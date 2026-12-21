using DeveAgentManager.Contracts;

namespace DeveAgentManager.Client.Services;

public sealed partial class ManagerApi
{
    /// <summary>Use <see cref="UsageClient"/>, which shares the answer.</summary>
    internal Task<List<LoginUsageDto>> ListLoginUsageAsync() => GetAsync<List<LoginUsageDto>>("api/usage");
    public Task<UsageHistoryDto> GetUsageHistoryAsync() => GetAsync<UsageHistoryDto>("api/usage/history");
    public Task<LoginUsageDetailDto> GetLoginUsageAsync(Guid accountId) => GetAsync<LoginUsageDetailDto>($"api/usage/{accountId}");
    internal Task DismissLoginUsageAsync(Guid accountId) => SendAsync(HttpMethod.Post, $"api/usage/{accountId}/dismiss");
}
