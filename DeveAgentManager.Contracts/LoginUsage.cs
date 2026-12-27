using DeveAgentManager.Core.Data;

namespace DeveAgentManager.Contracts;

/// <summary>One allowance of a subscription: how much of it is used, and when it starts over (null: nothing used yet).</summary>
/// <param name="RestartedAt">When it started over before its end, e.g. with a saved reset; its end stays the same.</param>
public sealed record UsageWindowDto(int Minutes, double UsedPercent, DateTime? ResetsAt, DateTime? RestartedAt = null)
{
    /// <summary>Since when <see cref="UsedPercent"/> was used.</summary>
    public DateTime? StartedAt => RestartedAt ?? ResetsAt?.AddMinutes(-Minutes);

    /// <summary>A five-hour limit, as opposed to a week or a month.</summary>
    public bool IsShort => Minutes < 24 * 60;
}

/// <summary>How much of a subscription login is left (see docs/login-usage.md).</summary>
/// <param name="Extra">What else the provider reports, e.g. "2 saved resets".</param>
/// <param name="Short">The 5-hour limit; null when the subscription has none.</param>
/// <param name="Week">The weekly (or monthly) limit.</param>
/// <param name="ReadAt">When these numbers were current; null when none were read yet.</param>
/// <param name="Problem">Why the provider couldn't be asked the last time.</param>
/// <param name="AgentCount">Running agents with this login: all of them for its managers, else the user's own.</param>
/// <param name="RunsOutAt">When the week's allowance is used up at this week's pace; null when it lasts or it is too early to say.</param>
/// <param name="BlockedUntil">A limit is reached: when agents can work again.</param>
/// <param name="RunsOutSoon">That is within a day, and agents would then wait for hours.</param>
/// <param name="CanExceed">Work goes on after a limit, on paid credits.</param>
/// <param name="Alert">It runs out within a day while agents use it, and the user hasn't dismissed that this week.</param>
public sealed record LoginUsageDto(Guid AccountId, string HarnessId, string Name, string? Username, bool IsDefault, AccountAccess Access,
    string? Plan, string? Extra, UsageWindowDto? Short, UsageWindowDto? Week, DateTime? ReadAt, string? Problem, int AgentCount,
    DateTime? RunsOutAt, DateTime? BlockedUntil, bool RunsOutSoon, bool CanExceed, bool Alert);

/// <param name="AgentId">Null for agents the user can't see and for conversations without an agent, which are added up.</param>
/// <param name="Percent">The part of the login's week, estimated from recorded tokens.</param>
public sealed record UsageShareDto(Guid AccountId, Guid? AgentId, Guid? SessionId, string Name, string? AgentName, double Percent);

/// <param name="Weeks">The weeks before this one, oldest first: how much was used when each ended.</param>
public sealed record UsageWeeksDto(Guid AccountId, IReadOnlyList<double> Weeks);

public sealed record UsageHistoryDto(IReadOnlyList<UsageShareDto> Agents, IReadOnlyList<UsageWeeksDto> Weeks);

public sealed record UsagePointDto(DateTime At, double UsedPercent);

/// <param name="Points">The week's use over time, whenever it changed.</param>
/// <param name="ShortWindows">The 5-hour windows of this week, oldest first, each with the most that was used.</param>
/// <param name="TotalPercent">Everything used in those windows, also before an early reset; can be over 100.</param>
public sealed record LoginUsageDetailDto(LoginUsageDto Login, IReadOnlyList<UsagePointDto> Points,
    IReadOnlyList<UsageWindowDto> ShortWindows, IReadOnlyList<UsageShareDto> Conversations, double TotalPercent);
