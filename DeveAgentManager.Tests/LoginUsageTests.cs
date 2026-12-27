using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeveAgentManager.Contracts;
using DeveAgentManager.Contracts.Pets;
using DeveAgentManager.Core.Abstractions;
using DeveAgentManager.Core.Accounts;
using DeveAgentManager.Core.Agents;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Events;
using DeveAgentManager.Core.Security;
using DeveAgentManager.Core.Sessions;
using DeveAgentManager.Core.Setup;
using DeveAgentManager.Core.Users;
using DeveAgentManager.Harnesses.Claude;
using DeveAgentManager.Harnesses.Codex;
using DeveAgentManager.Harnesses.Grok;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeveAgentManager.Tests;

/// <summary>What is left of subscription logins (docs/login-usage.md): sources, storage, forecasts and who sees what.</summary>
public sealed class LoginUsageTests : IAsyncLifetime
{
    private const int Hours5 = 300, Week = 10080;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    // The user's own Codex week: started Saturday 19 December 23:33, reset a week later.
    private static readonly DateTime Now = new(2026, 12, 21, 21, 40, 0, DateTimeKind.Utc);
    private static readonly DateTime Reset = new(2026, 12, 26, 22, 33, 32, DateTimeKind.Utc);

    private readonly string _folder = Directory.CreateTempSubdirectory("dam-usage-").FullName;
    private readonly Clock _clock = new();
    private readonly ManagerEvents _events = new();
    private readonly Provider _provider = new();
    private readonly Guid _owner = Guid.NewGuid(), _guest = Guid.NewGuid(), _runner = Guid.NewGuid();
    private Factory _factory = null!;
    private SecretProtector _protector = null!;
    private LoginUsageService _usage = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = new(Path.Combine(_folder, "test.db"));
        _protector = new(DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_folder, "keys"))));
        await using var db = _factory.CreateDbContext();
        await db.Database.MigrateAsync(Ct);
        db.Users.AddRange(new User { Id = _owner, Username = "owner", DisplayName = "Owner" }, new User { Id = _guest, Username = "guest", DisplayName = "Guest" });
        db.Runners.Add(new Runner { Id = _runner, Name = "runner-01", OwnerId = _owner, State = RunnerState.Ready });
        await db.SaveChangesAsync(Ct);
        var accounts = new AccountService(_factory, _protector, null!, [new CodexHarness(_provider), new GrokHarness(_provider), new ClaudeHarness()], _events, NullLogger<AccountService>.Instance);
        _usage = new(_factory, accounts, new(_factory, _protector, _events), _events, _clock, NullLogger<LoginUsageService>.Instance);
    }

    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public void AWeekRunsOutAtItsOwnPace()
    {
        // 90% after two days: used up early on Tuesday, long before Saturday.
        var week = new UsageWindowDto(Week, 90, Reset);
        Assert.Equal(new DateTime(2026, 12, 22, 3, 0, 0, DateTimeKind.Utc), UsageForecast.RunsOutAt(week, Now));
        Assert.True(UsageForecast.RunsOutSoon(UsageForecast.RunsOutAt(week, Now), Now));
        Assert.Null(UsageForecast.RunsOutAt(week with { UsedPercent = 20 }, Now)); // Lasts.
        Assert.Null(UsageForecast.RunsOutAt(week with { UsedPercent = 99 }, Reset.AddHours(-3))); // An hour early: too close to call.
        Assert.False(UsageForecast.RunsOutSoon(null, Now));
        Assert.Null(UsageForecast.RunsOutAt(week with { UsedPercent = 100 }, Now)); // Already out: BlockedUntil says until when.
        Assert.Null(UsageForecast.RunsOutAt(week with { UsedPercent = 9 }, Reset.AddDays(-7).AddHours(2))); // Too early to say.
        Assert.NotNull(UsageForecast.RunsOutAt(week with { UsedPercent = 40 }, Reset.AddDays(-7).AddHours(6)));
        var fiveHours = new UsageWindowDto(Hours5, 100, Now.AddHours(1));
        Assert.Equal(Now.AddHours(1), UsageForecast.BlockedUntil(fiveHours, week));
        Assert.Equal(Reset, UsageForecast.BlockedUntil(fiveHours, week with { UsedPercent = 100 }));
        Assert.Null(UsageForecast.BlockedUntil(UsageForecast.Current(fiveHours, Now.AddHours(2)), week));
        Assert.Equal(new UsageWindowDto(Week, 0, null), UsageForecast.Current(week, Reset));
    }

    [Theory]
    // Hours into the week and percent used, what the graph shows, when the week started over, and everything used.
    [InlineData("1:20 9:60 20:98 30:2 40:30", "20 60 98 2 30", 30, 128)]
    [InlineData("1:20 9:60 20:98 30:2", "20 60 98 2", 30, 100)] // Just now.
    [InlineData("1:20 9:45 10:39 11:45 12:46", "20 45 46", null, 46)] // An idle agent's older number.
    [InlineData("1:20 9:45 10:39 22:46", "20 45 39 46", null, 52)] // Nobody corrected it for hours: shown as it was, but no reset.
    [InlineData("20:98 30:2 31:98 32:4 50:20", "98 4 20", 32, 118)] // An idle agent still has the number from before the reset.
    [InlineData("20:80 30:60 40:65", "80 60 65", null, 85)] // The provider raised the limit.
    [InlineData("2:12 9:3 20:9", "12 3 9", null, 18)] // Too little to be a used reset.
    [InlineData("20:98 30:1 60:95 70:0 80:10", "98 1 95 0 10", 70, 203)] // Twice in a week.
    [InlineData("", "", null, 0)]
    public void AnEarlyResetIsToldFromLateReadings(string readings, string shown, int? restarted, double total)
    {
        var start = Reset.AddDays(-7);
        var track = UsageForecast.Track(readings.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(r => r.Split(':'))
            .Select(r => new UsagePointDto(start.AddHours(int.Parse(r[0])), int.Parse(r[1]))).ToList());
        Assert.Equal(shown, string.Join(' ', track.Points.Select(p => p.UsedPercent)));
        Assert.Equal(restarted is { } hours ? start.AddHours(hours) : null, track.RestartedAt);
        Assert.Equal(total, track.Total);
    }

    [Fact]
    public async Task AnEarlyResetStartsANewPaceToTheSameEnd()
    {
        var id = await LoginAsync("claude", "test-only-token");
        var agent = await AgentAsync("billing", id, _owner);
        var docs = await AgentAsync("docs", id, _owner);
        var start = Reset.AddDays(-7);
        async Task Read(double hours, double used) => Assert.True(await _usage.RecordAsync(id, new(start.AddHours(hours), [new(Week, used, Reset)]), Ct));
        await Read(10, 50);
        await Read(48, 98);
        await Read(72, 0);
        await Read(96, 40);
        _clock.Now = start.AddHours(100);
        await Read(100, 50);
        await _usage.SpendAsync(docs.Session, [Turn("before", start.AddHours(40), 900)], Ct);
        await _usage.SpendAsync(agent.Session, [Turn("since", start.AddHours(90), 100)], Ct);

        var login = Assert.Single(await _usage.ListAsync(Owner, Ct));
        Assert.Equal((50d, Reset, start.AddHours(72)), (login.Week!.UsedPercent, login.Week.ResetsAt!.Value, login.Week.RestartedAt!.Value));
        // Half in 28 hours: the other half takes as long. Over the whole week it would seem to last.
        Assert.InRange(login.RunsOutAt!.Value, start.AddHours(127.5), start.AddHours(128.5));
        Assert.Null(UsageForecast.RunsOutAt(login.Week with { RestartedAt = null }, _clock.Now));
        var detail = await _usage.DetailAsync(Owner, id, Ct);
        Assert.Equal([50d, 98d, 0d, 40d, 50d], detail.Points.Select(p => p.UsedPercent));
        Assert.Equal(148, detail.TotalPercent);
        Assert.Equal([("About billing", 50d)], detail.Conversations.Select(c => (c.Name, c.Percent))); // What came before used the part that was given back.
        // The next week starts as usual.
        _clock.Now = Reset.AddHours(20);
        await _usage.RecordAsync(id, new(_clock.Now, [new(Week, 30, Reset.AddDays(7))]), Ct);
        Assert.Null(Assert.Single(await _usage.ListAsync(Owner, Ct)).Week!.RestartedAt);
        Assert.Equal([98d], Assert.Single((await _usage.HistoryAsync(Owner, Ct)).Weeks).Weeks);
    }

    [Fact]
    public async Task CodexTellsItsLimitsWithoutTheRefreshToken()
    {
        _provider.Answer = """
            {"plan_type":"plus","rate_limit":{"allowed":true,"limit_reached":false,
              "primary_window":{"used_percent":86,"limit_window_seconds":18000,"reset_after_seconds":60,"reset_at":1797862132},
              "secondary_window":{"used_percent":90,"limit_window_seconds":604800,"reset_after_seconds":60,"reset_at":1798324412}},
             "credits":{"has_credits":true,"unlimited":false,"balance":"12.50"},"additional_rate_limits":null,"rate_limit_reset_credits":{"available_count":2}}
            """;
        var reading = await new CodexHarness(_provider).ReadUsageAsync(CodexSecret(), Ct);
        Assert.Equal("Plus", reading.Plan);
        Assert.Equal("2 saved resets, 12.5 credits", reading.Extra);
        Assert.True(reading.CanExceed);
        Assert.Equal([new(Hours5, 86, DateTimeOffset.FromUnixTimeSeconds(1797862132).UtcDateTime), new(Week, 90, DateTimeOffset.FromUnixTimeSeconds(1798324412).UtcDateTime)], reading.Windows);
        var request = Assert.Single(_provider.Requests);
        Assert.Equal((HttpMethod.Get, CodexHarness.UsageUrl), (request.Method, request.RequestUri!.ToString()));
        Assert.Equal("Bearer test-only-access", request.Headers.Authorization!.ToString());
        Assert.Equal("test-account", request.Headers.GetValues("ChatGPT-Account-Id").Single());
        Assert.DoesNotContain("test-only-refresh", request.ToString());
    }

    [Theory]
    [InlineData("""{"config":{"creditUsagePercent":82,"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-16T21:10:00Z","end":"2026-12-23T21:10:00Z"},"prepaidBalance":{"val":63}},"subscriptionTier":"SuperGrok"}""", 82, "$0.63 prepaid")]
    [InlineData("""{"config":{"currentPeriod":{"start":"2026-12-16T21:10:00Z","end":"2026-12-23T21:10:00Z"}},"subscriptionTier":"SuperGrok"}""", 0, null)]
    public async Task GrokTellsItsWeek(string answer, double used, string? extra)
    {
        _provider.Answer = answer;
        var reading = await new GrokHarness(_provider).ReadUsageAsync(GrokSecret(), Ct);
        Assert.Equal(new UsageWindowDto(Week, used, new(2026, 12, 23, 21, 10, 0, DateTimeKind.Utc)), Assert.Single(reading.Windows));
        Assert.Equal(("SuperGrok", extra), (reading.Plan, reading.Extra));
        Assert.Equal(GrokHarness.UsageUrl, Assert.Single(_provider.Requests).RequestUri!.ToString());
    }

    [Fact]
    public async Task ALoginOfAnotherIssuerIsNeverSentToGrok()
    {
        await Assert.ThrowsAsync<UsageReadException>(() => new GrokHarness(_provider).ReadUsageAsync(GrokSecret().Replace("https://auth.x.ai\"", "https://example.com\""), Ct));
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task ProvidersAreAskedOnScheduleAndARefusalIsShownAndRetriedLater()
    {
        var id = await LoginAsync("codex", CodexSecret());
        await LoginAsync("claude", "test-only-token");
        _provider.Status = HttpStatusCode.Forbidden;
        await _usage.CheckDueAsync(Ct);
        await _usage.CheckDueAsync(Ct);
        Assert.Single(_provider.Requests); // Claude can't be asked, and a refusal isn't repeated every minute.
        var refused = (await _usage.ListAsync(Owner, Ct)).Single(l => l.AccountId == id);
        Assert.Equal("ChatGPT refused to show this login's usage (403).", refused.Problem);
        Assert.Null(refused.ReadAt);
        _provider.Status = HttpStatusCode.OK;
        _provider.Answer = """{"plan_type":"plus","rate_limit":{"secondary_window":{"used_percent":40,"limit_window_seconds":604800,"reset_at":1798324412}}}""";
        _clock.Now += LoginUsageService.IdleInterval + TimeSpan.FromMinutes(1);
        await _usage.CheckDueAsync(Ct);
        var read = (await _usage.ListAsync(Owner, Ct)).Single(l => l.AccountId == id);
        Assert.Null(read.Problem);
        Assert.Equal(40, read.Week!.UsedPercent);
        await using var db = _factory.CreateDbContext();
        await db.Accounts.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Enabled, false), Ct);
        _clock.Now += TimeSpan.FromHours(2);
        await _usage.CheckDueAsync(Ct);
        Assert.Equal(2, _provider.Requests.Count); // A disabled login is left alone.
    }

    [Fact]
    public async Task TheNewestReadingCountsAndOldOrImpossibleOnesDont()
    {
        var id = await LoginAsync("codex", CodexSecret());
        Assert.True(await _usage.RecordAsync(id, new(Now, [new(Hours5, 20, Now.AddHours(3)), new(Week, 50, Reset)], "Plus", "1 saved reset", false), Ct));
        Assert.False(await _usage.RecordAsync(id, new(Now.AddMinutes(-10), [new(Week, 45, Reset)]), Ct));
        Assert.False(await _usage.RecordAsync(id, new(Now.AddMinutes(1), [new(Week, 99, Now.AddYears(1))]), Ct));
        // An agent's reading leaves out what only the provider knows.
        Assert.True(await _usage.RecordAsync(id, new(Now.AddMinutes(2), [new(Week, 250, Reset.AddSeconds(3))]), Ct));
        _clock.Now = Now.AddMinutes(3);
        var login = Assert.Single(await _usage.ListAsync(Owner, Ct));
        Assert.Equal((100d, 20d, "Plus", "1 saved reset"), (login.Week!.UsedPercent, login.Short!.UsedPercent, login.Plan, login.Extra));
        Assert.Equal(Reset.AddSeconds(3), login.BlockedUntil);
        var detail = await _usage.DetailAsync(Owner, id, Ct);
        Assert.Equal([50d, 100d], detail.Points.Select(p => p.UsedPercent));
        Assert.Single(detail.ShortWindows); // Resets seconds apart are the same window.
    }

    [Fact]
    public async Task ARunnerOnlyReportsForTheLoginItsAgentUses()
    {
        var id = await LoginAsync("claude", "test-only-token");
        var other = await LoginAsync("claude", "test-only-other");
        var agent = Guid.NewGuid();
        AgentUsageObservation Report(Guid account, string stamp, double used) => new(account.ToString("N"), stamp, 30, [new(Week, used, new DateTimeOffset(Reset).ToUnixTimeSeconds())]);
        await _usage.ObserveAsync(agent, id, Report(other, "1", 99), Ct);
        await _usage.ObserveAsync(agent, null, Report(id, "1", 99), Ct);
        await _usage.ObserveAsync(agent, id, new(id.ToString("N"), "1", double.NaN, [new(Week, 5, null)]), Ct);
        await _usage.ObserveAsync(agent, id, new(id.ToString("N"), "1", 0, [new(Week, double.NaN, null)]), Ct);
        Assert.All(await _usage.ListAsync(Owner, Ct), l => Assert.Null(l.ReadAt));
        var changes = 0;
        _events.Changed += e => { if (e.Kind == ManagerEventKind.LoginUsageChanged) changes++; };
        await _usage.ObserveAsync(agent, id, Report(id, "2", 33), Ct);
        _clock.Now += TimeSpan.FromMinutes(1);
        await _usage.ObserveAsync(agent, id, Report(id, "2", 33), Ct); // The same reading, seen again by the next check.
        var login = (await _usage.ListAsync(Owner, Ct)).Single(l => l.AccountId == id);
        Assert.Equal((33d, Now.AddSeconds(-30), 1), (login.Week!.UsedPercent, login.ReadAt!.Value, changes));
    }

    [Fact]
    public async Task RunningOutSoonIsAnAlertOncePerWeekAndOnlyWhileAgentsUseIt()
    {
        var id = await LoginAsync("codex", CodexSecret());
        await _usage.RecordAsync(id, new(Now, [new(Week, 90, Reset)], CanExceed: false), Ct);
        Assert.False((await _usage.ListAsync(Owner, Ct)).Single().Alert);
        await AgentAsync("billing", id, _owner);
        var login = (await _usage.ListAsync(Owner, Ct)).Single();
        Assert.Equal((true, 1), (login.Alert, login.AgentCount));
        await _usage.DismissAsync(Owner, id, Ct);
        Assert.False((await _usage.ListAsync(Owner, Ct)).Single().Alert);
        // The next week is a new alert.
        _clock.Now = Now.AddDays(7);
        await _usage.RecordAsync(id, new(_clock.Now, [new(Week, 95, Reset.AddDays(7))]), Ct);
        Assert.True((await _usage.ListAsync(Owner, Ct)).Single().Alert);
    }

    [Fact]
    public async Task UseIsSplitByTokensPerLoginAndHidesWhatTheUserCantSee()
    {
        var id = await LoginAsync("codex", CodexSecret(), (_guest, AccountAccess.Use));
        var second = await LoginAsync("codex", CodexSecret());
        await _usage.RecordAsync(id, new(Now, [new(Week, 80, Reset)]), Ct);
        await _usage.RecordAsync(second, new(Now, [new(Week, 10, Reset.AddDays(1))]), Ct);
        var billing = await AgentAsync("billing", id, _owner);
        var docs = await AgentAsync("docs", id, _guest);
        var at = Now.AddHours(-3);
        await _usage.SpendAsync(billing.Session, [Turn("old", Now.AddDays(-8), 900), Turn("a", at, 100)], Ct);
        await _usage.SpendAsync(billing.Session, [Turn("old", Now.AddDays(-8), 900), Turn("a", at, 200), Turn("b", at, 100)], Ct);
        await _usage.SpendAsync(docs.Session, [Turn("c", at, 100)], Ct);
        // After switching logins only what comes on top counts for the new one.
        await using (var db = _factory.CreateDbContext())
            await db.Agents.Where(a => a.Id == billing.Agent).ExecuteUpdateAsync(s => s.SetProperty(a => a.RunningAccountId, second), Ct);
        await _usage.SpendAsync(billing.Session, [Turn("a", at, 200), Turn("b", at, 150)], Ct);

        var owner = (await _usage.HistoryAsync(Owner, Ct)).Agents;
        Assert.Equal([("billing", 60d), ("docs", 20d)], owner.Where(a => a.AccountId == id).Select(a => (a.Name, a.Percent)));
        Assert.Equal([("billing", 10d)], owner.Where(a => a.AccountId == second).Select(a => (a.Name, a.Percent)));
        var guest = (await _usage.HistoryAsync(TestUsers.Plain(_guest), Ct)).Agents;
        Assert.Equal([("Other agents", (Guid?)null, 60d), ("docs", docs.Agent, 20d)], guest.Select(a => (a.Name, a.AgentId, a.Percent)));
        var conversations = (await _usage.DetailAsync(TestUsers.Plain(_guest), id, Ct)).Conversations;
        Assert.Equal([("Other conversations", (Guid?)null), ("About docs", docs.Session)], conversations.Select(c => (c.Name, c.SessionId)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _usage.DetailAsync(TestUsers.Plain(_guest), second, Ct));
        Assert.Equal(0, (await _usage.ListAsync(TestUsers.Plain(_guest), Ct)).Single(l => l.AccountId == id).AgentCount - 1); // Only their own agent.
    }

    [Fact]
    public async Task EarlierCodexReadingsGoToTheLoginWithTheSameReset()
    {
        var id = await LoginAsync("codex", CodexSecret());
        var other = await LoginAsync("codex", CodexSecret());
        await _usage.RecordAsync(id, new(Now, [new(Week, 90, Reset)]), Ct);
        await _usage.RecordAsync(other, new(Now, [new(Week, 10, Reset.AddDays(2))]), Ct);
        var mine = await AgentAsync("billing", id, _owner);
        var theirs = await AgentAsync("docs", other, _owner);
        LoggedUsage Logged(Guid session, DateTime at, double used, DateTime reset, double fiveHours = 50) =>
            CodexLoggedLimits.Parse(session, new JsonObject { ["timestamp"] = at.ToString("O"), ["type"] = "event_msg", ["payload"] = new JsonObject { ["type"] = "token_count",
                ["rate_limits"] = new JsonObject { ["limit_id"] = "codex",
                    ["primary"] = new JsonObject { ["used_percent"] = fiveHours, ["window_minutes"] = Hours5, ["resets_at"] = new DateTimeOffset(at.Date.AddDays(1)).ToUnixTimeSeconds() },
                    ["secondary"] = new JsonObject { ["used_percent"] = used, ["window_minutes"] = Week, ["resets_at"] = new DateTimeOffset(reset).ToUnixTimeSeconds() } } } }.ToJsonString())!;
        var logins = await _usage.WithoutHistoryAsync(Ct);
        Assert.Equal(2, logins.Count);
        await _usage.ImportAsync(logins,
        [
            // This week, although an agent now using another login wrote some of it; an idle conversation repeats an older number.
            Logged(theirs.Session, Now.AddDays(-1), 30, Reset, 100), Logged(mine.Session, Now.AddHours(-20), 60, Reset.AddSeconds(2)), Logged(mine.Session, Now.AddHours(-19), 31, Reset),
            // Last week: one login's conversations only. The week before: both, so nobody's.
            Logged(mine.Session, Now.AddDays(-5), 70, Reset.AddDays(-7)),
            Logged(mine.Session, Now.AddDays(-12), 40, Reset.AddDays(-14)), Logged(theirs.Session, Now.AddDays(-12), 41, Reset.AddDays(-14)),
        ], Ct);
        Assert.Empty(await _usage.WithoutHistoryAsync(Ct));
        var detail = await _usage.DetailAsync(Owner, id, Ct);
        Assert.Equal([30d, 60d, 90d], detail.Points.Select(p => p.UsedPercent));
        Assert.Equal(100, detail.ShortWindows.Max(w => w.UsedPercent));
        var weeks = (await _usage.HistoryAsync(Owner, Ct)).Weeks;
        Assert.Equal([70d], weeks.Single(w => w.AccountId == id).Weeks);
        Assert.Empty(weeks.Single(w => w.AccountId == other).Weeks);
    }

    [Theory]
    [InlineData("""{"timestamp":"2026-12-21T10:00:00Z","payload":{"type":"token_count","rate_limits":null}}""")]
    [InlineData("""{"timestamp":"2026-12-21T10:00:00Z","payload":{"type":"token_count","rate_limits":{"limit_id":"codex_other","secondary":{"used_percent":5,"window_minutes":10080,"resets_at":1798324412}}}}""")]
    [InlineData("""{"timestamp":"2026-12-21T10:00:00Z","payload":{"type":"user_message","message":"\"rate_limits\""}}""")]
    [InlineData("""not json "rate_limits" """)]
    public void OtherCodexRecordsAreNotReadings(string line) => Assert.Null(CodexLoggedLimits.Parse(Guid.NewGuid(), line));

    [Fact]
    public async Task ClaudesStatusLineSavesTheLimitsAndKeepsTheUsersOwnLine()
    {
        if (!OperatingSystem.IsLinux()) return;
        var config = Directory.CreateDirectory(Path.Combine(_folder, "claude config")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(_folder, "project")).FullName;
        var script = Path.Combine(config, "usage.js");
        await File.WriteAllTextAsync(script, new ClaudeHarness().LaunchFiles.Single().Content, Ct);
        var file = Path.Combine(config, "dam-usage.json");
        async Task<string> Run(string argument, object? input)
        {
            var start = new ProcessStartInfo("node", argument.Length == 0 ? [script] : [script, argument]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = project };
            (start.Environment["CLAUDE_CONFIG_DIR"], start.Environment["DAM_USAGE_FILE"], start.Environment["DAM_USAGE_ACCOUNT"]) = (config, file, "abc");
            using var process = Process.Start(start)!;
            await process.StandardInput.WriteAsync(input is string text ? text : JsonSerializer.Serialize(input));
            process.StandardInput.Close();
            var output = await process.StandardOutput.ReadToEndAsync(Ct);
            Assert.Equal("", await process.StandardError.ReadToEndAsync(Ct));
            await process.WaitForExitAsync(Ct);
            Assert.Equal(0, process.ExitCode);
            return output;
        }
        object Status(int replies, double used) => new { workspace = new { project_dir = project }, cost = new { total_api_duration_ms = replies },
            rate_limits = new { five_hour = new { used_percentage = used, resets_at = 1797862132 }, seven_day = new { used_percentage = 61, resets_at = 1798324412 } } };
        Assert.Equal("", await Run("", new { workspace = new { project_dir = project } })); // Before the first reply.
        Assert.Equal("", await Run("", "not json"));
        Assert.False(File.Exists(file));
        Assert.Equal("", await Run("", Status(10, 42.5)));
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))!;
        Assert.Equal("""[{"Minutes":300,"Used":42.5,"ResetsAt":1797862132},{"Minutes":10080,"Used":61,"ResetsAt":1798324412}]""", saved["Windows"]!.ToJsonString());
        await Run("", Status(10, 42.5));
        Assert.Equal((double)saved["At"]!, (double)JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))!["At"]!); // No new reply, no new reading.
        // The 5-hour window ended: an old week's number isn't a new reading.
        await Run("", new { cost = new { total_api_duration_ms = 10 }, rate_limits = new { seven_day = new { used_percentage = 61, resets_at = 1798324412 } } });
        Assert.Equal(saved.ToJsonString(), JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))!.ToJsonString());
        await Run("", Status(20, 42.5));
        Assert.NotEqual((double)saved["At"]!, (double)JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))!["At"]!);

        await File.WriteAllTextAsync(Path.Combine(config, "settings.json"), """{"statusLine":{"type":"command","command":"grep -o project_dir","padding":3}}""", Ct);
        Assert.Equal("project_dir\n", await Run("", Status(30, 43)));
        var line = JsonNode.Parse(await Run("settings", ""))!["statusLine"]!;
        Assert.Equal((3, "command", $"node \"{script}\""), ((int)line["padding"]!, (string)line["type"]!, (string)line["command"]!));
    }

    [Fact]
    public void OnlySubscriptionsGetTheStatusLine()
    {
        var harness = new ClaudeHarness();
        var launch = new HarnessLaunch("11111111-2222-3333-4444-555555555555", "maze", "/w");
        Assert.DoesNotContain("--settings", harness.BuildLaunchScript(launch));
        var login = Guid.NewGuid();
        var script = harness.BuildLaunchScript(launch with { SubscriptionId = login });
        Assert.Contains($"DAM_USAGE_ACCOUNT={login:N}", script);
        Assert.Contains("usage=(--settings \"$settings\")", script);
    }

    [Fact]
    public async Task TheProbeReadsCodexLimitsOfThisProcessAndLogin()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string session = "019a0000-0000-7000-8000-000000000001";
        var login = Guid.NewGuid();
        var auth = Directory.CreateDirectory(Path.Combine(_folder, "accounts", login.ToString("N"), "codex")).FullName + "/auth.json";
        await File.WriteAllTextAsync(auth, "{}", Ct);
        var home = Path.Combine(_folder, "codex-home");
        var history = Directory.CreateDirectory(Path.Combine(home, "sessions/2026/12/21")).FullName + $"/rollout-test-{session}.jsonl";
        File.CreateSymbolicLink(Path.Combine(home, "auth.json"), auth);
        string Limits(DateTime at, int used, string id = "codex") => JsonSerializer.Serialize(new { timestamp = at, type = "event_msg", payload = new { type = "token_count",
            rate_limits = new { limit_id = id, primary = new { used_percent = used, window_minutes = Hours5, resets_at = 1797862132 }, secondary = new { used_percent = 90.0, window_minutes = Week, resets_at = 1798324412 } } } }) + "\n";
        var header = JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = session } }) + "\n";
        await File.WriteAllTextAsync(history, header + Limits(DateTime.UtcNow.AddHours(-1), 10), Ct);
        var stub = Path.Combine(_folder, "codex");
        await File.WriteAllTextAsync(stub, "import time\ntime.sleep(60)\n", Ct);
        var start = new ProcessStartInfo("python3", [stub, "resume", session]);
        start.Environment["CODEX_HOME"] = home;
        using var codex = Process.Start(start)!;
        try
        {
            async Task<AgentUsageObservation?> Read()
            {
                var ticks = (await File.ReadAllTextAsync($"/proc/{codex.Id}/stat", Ct)).Split(')')[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries)[19];
                var code = "import pathlib,json,datetime,re,os\n" + NativeActivityProbe.Script + $"\nprint(json.dumps(observe(dict(Harness='codex',SessionId='{session}'),'%1|{codex.Id}|{ticks}|boot')['Usage']))";
                using var probe = Process.Start(new ProcessStartInfo("python3", ["-c", code]) { RedirectStandardOutput = true })!;
                return JsonSerializer.Deserialize<AgentUsageObservation>(await probe.StandardOutput.ReadToEndAsync(Ct));
            }
            await Task.Delay(300, Ct);
            Assert.Null(await Read()); // Written before this process, perhaps with another login.
            await File.AppendAllTextAsync(history, Limits(DateTime.UtcNow, 86) + Limits(DateTime.UtcNow, 1, "codex_other") + new string('x', 50), Ct);
            var usage = await Read();
            Assert.Equal((login.ToString("N"), 86d, 1798324412L), (usage!.Account, usage.Windows![0].Used, usage.Windows[1].ResetsAt!.Value));
            Assert.InRange(usage.AgeSeconds, 0, 10);
        }
        finally { codex.Kill(); }
    }

    [Theory]
    [InlineData("""[{"Minutes":10080,"Used":61.5,"ResetsAt":1798324412}]""", true)]
    [InlineData("""[{"Minutes":10080,"Used":61.5,"ResetsAt":null}]""", true)]
    [InlineData("""[{"Minutes":10080,"Used":NaN,"ResetsAt":null}]""", false)]
    [InlineData("""[{"Minutes":99999999999,"Used":1,"ResetsAt":null}]""", false)]
    [InlineData("""[{"Minutes":10080,"Used":Infinity,"ResetsAt":null}]""", false)]
    [InlineData("""[{"Minutes":{"a":1},"Used":1,"ResetsAt":null}]""", false)]
    [InlineData("""[{"Minutes":10080,"Used":1,"ResetsAt":1e400}]""", false)]
    [InlineData("\"text\"", false)]
    [InlineData("[", false)]
    public async Task ADamagedClaudeReadingIsLeftOut(string windows, bool read)
    {
        if (!OperatingSystem.IsLinux()) return;
        var file = Path.Combine(_folder, "dam-usage.json");
        await File.WriteAllTextAsync(file, $$"""{"At":{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}},"Account":"abc","Replies":1,"Windows":{{windows}}}""", Ct);
        var start = new ProcessStartInfo("sleep", "60");
        (start.Environment["DAM_USAGE_FILE"], start.Environment["DAM_USAGE_ACCOUNT"]) = (file, "abc");
        using var claude = Process.Start(start)!;
        try
        {
            await Task.Delay(100, Ct);
            var code = "import pathlib,json,datetime,re,os\n" + NativeActivityProbe.Script + $"\nprint(json.dumps(observe(dict(Harness='claude',SessionId='x'),'%1|{claude.Id}|1|boot')))";
            using var probe = Process.Start(new ProcessStartInfo("python3", ["-c", code]) { RedirectStandardOutput = true })!;
            // Whatever the file has, the Manager can read the answer.
            var usage = JsonSerializer.Deserialize<JsonElement>(await probe.StandardOutput.ReadToEndAsync(Ct)).GetProperty("Usage").Deserialize<AgentUsageObservation>();
            Assert.Equal(read, usage is not null);
            if (read) Assert.Equal(61.5, usage!.Windows![0].Used);
        }
        finally { claude.Kill(); }
    }

    private CurrentUser Owner => TestUsers.Plain(_owner);

    private static SessionUsageTurn Turn(string id, DateTime at, long tokens) => new() { PromptId = id, StartedAt = at, Tokens = tokens };

    private static string CodexSecret() => new JsonObject { ["auth_mode"] = "chatgpt", ["tokens"] = new JsonObject
    {
        // Expires in 2100, so it isn't renewed.
        ["id_token"] = "test", ["access_token"] = "test-only-access", ["refresh_token"] = "", ["account_id"] = "test-account",
    } }.ToJsonString();

    private static string GrokSecret() => """{"https://auth.x.ai::test":{"key":"test-only-access","oidc_issuer":"https://auth.x.ai","user_id":"test-user","expires_at":"2100-01-01T00:00:00Z"}}""";

    private async Task<Guid> LoginAsync(string harness, string secret, params (Guid User, AccountAccess Access)[] others)
    {
        await using var db = _factory.CreateDbContext();
        var account = new Account { Id = Guid.NewGuid(), HarnessId = harness, Name = harness, Kind = AccountKind.Subscription, CreatedById = _owner,
            ProtectedSecret = _protector.Protect(secret)!, ManagedRenewal = harness != "claude", CreatedAt = Now, UpdatedAt = Now };
        account.Grants.Add(new() { UserId = _owner, Access = AccountAccess.Manage, GrantedAt = Now });
        foreach (var (user, access) in others) account.Grants.Add(new() { UserId = user, Access = access, GrantedAt = Now });
        db.Accounts.Add(account);
        await db.SaveChangesAsync(Ct);
        return account.Id;
    }

    private async Task<(Guid Agent, Guid Session)> AgentAsync(string name, Guid login, Guid owner)
    {
        await using var db = _factory.CreateDbContext();
        var agent = new Agent { Id = Guid.NewGuid(), Name = name, RunnerId = _runner, OwnerId = owner, HarnessId = "codex", HarnessSessionId = Guid.NewGuid().ToString(), TmuxSession = "dam-" + name,
            WorkingDirectory = "/work", State = AgentState.Running, AccountId = login, RunningAccountId = login, CreatedAt = Now.AddDays(-30), UpdatedAt = Now };
        var session = new StoredSession { Id = Guid.NewGuid(), OwnerId = owner, AgentId = agent.Id, Title = "About " + name, HarnessId = "codex", HarnessSessionId = agent.HarnessSessionId, CreatedAt = Now, UpdatedAt = Now };
        db.AddRange(agent, session);
        await db.SaveChangesAsync(Ct);
        return (agent.Id, session.Id);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTime Now { get; set; } = LoginUsageTests.Now;
        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    private sealed class Provider : HttpMessageHandler
    {
        public string Answer { get; set; } = "{}";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Answer) });
        }
    }

    private sealed class Factory(string file) : IDbContextFactory<ManagerDbContext>
    {
        public ManagerDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ManagerDbContext>().UseSqlite("Data Source=" + file + ";Pooling=False").Options);
    }
}
