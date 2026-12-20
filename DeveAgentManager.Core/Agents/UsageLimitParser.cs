using System.Globalization;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace DeveAgentManager.Core.Agents;

public sealed record ParsedUsageLimit(string Message, DateTime? ResetAt, string? TimeZoneId, bool NativeAutoContinue, string? Detail);

/// <summary>Only recognizes a harness error immediately before its current prompt. Never interprets a low-usage warning as a stop.</summary>
public static class UsageLimitParser
{
    internal const int MaxScreenLength = 262_144;
    internal const int MaxLineLength = 8_192;
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(100);
    private static readonly ConcurrentDictionary<(string, RegexOptions), Regex> Expressions = new();
    private static Regex Expression(string pattern, RegexOptions options) => Expressions.GetOrAdd((pattern, options),
        key => new Regex(key.Item1, key.Item2 | RegexOptions.NonBacktracking, Budget));
    private static Match Match(string text, string pattern)
    {
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline;
        try { return Expression(pattern, options).Match(text); }
        catch (RegexMatchTimeoutException ex) { throw new UsageLimitRegexException("match", text, pattern, options, ex.MatchTimeout); }
    }
    private static string Replace(string text, string pattern, string replacement, RegexOptions options = RegexOptions.None)
    {
        try { return Expression(pattern, options).Replace(text, replacement); }
        catch (RegexMatchTimeoutException ex) { throw new UsageLimitRegexException("replace", text, pattern, options, ex.MatchTimeout); }
    }
    private static void Bound(string text, int maximum, string stage)
    {
        if (text.Length > maximum) throw new UsageLimitInputException(stage, text);
    }
    private static bool IsPrompt(string line)
    {
        var text = line.AsSpan().TrimStart();
        return text.Length > 0 && text[0] is '›' or '❯' && (text.Length == 1 || char.IsWhiteSpace(text[1]));
    }
    private static bool IsBox(string line)
    {
        var text = line.AsSpan().Trim();
        return text.Length >= 4 && text.IndexOfAnyExcept('─') < 0;
    }
    private static string CollapseWhitespace(string text) => string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // Codex's key hints under a banner above its composer (codex-rs/tui/src/bottom_pane/actionable_banner.rs), wrapped or not.
    private const string CodexBannerHint = @"^\s*(?:·\s*)?(?:Press a number to choose|↑↓ choose|enter select|esc (?:to )?dismiss|type to continue)"
        + @"(?:\s*·\s*(?:Press a number to choose|↑↓ choose|enter select|esc (?:to )?dismiss|type to continue))*\s*$";
    // The row Codex renders between that banner and its composer while commands run in the background
    // ("2 background terminals running · /ps to view · /stop to close", codex-rs/tui/src/bottom_pane/unified_exec_footer.rs).
    private const string CodexBelowBanner = @"^\s*[1-9][0-9]* background terminals? running\b";

    /// <summary>
    /// Where a banner Codex shows above its composer begins, e.g. its offer when the usage limit is reached ("You're out
    /// of Codex messages", "› 1. Upgrade", "2. Reset usage", "Press a number to choose"). It is part of the input area,
    /// not the conversation. A title and description, numbered actions and one of Codex's own key hints, each block after
    /// a blank line; Codex's background-terminal row can follow the hints. Without such a hint there is no banner: the
    /// current prompt is returned.
    /// </summary>
    private static int CodexBannerStart(string[] lines, int prompt)
    {
        var i = prompt - 1;
        while (i >= 0 && (string.IsNullOrWhiteSpace(lines[i]) || (prompt - i <= 4 && Match(lines[i], CodexBelowBanner).Success))) i--;
        var hint = i;
        while (i >= 0 && hint - i < 2 && Match(lines[i], CodexBannerHint).Success) i--;
        if (i == hint) return prompt;
        var start = i + 1;
        while (i >= 0 && string.IsNullOrWhiteSpace(lines[i])) i--;
        // Numbered actions, the selected one marked with ›.
        var actions = i;
        while (i >= 0 && actions - i < 9 && Match(lines[i], @"^\s*(?:›\s*)?[1-9]\.\s+\S").Success) i--;
        if (i < actions)
        {
            start = i + 1;
            while (i >= 0 && string.IsNullOrWhiteSpace(lines[i])) i--;
        }
        // Its title and description, after a blank line. Without one they can't be told from the conversation.
        var header = i;
        while (i >= 0 && header - i < 6 && !string.IsNullOrWhiteSpace(lines[i]) && !Match(lines[i], @"^\s*[›❯•●◦■⎿└⚠]").Success) i--;
        if (i < header && i >= 0 && string.IsNullOrWhiteSpace(lines[i])) start = i + 1;
        return start;
    }

    // Titles of Codex's banner when the account is out of usage. The backend sends its copy; these are the ones seen
    // ("You're out of Codex messages", codex-cli 0.177/0.178) and in Codex's own tests ("Usage limit reached").
    private const string CodexLimitBannerTitle = @"(?:You're out of Codex messages|Usage limit reached)";

    /// <summary>
    /// Codex's usage-limit banner on its own, e.g. after switching to Codex or starting it while the account is out of
    /// usage, when no rejection was printed. Codex shows it while its account read (every 5 to 60 seconds) says usage is
    /// exhausted and removes it once usage is back, so it is current by itself; text above it is no later output.
    /// </summary>
    private static ParsedUsageLimit? ParseCodexLimitBanner(string[] lines, int banner, int prompt, string? processTimeZone, DateTime nowUtc)
    {
        if (banner >= prompt || !Match(lines[banner], @"^\s*" + CodexLimitBannerTitle + @"\s*$").Success) return null;
        // The title and description, up to the blank line above its actions.
        var header = lines.Skip(banner).Take(Math.Min(6, prompt - banner)).TakeWhile(line => !string.IsNullOrWhiteSpace(line));
        return ParseMessage("codex", CollapseWhitespace(string.Join(" ", header)), processTimeZone, nowUtc, false);
    }

    public static UsageLimitRead Inspect(string harness, string screen, string? zone, DateTime now) =>
        UsageLimitRead.Capture(() => Parse(harness, screen, zone, now));
    public static UsageLimitRead InspectStored(string harness, string message, string? zone, DateTime observedAt) =>
        UsageLimitRead.Capture(() => ParseStored(harness, message, zone, observedAt));

    private static ParsedUsageLimit? ParsePi(string[] lines, string? processTimeZone)
    {
        // Pi has a boxed composer rather than a prompt marker. Require its workspace footer,
        // but not the usage counters: short terminals can show only the workspace line.
        var close = Array.FindLastIndex(lines, IsBox);
        if (close < 1) return null;
        var workspace = lines.Skip(close + 1).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        if (workspace is null || !Match(workspace, @"^\s*(?:~/|/|[A-Z]:[\\/])").Success) return null;
        var open = Array.FindLastIndex(lines, close - 1, IsBox);
        if (open < 0 || lines.Skip(open + 1).Any(line => Match(line, @"^\s*─+\s+[⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏] Working\b").Success)) return null;

        var body = string.Join('\n', lines.Take(open));
        var error = Match(body, @"^[ \t]*(?<message>Error:\s*429\s+quota\s+exceeded\.?)\s*"
            + @"(?:If\s+this\s+looks\s+like\s+a\s+pi\s+bug,\s*/bug\s+sends\s+a\s+report\s+to\s+the\s+developers\.\s*)?\z");
        if (!error.Success) return null;
        // Only the current error and pi's optional bug-report hint may precede the composer.
        // A later response, tool result or retry makes an earlier quota error historical.
        var message = CollapseWhitespace(error.Groups["message"].Value);
        return new(message, null, processTimeZone, false, "Pi did not provide a reset time.");
    }

    public static ParsedUsageLimit? Parse(string harness, string screen, string? processTimeZone, DateTime nowUtc)
    {
        if (harness is not ("codex" or "claude" or "pi")) return null;
        Bound(screen, MaxScreenLength, "screen-length");
        screen = screen.Replace('’', '\'').Replace('\u00a0', ' ');
        var lines = screen.Split('\n');
        foreach (var line in lines) Bound(line, MaxLineLength, "line-length");
        if (harness == "pi") return ParsePi(lines, processTimeZone);
        if (harness is not ("codex" or "claude")) return null;
        var prompt = Array.FindLastIndex(lines, IsPrompt);
        if (prompt < 0) return null;
        // Codex draws a line above (and below) its composer when its prompt has no background colour, e.g. when it
        // couldn't read the terminal's (codex-rs/tui/src/bottom_pane/chat_composer.rs, Borders::TOP | Borders::BOTTOM).
        var composer = harness == "codex" && prompt > 0 && IsBox(lines[prompt - 1]) ? prompt - 1 : prompt;
        // The conversation ends above a banner over Codex's composer.
        var end = harness == "codex" ? CodexBannerStart(lines, composer) : prompt;
        var prefix = harness == "codex"
            ? @"^\s*■\s*(?:Error running remote compac(?:t|tion) task:\s*)?You've hit your usage limit\b"
            : @"^\s*(?:[⎿■└]\s*)?(?:You've hit your (?:(?:session|weekly|monthly|Opus|Sonnet) )?limit\b|Claude (?:AI )?usage limit reached\b|Usage limit reached\b)";
        var start = -1;
        for (var i = Math.Max(0, end - 16); i < end; i++)
            if (Match(lines[i], prefix).Success) start = i;
        // Below the prompt, Claude Code says it waits for the reset itself: on one line, or (newer versions) as
        // "⚠ Usage limit reached · limit resets 6:40pm" followed by "Continuing automatically at 6:40pm · esc to cancel".
        var footer = harness == "claude" ? lines.Skip(Math.Max(prompt, lines.Length - 12)).ToArray() : [];
        var nativeFooter = footer.LastOrDefault(line => Match(line,
            @"^\s*(?:[⎿■└]\s*|⚠\uFE0F?\s*)?Usage limit (?:reached|reset)\s*·\s*(?:continuing (?:automatically|shortly)|limit resets\b)").Success);
        var footerContinues = footer.Any(line => Match(line,
            @"^\s*(?:[⎿■└]\s*|⚠\uFE0F?\s*)?(?:Usage limit (?:reached|reset)\s*·\s*)?continuing (?:automatically|shortly)\b").Success);
        // Without a current rejection, Codex's own usage-limit banner still says the limit is reached.
        ParsedUsageLimit? NoRejection() => harness == "codex" ? ParseCodexLimitBanner(lines, end, composer, processTimeZone, nowUtc) : null;
        if (start < 0 && nativeFooter is null) return NoRejection();
        // A later submitted prompt or assistant/tool output means this is an old error in the conversation.
        var following = start < 0 ? [] : lines.Skip(start + 1).Take(end - start - 1).ToArray();
        bool CompletedFooter(string line) => harness == "claude" && Match(line,
            @"^\s*[✻✢✽✶✳*] .+ for \d+[smh](?: \d+[smh])*\s*·\s*done \d{1,2}:\d{2}(?: [AP]M)?(?:\s*·\s*[1-9][0-9]* shells? still running)?\s*$").Success;
        // Claude Code's own notice about this limit ("● Usage limit reached · continuing automatically at 6:40pm") is
        // part of it, not later output. "● Usage limit reset" is not: the limit is over.
        bool LimitNotice(string line) => harness == "claude" && Match(line,
            @"^\s*●\s*Usage limit reached(?: again)?\s*·\s*continuing (?:automatically|shortly)\b").Success;
        if (following.Any(line => !CompletedFooter(line) && !LimitNotice(line) && Match(line, @"^\s*[›❯•●◦■⎿└✻✢✽✶✳*]").Success)) return NoRejection();
        bool StatusFooter(string line) => harness == "codex" && Match(line,
            @"^\s*(?:⚠\uFE0F?|[0-9]+ background terminals? running\b|(?:5h|weekly)\s+(?:limit:\s*)?[0-9]+%\s+left\b)").Success;
        var message = CollapseWhitespace(start < 0 ? nativeFooter! : string.Join(" ", new[] { lines[start] }
            .Concat(following.TakeWhile(line => !CompletedFooter(line) && !StatusFooter(line) && !LimitNotice(line)))));
        var native = footerContinues || following.Any(LimitNotice) || message.Contains("continuing automatically", StringComparison.OrdinalIgnoreCase);
        return ParseMessage(harness, message, processTimeZone, nowUtc, native);
    }

    internal static ParsedUsageLimit? ParseStored(string harness, string message, string? processTimeZone, DateTime observedAt)
    {
        if (harness is not ("codex" or "claude" or "pi")) return null;
        Bound(message, 1800, "stored-message-length");
        message = CollapseWhitespace(message.Replace('’', '\'').Replace('\u00a0', ' '));
        if (harness == "pi") return new(message, null, processTimeZone, false, "Pi did not provide a reset time.");
        return ParseMessage(harness, message, processTimeZone, observedAt,
            message.Contains("continuing automatically", StringComparison.OrdinalIgnoreCase));
    }

    private static ParsedUsageLimit? ParseMessage(string harness, string message, string? processTimeZone, DateTime nowUtc, bool native)
    {
        // Claude shows its error under a tool-result connector (⎿); it is not part of the message. (Codex's ■ stays:
        // its prefix requires it when a stored message is parsed again.)
        message = Replace(message, @"^[⎿└]\s*", "", RegexOptions.None);
        if (harness == "codex")
            // Recaps, background counters and warning panels are separate from the rejection.
            // Use the warning marker as the boundary, not its changeable English wording.
            // Normalize stored messages too, preserving the original observation date.
            message = Replace(message, @"\s+(?:↳\s*Recap:|\d+ background terminals? running\b|⚠\uFE0F?).*$", "",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
        Bound(message, 1800, "message-length");
        string reset;
        if (harness == "codex" && Match(message, "^" + CodexLimitBannerTitle + " ").Success)
        {
            // Codex writes the banner's reset itself (status/helpers.rs format_reset_timestamp): "17:59" or "5:59 PM",
            // followed by " on 21 Dec" when it is another day. The words around it are the backend's.
            var at = Match(message, @"\bresets on (?<time>\d{1,2}:\d{2}(?: ?[ap]m)?)(?: on (?<day>\d{1,2}) (?<month>[a-z]{3}))?(?:[.,;]|\s|$)");
            if (!at.Success) return NoReset();
            reset = at.Groups["day"].Success ? $"{at.Groups["month"].Value} {at.Groups["day"].Value} {at.Groups["time"].Value}" : at.Groups["time"].Value;
        }
        else
        {
            var marker = Match(message, @"(?:try again at|will reset at|\bresets|continuing automatically at)\s+(?<reset>.+)$");
            if (!marker.Success) return NoReset();
            reset = marker.Groups["reset"].Value.Split('·')[0].Trim().TrimEnd('.');
        }
        // Claude can append a subscription action on the same or a wrapped line. It is not part of
        // the reset timestamp. Keep it in Message, but remove only this known suffix when parsing.
        if (harness == "claude")
            reset = Replace(reset, @"\s*/\s*upgrade\s+to increase your usage limit\.?$", "",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
        var zoneMatch = Match(reset, @"\s*\((?<zone>[^()]+)\)$");
        var zoneId = zoneMatch.Success ? zoneMatch.Groups["zone"].Value.Trim() : processTimeZone;
        if (zoneMatch.Success) reset = reset[..zoneMatch.Index].Trim();
        TimeZoneInfo zone;
        try
        {
            // Abbreviations such as CST are ambiguous. Only UTC/GMT or an actual IANA region is accepted.
            if (zoneId is null || !(zoneId.Contains('/') || zoneId is "UTC" or "Etc/UTC" or "GMT")) throw new TimeZoneNotFoundException();
            zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return new(message, null, zoneId, native, "The timezone is unknown or ambiguous. Choose the reset time manually.");
        }

        var localNow = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
        var clock = Match(reset, @"(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ap>am|pm)?$");
        if (!clock.Success || (!clock.Groups["m"].Success && !clock.Groups["ap"].Success)) return Unknown();
        if (!int.TryParse(clock.Groups["h"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var hour)) return Unknown();
        var minute = 0;
        if (clock.Groups["m"].Success && !int.TryParse(clock.Groups["m"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out minute)) return Unknown();
        if (minute > 59 || hour > 23) return Unknown();
        if (clock.Groups["ap"].Success)
        {
            if (hour is < 1 or > 12) return Unknown();
            hour = hour % 12 + (clock.Groups["ap"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase) ? 12 : 0);
        }
        var dateText = reset[..clock.Index].Trim().TrimEnd(',').Trim();
        dateText = Replace(dateText, @"\s+at$", "", RegexOptions.IgnoreCase).Trim();
        dateText = Replace(dateText, @"\b(\d{1,2})(?:st|nd|rd|th)\b", "$1", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        DateTime date;
        if (dateText.Length == 0 || dateText.Equals("today", StringComparison.OrdinalIgnoreCase)) date = localNow.Date;
        else if (dateText.Equals("tomorrow", StringComparison.OrdinalIgnoreCase)) date = localNow.Date.AddDays(1);
        else
        {
            var formats = new[] { "MMM d, yyyy", "MMMM d, yyyy", "MMM d yyyy", "MMMM d yyyy", "yyyy-MM-dd", "MMM d", "MMMM d" };
            if (!DateTime.TryParseExact(dateText, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out date)) return Unknown();
            if (!Match(dateText, @"\b\d{4}\b").Success)
            {
                try { date = new DateTime(localNow.Year, date.Month, date.Day); }
                catch (ArgumentOutOfRangeException) { return Unknown(); }
                if (date < localNow.Date.AddDays(-1)) date = date.AddYears(1);
            }
        }
        var localReset = DateTime.SpecifyKind(date.Date.AddHours(hour).AddMinutes(minute), DateTimeKind.Unspecified);
        if (dateText.Length == 0)
        {
            // Near midnight a morning reset may mean tomorrow. Otherwise retain a past
            // time on the observation day so enabling auto mode after reset can catch up.
            if (localReset < localNow.AddMinutes(-5) && localNow.Hour >= 18 && localReset.Hour < 6
                && localReset.AddDays(1) <= localNow.AddHours(6)) localReset = localReset.AddDays(1);
            // A time-only message cannot establish a weekly reset or the date of an old error.
            if (localReset > localNow.AddHours(6)) return Unknown();
        }
        var overlap = zone.IsAmbiguousTime(localReset);
        if (zone.IsInvalidTime(localReset) || overlap && dateText.Length == 0)
            return new(message, null, zoneId, native, "This reset falls in a daylight-saving clock change. Use a duration to choose an exact continuation time.");
        // A dated reset names the repeated civil time but omits its UTC offset. Waiting for the later
        // occurrence avoids retrying before either possible reset. Keep undated overlaps uncertain.
        var utc = overlap ? zone.GetAmbiguousTimeOffsets(localReset).Select(offset => new DateTimeOffset(localReset, offset).UtcDateTime).Max()
            : TimeZoneInfo.ConvertTimeToUtc(localReset, zone);
        if ((dateText.Length != 0 && utc < nowUtc.AddMinutes(-5)) || utc > nowUtc.AddDays(32)) return Unknown();
        return new(message, utc, zoneId, native, overlap
            ? $"Clocks repeat; using the later occurrence ({utc:HH:mm} UTC)."
            : null);

        ParsedUsageLimit Unknown() => new(message, null, zoneId, native,
            "The reset date or time is uncertain. Choose the reset time manually before scheduling.");
        ParsedUsageLimit NoReset() => new(message, null, processTimeZone, native,
            "No unambiguous reset time was found. Choose a reset date and time or a continuation duration.");
    }
}
