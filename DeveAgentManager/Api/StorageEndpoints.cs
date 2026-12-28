using DeveAgentManager.Contracts;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Storage;
using DeveAgentManager.Core.Users;

namespace DeveAgentManager.Api;

/// <summary>What fills the disks, and deleting it (docs/storage.md). Lists hold only what is the user's.</summary>
internal static class StorageEndpoints
{
    /// <summary>An upload's name is its own forever, so its picture never changes.</summary>
    private static readonly TimeSpan PictureAge = TimeSpan.FromDays(7);

    public static void MapStorageEndpoints(this RouteGroupBuilder api)
    {
        var storage = api.MapGroup("/storage");
        storage.MapGet("/", (CurrentUser user, StorageService service, CancellationToken ct) => service.OverviewAsync(user, ct)).ForAnyUser();
        storage.MapGet("/finding", (UploadIndex uploads) => uploads.Finding).ForAnyUser();
        // Checks every key: it names a place, not a right.
        storage.MapPost("/delete", (StorageDeleteRequest request, CurrentUser user, StorageService service, CancellationToken ct) =>
            service.DeleteAsync(user, request.Keys ?? [], ct)).ForAnyUser();
        storage.MapGet("/runners/{runnerId:guid}", (Guid runnerId, CurrentUser user, StorageService service, CancellationToken ct) =>
            service.RunnerAsync(user, runnerId, ct)).RequireRunner(RunnerAccess.Use);
        storage.MapGet("/runners/{runnerId:guid}/image", async (Guid runnerId, string? name, bool? small, CurrentUser user, StorageService service, HttpContext context, CancellationToken ct) =>
            await service.ImageAsync(user, runnerId, name ?? "", small == true, ct) is { } image
                ? ManagerApi.Image(context, image.Data, image.ContentType, PictureAge) : Results.NotFound()).RequireRunner(RunnerAccess.Use);
    }
}
