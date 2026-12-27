using DeveAgentManager.Contracts;

namespace DeveAgentManager.Core.Accounts;

/// <summary>What a subscription's limits mean now: windows that ended since they were read, and when the week runs out.</summary>
public static class UsageForecast
{
    /// <summary>Earlier in a week, one busy hour would predict that it runs out within a day.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromHours(12);

    /// <summary>Running out this shortly before the reset is within the estimate's error, and hardly makes agents wait.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromHours(2);

    /// <summary>An idle agent can repeat its last reading until its 5-hour window ends.</summary>
    private static readonly TimeSpan Late = TimeSpan.FromHours(5);

    /// <summary>A smaller drop can be a correction or a late reading; nobody uses a reset for less.</summary>
    private const double SmallestReset = 20;

    /// <summary>
    /// How the use of one week went, from its readings, oldest first. A lower reading is a late one when the use is (nearly)
    /// back within hours, and left out. Otherwise the use really dropped: to less than half means it started over early.
    /// </summary>
    public static UsageTrack Track(IReadOnlyList<UsagePointDto> readings)
    {
        var points = new List<UsagePointDto>();
        DateTime? restarted = null;
        var (used, total) = (0d, 0d);
        for (var i = 0; i < readings.Count; i++)
        {
            var (at, now) = readings[i];
            if (now == used) continue;
            if (now < used)
            {
                var back = used - (used - now) / 4;
                if (readings.Skip(i + 1).TakeWhile(p => p.At <= at + Late).Any(p => p.UsedPercent >= back)) continue;
                if (used - now >= SmallestReset && now <= used / 2) (restarted, total) = (at, total + now);
            }
            else total += now - used;
            used = now;
            points.Add(readings[i]);
        }
        return new(points, restarted, total);
    }

    /// <summary>The window as it is now: after its reset nothing is used, and the next one starts with the first use.</summary>
    public static UsageWindowDto? Current(UsageWindowDto? window, DateTime now) =>
        window?.ResetsAt is { } reset && reset <= now ? window with { UsedPercent = 0, ResetsAt = null, RestartedAt = null } : window;

    public static bool IsUsedUp(UsageWindowDto? window) => window is not null && Math.Round(window.UsedPercent) >= 100;

    /// <summary>When the allowance is used up at the pace since the window started (over), to the half hour; null when it lasts, is
    /// already used up, or it is too early to say.</summary>
    public static DateTime? RunsOutAt(UsageWindowDto? week, DateTime now)
    {
        if (week is not { ResetsAt: { } reset, StartedAt: { } start } || week.UsedPercent <= 0 || IsUsedUp(week)) return null;
        var elapsed = now - start;
        if (elapsed <= TimeSpan.Zero || elapsed < Settled && week.UsedPercent < 25) return null;
        var at = start + elapsed * (100 / week.UsedPercent);
        if (reset - at <= Margin) return null;
        var half = TimeSpan.FromMinutes(30).Ticks;
        var rounded = new DateTime((at.Ticks + half / 2) / half * half, DateTimeKind.Utc);
        return rounded < now ? now : rounded;
    }

    public static DateTime? BlockedUntil(UsageWindowDto? shortWindow, UsageWindowDto? week) =>
        IsUsedUp(week) ? week!.ResetsAt : IsUsedUp(shortWindow) ? shortWindow!.ResetsAt : null;

    /// <summary>Worth a notification: it runs out within a day.</summary>
    public static bool RunsOutSoon(DateTime? runsOutAt, DateTime now) => runsOutAt <= now.AddDays(1);
}

/// <param name="Points">The readings without late ones: only lower than the one before when the use really dropped.</param>
/// <param name="RestartedAt">The last time the week started over before its end.</param>
/// <param name="Total">Everything used in the week, also before it started over.</param>
public sealed record UsageTrack(IReadOnlyList<UsagePointDto> Points, DateTime? RestartedAt, double Total);
