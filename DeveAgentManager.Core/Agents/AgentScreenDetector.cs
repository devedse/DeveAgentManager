using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using DeveAgentManager.Contracts;

namespace DeveAgentManager.Core.Agents;

public sealed record AgentScreenDetection(AgentActivityStatus Status, string Reason, string Rule,
    string? Evidence = null, bool QuestionWaiting = false, string? CompletionEvidence = null, int? BackgroundTaskCount = null,
    int? SubagentCount = null);

/// <summary>Named rules examine live controls near the current prompt, rather than arbitrary conversation text.</summary>
public static class AgentScreenDetector
{
    private sealed record Rule(string Id, int Priority, string Region, Func<Context, AgentScreenDetection?> Match);
    private sealed record Context(string Harness, string[] Lines, int Prompt, string Before, string After, string Tail, DateTime Now);
    // Rule patterns are fixed. Keep them instead of thrashing the process-wide 15-entry Regex cache every poll.
    private static readonly ConcurrentDictionary<string, Regex> Patterns = new();
    private static Regex Pattern(string pattern) => Patterns.GetOrAdd(pattern,
        p => new Regex(p, RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)));
    private static bool Has(string text, string pattern) => Pattern(pattern).IsMatch(text);
    private static string? Find(string text, string pattern) => Pattern(pattern).Match(text) is { Success: true } m ? m.Value.Trim() : null;
    private static string Evidence(string value) => value.Length <= 240 ? value : value[..240] + "…";
    private const string Border = @"^\s*[─━]{3}";
    // Claude lists its background agents below the composer: "● main", then a row for each ("◯ general-purpose  Rename
    // fields  32m 6s · ↓ 93.8k tokens") and "↓ 4 more" in a long list. ● is the one on the screen and ❯ the selected row.
    // A subagent leaves the list when it finishes, unless it is on the screen; a teammate stays and says "idle".
    private const string ClaudeListMain = @"^\s*(?:❯\s+)?[●⏺◯○]\s+main(?:\s{2,}[^\n]*)?\s*$";
    private const string ClaudeListRunning = @"^\s*(?:❯\s+)?[●⏺◯○]\s+\S[^\n]*\s(?:[0-9]+[dhm]\s+)*[0-9]+[smhd](?:\s*·\s*[↓↑][^\n]*)?\s*$";
    private const string PromptPattern = @"^\s*(?:[›❯](?:\s|$)|›[⠁⠂⠄⠈⠐⠠⡀⢀])";
    private static string? CodexCompletion(string text) => text.Split('\n').LastOrDefault(line =>
        Has(line, @"^\s*Worked for [0-9][^\n]*[·•]\s*(?:[0-9]{1,2}:[0-9]{2}|[A-Z][a-z]{2}\s+[0-9]{1,2}\s+at\s+[0-9]{1,2}:[0-9]{2})[^\n]*$"))?.Trim();
    private static readonly Rule[] Rules =
    [
        new("codex-transcript-viewer", 110, "viewer controls", c => c.Harness == "codex"
            && (Has(c.After, "↑/↓ to scroll") && Has(c.After, "q to quit") && Has(c.After, "pgup/pgdn|home/end")
                || Has(c.Tail, "↓ Back to bottom") && Has(c.Tail, "enter/esc latest"))
            ? new(AgentActivityStatus.Unknown, "Codex is showing conversation history; this view does not establish live activity.", "") : null),
        new("usage-limit", 100, "current error", c => Limit(c)),
        new("live-input-controls", 90, "below current prompt / modal controls", Blocked),
        new("grok-input-controls", 90, "live selection controls", c => c.Harness == "grok"
            && Has(c.Tail, @"Enter:(?:submit|select|confirm)\b") && Has(c.Tail, @"(?:Esc|Ctrl\+c):cancel\b")
            ? new(AgentActivityStatus.NeedsInput, "Grok is waiting for a selection or answer.", "", Evidence(c.Tail), QuestionWaiting: Has(c.Tail, "Enter:submit")) : null),
        new("codex-live-activity", 80, "last activity above current prompt", CodexWorking),
        new("claude-live-activity", 80, "live footer", ClaudeWorking),
        new("pi-live-activity", 80, "live footer", c => c.Harness == "pi" && Find(c.Tail, @"^\s*─+\s+[⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏] Working[^\n]*") is { } line
            ? new(AgentActivityStatus.Working, "Pi is working.", "", Evidence(line)) : null),
        new("grok-live-activity", 80, "status above boxed composer", GrokWorking),
        new("codex-ready-prompt", 50, "composer and latest response", CodexReady),
        new("claude-ready-prompt", 50, "prompt box and completion footer", ClaudeReady),
        new("pi-ready-prompt", 50, "empty prompt box and usage footer", PiReady),
        new("grok-ready-prompt", 50, "boxed composer and shortcuts", c => GrokComposer(c)
            && Has(c.After, @"Ctrl\+x:shortcuts\b") && Has(c.After, @"Shift\+Tab:mode\b")
            && !Has(c.After, @"Ctrl\+c:cancel\b|Enter:(?:queue|send now)\b")
            ? new(AgentActivityStatus.Ready, "Grok's prompt is ready for input.", "", Evidence(c.Lines[c.Prompt].Trim())) : null),
    ];

    private static readonly Rule[] OrderedRules = Rules.OrderByDescending(r => r.Priority).ToArray();

    private static AgentScreenDetection? Limit(Context context)
    {
        var read = UsageLimitParser.Inspect(context.Harness, string.Join('\n', context.Lines), "UTC", context.Now);
        return !read.Available ? new(AgentActivityStatus.Unknown, read.Problem!, "usage-limit-unavailable")
            : read.Limit is { } limit ? new(AgentActivityStatus.UsageLimited, "The harness has reached its usage allowance.", "", Evidence(limit.Message)) : null;
    }

    public static AgentScreenDetection Detect(string harness, string screen, DateTime now)
    {
        try { return DetectScreen(harness, screen, now); }
        catch (RegexMatchTimeoutException)
        {
            // A pathological screen must not discard the other agents in the Runner's observation batch.
            return new(AgentActivityStatus.Unknown, "Status matching timed out for this screen; it will be checked again.", $"{harness}/matching-timeout");
        }
    }

    private static AgentScreenDetection DetectScreen(string harness, string screen, DateTime now)
    {
        var lines = screen.Replace('\u00a0', ' ').Split('\n').TakeLast(100).ToArray();
        var prompt = Array.FindLastIndex(lines, l => Has(l, harness == "grok" ? @"^\s*│\s*❯(?:\s|$)" : PromptPattern));
        if (harness == "claude") prompt = ClaudeComposer(lines, prompt);
        var before = string.Join('\n', prompt >= 0 ? lines.Take(prompt) : lines);
        var after = prompt >= 0 ? string.Join('\n', lines.Skip(prompt + 1)) : "";
        var tail = string.Join('\n', lines.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(15));
        var c = new Context(harness, lines, prompt, before, after, tail, now);
        foreach (var rule in OrderedRules)
            if (rule.Match(c) is { } match) return match with { Rule = $"{harness}/{rule.Id} · {rule.Region}", BackgroundTaskCount = BackgroundCount(c),
                SubagentCount = Subagents(c).Count is > 0 and var subagents ? subagents : null };
        return new(AgentActivityStatus.Unknown, "The current screen has no recognized live status. No completion is inferred.", $"{harness}/unrecognized-screen");
    }

    // Only the live controls below the composer establish background activity. Historical
    // "shell still running" completion text and commands typed into the composer are not evidence.
    private static int? BackgroundCount(Context c)
    {
        if (c.Prompt < 0) return null;
        if (c.Harness == "codex") return Count(c.After, @"^\s*([1-9][0-9]*)\s+background terminals? running\b");
        if (c.Harness != "claude") return null;
        var footer = ClaudeFooter(c);
        var list = Array.FindIndex(footer, l => Has(l, ClaudeListMain));
        var controls = string.Join('\n', list < 0 ? footer : footer.Take(list));
        // One kind is named ("2 shells", also "1 shell, 1 monitor"); a mix with subagents is "3 background tasks" in all.
        if (Count(controls, @"(?:^|·)\s*([1-9][0-9]*)\s+background\s+tasks?\b") is { } all)
            return all - Subagents(c).Count is > 0 and var others ? others : null;
        return Count(controls, @"(?:^|[·,])\s*([1-9][0-9]*)\s+(?:shells?|monitors?|MCP tasks?)\b");
    }

    private static int? Count(string text, string pattern)
    {
        var total = Pattern(pattern).Matches(text).Sum(m => int.TryParse(m.Groups[1].Value, out var count) ? count : 0);
        return total > 0 ? total : null;
    }

    /// <summary>While a row of Claude's agent list is selected, its ❯ is the last one; the composer is the box above the list.</summary>
    private static int ClaudeComposer(string[] lines, int prompt)
    {
        if (prompt < 1 || !Has(lines[prompt], @"^\s*❯\s+[●⏺◯○]\s+\S") || lines.Skip(prompt + 1).Any(l => Has(l, Border))) return prompt;
        var bottom = Array.FindLastIndex(lines, prompt - 1, l => Has(l, Border));
        var composer = bottom < 1 ? -1 : Array.FindLastIndex(lines, bottom - 1, l => Has(l, PromptPattern));
        return composer < 0 ? prompt : composer;
    }

    /// <summary>What Claude draws below the composer's box: its mode and hints, and the list of its background agents.</summary>
    private static string[] ClaudeFooter(Context c)
    {
        var border = c.Harness == "claude" && c.Prompt >= 0 ? Array.FindIndex(c.Lines, c.Prompt + 1, l => Has(l, Border)) : -1;
        return border < 0 ? [] : c.Lines[(border + 1)..];
    }

    private static (int Count, string? Row) Subagents(Context c)
    {
        var footer = ClaudeFooter(c);
        var main = Array.FindIndex(footer, l => Has(l, ClaudeListMain));
        if (main < 0) return default;
        var running = footer.Skip(main + 1).Where(l => Has(l, ClaudeListRunning)
            // The one on the screen keeps its row after it finished, so only its own activity line tells that it works.
            && (!Has(l, @"^\s*(?:❯\s+)?[●⏺]") || ClaudeSpinner(c) is not null)).ToArray();
        return running.Length == 0 ? default
            : (running.Length + (Count(string.Join('\n', footer.Skip(main)), @"(?:^|\s{2})[↑↓]\s+([1-9][0-9]*)\s+more\s*$") ?? 0), running[0]);
    }

    private static AgentScreenDetection? Blocked(Context c)
    {
        // Only control hints outside the editable prompt. A quoted approval in history is not a blocker.
        var controls = c.Prompt >= 0 ? c.After : c.Tail;
        // Approval option cursors use the same marker as the composer. Bound this check to the current panel.
        var panelStart = Array.FindLastIndex(c.Lines, l => Has(l, @"^\s*[─━]{3}"));
        var panel = string.Join('\n', c.Lines.Skip(Math.Max(0, panelStart + 1)));
        if (c.Harness is "claude" or "codex" && Has(panel, @"(?im)^\s*(?:Do you want to proceed\?|Would you like to run the following command\?|Do you trust .+\?)")
            && Has(panel, @"(?im)^\s*[›❯]?\s*[123]\.\s*(?:Yes|No|Trust)\b")
            && (Has(panel, @"(?i)(esc to cancel|enter to confirm|tab to amend|ctrl\+e to explain)") || Has(panel, @"(?i)Bash command")))
            return new(AgentActivityStatus.NeedsInput, "The agent is waiting for command approval.", "", "Approval options and live controls are visible.");
        var hint = Find(controls, @"(?i)^\s*(?:[›❯?]\s*)?(?:press )?(?:enter to (?:submit (?:all|answer)|confirm|select)|.*(?:esc to cancel|tab/arrow keys to navigate))[^\n]*$");
        var question = Has(controls, @"(?i)enter to submit (?:answer|all)");
        var permission = Has(c.Tail, @"(?i)(allow (?:this |the )?command\?|do you (?:trust|want to (?:allow|proceed))|waiting for permission|permission required)");
        if (hint is not null && (question || permission || Has(controls, @"(?i)(enter to confirm|enter to select|tab/arrow keys to navigate)")))
            return new(AgentActivityStatus.NeedsInput, question ? "The agent is waiting for your answer." : "The agent is waiting for a selection or approval.", "", Evidence(hint));
        if (Has(c.Tail, @"(?i)Update available!") && Has(c.Tail, @"(?i)Update now") && Has(c.Tail, @"(?i)Press enter to continue\s*$"))
            return new(AgentActivityStatus.NeedsInput, "A harness update prompt needs a selection.", "", "Update now / Skip; press Enter to continue.");
        return null;
    }

    private static AgentScreenDetection? CodexWorking(Context c)
    {
        if (c.Harness != "codex" || c.Prompt < 0) return null;
        var lines = c.Before.Split('\n');
        var start = Array.FindLastIndex(lines, l => Has(l, @"^\s*(?:[•◦]\s+)?[^\s›❯•◦■✗✓─][^\n]+ \([0-9]"));
        if (start < 0) return null;
        var line = lines[start].Trim();
        // A later tool result, response or submitted prompt invalidates a historical activity line.
        if (lines.Skip(start + 1).Any(l => Has(l, @"^\s*(?:[›❯](?![⠁⠂⠄⠈⠐⠠⡀⢀])|[■✗✓])|^\s*Worked for [0-9]|^\s*[•◦] (?!Queued follow-up inputs|Messages to be submitted)"))) return null;
        var knownTruncated = Has(line, @"^(?:[•◦]\s+)?(?:Working|Compacting context|Waiting for background terminal) \([0-9]");
        var timed = Has(line, @"^(?:[•◦]\s+)?[^\n]+ \((?:[0-9]+[hm] )*[0-9]+s(?: • [^\n]*to interrupt)?\)(?: · [^\n]*)?$");
        if (!knownTruncated && !timed) return null;
        if (Has(line, @"^(?:[•◦]\s+)?(?:Reconnect failed|Compacted context|Done\b|Completed\b|Finished\b|Ran |Edited |Added |Deleted |Updated |Failed \(exit)")) return null;
        var waiting = Has(string.Join('\n', lines.Skip(start)), @"(?i)(Queued follow-up inputs|shift\+← to answer|shift\+left to answer)");
        return new(AgentActivityStatus.Working, line.Contains("Compacting context") ? "Codex is compacting context."
            : line.Contains("Waiting for background terminal") ? "Codex is waiting for a background command." : "Codex is working.", "", Evidence(line), waiting,
            CompletionEvidence: CodexCompletion(c.Before));
    }

    private static bool GrokComposer(Context c) => c.Harness == "grok" && c.Prompt >= 0
        && Has(c.After, @"^\s*╰─+.*─╯\s*$");

    private static AgentScreenDetection? GrokWorking(Context c)
    {
        if (!GrokComposer(c)) return null;
        var live = string.Join('\n', c.Before.Split('\n').TakeLast(8));
        var line = Find(live, @"^\s*[⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏][^\n]+\[stop\]\s*$");
        if (!Has(c.After, @"Ctrl\+c:cancel\b")) line = null;
        if (line is null) line = Find(live, @"^\s*[^\n]*still running · send a message to interrupt\s*$");
        return line is null ? null : new(AgentActivityStatus.Working, "Grok is working.", "", Evidence(line));
    }

    private static AgentScreenDetection? ClaudeWorking(Context c)
    {
        if (c.Harness != "claude") return null;
        var spinner = ClaudeSpinner(c);
        var line = spinner?.Line ?? Find(c.After, @"^\s*[⏵⏸][^\n]*esc to interrupt[^\n]*");
        var waiting = spinner?.Waiting == true;
        // A finished background command wakes Claude for a short turn, after which it no longer says that it waits.
        if (line is null && Subagents(c).Row is { } row) (line, waiting) = (string.Join(" ", row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), true);
        return line is null ? null : new(AgentActivityStatus.Working, waiting ? "Claude Code is waiting for background agents to finish." : "Claude Code is working.", "", Evidence(line));
    }

    private static (string Line, bool Waiting)? ClaudeSpinner(Context c)
    {
        var recent = AfterLastSubmitted(c);
        // Claude explicitly wraps this status on narrow terminals, so capture-pane -J may
        // still return multiple lines. Match the complete known phrase across those breaks.
        var spinner = Pattern(@"^\s*[✢✳✶✻✽*·](?: \S[^\n]*… (?:\([0-9]+[smh]|$)[^\n]*|[ \t]+(?<waiting>Waiting\s+for\s+[1-9][0-9]*\s+background\s+agents?\s+to\s+finish)[^\S\n]*$)")
            .Matches(recent).Cast<Match>().LastOrDefault();
        // The optional feedback survey shares the assistant's bullet, but can appear while
        // work continues. Exclude only its complete panel, including wrapped choices;
        // real responses, submitted prompts and completion footers still invalidate a spinner.
        var following = spinner is null ? "" : recent[(spinner.Index + spinner.Length)..];
        following = Regex.Replace(following,
            @"^\s*●\s+How\s+is\s+Claude\s+doing\s+this\s+session\?\s*\(optional\)\s+1:\s*Bad\s+2:\s*Fine\s+3:\s*Good\s+0:\s*Dismiss[^\S\n]*(?=\n|$)", "",
            RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        var stale = spinner is not null && Has(following, @"^\s*[●❯]|^\s*[✢✳✶✻✽*·] .+ for [0-9]+[smh]");
        return spinner is null || stale ? null
            : (string.Join(" ", spinner.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), spinner.Groups["waiting"].Success);
    }

    private static string AfterLastSubmitted(Context c)
    {
        var lines = c.Before.Split('\n');
        var submitted = Array.FindLastIndex(lines, l => Has(l, PromptPattern));
        return string.Join('\n', lines.Skip(submitted + 1));
    }

    private static AgentScreenDetection? CodexReady(Context c)
    {
        if (c.Harness != "codex" || c.Prompt < 0) return null;
        var content = AfterLastSubmitted(c);
        var completed = CodexCompletion(content);
        // The shortcuts hint can disappear while editing or be replaced by warning counters.
        var composerFooter = Has(c.After, @"\? for shortcuts")
            || Has(c.After, @"(?i)^\s*(?:GPT-\S+|o[134](?:-\S+)?)\s+(?:low|medium|high|xhigh|minimal|default)\b");
        if (!composerFooter && completed is null) return null;
        var current = c.Lines[c.Prompt].Trim();
        if (completed is not null)
            return new(AgentActivityStatus.Ready, "Codex finished its turn and its prompt is ready for input.", "", Evidence(completed), CompletionEvidence: completed);
        if (current != "›" && current != "› Ask Codex to do anything")
            return new(AgentActivityStatus.Ready, "Codex's prompt contains a draft; it is ready for input.", "", Evidence(current));
        var response = Find(content, @"^\s*[•] (?!Ran |Running |Edited |Added |Deleted |Updated |Waiting |Working |Compacting |Queued |The status says |You)[^\n]+$");
        var lastMarker = content.Split('\n').LastOrDefault(l => Has(l, @"^\s*[•›■]"));
        if (response is not null && lastMarker is not null && Has(lastMarker, @"^\s*• (?!Ran |Running |Edited |Added |Deleted |Updated |Waiting |Working |Compacting |Queued |The status says )"))
            return new(AgentActivityStatus.Ready, "Codex's prompt is ready for input; the visible text alone does not establish a finished turn.", "", Evidence(lastMarker));
        // The initial empty composer is ready, but a submitted prompt without a settled response is ambiguous.
        if (!Has(c.Before, @"^\s*› ") && !Has(c.Before, @"^\s*[•◦■] "))
            return new(AgentActivityStatus.Ready, "Codex's initial prompt is ready.", "", current);
        return new(AgentActivityStatus.Ready, "Codex's prompt is ready for input; no new completion is inferred.", "", Evidence(current));
    }

    private static AgentScreenDetection? ClaudeReady(Context c)
    {
        if (c.Harness != "claude" || c.Prompt < 0 || !Has(c.After, @"(?i)(shift\+tab|bypass permissions|accept edits|\? for shortcuts)")) return null;
        if (!Has(c.Before, @"^\s*[─━]{3}")) return null;
        var completion = Find(AfterLastSubmitted(c), @"^\s*[✢✳✶✻✽*·] .+ for [0-9]+[smh][^\n]*$");
        return new(AgentActivityStatus.Ready, "Claude Code's prompt is ready for input.", "", completion is null ? "Prompt box and keyboard controls are visible." : Evidence(completion),
            CompletionEvidence: completion);
    }

    private static AgentScreenDetection? PiReady(Context c)
    {
        if (c.Harness != "pi" || !(Has(c.Tail, @"^↑[0-9]+ .*↓[0-9]+") && Has(c.Tail, @"^think:")
            || Has(c.Tail, @"[0-9]+(?:\.[0-9]+)?%/[0-9].* ·|[0-9]+(?:\.[0-9]+)?%/[0-9].* •"))) return null;
        var separator = Array.FindLastIndex(c.Lines, l => Has(l, @"^─{4,}\s*$"));
        // The empty prompt box: two separators with nothing but blank (cursor) lines between them.
        var open = separator - 1;
        while (open >= 0 && string.IsNullOrWhiteSpace(c.Lines[open])) open--;
        if (separator < 1 || open < 0 || !Has(c.Lines[open], @"^─{4,}\s*$")) return null;
        var body = c.Lines.Take(open).ToArray();
        var end = Array.FindLastIndex(body, l => Has(l, @"^─{4,}\s*$"));
        var response = string.Join('\n', body.Skip(end + 1)).Trim();
        return new(AgentActivityStatus.Ready, "Pi's prompt is ready for input.", "", "Empty prompt box and usage footer are visible.",
            CompletionEvidence: response.Length > 0 ? response : null);
    }
}
