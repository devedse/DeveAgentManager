using DeveAgentManager.Contracts;

namespace DeveAgentManager.Core.Accounts;

/// <summary>What a subscription's limits mean now: windows that ended since they were read, and when the week runs out.</summary>
public static class UsageForecast
{
    /// <summary>Earlier in a week, one busy hour would predict that it runs out within a day.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromHours(12);

    /// <summary>Running out this shortly before the reset is within the estimate's error, and hardly makes agents wait.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromHours(2);

    /// <summary>The window as it is now: after its reset nothing is used, and the next one starts with the first use.</summary>
    public static UsageWindowDto? Current(UsageWindowDto? window, DateTime now) =>
        window?.ResetsAt is { } reset && reset <= now ? window with { UsedPercent = 0, ResetsAt = null } : window;

    public static bool IsUsedUp(UsageWindowDto? window) => window is not null && Math.Round(window.UsedPercent) >= 100;

    /// <summary>When the allowance is used up at the pace since the window started, to the half hour; null when it lasts, is
    /// already used up, or it is too early to say.</summary>
    public static DateTime? RunsOutAt(UsageWindowDto? week, DateTime now)
    {
        if (week?.ResetsAt is not { } reset || week.UsedPercent <= 0 || IsUsedUp(week)) return null;
        var start = reset.AddMinutes(-week.Minutes);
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
