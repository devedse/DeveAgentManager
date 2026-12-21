using System.Text.Json;
using System.Text.Json.Nodes;
using DeveAgentManager.Contracts;
using DeveAgentManager.Core.Accounts;

namespace DeveAgentManager.Core.Sessions;

/// <summary>The limits in a Codex <c>token_count</c> record: <c>rate_limits.primary</c> (5 hours) and <c>secondary</c> (a week).</summary>
internal static class CodexLoggedLimits
{
    public static LoggedUsage? Parse(Guid sessionId, string line)
    {
        JsonObject? record;
        try { record = JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { return null; }
        if (record?["payload"] is not JsonObject payload || JsonLines.Str(payload, "type") != "token_count" || payload["rate_limits"] is not JsonObject limits
            || JsonLines.Str(limits, "limit_id") is { } limit && limit != "codex" || JsonLines.Time(record["timestamp"]) is not { } at) return null;
        var windows = new[] { limits["primary"], limits["secondary"] }.OfType<JsonObject>().Select(Window).OfType<UsageWindowDto>().ToList();
        return windows.FirstOrDefault(w => !w.IsShort) is { } week ? new(sessionId, at, windows.FirstOrDefault(w => w.IsShort), week) : null;
    }

    private static UsageWindowDto? Window(JsonObject window) =>
        window["used_percent"] is JsonValue used && used.TryGetValue<double>(out var percent) && double.IsFinite(percent)
            && JsonLines.Long(window["window_minutes"]) is > 0 and <= 60 * 24 * 40 and var minutes && JsonLines.Long(window["resets_at"]) is > 0 and < 100_000_000_000 and var reset
            ? new((int)minutes, Math.Clamp(percent, 0, 100), DateTimeOffset.FromUnixTimeSeconds(reset).UtcDateTime) : null;
}
