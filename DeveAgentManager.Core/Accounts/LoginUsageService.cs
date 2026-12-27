using System.Collections.Concurrent;
using System.Text.Json;
using DeveAgentManager.Contracts;
using DeveAgentManager.Contracts.Pets;
using DeveAgentManager.Core.Abstractions;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Events;
using DeveAgentManager.Core.Setup;
using DeveAgentManager.Core.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DeveAgentManager.Core.Accounts;

/// <summary>
/// How much of each subscription login is used (docs/login-usage.md). Readings come from the provider (Codex, Grok) and
/// from running agents (Codex's session file, Claude Code's status line); the newest one counts, whatever its source.
/// </summary>
public sealed class LoginUsageService(IDbContextFactory<ManagerDbContext> factory, AccountService accounts, UserSettingsStore settings,
    ManagerEvents events, TimeProvider clock, ILogger<LoginUsageService> logger)
{
    /// <summary>A provider is asked this often while agents use the login, and less often otherwise.</summary>
    internal static readonly TimeSpan BusyInterval = TimeSpan.FromMinutes(10), IdleInterval = TimeSpan.FromMinutes(30);

    /// <summary>Reset times of the same window differ by seconds between readings.</summary>
    private static readonly TimeSpan SameReset = TimeSpan.FromMinutes(10);
    private const int WeekMinutes = 7 * 24 * 60;

    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly ConcurrentDictionary<Guid, string> _observed = new();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// A reading an agent's Runner reported. Runners are not trusted with other logins: it only counts for the login the
    /// agent runs with. Cheap when nothing changed, as every agent check calls it.
    /// </summary>
    public async Task ObserveAsync(Guid agentId, Guid? runningAccountId, AgentUsageObservation reading, CancellationToken ct)
    {
        if (runningAccountId is not { } accountId || !Guid.TryParse(reading.Account, out var reported) || reported != accountId
            || reading.Stamp is not { Length: > 0 and < 100 } || reading.Windows is not { Count: > 0 and <= 4 }
            || !double.IsFinite(reading.AgeSeconds) || reading.AgeSeconds > TimeSpan.FromDays(40).TotalSeconds) return;
        var stamp = accountId.ToString("N") + reading.Stamp;
        if (_observed.GetValueOrDefault(agentId) == stamp) return;
        var at = Now.AddSeconds(-Math.Max(0, reading.AgeSeconds));
        var windows = reading.Windows.Where(w => w is not null && double.IsFinite(w.Used) && w.Minutes is > 0 and <= 60 * 24 * 40)
            .Select(w => new UsageWindowDto(w.Minutes, w.Used, w.ResetsAt is > 0 and < 100_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds(w.ResetsAt.Value).UtcDateTime : null)).ToList();
        if (windows.Count == 0) return;
        await RecordAsync(accountId, new LoginUsageReading(at, windows, reading.Plan is { Length: <= 40 } ? reading.Plan : null), ct);
        _observed[agentId] = stamp;
    }

    /// <summary>Saves a reading unless a newer one is known. Returns whether it was newer.</summary>
    public async Task<bool> RecordAsync(Guid accountId, LoginUsageReading reading, CancellationToken ct)
    {
        var changed = false;
        await _writes.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            if (!await db.Accounts.AnyAsync(a => a.Id == accountId && a.Kind == AccountKind.Subscription, ct)) return false;
            var state = await StateAsync(db, accountId, ct);
            // Clocks and transfers are not exact to the second; the same reading must not count twice.
            if (state.ReadAt is { } last && reading.At <= last.AddSeconds(5)) return false;
            var windows = reading.Windows.Where(w => Plausible(w, reading.At)).Select(w => w with { UsedPercent = Math.Clamp(w.UsedPercent, 0, 100) }).ToList();
            if (windows.Count == 0 && reading.Windows.Count > 0) return false;
            var shortWindow = windows.FirstOrDefault(w => w.IsShort);
            var week = windows.Where(w => !w.IsShort).MaxBy(w => w.Minutes);
            changed = state.ReadAt is null
                || shortWindow is not null && Differs(shortWindow, state.ShortUsed, state.ShortResetsAt)
                || week is not null && Differs(week, state.WeekUsed, state.WeekResetsAt)
                || (reading.Plan ?? state.Plan) != state.Plan;
            state.ReadAt = reading.At;
            state.Plan = reading.Plan ?? state.Plan;
            if (reading.CanExceed is { } canExceed) (state.CanExceed, state.Extra) = (canExceed, reading.Extra);
            // A source can leave a window out; the one known then still stands.
            if (shortWindow is not null)
            {
                (state.ShortMinutes, state.ShortUsed, state.ShortResetsAt) = (shortWindow.Minutes, shortWindow.UsedPercent, shortWindow.ResetsAt);
                await KeepWindowAsync(db, accountId, shortWindow, reading.At, ct);
            }
            if (week is not null)
            {
                (state.WeekMinutes, state.WeekUsed, state.WeekResetsAt) = (week.Minutes, week.UsedPercent, week.ResetsAt);
                await KeepWindowAsync(db, accountId, week, reading.At, ct);
                await KeepPointAsync(db, accountId, week.UsedPercent, reading.At, ct);
            }
            await db.SaveChangesAsync(ct);
        }
        finally { _writes.Release(); }
        if (changed) events.Publish(new ManagerEvent(ManagerEventKind.LoginUsageChanged));
        return true;
    }

    private static bool Plausible(UsageWindowDto window, DateTime at) => double.IsFinite(window.UsedPercent) && window.Minutes > 0
        && (window.ResetsAt is not { } reset || reset > at.AddMinutes(-window.Minutes) && reset < at.AddMinutes(window.Minutes).AddHours(1));

    private static bool Differs(UsageWindowDto window, double used, DateTime? resetsAt) =>
        Math.Round(window.UsedPercent) != Math.Round(used) || !Same(window.ResetsAt, resetsAt);

    private static bool Same(DateTime? one, DateTime? other) => one is { } a && other is { } b ? (a - b).Duration() <= SameReset : one is null && other is null;

    private static async Task<AccountUsage> StateAsync(ManagerDbContext db, Guid accountId, CancellationToken ct)
    {
        var state = await db.AccountUsages.FindAsync([accountId], ct);
        if (state is null) db.AccountUsages.Add(state = new AccountUsage { AccountId = accountId });
        return state;
    }

    private static async Task KeepWindowAsync(ManagerDbContext db, Guid accountId, UsageWindowDto window, DateTime at, CancellationToken ct)
    {
        if (window.ResetsAt is not { } reset) return;
        var (from, to) = (reset - SameReset, reset + SameReset);
        var kept = db.AccountUsageWindows.Local.FirstOrDefault(w => w.AccountId == accountId && w.Minutes == window.Minutes && w.ResetsAt >= from && w.ResetsAt <= to)
            ?? await db.AccountUsageWindows.FirstOrDefaultAsync(w => w.AccountId == accountId && w.Minutes == window.Minutes && w.ResetsAt >= from && w.ResetsAt <= to, ct);
        if (kept is null) db.AccountUsageWindows.Add(kept = new AccountUsageWindow { AccountId = accountId, Minutes = window.Minutes, ResetsAt = reset });
        kept.Used = Math.Max(kept.Used, window.UsedPercent);
        if (at > kept.LastAt) kept.LastAt = at;
    }

    private static async Task KeepPointAsync(ManagerDbContext db, Guid accountId, double used, DateTime at, CancellationToken ct)
    {
        var last = await db.AccountUsagePoints.AsNoTracking().Where(p => p.AccountId == accountId && p.At <= at).OrderByDescending(p => p.At).FirstOrDefaultAsync(ct);
        if (last is null || last.At < at && Math.Round(last.Used) != Math.Round(used)) db.AccountUsagePoints.Add(new AccountUsagePoint { AccountId = accountId, At = at, Used = used });
    }

    /// <summary>Asks the providers that can tell, for the logins that are due. A failure is kept with the login and tried again later.</summary>
    public async Task CheckDueAsync(CancellationToken ct)
    {
        List<(Account Account, bool Busy)> due = [];
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            var now = Now;
            var readable = accounts.Harnesses.Where(h => h.ReadsUsage).Select(h => h.Id).ToList();
            var waiting = await db.AccountUsages.Where(u => u.NextCheckAt > now).Select(u => u.AccountId).ToListAsync(ct);
            foreach (var account in await db.Accounts.AsNoTracking().Where(a => a.Enabled && a.ManagedRenewal && a.Kind == AccountKind.Subscription
                         && readable.Contains(a.HarnessId) && !waiting.Contains(a.Id)).ToListAsync(ct))
                due.Add((account, await Running(AccountService.RelevantAgents(db, account.Id)).AnyAsync(ct)));
        }

        foreach (var (account, busy) in due)
        {
            string? problem = null;
            var next = busy ? BusyInterval : IdleInterval;
            try { await RecordAsync(account.Id, await accounts.ReadUsageAsync(account, ct), ct); }
            catch (UsageReadException ex)
            {
                problem = ex.Message;
                next = ex.RetryAfter is { } wait && wait > IdleInterval ? wait < TimeSpan.FromDays(1) ? wait : TimeSpan.FromDays(1) : IdleInterval;
            }
            catch (AccountRenewalException ex) { problem = ex.Message; next = IdleInterval; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException && !ct.IsCancellationRequested)
            {
                problem = ex is HttpRequestException or TaskCanceledException ? $"{accounts.GetHarness(account.HarnessId).DisplayName} couldn't be reached to read the usage."
                    : $"{accounts.GetHarness(account.HarnessId).DisplayName} answered the usage request in a way the Manager doesn't know.";
                logger.LogDebug(ex, "Reading the usage of login {Account} failed", account.Name);
            }
            await UpdateAsync(account.Id, state =>
            {
                // Once, not at every try.
                if (problem is not null && problem != state.Problem) logger.LogInformation("The usage of login {Account} couldn't be read: {Problem}", account.Name, problem);
                (state.Problem, state.NextCheckAt) = (problem, Now + next);
            }, ct);
        }
    }

    private async Task UpdateAsync(Guid accountId, Action<AccountUsage> change, CancellationToken ct)
    {
        await _writes.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            if (!await db.Accounts.AnyAsync(a => a.Id == accountId, ct)) return;
            change(await StateAsync(db, accountId, ct));
            await db.SaveChangesAsync(ct);
        }
        finally { _writes.Release(); }
    }

    private static IQueryable<Agent> Running(IQueryable<Agent> agents) => agents.Where(a => a.State == AgentState.Running || a.State == AgentState.Starting);

    /// <summary>
    /// Counts a conversation's recorded tokens for the login its agent uses now. Tokens already counted stay with the login
    /// that used them, so switching a login splits a conversation between both.
    /// </summary>
    public async Task SpendAsync(Guid sessionId, IReadOnlyList<SessionUsageTurn> turns, CancellationToken ct)
    {
        var since = Now.AddDays(-9);
        if (!turns.Any(t => t.Tokens > 0 && t.StartedAt >= since)) return;
        await _writes.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var agent = await AgentOfAsync(db, sessionId, ct);
            if (agent is null || await LoginOfAsync(db, agent, ct) is not { } accountId) return;
            // A conversation copied to a new agent brings its past along; that wasn't used again.
            var from = agent.CreatedAt > since ? agent.CreatedAt : since;
            var hours = turns.Where(t => t.Tokens > 0 && t.StartedAt >= from).GroupBy(t => Hour(t.StartedAt)).ToDictionary(g => g.Key, g => g.Sum(t => t.Tokens));
            var kept = await db.AccountSpends.Where(s => s.SessionId == sessionId && s.Hour >= since.AddHours(-1)).ToListAsync(ct);
            foreach (var (hour, tokens) in hours)
            {
                var added = tokens - kept.Where(s => s.Hour == hour).Sum(s => s.Tokens);
                if (added <= 0) continue;
                var row = kept.FirstOrDefault(s => s.Hour == hour && s.AccountId == accountId);
                if (row is null) db.AccountSpends.Add(row = new AccountSpend { AccountId = accountId, SessionId = sessionId, Hour = hour });
                row.Tokens += added;
            }
            await db.SaveChangesAsync(ct);
        }
        finally { _writes.Release(); }
    }

    private static Task<Agent?> AgentOfAsync(ManagerDbContext db, Guid sessionId, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => db.Sessions.Any(s => s.Id == sessionId && s.AgentId == a.Id), ct);

    private static DateTime Hour(DateTime at) => new(at.Year, at.Month, at.Day, at.Hour, 0, 0, DateTimeKind.Utc);

    private static async Task<Guid?> LoginOfAsync(ManagerDbContext db, Agent agent, CancellationToken ct)
    {
        if ((agent.RunningAccountId ?? agent.AccountId) is { } id) return await db.Accounts.AnyAsync(a => a.Id == id, ct) ? id : null;
        if (agent.HarnessId != "pi") return await db.UserHarnessDefaults.Where(p => p.UserId == agent.OwnerId && p.HarnessId == agent.HarnessId).Select(p => (Guid?)p.AccountId).FirstOrDefaultAsync(ct);
        // pi can use several logins at once and doesn't say which one a reply used.
        var logins = await db.AgentPiLogins.Where(b => b.AgentId == agent.Id).Select(b => b.AccountId).Take(2).ToListAsync(ct);
        return logins.Count == 1 ? logins[0] : null;
    }

    /// <summary>The subscription logins the user can use, with what is left of them.</summary>
    public async Task<List<LoginUsageDto>> ListAsync(CurrentUser user, CancellationToken ct)
    {
        var now = Now;
        var dismissed = await settings.GetUsageDismissalsAsync(user.Id, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var defaults = await db.UserHarnessDefaults.Where(p => p.UserId == user.Id).Select(p => p.AccountId).ToListAsync(ct);
        var rows = await (from a in db.Accounts.AsNoTracking()
            join g in db.AccountGrants on a.Id equals g.AccountId
            join u in db.AccountUsages on a.Id equals u.AccountId into usages
            from usage in usages.DefaultIfEmpty()
            where g.UserId == user.Id && a.Enabled && a.Kind == AccountKind.Subscription
            orderby a.HarnessId, a.Name
            select new { Account = a, g.Access, Username = a.CreatedBy == null ? null : a.CreatedBy.Username, Usage = usage }).ToListAsync(ct);
        var tracks = await TracksAsync(db, rows.Where(r => r.Usage?.WeekResetsAt > now).ToDictionary(r => r.Account.Id, r => r.Usage!.WeekResetsAt!.Value.AddMinutes(-r.Usage.WeekMinutes ?? 0)), ct);
        var result = new List<LoginUsageDto>();
        foreach (var row in rows)
        {
            var agents = Running(AccountService.RelevantAgents(db, row.Account.Id));
            if (row.Access != AccountAccess.Manage && !user.Has(UserRoles.HarnessLoginManager)) agents = agents.Where(a => a.OwnerId == user.Id);
            result.Add(ToDto(row.Account, row.Access, row.Username, defaults.Contains(row.Account.Id), row.Usage, tracks.GetValueOrDefault(row.Account.Id)?.RestartedAt, await agents.CountAsync(ct), dismissed, now));
        }
        return result;
    }

    /// <summary>How each login's week went since it started.</summary>
    private static async Task<Dictionary<Guid, UsageTrack>> TracksAsync(ManagerDbContext db, IReadOnlyDictionary<Guid, DateTime> starts, CancellationToken ct)
    {
        if (starts.Count == 0) return [];
        var (ids, first) = (starts.Keys.ToList(), starts.Values.Min());
        var points = await db.AccountUsagePoints.AsNoTracking().Where(p => ids.Contains(p.AccountId) && p.At >= first).OrderBy(p => p.At).ToListAsync(ct);
        return points.Where(p => p.At >= starts[p.AccountId]).GroupBy(p => p.AccountId)
            .ToDictionary(g => g.Key, g => UsageForecast.Track(g.Select(p => new UsagePointDto(p.At, p.Used)).ToList()));
    }

    internal static LoginUsageDto ToDto(Account account, AccountAccess access, string? username, bool isDefault, AccountUsage? usage, DateTime? restartedAt, int agents,
        IReadOnlyDictionary<Guid, DateTime> dismissed, DateTime now)
    {
        var shortWindow = UsageForecast.Current(usage?.ShortMinutes is { } minutes ? new(minutes, usage.ShortUsed, usage.ShortResetsAt) : null, now);
        var week = UsageForecast.Current(usage?.WeekMinutes is { } weekMinutes ? new(weekMinutes, usage.WeekUsed, usage.WeekResetsAt, restartedAt) : null, now);
        var runsOut = UsageForecast.RunsOutAt(week, now);
        var canExceed = usage?.CanExceed == true;
        var soon = !canExceed && UsageForecast.RunsOutSoon(runsOut, now);
        var alert = agents > 0 && soon && !Same(dismissed.TryGetValue(account.Id, out var until) ? until : null, week!.ResetsAt);
        return new(account.Id, account.HarnessId, account.Name, username, isDefault, access, usage?.Plan, usage?.Extra, shortWindow, week, usage?.ReadAt,
            usage?.Problem, agents, runsOut, canExceed ? null : UsageForecast.BlockedUntil(shortWindow, week), soon, canExceed, alert);
    }

    /// <summary>Hides the notification that a login runs out, until its next week.</summary>
    public async Task DismissAsync(CurrentUser user, Guid accountId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if ((await db.AccountUsages.AsNoTracking().FirstOrDefaultAsync(u => u.AccountId == accountId, ct))?.WeekResetsAt is not { } reset) return;
        var now = Now;
        var dismissed = (await settings.GetUsageDismissalsAsync(user.Id, ct)).Where(d => d.Value > now).ToDictionary();
        dismissed[accountId] = reset;
        await settings.SaveUsageDismissalsAsync(user.Id, dismissed, ct);
    }

    /// <summary>Which agents used the logins this week, and how much of the past weeks was used.</summary>
    public async Task<UsageHistoryDto> HistoryAsync(CurrentUser user, CancellationToken ct)
    {
        var logins = await ListAsync(user, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var agents = new List<UsageShareDto>();
        var weeks = new List<UsageWeeksDto>();
        foreach (var login in logins)
        {
            agents.AddRange(await SharesAsync(db, user, login, byAgent: true, ct));
            var minutes = login.Week?.Minutes ?? WeekMinutes;
            var past = await db.AccountUsageWindows.AsNoTracking().Where(w => w.AccountId == login.AccountId && w.Minutes == minutes)
                .OrderByDescending(w => w.LastAt).Take(7).ToListAsync(ct);
            weeks.Add(new(login.AccountId, past.Where(w => !Same(w.ResetsAt, login.Week?.ResetsAt)).Take(5).Reverse().Select(w => w.Used).ToList()));
        }
        return new(agents.OrderByDescending(a => a.Percent).ToList(), weeks);
    }

    public async Task<LoginUsageDetailDto> DetailAsync(CurrentUser user, Guid accountId, CancellationToken ct)
    {
        var login = (await ListAsync(user, ct)).FirstOrDefault(l => l.AccountId == accountId) ?? throw new KeyNotFoundException("Subscription login not found.");
        await using var db = await factory.CreateDbContextAsync(ct);
        if (login.Week is not { ResetsAt: { } reset, Minutes: var minutes }) return new(login, [], [], [], 0);
        var start = reset.AddMinutes(-minutes);
        var track = (await TracksAsync(db, new Dictionary<Guid, DateTime> { [accountId] = start }, ct)).GetValueOrDefault(accountId);
        var windows = await db.AccountUsageWindows.AsNoTracking().Where(w => w.AccountId == accountId && w.Minutes < 24 * 60 && w.ResetsAt > start)
            .OrderBy(w => w.ResetsAt).Select(w => new UsageWindowDto(w.Minutes, w.Used, w.ResetsAt)).ToListAsync(ct);
        return new(login, track?.Points ?? [], windows, await SharesAsync(db, user, login, byAgent: false, ct), track?.Total ?? 0);
    }

    /// <summary>
    /// Splits the week's use (since an early reset, if there was one) by recorded tokens. Agents and
    /// conversations the user can't see are one nameless entry, so the others keep their real share.
    /// </summary>
    private static async Task<List<UsageShareDto>> SharesAsync(ManagerDbContext db, CurrentUser user, LoginUsageDto login, bool byAgent, CancellationToken ct)
    {
        if (login.Week is not { StartedAt: { } since, UsedPercent: > 0 and var used }) return [];
        var start = Hour(since);
        var spends = await (from s in db.AccountSpends.AsNoTracking()
            where s.AccountId == login.AccountId && s.Hour >= start
            group s by s.SessionId into g
            select new { SessionId = g.Key, Tokens = g.Sum(s => s.Tokens) }).ToListAsync(ct);
        var total = spends.Sum(s => (double)s.Tokens);
        if (total <= 0) return [];
        var ids = spends.Select(s => s.SessionId).ToList();
        var sessions = await db.Sessions.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.Title, s.AgentId }).ToDictionaryAsync(s => s.Id, ct);
        var visibleSessions = (await AccessControl.VisibleSessions(db, user).Where(s => ids.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct)).ToHashSet();
        var agents = await AccessControl.VisibleAgents(db, user).Select(a => new { a.Id, a.Name }).ToDictionaryAsync(a => a.Id, a => a.Name, ct);
        return spends.Select(s =>
            {
                var session = sessions[s.SessionId];
                var agentId = session.AgentId is { } id && agents.ContainsKey(id) ? session.AgentId : null;
                var name = agentId is null ? null : agents[agentId.Value];
                return byAgent
                    ? (Key: agentId, Session: (Guid?)null, Name: name ?? "Other agents", Agent: name, s.Tokens)
                    : visibleSessions.Contains(s.SessionId) ? (Key: (Guid?)s.SessionId, Session: s.SessionId, Name: session.Title, Agent: name, s.Tokens)
                    : (Key: null, Session: null, Name: "Other conversations", Agent: null, s.Tokens);
            })
            .GroupBy(s => s.Key)
            .Select(g => new UsageShareDto(login.AccountId, byAgent ? g.Key : g.First().Agent is null ? null : sessions[g.Key!.Value].AgentId, g.First().Session, g.First().Name, g.First().Agent,
                g.Sum(s => (double)s.Tokens) / total * used))
            .Where(s => s.Percent >= 0.5).OrderByDescending(s => s.Percent).ToList();
    }

    /// <summary>Logins whose earlier readings may be in the saved Codex conversations (<see cref="ImportAsync"/>).</summary>
    internal async Task<List<Guid>> WithoutHistoryAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await (from u in db.AccountUsages join a in db.Accounts on u.AccountId equals a.Id
            where !u.HistoryImported && u.WeekResetsAt != null && a.HarnessId == "codex" select a.Id).ToListAsync(ct);
    }

    /// <summary>
    /// Adds readings from before the Manager kept them. A session file doesn't name its login, but a week's reset time tells
    /// them apart: this week's readings belong to the login with the same reset. An older week is only taken when every
    /// conversation in it belongs to one login and it doesn't overlap a week that login already has.
    /// </summary>
    internal async Task ImportAsync(IReadOnlyCollection<Guid> accountIds, IReadOnlyList<LoggedUsage> readings, CancellationToken ct)
    {
        var changed = false;
        await _writes.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var states = await db.AccountUsages.Where(u => accountIds.Contains(u.AccountId)).ToListAsync(ct);
            var owners = new Dictionary<Guid, Guid?>();
            foreach (var sessionId in readings.Select(r => r.SessionId).Distinct())
                owners[sessionId] = await AgentOfAsync(db, sessionId, ct) is { } agent
                    ? await LoginOfAsync(db, agent, ct) : null;
            var weeks = new List<List<LoggedUsage>>();
            foreach (var reading in readings.Where(r => r.Week.ResetsAt is not null).OrderBy(r => r.Week.ResetsAt))
                if (weeks.LastOrDefault() is { } group && Same(group[0].Week.ResetsAt, reading.Week.ResetsAt)) group.Add(reading);
                else weeks.Add([reading]);
            // This week first: older ones must not overlap it.
            foreach (var week in weeks.OrderByDescending(w => w[0].Week.ResetsAt))
            {
                var reset = week[0].Week.ResetsAt!.Value;
                var state = states.FirstOrDefault(s => Same(s.WeekResetsAt, reset));
                if (state is null)
                {
                    var login = week.Select(r => owners.GetValueOrDefault(r.SessionId)).Distinct().ToList();
                    if (login is not [{ } only] || (state = states.FirstOrDefault(s => s.AccountId == only)) is null || reset > state.WeekResetsAt) continue;
                    var known = db.AccountUsageWindows.Local.Where(w => w.AccountId == only && w.Minutes == week[0].Week.Minutes).Select(w => w.ResetsAt)
                        .Concat(await db.AccountUsageWindows.Where(w => w.AccountId == only && w.Minutes == week[0].Week.Minutes).Select(w => w.ResetsAt).ToListAsync(ct));
                    if (known.Any(r => (r - reset).Duration() < TimeSpan.FromMinutes(week[0].Week.Minutes) - SameReset)) continue;
                }
                var used = -1d;
                var taken = (await db.AccountUsagePoints.Where(p => p.AccountId == state.AccountId).Select(p => p.At).ToListAsync(ct)).ToHashSet();
                foreach (var reading in week.OrderBy(r => r.At))
                {
                    await KeepWindowAsync(db, state.AccountId, reading.Week, reading.At, ct);
                    if (reading.Short is not null) await KeepWindowAsync(db, state.AccountId, reading.Short, reading.At, ct);
                    // Conversations report out of step: one that was idle repeats an older, lower number.
                    if (Math.Round(reading.Week.UsedPercent) <= Math.Round(used)) continue;
                    used = reading.Week.UsedPercent;
                    if (taken.Add(reading.At)) db.AccountUsagePoints.Add(new AccountUsagePoint { AccountId = state.AccountId, At = reading.At, Used = used });
                }
                changed = true;
            }
            foreach (var state in states) state.HistoryImported = true;
            await db.SaveChangesAsync(ct);
        }
        finally { _writes.Release(); }
        if (changed) events.Publish(new ManagerEvent(ManagerEventKind.LoginUsageChanged));
    }

    /// <summary>Drops what no page shows anymore.</summary>
    public async Task PruneAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var (month, quarter) = (Now.AddDays(-35), Now.AddDays(-90));
        await db.AccountUsagePoints.Where(p => p.At < month).ExecuteDeleteAsync(ct);
        await db.AccountSpends.Where(s => s.Hour < month).ExecuteDeleteAsync(ct);
        await db.AccountUsageWindows.Where(w => w.LastAt < month && w.Minutes < 24 * 60 || w.LastAt < quarter && w.Minutes <= WeekMinutes || w.LastAt < Now.AddDays(-250)).ExecuteDeleteAsync(ct);
    }
}

/// <summary>What the agent check read on the Runner (Scripts/agent-activity.py): untrusted, see <see cref="LoginUsageService.ObserveAsync"/>.</summary>
/// <param name="Account">The login's id, from the environment or login file the harness runs with.</param>
/// <param name="Stamp">Changes with every new reading.</param>
public sealed record AgentUsageObservation(string? Account, string? Stamp, double AgeSeconds, IReadOnlyList<AgentUsageWindow>? Windows, string? Plan = null);

/// <param name="ResetsAt">Epoch seconds.</param>
public sealed record AgentUsageWindow(int Minutes, double Used, long? ResetsAt);

/// <summary>A reading Codex wrote into a saved conversation.</summary>
internal sealed record LoggedUsage(Guid SessionId, DateTime At, UsageWindowDto? Short, UsageWindowDto Week);
