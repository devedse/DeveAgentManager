using DeveAgentManager.Client.Shared;
using DeveAgentManager.Contracts;
using DeveAgentManager.Core.Data;
using Xunit;

namespace DeveAgentManager.Tests;

/// <summary>The bars, labels and wording of subscription usage in the Portal.</summary>
public sealed class UsageRunwayTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");
    private static readonly DateTime Now = new(2026, 12, 21, 21, 40, 0, DateTimeKind.Utc);
    private static readonly DateTime Reset = Now.AddDays(3.5);

    private static LoginUsageDto Login(double week = 40, double? hours = 20, DateTime? runsOut = null, bool soon = false, DateTime? blocked = null, bool exceed = false, DateTime? reset = null) =>
        new(Guid.NewGuid(), "codex", "Plus", "alice", false, AccountAccess.Use, "Plus", null, hours is { } used ? new(300, used, Now.AddHours(3)) : null,
            new(10080, week, reset ?? Reset), Now, null, 2, runsOut, blocked, soon, exceed, false);

    private static (string Kind, double Left, double Width)[] Bars(LoginUsageDto login, int hours = 168) =>
        UsageRunway.Build(login, Now, hours, Zone).Segments.Select(s => (s.Kind, Math.Round(s.Left, 1), Math.Round(s.Width, 1))).ToArray();

    private static string[] Labels(LoginUsageDto login, int hours = 168) => UsageRunway.Build(login, Now, hours, Zone).Labels.Select(l => $"{l.Strong} {l.Text}".Trim()).ToArray();

    [Fact]
    public void ALoginThatLastsHasRoomUntilItsReset()
    {
        Assert.Equal([("go", 0, 50), ("next", 50, 50)], Bars(Login()));
        Assert.Equal(["Resets Fri 10:40"], Labels(Login()));
        Assert.Equal("Lasts until Fri 10:40", UsageText.Outlook(Login(), Now, Zone));
        Assert.Equal([("go", 0, 100)], Bars(Login(), 12));
        Assert.Equal(["5-hour reset Tue 01:40"], Labels(Login(), 12));
        Assert.Equal(["Room for all 12 hours"], Labels(Login(hours: null), 12));
    }

    [Fact]
    public void ALoginThatRunsOutWaitsForItsReset()
    {
        var login = Login(90, runsOut: Now.AddHours(16.8), soon: true);
        Assert.Equal([("warn", 0, 10), ("wait", 10, 40), ("next", 50, 50)], Bars(login));
        Assert.Equal(["Runs out Tue 15:28", "Back Fri 10:40"], Labels(login));
        Assert.Equal("Runs out Tue 15:28, back Fri 10:40", UsageText.Outlook(login, Now, Zone));
        // Close together, the reset's label would cover the more important one.
        Assert.Equal(["Runs out Fri 02:40"], Labels(Login(60, runsOut: Now.AddHours(76))));
        var paid = login with { CanExceed = true, RunsOutSoon = false };
        Assert.Equal(["go", "credits", "next"], Bars(paid).Select(b => b.Kind));
        Assert.Equal("On credits from Tue 15:28", UsageText.Outlook(paid, Now, Zone));
    }

    [Fact]
    public void AReachedLimitWaitsFirst()
    {
        var hours = Login(40, 100, blocked: Now.AddHours(3));
        Assert.Equal([("wait", 0, 25), ("go", 25, 75)], Bars(hours, 12));
        Assert.Equal(["Waiting until Tue 01:40, then 2 agents can continue"], Labels(hours, 12));
        var week = Login(100, blocked: Reset);
        Assert.Equal([("wait", 0, 50), ("next", 50, 50)], Bars(week));
        Assert.Equal(["Waiting until Fri 10:40", "Back Fri 10:40"], Labels(week));
        // It would run out before the 5-hour limit ends: there is nothing to work with in between.
        Assert.DoesNotContain(Bars(Login(99, 100, Now.AddHours(1), true, Now.AddHours(3))), b => b.Kind is "warn" or "go");
        Assert.Equal(["credits", "next"], Bars(Login(100, exceed: true)).Select(b => b.Kind));
    }

    [Fact]
    public void ALoginThatWasNeverReadHasNoBar()
    {
        var unread = Login() with { ReadAt = null, Problem = "Grok refused to show this login's usage (403)." };
        Assert.Empty(Bars(unread));
        Assert.Equal(unread.Problem, UsageText.Outlook(unread, Now, Zone));
        Assert.Equal("Nothing used yet", UsageText.Outlook(Login(0) with { Week = new(10080, 0, null) }, Now, Zone));
    }

    [Fact]
    public void TheAxisFollowsLocalDaysThroughAClockChange()
    {
        // Clocks go forward on Sunday 28 March 2027 at 02:00.
        var before = new DateTime(2027, 3, 27, 11, 0, 0, DateTimeKind.Utc);
        var days = UsageRunway.Ticks(before, 168, Zone);
        Assert.Equal(["28", "29", "30", "31", "1", "2", "3"], days.Select(d => d.Local.Day.ToString()));
        Assert.Equal([12, 35, 59], days.Take(3).Select(d => Math.Round(d.Left / 100 * 168)));
        Assert.Equal([14, 16, 18, 20, 22], UsageRunway.Ticks(before, 12, Zone).Select(d => d.Local.Hour));
        Assert.DoesNotContain(UsageRunway.Ticks(before.AddHours(12), 12, Zone), d => Zone.IsInvalidTime(d.Local));
    }

    [Fact]
    public void MostRoomIsOnlySaidWhenThereIsAChoice()
    {
        var (full, some, waiting) = (Login(80), Login(30), Login(5, 100, blocked: Now.AddHours(1)));
        Assert.Equal(some.AccountId, UsageText.MostRoom([full, some, waiting]));
        Assert.Null(UsageText.MostRoom([some]));
        Assert.Null(UsageText.MostRoom([some, Login() with { ReadAt = null }]));
        Assert.Equal(50, UsageText.EvenPace(some.Week, Now));
        Assert.Equal(40, UsageText.EvenPace(some.Short, Now));
        Assert.Null(UsageText.EvenPace(new(300, 0, null), Now));
        Assert.Equal(12.5, UsageText.EvenPace(some.Week! with { RestartedAt = Now.AddDays(-0.5) }, Now)); // An early reset: half a day of the four that are left then.
        Assert.Equal($"Plus · {some.AccountId.ToString("N")[..6]}", UsageText.Name(some, [full, some]));
        Assert.Equal("Plus", UsageText.Name(some, [some]));
    }
}
