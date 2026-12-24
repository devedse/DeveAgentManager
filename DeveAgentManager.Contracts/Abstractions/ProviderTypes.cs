namespace DeveAgentManager.Core.Abstractions;

public sealed record RunnerProviderCapabilities(
    bool CanStartStop,
    bool CanDestroy,
    bool SupportsTemplates,
    bool SupportsSizing,
    bool RequiresConnectionDetails);

public enum RunnerKind
{
    Headless,
    Desktop,
}

/// <param name="BrowserDesktop">A desktop the Manager sets up and serves in the browser, for machines without a screen.</param>
public sealed record RunnerTemplate(string Id, string DisplayName, RunnerKind Kind, string Description, bool BrowserDesktop = false);

public sealed record ProviderSetting(string Name, string? Value, bool IsSecret = false);

public enum CheckStatus
{
    Ok,
    Warning,
    Failed,
}

public sealed record ProviderCheck(string Name, CheckStatus Status, string Message);

/// <summary>Connection details for providers that register an existing machine instead of creating one.</summary>
public sealed record ConnectionDetails(string Host, int Port, string Username, string? Password);

public enum MachinePowerState
{
    Unknown,
    Running,
    Stopped,
    Missing,
}

/// <summary>What the provider gives a machine now, which may differ from what it was created with.</summary>
/// <param name="DiskGb">Null when the provider doesn't say.</param>
public sealed record MachineSize(int Cores, int MemoryMb, int? DiskGb);

/// <param name="CpuUsage">Percent, 0-100.</param>
/// <param name="Size">Null when the provider doesn't size machines or doesn't say.</param>
public sealed record MachineStatus(
    MachinePowerState PowerState,
    string? Address = null,
    double? CpuUsage = null,
    long? MemoryUsedBytes = null,
    long? MemoryTotalBytes = null,
    TimeSpan? Uptime = null,
    string? Detail = null,
    long? DiskUsedBytes = null,
    long? DiskTotalBytes = null,
    MachineSize? Size = null);
