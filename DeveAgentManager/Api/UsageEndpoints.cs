using DeveAgentManager.Core.Accounts;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Users;

namespace DeveAgentManager.Api;

/// <summary>How much of the subscription logins is left (docs/login-usage.md).</summary>
internal static class UsageEndpoints
{
    public static void MapUsageEndpoints(this RouteGroupBuilder api)
    {
        var usage = api.MapGroup("/usage");
        usage.MapGet("/", (CurrentUser user, LoginUsageService service, CancellationToken ct) => service.ListAsync(user, ct)).ForAnyUser();
        usage.MapGet("/history", (CurrentUser user, LoginUsageService service, CancellationToken ct) => service.HistoryAsync(user, ct)).ForAnyUser();
        usage.MapGet("/{accountId:guid}", (Guid accountId, CurrentUser user, LoginUsageService service, CancellationToken ct) =>
            service.DetailAsync(user, accountId, ct)).RequireAccount(AccountAccess.Use);
        usage.MapPost("/{accountId:guid}/dismiss", async (Guid accountId, CurrentUser user, LoginUsageService service, CancellationToken ct) =>
        {
            await service.DismissAsync(user, accountId, ct);
            return Results.NoContent();
        }).RequireAccount(AccountAccess.Use);
    }
}
