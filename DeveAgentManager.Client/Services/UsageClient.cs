using DeveAgentManager.Contracts;
using DeveAgentManager.Core.Events;

namespace DeveAgentManager.Client.Services;

/// <summary>
/// What is left of the user's subscription logins (docs/login-usage.md). The top bar, the bell, an agent's toolbar and
/// menus all show it, so they share one answer until the Manager reports a change or it is half a minute old.
/// </summary>
public sealed class UsageClient
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);
    private readonly ManagerApi _api;
    private readonly BrowserClock _clock;
    private Task<List<LoginUsageDto>>? _list;
    private long _asked;

    public UsageClient(ManagerApi api, BrowserClock clock, LiveUpdates live)
    {
        (_api, _clock) = (api, clock);
        live.Changed += e => { if (e.Kind == ManagerEventKind.LoginUsageChanged) _list = null; };
        live.Reconnected += () => _list = null;
    }

    /// <summary>The device's time zone when the usage was last loaded; every shown time is in it.</summary>
    public TimeZoneInfo Zone { get; private set; } = TimeZoneInfo.Local;

    public async Task<List<LoginUsageDto>> ListAsync()
    {
        if (_list is not { IsFaulted: false, IsCanceled: false } || Environment.TickCount64 - _asked > MaxAge.TotalMilliseconds)
        {
            _asked = Environment.TickCount64;
            _list = _api.ListLoginUsageAsync();
        }
        var list = await _list;
        Zone = await _clock.ZoneAsync();
        return list;
    }

    public async Task DismissAsync(Guid accountId)
    {
        await _api.DismissLoginUsageAsync(accountId);
        _list = null;
    }
}
