using DeveAgentManager.Core.Agents;
using Xunit;

namespace DeveAgentManager.Tests;

public sealed class UsageLimitParserTests
{
    internal static string Codex(string reset) => $"■ You've hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro),\nvisit https://chatgpt.com/codex/settings/usage to purchase more credits or try again\nat {reset}.\n\n› Ask Codex to do anything\n  ? for shortcuts";
    internal static string Claude(string message) => $"{message}\n\n❯ \n  bypass permissions on";
    internal static string PiQuotaScreen => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Screens", "pi-quota-exceeded.txt"));

    internal static string ChangedCodexReset => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Screens", "codex-changed-usage-reset.txt"));

    [Fact]
    public void LatestClockOnlyLimitWinsOverEarlierDatedLimitEvenAfterReset()
    {
        var now = new DateTime(2026, 10, 16, 16, 34, 0, DateTimeKind.Utc);
        var parsed = UsageLimitParser.Parse("codex", ChangedCodexReset, "Europe/Amsterdam", now)!;
        Assert.Equal(new DateTime(2026, 10, 16, 16, 26, 0, DateTimeKind.Utc), parsed.ResetAt);
        Assert.DoesNotContain("Oct 22", parsed.Message);
        Assert.Equal(DeveAgentManager.Contracts.AgentActivityStatus.UsageLimited,
            AgentScreenDetector.Detect("codex", ChangedCodexReset, now).Status);
    }

    /// <summary>
    /// Codex 0.177 shows a banner above its composer after the rejection ("You're out of Codex messages", numbered
    /// actions, "Press a number to choose"). It belongs to the input area: the rejection stays current, and its text
    /// isn't part of the message. Its "› 1." action isn't a later prompt.
    /// </summary>
    [Fact]
    public void CodexOutOfMessagesBannerKeepsTheRejectionCurrent()
    {
        var screen = AgentActivityTests.Screen("codex-out-of-messages-banner");
        var now = new DateTime(2026, 12, 15, 0, 13, 0, DateTimeKind.Utc);
        var parsed = UsageLimitParser.Parse("codex", screen, "Europe/Amsterdam", now)!;
        Assert.Equal(new DateTime(2026, 12, 15, 3, 13, 0, DateTimeKind.Utc), parsed.ResetAt);
        Assert.Equal("■ You've hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro), visit https://chatgpt.com/ "
            + "settings/usage to purchase more credits or try again at 4:13 AM.", parsed.Message);
        Assert.Null(parsed.Detail);
        Assert.Equal(DeveAgentManager.Contracts.AgentActivityStatus.UsageLimited, AgentScreenDetector.Detect("codex", screen, now).Status);

        // Codex's other banner forms (its own snapshots): dismissible, with the hint wrapped over two lines, and with
        // arrow navigation.
        foreach (var banner in new[]
        {
            "  Usage limit reached\n  Your included usage is depleted.\n  Choose an action to continue.\n\n› 1. Open usage settings\n  2. View usage\n\n  Press a number to choose · esc to dismiss\n  · type to continue\n",
            "  Usage limit reached\n\n› 1. Open usage settings\n  2. View usage\n\n  ↑↓ choose · enter select · esc dismiss · type to continue\n",
            "  You're out of Codex messages\n  Your rate limit resets on 04:13.\n\n  esc to dismiss · type to continue\n",
        })
        {
            var variant = screen.Replace("  You're out of Codex messages\n  Your rate limit resets on 04:13. Upgrade or use one of your rate limit resets now.\n\n› 1. Upgrade\n  2. Reset usage\n\n  Press a number to choose\n", banner);
            Assert.NotEqual(screen, variant);
            Assert.Equal(parsed.ResetAt, UsageLimitParser.Parse("codex", variant, "Europe/Amsterdam", now)?.ResetAt);
        }

        // A later prompt still makes the rejection history. Codex's usage-limit banner itself is current (Codex removes it
        // once usage is back), so the limit stays, with the banner's own text and reset.
        var answered = screen.Replace("\n  You're out of Codex messages", "\n› continue\n\n• Continuing with the second view.\n\n  You're out of Codex messages");
        var current = UsageLimitParser.Parse("codex", answered, "Europe/Amsterdam", now)!;
        Assert.Equal("You're out of Codex messages Your rate limit resets on 04:13. Upgrade or use one of your rate limit resets now.", current.Message);
        Assert.Equal(parsed.ResetAt, current.ResetAt);
        // Another banner over the composer is no limit.
        Assert.Null(UsageLimitParser.Parse("codex", answered.Replace("You're out of Codex messages", "Keep using Daybreak mode"), "Europe/Amsterdam", now));
        // Without one of Codex's own key hints, numbered lines are not a banner: an option list in the conversation.
        Assert.Null(UsageLimitParser.Parse("codex", screen.Replace("  Press a number to choose\n", "  Pick one of these\n"), "Europe/Amsterdam", now));
    }

    [Fact]
    public void CodexOutOfMessagesBannerOverBackgroundTerminalsKeepsTheRejectionCurrent()
    {
        // Codex 0.178 with background commands: its "2 background terminals running" row sits between the banner's
        // key hint and the composer, and the rejection was repeated after a continue.
        var screen = AgentActivityTests.Screen("codex-out-of-messages-banner-background");
        var now = new DateTime(2026, 12, 19, 3, 30, 0, DateTimeKind.Utc);
        var parsed = UsageLimitParser.Parse("codex", screen, "Europe/Amsterdam", now)!;
        Assert.Equal(new DateTime(2026, 12, 19, 5, 38, 0, DateTimeKind.Utc), parsed.ResetAt);
        Assert.Equal("■ You've hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro), visit https://chatgpt.com/settings/ "
            + "usage to purchase more credits or try again at 6:38 AM.", parsed.Message);
        Assert.Null(parsed.Detail);
        var detection = AgentScreenDetector.Detect("codex", screen, now);
        Assert.Equal(DeveAgentManager.Contracts.AgentActivityStatus.UsageLimited, detection.Status);

        // The row alone is no banner: without Codex's key hint the numbered lines are conversation.
        Assert.Null(UsageLimitParser.Parse("codex", screen.Replace("  Press a number to choose\n", "  Pick one of these\n"), "Europe/Amsterdam", now));
        // A reply after the rejection makes it history; the banner is still the current limit.
        var replied = screen.Replace("\n\n  You're out of Codex messages", "\n\n• Pulled and reviewed.\n\n  You're out of Codex messages");
        Assert.StartsWith("You're out of Codex messages Your rate limit resets on 06:38.", UsageLimitParser.Parse("codex", replied, "Europe/Amsterdam", now)!.Message);
        Assert.Null(UsageLimitParser.Parse("codex", replied.Replace("You're out of Codex messages", "Keep using Daybreak mode"), "Europe/Amsterdam", now));
    }

    [Fact]
    public void CodexComposerBorderIsNotPartOfTheConversation()
    {
        // When Codex's prompt has no background colour (it couldn't read the terminal's), it draws a line above and
        // below its composer. The banner over it is still recognized, and the line is never part of a message.
        var screen = AgentActivityTests.Screen("codex-out-of-messages-banner-bordered");
        var now = new DateTime(2026, 12, 20, 17, 37, 0, DateTimeKind.Utc);
        var parsed = UsageLimitParser.Parse("codex", screen, "Europe/Amsterdam", now)!;
        Assert.Equal("■ You've hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro), visit https://chatgpt.com/settings/usage "
            + "to purchase more credits or try again at 11:01 PM.", parsed.Message);
        Assert.Equal(new DateTime(2026, 12, 20, 22, 1, 0, DateTimeKind.Utc), parsed.ResetAt);
        Assert.Equal(DeveAgentManager.Contracts.AgentActivityStatus.UsageLimited, AgentScreenDetector.Detect("codex", screen, now).Status);

        // The banner alone, and the rejection alone, over the bordered composer.
        var bannerStart = screen.IndexOf("  You're out of Codex messages", StringComparison.Ordinal);
        var border = screen.IndexOf('─');
        var bannerOnly = screen[..screen.IndexOf("■ You", StringComparison.Ordinal)] + screen[bannerStart..];
        Assert.Equal("You're out of Codex messages Your rate limit resets on 23:01. To continue using Codex, add credits or upgrade to Pro today.",
            UsageLimitParser.Parse("codex", bannerOnly, "Europe/Amsterdam", now)!.Message);
        var rejectionOnly = screen[..bannerStart] + screen[border..];
        var rejection = UsageLimitParser.Parse("codex", rejectionOnly, "Europe/Amsterdam", now)!;
        Assert.Equal(parsed.Message, rejection.Message);
        Assert.Equal(parsed.ResetAt, rejection.ResetAt);
        // Once Codex removes the banner and the rejection is answered, there is no limit.
        Assert.Null(UsageLimitParser.Parse("codex", rejectionOnly.Replace("PM.\n", "PM.\n\n› continue\n\n• Resumed.\n"), "Europe/Amsterdam", now));
    }

    [Fact]
    public void CodexUsageLimitBannerWithoutRejectionIsTheCurrentLimit()
    {
        // After a switch to Codex (codex-cli 0.178.0), Codex printed no rejection: only its banner, from its account read.
        var screen = AgentActivityTests.Screen("codex-out-of-messages-banner-only");
        var now = new DateTime(2026, 12, 20, 15, 35, 0, DateTimeKind.Utc);
        var parsed = UsageLimitParser.Parse("codex", screen, "Europe/Amsterdam", now)!;
        Assert.Equal("You're out of Codex messages Your rate limit resets on 17:59. To continue using Codex, add credits or upgrade to Pro today.", parsed.Message);
        Assert.Equal(new DateTime(2026, 12, 20, 16, 59, 0, DateTimeKind.Utc), parsed.ResetAt);
        Assert.Equal("Europe/Amsterdam", parsed.TimeZoneId);
        Assert.Null(parsed.Detail);
        Assert.False(parsed.NativeAutoContinue);
        Assert.Equal(DeveAgentManager.Contracts.AgentActivityStatus.UsageLimited, AgentScreenDetector.Detect("codex", screen, now).Status);
        // The stored message gives the same reset, anchored to when it was seen.
        var stored = UsageLimitParser.InspectStored("codex", parsed.Message, "Europe/Amsterdam", now);
        Assert.True(stored.Available);
        Assert.Equal(parsed, stored.Limit);

        // Codex's other clock and another day: "5:59 PM", " on 21 Dec".
        foreach (var (time, reset) in new[]
        {
            ("5:59 PM", new DateTime(2026, 12, 20, 16, 59, 0, DateTimeKind.Utc)),
            ("17:59 on 21 Dec", new DateTime(2026, 12, 21, 16, 59, 0, DateTimeKind.Utc)),
            ("9:05 AM on 2 Jan", new DateTime(2027, 1, 2, 8, 5, 0, DateTimeKind.Utc)),
        })
        {
            var variant = UsageLimitParser.Parse("codex", screen.Replace("resets on 17:59.", $"resets on {time}."), "Europe/Amsterdam", now)!;
            Assert.Equal(reset, variant.ResetAt);
            Assert.Equal(reset, UsageLimitParser.ParseStored("codex", variant.Message, "Europe/Amsterdam", now)!.ResetAt);
        }
        // Codex's test copy, without a reset: still a limit, its time chosen by hand.
        var depleted = UsageLimitParser.Parse("codex", screen.Replace("  You're out of Codex messages\n  Your rate limit resets on 17:59. To continue using Codex, add credits or upgrade to Pro today.",
            "  Usage limit reached\n  Choose how to continue."), "Europe/Amsterdam", now)!;
        Assert.Equal("Usage limit reached Choose how to continue.", depleted.Message);
        Assert.Null(depleted.ResetAt);
        Assert.NotNull(depleted.Detail);

        // Not a usage limit: another banner, and numbered lines without Codex's key hint (conversation).
        Assert.Null(UsageLimitParser.Parse("codex", screen.Replace("You're out of Codex messages", "You're now using Luna, a faster model for simpler tasks."), "Europe/Amsterdam", now));
        Assert.Null(UsageLimitParser.Parse("codex", screen.Replace("  Press a number to choose\n", "  Pick one of these\n"), "Europe/Amsterdam", now));
        // Once usage is back Codex removes the banner: no limit.
        var recovered = screen[..screen.IndexOf("  You're out of Codex messages", StringComparison.Ordinal)] + screen[screen.IndexOf("› Ask Codex", StringComparison.Ordinal)..];
        Assert.Null(UsageLimitParser.Parse("codex", recovered, "Europe/Amsterdam", now));
    }

    [Theory]
    [InlineData(" · 2 shells still running")]
    [InlineData(" · 1 shell still running")]
    [InlineData("")]
    public void ClaudeSessionLimitWithBackgroundShellsRemainsLimited(string suffix)
    {
        var screen = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Screens", "claude-session-limit-background-shells.txt"))
            .Replace(" · 2 shells still running", suffix);
        var now = new DateTime(2026, 10, 18, 0, 0, 0, DateTimeKind.Utc);
        var parsed = UsageLimitParser.Parse("claude", screen, "UTC", now);
        Assert.NotNull(parsed);
        Assert.Equal(new DateTime(2026, 10, 18, 0, 50, 0, DateTimeKind.Utc), parsed.ResetAt);
        Assert.Equal("Europe/Amsterdam", parsed.TimeZoneId);
        Assert.True(parsed.NativeAutoContinue);
        Assert.DoesNotContain("shell", parsed.Message);
        var detection = AgentScreenDetector.Detect("claude", screen, now);
        Assert.Equal(DeveAgentManager.Contracts.AgentActivityStatus.UsageLimited, detection.Status);
        Assert.Equal(2, detection.BackgroundTaskCount);

        // A real assistant response still makes the earlier rejection historical.
        Assert.Null(UsageLimitParser.Parse("claude", screen.Replace("✻ Sautéed", "● Work resumed.\n✻ Sautéed"), "UTC", now));
    }

    [Theory]
    [InlineData("⚠ Heads up, you have less than 25% of your weekly limit left. Run /status for a breakdown.")]
    [InlineData("⚠ Heads up, you have less than 25% of your\nweekly limit left. Run /status for a breakdown.")]
    [InlineData("⚠️\nHeads up, you have less than 25% of your weekly limit left.")]
    [InlineData("⚠ Usage warning: an earlier window resets at Oct 22nd, 2026 8:41 AM.")]
    public void CodexWarningPanelCannotBecomePartOfLiveOrStoredReset(string warning)
    {
        var at = new DateTime(2026, 10, 16, 17, 34, 0, DateTimeKind.Utc);
        var clean = UsageLimitParser.Parse("codex", Codex("6:26 PM"), "Europe/Amsterdam", at)!;
        var screen = Codex("6:26 PM").Replace("\n\n›", "\n\n" + warning + "\n\n›");
        Assert.Equal(clean, UsageLimitParser.Parse("codex", screen, "Europe/Amsterdam", at));
        var stored = UsageLimitParser.InspectStored("codex", clean.Message + " " + warning, "Europe/Amsterdam", at);
        Assert.True(stored.Available);
        Assert.Equal(clean, stored.Limit);
        Assert.Null(UsageLimitParser.Parse("codex", screen.Replace("\n\n›", "\n• Working (1s • esc to interrupt)\n\n›"), "Europe/Amsterdam", at));
        var unknown = UsageLimitParser.Parse("codex", screen.Replace("6:26 PM", "an unknown time"), "Europe/Amsterdam", at)!;
        Assert.Null(unknown.ResetAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PiQuotaErrorHasNoResetTime(bool wrapped)
    {
        var screen = PiQuotaScreen;
        if (wrapped) screen = screen.Replace("quota exceeded", "quota\n exceeded")
            .Replace("/bug sends a report", "/bug sends\n a report");
        var parsed = UsageLimitParser.Parse("pi", screen, "UTC", DateTime.UtcNow);
        Assert.NotNull(parsed);
        Assert.Equal("Error: 429 quota exceeded", parsed.Message);
        Assert.Null(parsed.ResetAt);
        Assert.False(parsed.NativeAutoContinue);
        Assert.Equal("Pi did not provide a reset time.", parsed.Detail);
    }

    [Fact]
    public void PiQuotaErrorDoesNotRequireBugHintOrAnEmptyDraft()
    {
        var screen = PiQuotaScreen.Replace(" If this looks like a pi bug, /bug sends a report to the developers.", "")
            .Replace("─\n\n─", "─\nmy draft\n─");
        Assert.NotNull(UsageLimitParser.Parse("pi", screen, "UTC", DateTime.UtcNow));
    }

    [Theory]
    [InlineData("\nThe operation succeeded.")]
    [InlineData("\n$ echo done\ndone\nTook 1.5s")]
    [InlineData("\n── ⠼ Working (medium effort)... ─────")]
    public void PiHistoricalQuotaErrorIsNotAnActiveLimit(string laterOutput)
    {
        var screen = PiQuotaScreen.Replace("to the developers.", "to the developers." + laterOutput);
        Assert.Null(UsageLimitParser.Parse("pi", screen, "UTC", DateTime.UtcNow));
        Assert.NotEqual(DeveAgentManager.Contracts.AgentActivityStatus.UsageLimited,
            AgentScreenDetector.Detect("pi", screen, DateTime.UtcNow).Status);
    }

    [Theory]
    [InlineData("Error: 500 server error")]
    [InlineData("Error: 429 Too Many Requests")]
    [InlineData("The example says Error: 429 quota exceeded")]
    public void PiOnlyRecognizesTheQuotaError(string message)
    {
        var screen = PiQuotaScreen.Replace("Error: 429 quota exceeded", message);
        Assert.Null(UsageLimitParser.Parse("pi", screen, "UTC", DateTime.UtcNow));
    }

    [Fact]
    public void PiQuotaTextNeedsAComposerAndCannotComeFromItsDraft()
    {
        Assert.Null(UsageLimitParser.Parse("pi", "Error: 429 quota exceeded", "UTC", DateTime.UtcNow));
        var screen = PiQuotaScreen.Replace("Error: 429 quota exceeded", "Done.")
            .Replace("─\n\n─", "─\nError: 429 quota exceeded\n─");
        Assert.Null(UsageLimitParser.Parse("pi", screen, "UTC", DateTime.UtcNow));
    }

    [Theory]
    [InlineData("⚠ 5h limit: 48% left · /status")]
    [InlineData("⚠ Weekly 48% left")]
    public void CodexQuotaFooterDoesNotPollutePastReset(string footer)
    {
        var screen = Codex("7:23 PM").Replace("■ You've", "■ Error running remote compact task: You've")
            .Replace("\n\n›", "\n" + footer + "\n\n›");
        var now = new DateTime(2026, 10, 3, 19, 1, 0, DateTimeKind.Utc);
        var parsed = UsageLimitParser.Parse("codex", screen, "Europe/Amsterdam", now)!;
        Assert.Equal(new DateTime(2026, 10, 3, 17, 23, 0, DateTimeKind.Utc), parsed.ResetAt);
        Assert.DoesNotContain("48%", parsed.Message);
    }

    [Theory]
    [InlineData("\n\n  ↳ Recap: Tests passed. Next: Update the report; integrate and")]
    [InlineData("\n\n  ↳ Recap: Tests passed.\n    Next: Update the report; integrate and")]
    [InlineData("\n\n  ↳\n    Recap: The previous login resets at 3:10 PM.")]
    public void CodexLatestResetExcludesRecapAndOlderLoginError(string recap)
    {
        var now = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        var latest = Codex("1:25 PM");
        var screen = "■ You've hit your usage limit. Try again at 3:10 PM.\n\n› Go\n\n"
            + latest.Replace("\n\n›", recap + "\n\n›");
        var parsed = UsageLimitParser.Parse("codex", screen, "UTC", now)!;
        Assert.Equal(new DateTime(2026, 10, 16, 13, 25, 0, DateTimeKind.Utc), parsed.ResetAt);
        Assert.Equal(UsageLimitParser.Parse("codex", latest, "UTC", now)!.Message, parsed.Message);
        Assert.Null(parsed.Detail);

        var stored = UsageLimitParser.InspectStored("codex", parsed.Message + recap, "UTC", now);
        Assert.True(stored.Available);
        Assert.Equal(parsed, stored.Limit);
    }

    [Fact]
    public void CodexRecapCannotSupplyAMissingResetOrHideLaterWork()
    {
        var now = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        var screen = Codex("an unknown time").Replace("\n\n›", "\n  ↳ Recap: Try again at 1:25 PM.\n\n›");
        Assert.Null(UsageLimitParser.Parse("codex", screen, "UTC", now)!.ResetAt);
        var resumed = screen.Replace("\n\n›", "\n• Working (1s • esc to interrupt)\n\n›");
        Assert.Null(UsageLimitParser.Parse("codex", resumed, "UTC", now));
    }

    [Fact]
    public void DetectsRemoteCompactionUsageErrorAndItsReset()
    {
        var screen = Codex("7:23 PM").Replace("■ You've", "■ Error running remote compact task: You've");
        var now = new DateTime(2026, 10, 3, 16, 12, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 10, 3, 17, 23, 0, DateTimeKind.Utc), UsageLimitParser.Parse("codex", screen, "Europe/Amsterdam", now)!.ResetAt);
        Assert.Equal(DeveAgentManager.Contracts.AgentActivityStatus.UsageLimited, AgentScreenDetector.Detect("codex", screen, now).Status);
    }

    [Theory]
    [InlineData("1 background terminal running · /ps to view · /stop to close")]
    [InlineData("1 background terminal\nrunning · /ps to view · /stop to close")]
    [InlineData("2 background terminals running · /ps to view · /stop to close")]
    public void CodexResetExcludesBackgroundTerminalFooter(string footer)
    {
        var screen = Codex("Oct 2nd, 2026 12:08 AM").Replace("\n\n›", "\n\n" + footer + "\n\n›");
        var parsed = UsageLimitParser.Parse("codex", screen, "Europe/Amsterdam", new DateTime(2026, 10, 1, 20, 16, 0, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2026, 10, 1, 22, 8, 0, DateTimeKind.Utc), parsed!.ResetAt);
        Assert.DoesNotContain("background terminal", parsed.Message);
    }

    [Theory]
    [InlineData("codex", "Oct 1st, 2026 12:30 AM", "Europe/Amsterdam", "2026-09-30T21:26:00Z", "2026-09-30T22:30:00Z")]
    [InlineData("codex", "October 2nd, 2026 1:30 PM", "UTC", "2026-09-30T21:26:00Z", "2026-10-02T13:30:00Z")]
    [InlineData("codex", "9:37 PM", "UTC", "2026-09-29T20:47:00Z", "2026-09-29T21:37:00Z")]
    [InlineData("codex", "9:37 PM", "Europe/Amsterdam", "2026-09-29T18:47:00Z", "2026-09-29T19:37:00Z")]
    [InlineData("codex", "12:15 AM", "Europe/Amsterdam", "2026-09-29T21:50:00Z", "2026-09-29T22:15:00Z")]
    [InlineData("claude", "└ You've hit your weekly limit · resets Oct 4, 3am (Europe/Amsterdam) /\nupgrade to increase your usage limit.", "UTC", "2026-10-01T19:45:00Z", "2026-10-04T01:00:00Z")]
    [InlineData("claude", "└ You've hit your weekly limit · resets Oct 4, 3am (Europe/Amsterdam) /upgrade to increase your usage limit.", "UTC", "2026-10-01T19:45:00Z", "2026-10-04T01:00:00Z")]
    [InlineData("claude", "└ You've hit your weekly limit · resets Oct 4, 3am (Europe/Amsterdam)\n  /upgrade to increase your usage limit.", "Europe/Madrid", "2026-10-01T19:45:00Z", "2026-10-04T01:00:00Z")]
    [InlineData("claude", "You've hit your limit · resets 7am (UTC)", "Europe/Amsterdam", "2026-09-29T05:00:00Z", "2026-09-29T07:00:00Z")]
    [InlineData("claude", "⎿ Claude usage limit reached. Your limit will reset at 3pm (America/Santiago).", "UTC", "2026-09-29T16:00:00Z", "2026-09-29T18:00:00Z")]
    [InlineData("claude", "You've hit your weekly limit · resets Oct 2 at 12am (Asia/Tokyo)", "UTC", "2026-09-29T16:00:00Z", "2026-10-01T15:00:00Z")]
    [InlineData("claude", "You've hit your limit · resets Jan 1, 2027, 9am (UTC)", "UTC", "2026-12-30T16:00:00Z", "2027-01-01T09:00:00Z")]
    [InlineData("claude", "You've hit your limit · resets Jan 1, 9am (UTC)", "UTC", "2026-12-30T16:00:00Z", "2027-01-01T09:00:00Z")]
    public void ResolvesResetInMessageOrProcessTimezone(string harness, string message, string zone, string now, string expected)
    {
        var parsed = UsageLimitParser.Parse(harness, harness == "codex" ? Codex(message) : Claude(message), zone, DateTime.Parse(now).ToUniversalTime());
        Assert.NotNull(parsed);
        Assert.Equal(DateTime.Parse(expected).ToUniversalTime(), parsed.ResetAt);
    }

    [Theory]
    [InlineData("You've hit your limit · resets 2:30am (America/New_York)", "2026-03-08T05:00:00Z")]
    [InlineData("You've hit your limit · resets 1:30am (America/New_York)", "2026-11-01T04:00:00Z")]
    [InlineData("You've hit your limit · resets 3pm (CST)", "2026-09-29T13:00:00Z")]
    [InlineData("You've hit your limit · resets 3pm (Not/AZone)", "2026-09-29T13:00:00Z")]
    [InlineData("You've hit your weekly limit · resets next week", "2026-09-29T13:00:00Z")]
    [InlineData("You've hit your limit · resets 29:99", "2026-09-29T13:00:00Z")]
    public void RequiresConfirmationWhenDateOrTimezoneIsAmbiguous(string message, string now)
    {
        var parsed = UsageLimitParser.Parse("claude", Claude(message), "UTC", DateTime.Parse(now).ToUniversalTime());
        Assert.NotNull(parsed);
        Assert.Null(parsed.ResetAt);
        Assert.NotNull(parsed.Detail);
    }

    [Fact]
    public void RecognizesNativeAutoContinueSoManagerDoesNotDuplicateIt()
    {
        var parsed = UsageLimitParser.Parse("claude", Claude("Usage limit reached · continuing automatically at 3:45pm · esc to cancel"), "UTC", new DateTime(2026, 9, 29, 14, 0, 0, DateTimeKind.Utc));
        Assert.True(parsed?.NativeAutoContinue);
        Assert.NotNull(parsed?.ResetAt);
    }

    [Theory]
    [InlineData("Oct 25, 2am (Europe/Amsterdam)", "2026-10-25T01:00:00Z")]
    [InlineData("Nov 1, 1:30am (America/New_York)", "2026-11-01T06:30:00Z")]
    public void DatedRepeatedClockResolvesToLaterOccurrenceWithLiveAndStoredParity(string reset, string expected)
    {
        var observed = new DateTime(2026, 10, 20, 1, 22, 0, DateTimeKind.Utc);
        var screen = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Screens", "claude-weekly-limit-dst.txt"))
            .Replace("Oct 25, 2am (Europe/Amsterdam)", reset);
        var parsed = UsageLimitParser.Parse("claude", screen, "UTC", observed)!;
        Assert.Equal(DateTime.Parse(expected).ToUniversalTime(), parsed.ResetAt);
        Assert.Contains("later occurrence", parsed.Detail!);
        Assert.False(parsed.NativeAutoContinue); // Claude stopped its own automatic wait for the weekly limit.
        Assert.Equal(parsed, UsageLimitParser.InspectStored("claude", parsed.Message, "UTC", observed).Limit);
        Assert.Equal(DeveAgentManager.Contracts.AgentActivityStatus.UsageLimited,
            AgentScreenDetector.Detect("claude", screen, observed).Status);
    }

    [Theory]
    [InlineData("You've hit your weekly limit · resets Mar 8, 2:30am (America/New_York)", "2026-03-01T05:00:00Z")]
    [InlineData("You've hit your limit · resets 1:30am (America/New_York)", "2026-11-01T04:00:00Z")]
    public void MissingClockAndUndatedOverlapRemainUncertain(string message, string observed)
    {
        var parsed = UsageLimitParser.Parse("claude", Claude(message), "UTC", DateTime.Parse(observed).ToUniversalTime())!;
        Assert.Null(parsed.ResetAt);
        Assert.Contains("clock change", parsed.Detail!);
    }

    [Fact]
    public void RecognizesNativeWaitBelowThePrompt()
    {
        var screen = Claude("You've hit your limit · resets 3pm (UTC)") + "\nUsage limit reached · continuing automatically at 3pm · esc to cancel";
        Assert.True(UsageLimitParser.Parse("claude", screen, "UTC", new DateTime(2026, 9, 29, 14, 0, 0, DateTimeKind.Utc))?.NativeAutoContinue);
    }

    [Theory]
    [InlineData("› Explain You've hit your usage limit and try again at 9pm\n› Ask Codex to do anything")]
    [InlineData("• The status says You've hit your usage limit. Try again at 9pm.\n› Ask Codex to do anything")]
    [InlineData("⚠ 5h 10% left\n› Ask Codex to do anything")]
    [InlineData("■ You've hit your usage limit. Try again at 9pm.\n› continue\n• Done.\n› Ask Codex to do anything")]
    [InlineData("■ You've hit your usage limit. Try again at 9pm.\n• Working (1s • esc to interrupt)\n› Ask Codex to do anything")]
    public void IgnoresConversationPromptsWarningsAndOldErrors(string screen) =>
        Assert.Null(UsageLimitParser.Parse("codex", screen, "UTC", new DateTime(2026, 9, 29, 20, 0, 0, DateTimeKind.Utc)));
}
