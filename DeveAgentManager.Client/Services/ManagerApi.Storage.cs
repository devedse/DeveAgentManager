using DeveAgentManager.Contracts;

namespace DeveAgentManager.Client.Services;

public sealed partial class ManagerApi
{
    /// <summary>What is stored on the Manager, and the Runners to ask next (<see cref="GetRunnerStorageAsync"/>).</summary>
    public Task<StorageOverviewDto> GetStorageAsync() => GetAsync<StorageOverviewDto>("api/storage");
    public Task<StoragePlaceDto> GetRunnerStorageAsync(Guid runnerId) => GetAsync<StoragePlaceDto>($"api/storage/runners/{runnerId}");
    public Task<StorageFindingDto> GetStorageFindingAsync() => GetAsync<StorageFindingDto>("api/storage/finding");
    public Task<StorageDeleteResultDto> DeleteStorageAsync(List<string> keys) => SendAsync<StorageDeleteResultDto>(HttpMethod.Post, "api/storage/delete", new StorageDeleteRequest(keys));

    /// <summary>An uploaded image by its item's key ("upload:runner:name").</summary>
    public static string UploadImageUrl(string key, bool small)
    {
        var parts = key.Split(':', 3);
        return $"api/storage/runners/{Guid.ParseExact(parts[1], "N")}/image?name={Uri.EscapeDataString(parts[2])}{(small ? "&small=true" : "")}";
    }
}
