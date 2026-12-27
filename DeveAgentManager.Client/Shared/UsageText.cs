using System.Globalization;
using DeveAgentManager.Contracts;

namespace DeveAgentManager.Client.Shared;

/// <summary>How a login's usage is worded, in the device's time zone. Every place that shows it uses the same words.</summary>
public static class UsageText
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    /// <summary>"23:55" today, "Sat 23:33" within a week, else "26 Dec".</summary>
    public static string When(DateTime utc, DateTime now, TimeZoneInfo zone)
    {
        var (at, today) = (Local(utc, zone), Local(now, zone));
        var days = Math.Abs((at.Date - today.Date).Days);
        return at.ToString(days == 0 ? "HH:mm" : days < 7 ? "ddd HH:mm" : "d MMM", Culture);
    }

    public static DateTime Local(DateTime utc, TimeZoneInfo zone) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

    /// <summary>"5d 1h", "2h 10m" or "4m".</summary>
    public static string Span(TimeSpan span)
    {
        var minutes = (long)Math.Max(0, Math.Round(span.TotalMinutes));
        return minutes >= 24 * 60 ? $"{minutes / (24 * 60)}d {minutes % (24 * 60) / 60}h" : minutes >= 60 ? $"{minutes / 60}h {minutes % 60}m" : $"{minutes}m";
    }

    public static string Percent(double value) => $"{Math.Round(Math.Clamp(value, 0, 100)).ToString(Culture)}%";

    /// <summary>For styles, which need a dot whatever the language.</summary>
    public static string Css(double value) => value.ToString("0.##", Culture);

    public static bool UsedUp(UsageWindowDto? window) => window is not null && Math.Round(window.UsedPercent) >= 100;

    public static string Color(LoginUsageDto login, UsageWindowDto? window) =>
        UsedUp(window) ? "lu-full" : login.RunsOutSoon && window is { IsShort: false } ? "lu-warn" : "lu-ok";

    /// <summary>What it means for its agents, in one short line.</summary>
    public static string Outlook(LoginUsageDto login, DateTime now, TimeZoneInfo zone)
    {
        string At(DateTime at) => When(at, now, zone);
        if (login.ReadAt is null || login.Week is null && login.Short is null) return login.Problem ?? "No reading yet";
        if (login.BlockedUntil is { } until) return $"Waiting until {At(until)}";
        if (UsedUp(login.Week)) return login.Week!.ResetsAt is { } back ? $"On credits until {At(back)}" : "On credits";
        if (login.RunsOutAt is { } at) return login.CanExceed ? $"On credits from {At(at)}" : $"Runs out {At(at)}, back {At(login.Week!.ResetsAt!.Value)}";
        return login.Week?.ResetsAt is { } reset ? $"Lasts until {At(reset)}" : login.Week is null ? "No weekly limit" : "Nothing used yet";
    }

    /// <summary>"Week" or "Month": what the long allowance is.</summary>
    public static string Period(UsageWindowDto? window) => window?.Minutes > 8 * 24 * 60 ? "Month" : "Week";

    /// <summary>Where an even pace would be now, in percent of the allowance.</summary>
    public static double? EvenPace(UsageWindowDto? window, DateTime now) => window is { ResetsAt: { } reset, StartedAt: { } start } && reset > start
        ? Math.Clamp((now - start) / (reset - start) * 100, 0, 100) : null;

    public static string Agents(int count) => count == 1 ? "1 agent" : $"{count} agents";

    /// <summary>A name, with whose it is when several people's logins are listed and its id when two would look the same.</summary>
    public static string Name(LoginUsageDto login, IEnumerable<LoginUsageDto> all) =>
        all.Any(l => l.AccountId != login.AccountId && l.HarnessId == login.HarnessId && l.Name == login.Name && l.Username == login.Username)
            ? $"{login.Name} · {login.AccountId.ToString("N")[..6]}" : login.Name;

    /// <summary>The login with the most left of its week, when there is a choice to make.</summary>
    public static Guid? MostRoom(IEnumerable<LoginUsageDto> logins)
    {
        var read = logins.Where(l => l is { ReadAt: not null, Week: not null }).ToList();
        return read.Count < 2 ? null : read.Where(l => l.BlockedUntil is null && !l.RunsOutSoon && !UsedUp(l.Week)).MinBy(l => l.Week!.UsedPercent)?.AccountId;
    }
}
