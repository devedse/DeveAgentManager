using DeveAgentManager.Core.Sessions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DeveAgentManager.Core.Accounts;

/// <summary>Reads the usage of logins whose provider can tell, and looks up earlier Codex readings once per login.</summary>
public sealed class LoginUsageMonitor(LoginUsageService usage, SessionService sessions, ILogger<LoginUsageMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            var minute = 0;
            do
            {
                await TryAsync("Reading the logins' usage", () => usage.CheckDueAsync(stoppingToken));
                await TryAsync("Looking up earlier usage", async () =>
                {
                    if (await usage.WithoutHistoryAsync(stoppingToken) is { Count: > 0 } logins)
                        await usage.ImportAsync(logins, await sessions.LoggedUsageAsync(DateTime.UtcNow.AddDays(-42), stoppingToken), stoppingToken);
                });
                if (minute++ % (24 * 60) == 0) await TryAsync("Removing old usage", () => usage.PruneAsync(stoppingToken));
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task TryAsync(string what, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "{What} failed", what); }
    }
}
