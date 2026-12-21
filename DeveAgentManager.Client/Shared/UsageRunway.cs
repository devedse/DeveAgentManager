using DeveAgentManager.Contracts;

namespace DeveAgentManager.Client.Shared;

/// <summary>When a login's agents can work in the coming hours: the bar, reset marks and labels of a row in the Runway.</summary>
public static class UsageRunway
{
    // The narrowest bar that shows labels, and the average width of a character in them.
    private const double LabelWidth = 6.4 / 376 * 100;

    /// <param name="Kind">The CSS class: go, warn, wait, credits or next.</param>
    public sealed record Segment(string Kind, double Left, double Width, string Tip);

    /// <param name="Short">A 5-hour reset instead of the week's.</param>
    public sealed record Mark(double Left, bool Short);

    /// <param name="Characters">Keeps the label inside the bar.</param>
    public sealed record Label(double Left, string Strong, string Text)
    {
        public int Characters => Strong.Length + Text.Length + 1;
    }

    public sealed record Lane(IReadOnlyList<Segment> Segments, IReadOnlyList<Mark> Marks, IReadOnlyList<Label> Labels);

    public static Lane Build(LoginUsageDto login, DateTime now, int hours, TimeZoneInfo zone)
    {
        var segments = new List<Segment>();
        var marks = new List<Mark>();
        var labels = new List<Label>();
        if (login.ReadAt is null || login.Week is null && login.Short is null) return new(segments, marks, labels);

        var end = now.AddHours(hours);
        double X(DateTime at) => Math.Clamp((at - now) / (end - now) * 100, 0, 100);
        string At(DateTime at) => UsageText.When(at, now, zone);
        void Add(string kind, DateTime from, DateTime to, string tip)
        {
            if (to > from && from < end) segments.Add(new(kind, X(from), X(to) - X(from), tip));
        }

        var weekUsedUp = UsageText.UsedUp(login.Week);
        var reset = login.Week?.ResetsAt;
        var period = UsageText.Period(login.Week).ToLowerInvariant();
        var from = now;
        if (login.BlockedUntil is { } until && until > now)
        {
            Add("wait", now, until, weekUsedUp ? $"The {period} is used up until {At(until)}." : $"The 5-hour limit is reached until {At(until)}.");
            labels.Add(new(0, "Waiting", $"until {At(until)}{(login.AgentCount > 0 && !weekUsedUp ? $", then {UsageText.Agents(login.AgentCount)} can continue" : "")}"));
            from = until;
        }
        var stop = reset ?? end;
        if (weekUsedUp)
        {
            if (login.CanExceed)
            {
                Add("credits", from, stop, $"The {period} is used up; work goes on with paid credits.");
                labels.Add(new(0, "On credits", reset is null ? "" : $"until {At(stop)}"));
            }
        }
        else if (login.RunsOutAt is { } empty)
        {
            if (empty < from) empty = from;
            Add(login.RunsOutSoon ? "warn" : "go", from, empty, $"At this {period}'s pace it runs out around {At(empty)}.");
            Add(login.CanExceed ? "credits" : "wait", empty, stop, login.CanExceed ? "Work goes on with paid credits." : $"Waiting for the reset, {UsageText.Span(stop - empty)}.");
            if (empty < end) labels.Add(new(X(empty), login.CanExceed ? "Credits" : "Runs out", login.CanExceed ? $"from {At(empty)}" : At(empty)));
        }
        else Add("go", from, stop, reset is null ? "Nothing used yet." : $"Room until the {period} resets {At(stop)}.");

        if (reset is { } next && next < end)
        {
            Add("next", next, end, $"A new {period} from {At(next)}.");
            marks.Add(new(X(next), false));
            labels.Add(new(X(next), login.RunsOutAt is null && !weekUsedUp || login.CanExceed ? "Resets" : "Back", At(next)));
        }
        // The 5-hour reset only means something on a scale of hours.
        if (hours <= 24 && login.BlockedUntil is null && login.Short is { ResetsAt: { } soon, UsedPercent: > 0 } && soon < end)
        {
            marks.Add(new(X(soon), true));
            labels.Add(new(X(soon), "5-hour reset", At(soon)));
        }
        if (labels.Count == 0) labels.Add(new(0, "", $"Room for all {(hours <= 24 ? $"{hours} hours" : $"{hours / 24} days")}"));
        return new(segments, marks, Fitting(labels));
    }

    /// <summary>The first labels matter most; one that would overlap those is left out (the bar's own text says it too).</summary>
    private static List<Label> Fitting(List<Label> labels)
    {
        var shown = new List<(double From, double To)>();
        return labels.Where(label =>
        {
            var width = label.Characters * LabelWidth;
            var from = Math.Max(0, Math.Min(label.Left, 100 - width));
            if (shown.Any(s => from < s.To + 2 && s.From < from + width + 2)) return false;
            shown.Add((from, from + width));
            return true;
        }).ToList();
    }

    /// <summary>Where days (or every two hours) start.</summary>
    public static IReadOnlyList<(double Left, DateTime Local)> Ticks(DateTime now, int hours, TimeZoneInfo zone)
    {
        var step = hours <= 24 ? 2 : 24;
        var local = UsageText.Local(now, zone);
        var tick = local.Date.AddHours(step == 24 ? 24 : (local.Hour / step + 1) * step);
        var result = new List<(double, DateTime)>();
        for (; ; tick = tick.AddHours(step))
        {
            // An hour the clocks skip has no place on the axis.
            if (zone.IsInvalidTime(tick)) continue;
            var left = (TimeZoneInfo.ConvertTimeToUtc(tick, zone) - now).TotalHours / hours * 100;
            if (left >= 100) return result;
            result.Add((left, tick));
        }
    }
}
