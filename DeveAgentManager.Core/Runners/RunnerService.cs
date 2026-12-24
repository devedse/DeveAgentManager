using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using DeveAgentManager.Core.Abstractions;
using DeveAgentManager.Core.Agents;
using DeveAgentManager.Core.Configuration;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Events;
using DeveAgentManager.Core.Security;
using DeveAgentManager.Core.Sessions;
using DeveAgentManager.Core.Ssh;
using DeveAgentManager.Core.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DeveAgentManager.Core.Runners;

/// <summary>
/// Creates and manages Runners. Long operations (create, start, setup, delete) run in the background, one at a time
/// per Runner, and report progress in the Runner's setup log.
/// </summary>
public sealed partial class RunnerService(
    IDbContextFactory<ManagerDbContext> dbFactory,
    IEnumerable<IRunnerProvider> providers,
    RunnerSetupService setup,
    RunnerUsers users,
    AgentService agents,
    SessionService sessions,
    RunnerShell shell,
    RunnerLogStore logs,
    ManagerEvents events,
    ManagerOptions options,
    ManagerSshKey sshKey,
    SecretProtector protector,
    AuditLog audit,
    IHostApplicationLifetime lifetime,
    ILogger<RunnerService> logger,
    RunnerUpdateCache updateCache,
    RunnerGpu gpu)
{
    private static readonly TimeSpan SshTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How many operations a Runner's activity list keeps.</summary>
    private const int ActivityKept = 100;

    private readonly ConcurrentDictionary<Guid, Operation> _operations = new();
    private readonly Dictionary<string, IRunnerProvider> _providers = providers.ToDictionary(p => p.Id);

    public IReadOnlyCollection<IRunnerProvider> Providers => _providers.Values;

    public IRunnerProvider? FindProvider(string providerId) => _providers.GetValueOrDefault(providerId);

    /// <summary>The operation currently running for a Runner, e.g. "Creating", or null.</summary>
    public string? CurrentOperation(Guid runnerId) => _operations.GetValueOrDefault(runnerId)?.Name;

    /// <summary>Cancels the running operation (for example a setup that hangs). The Runner ends up in the Error state.</summary>
    public bool Cancel(Guid runnerId)
    {
        if (!_operations.TryGetValue(runnerId, out var operation) || operation.Name == "Deleting")
        {
            return false;
        }

        logs.For(runnerId).Warning($"Cancelling: {operation.Name.ToLowerInvariant()}...");
        operation.Cancellation.Cancel();
        return true;
    }

    /// <summary>Every Runner, for the Manager's own work (monitors). Lists for users come from <see cref="ListVisibleAsync"/>.</summary>
    public async Task<List<Runner>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Runners.AsNoTracking().Include(r => r.Agents).OrderBy(r => r.Name).ToListAsync(cancellationToken);
    }

    /// <summary>The Runners a user can see, with what deciding their access needs (owner, members, agents' shares).</summary>
    public async Task<List<Runner>> ListVisibleAsync(CurrentUser user, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var runners = await WithAccess(AccessControl.VisibleRunners(db, user)).OrderBy(r => r.Name).ToListAsync(cancellationToken);
        await agents.LoadDisplayAsync(db, runners.SelectMany(r => r.Agents), cancellationToken);
        return runners;
    }

    public async Task<Runner?> GetAsync(Guid runnerId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var runner = await WithAccess(db.Runners).FirstOrDefaultAsync(r => r.Id == runnerId, cancellationToken);
        if (runner is not null) await agents.LoadDisplayAsync(db, runner.Agents, cancellationToken);
        return runner;
    }

    private static IQueryable<Runner> WithAccess(IQueryable<Runner> runners) => runners.AsNoTracking().AsSplitQuery()
        .Include(r => r.Owner).Include(r => r.Members).ThenInclude(m => m.User)
        .Include(r => r.Agents).ThenInclude(a => a.Project)
        .Include(r => r.Agents).ThenInclude(a => a.Shares)
        .Include(r => r.Agents).ThenInclude(a => a.Owner)
        .Include(r => r.Agents).ThenInclude(a => a.Account).ThenInclude(a => a!.CreatedBy);

    /// <summary>The operations that ran on a Runner, newest first.</summary>
    public async Task<List<RunnerActivity>> ListActivityAsync(Guid runnerId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.RunnerActivities.AsNoTracking().Where(a => a.RunnerId == runnerId).OrderByDescending(a => a.StartedAt).ThenByDescending(a => a.Id)
            .Take(ActivityKept).ToListAsync(cancellationToken);
    }

    /// <summary>Creates a Runner owned by <paramref name="actor"/> (who needs the Runner creator role).</summary>
    public async Task<Runner> CreateAsync(CurrentUser actor, CreateRunnerRequest request, CancellationToken cancellationToken = default)
    {
        var name = request.Name.Trim().ToLowerInvariant();
        if (!RunnerName().IsMatch(name))
        {
            throw new ArgumentException("Use lowercase letters, digits and dashes (it becomes the hostname), for example 'runner-01'.");
        }

        var provider = FindProvider(request.ProviderId) ?? throw new ArgumentException($"Unknown provider '{request.ProviderId}'.");
        if (!provider.IsConfigured)
        {
            throw new InvalidOperationException($"{provider.DisplayName} is not configured. Check Settings.");
        }

        if (provider.Capabilities.RequiresConnectionDetails && string.IsNullOrWhiteSpace(request.Connection?.Host))
        {
            throw new ArgumentException("Enter the host of the machine.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (await db.Runners.AnyAsync(r => r.Name == name, cancellationToken))
        {
            throw new ArgumentException($"A Runner named '{name}' already exists.");
        }

        var template = provider.GetTemplates().FirstOrDefault(t => t.Id == request.TemplateId);
        var now = DateTime.UtcNow;
        var runner = new Runner
        {
            Id = Guid.NewGuid(),
            OwnerId = actor.Id,
            Name = name,
            ProviderId = provider.Id,
            TemplateId = template?.Id,
            Kind = template?.Kind ?? RunnerKind.Headless,
            BrowserDesktop = template is { Kind: RunnerKind.Desktop, BrowserDesktop: true },
            State = RunnerState.Creating,
            StateMessage = "Queued",
            // Existing machines have whatever size they have.
            Cores = provider.Capabilities.SupportsSizing ? request.Cores : 0,
            MemoryMb = provider.Capabilities.SupportsSizing ? request.MemoryMb : 0,
            DiskGb = provider.Capabilities.SupportsSizing ? request.DiskGb : 0,
            Harnesses = string.Join(',', request.Harnesses),
            Tools = string.Join(',', (request.Tools ?? []).Select(t => setup.GetTool(t).Id).Distinct()),
            CreatedAt = now,
            UpdatedAt = now,
        };

        // A VM gets a password of its own (see RunnerPasswords); an existing machine keeps the one it was added with.
        var password = request.Connection?.Password ?? RunnerPasswords.Generate();
        if (request.Connection is { } connection)
        {
            runner.Host = connection.Host.Trim();
            runner.SshPort = connection.Port;
            runner.Username = connection.Username.Trim();
        }
        else
        {
            runner.Username = options.RunnerUsername;
        }

        runner.ProtectedPassword = protector.Protect(password);
        runner.PasswordChangedAt = now;

        db.Runners.Add(runner);
        await db.SaveChangesAsync(cancellationToken);
        events.RunnerChanged(runner.Id);
        await audit.RecordAsync(actor, AuditActions.RunnerCreated, $"Runner {runner.Name}", $"{provider.DisplayName}{(template is null ? "" : $", {template.DisplayName}")}", cancellationToken);

        _ = StartOperation(runner.Id, "Creating", async (op, cancellation) =>
        {
            op.Log.Step($"Creating Runner '{runner.Name}' with {provider.DisplayName}");
            var request2 = new MachineCreateRequest(
                runner.Name,
                runner.TemplateId,
                runner.Cores,
                runner.MemoryMb,
                runner.DiskGb,
                new RunnerAccount(options.RunnerUsername, password, sshKey.PublicKey),
                request.Connection);

            await op.SetStateAsync(RunnerState.Creating, "Creating the machine");
            var handle = await provider.CreateMachineAsync(request2, async allocated =>
            {
                op.Runner.MachineId = allocated.MachineId;
                op.Runner.ProviderData = allocated.ProviderData;
                await op.SaveAsync();
            }, op.Log, cancellation);

            op.Runner.MachineId = handle.MachineId;
            op.Runner.ProviderData = handle.ProviderData;
            await op.SaveAsync();
            await BringOnlineAsync(op, provider, runSetup: true, cancellation, updateSystem: CreatedByManager(provider));
        });

        return runner;
    }

    /// <summary>
    /// A machine the Manager made (a VM or container from a template, often months older than its packages): its first
    /// setup updates the system packages too. An existing machine's packages are its owner's; Update all updates them.
    /// </summary>
    private static bool CreatedByManager(IRunnerProvider provider) => !provider.Capabilities.RequiresConnectionDetails;

    public void Start(Guid runnerId) => StartOperation(runnerId, "Starting", async (op, cancellation) =>
    {
        var provider = GetProvider(op.Runner);
        await BringOnlineAsync(op, provider, runSetup: op.Runner.SetupVersion is null, cancellation, updateSystem: CreatedByManager(provider));
    });

    /// <summary>Update all: the system packages, then the whole setup again.</summary>
    public void RerunSetup(Guid runnerId) => StartOperation(runnerId, "Setting up", async (op, cancellation) =>
    {
        var provider = GetProvider(op.Runner);
        await BringOnlineAsync(op, provider, runSetup: true, cancellation, updateSystem: true);
    }, waitForUpdateCheck: true);

    /// <summary>
    /// Updates the system packages (apt-get dist-upgrade) without the rest of the setup. The Runner stays usable and
    /// running agents keep running. Returns the error, or null when it worked.
    /// </summary>
    public Task<string?> UpdateSystemPackages(Guid runnerId) =>
        StartOperation(runnerId, "Updating system packages", async (op, cancellation) =>
        {
            RequireReady(op.Runner);
            await setup.UpdateSystemPackagesAsync(op.Runner, op.Log, cancellation);
            op.Log.Success("System packages updated");
        }, markFailed: false, waitForUpdateCheck: true);

    /// <summary>
    /// Updates one harness without the rest of the setup: installs its latest version, updates its packages, then applies
    /// its configuration from the Setup Profile (packages added and removed, model, settings). The Runner stays usable;
    /// running agents keep the old version until they are restarted. Returns the error, or null when it worked.
    /// </summary>
    public Task<string?> UpdateHarness(Guid runnerId, string harnessId) =>
        StartOperation(runnerId, $"Updating {setup.GetHarness(harnessId).DisplayName}", async (op, cancellation) =>
        {
            RequireReady(op.Runner);
            await setup.UpdateHarnessAsync(op.Runner, harnessId, op.Log, cancellation);
            await op.SaveAsync();
        }, markFailed: false, waitForUpdateCheck: true);

    /// <summary>Installs a harness on a Runner that was set up without it (e.g. Claude Code on a Runner made for pi).</summary>
    public Task<string?> InstallHarness(Guid runnerId, string harnessId) =>
        StartOperation(runnerId, $"Installing {setup.GetHarness(harnessId).DisplayName}", async (op, cancellation) =>
        {
            RequireReady(op.Runner);
            if (!op.Runner.HarnessIds.Contains(harnessId))
            {
                op.Runner.Harnesses = string.Join(',', op.Runner.HarnessIds.Append(harnessId));
                await op.SaveAsync();
            }

            await setup.UpdateHarnessAsync(op.Runner, harnessId, op.Log, cancellation);
            await op.SaveAsync();
        }, markFailed: false, waitForUpdateCheck: true);

    /// <summary>Installs a tool (e.g. VS Code) on a Runner, or its latest version when it has it. Returns the error, or null.</summary>
    public Task<string?> InstallTool(Guid runnerId, string toolId, bool update = false)
    {
        var tool = setup.GetTool(toolId);
        return StartOperation(runnerId, $"{(update ? "Updating" : "Installing")} {tool.DisplayName}", async (op, cancellation) =>
        {
            RequireReady(op.Runner);
            if (!op.Runner.ToolIds.Contains(tool.Id))
            {
                op.Runner.Tools = string.Join(',', op.Runner.ToolIds.Append(tool.Id));
                await op.SaveAsync();
            }

            await setup.UpdateToolAsync(op.Runner, tool.Id, op.Log, cancellation);
            await op.SaveAsync();
        }, markFailed: false, waitForUpdateCheck: true);
    }

    /// <summary>Installs the drivers for a GPU the host passes into the Runner (<see cref="RunnerGpu"/>). Returns the error, or null.</summary>
    public Task<string?> SetUpGpu(Guid runnerId) =>
        StartOperation(runnerId, "Setting up the GPU", async (op, cancellation) =>
        {
            RequireReady(op.Runner);
            await gpu.InstallAsync(op.Runner, op.Log, cancellation);
        }, markFailed: false);

    /// <summary>
    /// Adds a desktop in the browser to a headless Runner (XFCE on KasmVNC; containers have no screen). Running agents
    /// get its environment when they restart. Returns the error, or null.
    /// </summary>
    public Task<string?> AddDesktop(Guid runnerId) =>
        StartOperation(runnerId, "Adding a desktop", async (op, cancellation) =>
        {
            RequireReady(op.Runner);
            if (op.Runner.Kind == RunnerKind.Desktop)
            {
                throw new InvalidOperationException($"'{op.Runner.Name}' already has a desktop.");
            }

            op.Log.Step("Adding a desktop in the browser: XFCE on KasmVNC");
            await setup.AddBrowserDesktopAsync(op.Runner, op.Log, cancellation);
            op.Runner.Kind = RunnerKind.Desktop;
            op.Runner.BrowserDesktop = true;
            await op.SaveAsync();
            op.Log.Success("Desktop ready: Open desktop on the Runner page. Restart running agents so the apps they start appear on it.");
        }, markFailed: false);

    /// <summary>Applies a harness's configuration from the Setup Profile (after it changed). Returns the error, or null.</summary>
    public Task<string?> ApplyHarnessConfig(Guid runnerId, string harnessId) =>
        StartOperation(runnerId, $"Configuring {setup.GetHarness(harnessId).DisplayName}", async (op, cancellation) =>
        {
            RequireReady(op.Runner);
            await setup.ApplyHarnessConfigAsync(op.Runner, harnessId, op.Log, cancellation);
            op.Log.Success($"{setup.GetHarness(harnessId).DisplayName} configured");
        }, markFailed: false);

    private static void RequireReady(Runner runner)
    {
        if (runner.State != RunnerState.Ready)
        {
            throw new InvalidOperationException($"Runner '{runner.Name}' is not ready ({runner.State}).");
        }
    }

    public void Stop(Guid runnerId) => StartOperation(runnerId, "Stopping", async (op, cancellation) =>
    {
        await ShutDownAsync(op, "stopped", cancellation);
        await op.SetStateAsync(RunnerState.Stopped, null);
        op.Log.Success("Runner stopped");
    });

    /// <summary>Shuts the machine down and starts it again, as Stop and then Start: running agents stop.</summary>
    public Task<string?> Restart(Guid runnerId) => StartOperation(runnerId, "Restarting", async (op, cancellation) =>
    {
        await ShutDownAsync(op, "restarted", cancellation);
        op.Log.Info("Runner stopped; starting it again");
        await BringOnlineAsync(op, GetProvider(op.Runner), runSetup: op.Runner.SetupVersion is null, cancellation, updateSystem: CreatedByManager(GetProvider(op.Runner)));
    });

    // The conversations are saved first: the shutdown ends every harness on the machine.
    private async Task ShutDownAsync(RunnerOperation op, string what, CancellationToken cancellation)
    {
        var provider = GetProvider(op.Runner);
        if (!provider.Capabilities.CanStartStop)
        {
            throw new InvalidOperationException($"{provider.DisplayName} Runners can't be {what} from the Manager.");
        }

        if (op.Runner.State == RunnerState.Ready)
        {
            await sessions.TrySyncRunnerAsync(op.Runner, cancellation, finalOperation: what == "stopped" ? "stopping the Runner" : "restarting the Runner");
        }

        await op.SetStateAsync(RunnerState.Stopping, "Shutting down");
        shell.Invalidate(op.Runner.Id);
        await provider.StopMachineAsync(op.Runner.ToMachine(), op.Log, cancellation);
        await agents.MarkAllStoppedAsync(op.Runner.Id, cancellation);
    }

    /// <summary>Removes the Runner. With <paramref name="destroyMachine"/> the machine itself is deleted too (Proxmox VM).</summary>
    public void Delete(CurrentUser actor, Guid runnerId, bool destroyMachine) => StartOperation(runnerId, "Deleting", async (op, cancellation) =>
    {
        var provider = FindProvider(op.Runner.ProviderId);
        if (op.Runner.State == RunnerState.Ready)
        {
            // The conversations outlive the Runner: take the latest copy first.
            op.Log.Info("Saving the agents' conversations");
            await sessions.TrySyncRunnerAsync(op.Runner, cancellation, finalOperation: "removing the Runner");
        }

        await op.SetStateAsync(RunnerState.Deleting, "Deleting");

        if (destroyMachine && provider is { Capabilities.CanDestroy: true } && op.Runner.MachineId is not null)
        {
            await provider.DestroyMachineAsync(op.Runner.ToMachine(), op.Log, cancellation);
        }
        else if (op.Runner.Host is not null && op.Runner.Agents.Count > 0)
        {
            // An existing machine keeps running: stop the agents we started on it.
            try
            {
                await agents.StopAllOnRunnerAsync(op.Runner, cancellation);
            }
            catch (Exception ex)
            {
                op.Log.Warning($"Could not stop the agents on the machine: {ex.Message}");
            }
        }

        foreach (var agent in op.Runner.Agents) await sessions.PreserveArtifactsAsync(agent.Id, cancellation);
        shell.Invalidate(op.Runner.Id);
        await op.RemoveAsync();
        logs.Delete(op.Runner.Id);
        events.Publish(new ManagerEvent(ManagerEventKind.RunnerRemoved, op.Runner.Id));
        await audit.RecordAsync(actor, AuditActions.RunnerDeleted, $"Runner {op.Runner.Name}", destroyMachine ? "With its machine" : "The machine was kept", CancellationToken.None);
    }, deleting: true, replaceRunning: true);

    /// <summary>
    /// Reads the installed versions again (they are otherwise read after a setup, install or update, and harnesses like
    /// Claude Code update themselves). Skipped while an operation runs: it reads them itself.
    /// </summary>
    public async Task RefreshVersionsAsync(Guid runnerId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var runner = await db.Runners.FirstOrDefaultAsync(r => r.Id == runnerId, cancellationToken) ?? throw new KeyNotFoundException("Runner not found.");
        RequireReady(runner);
        if (CurrentOperation(runnerId) is not null)
        {
            return;
        }

        var versions = await setup.ReadVersionsAsync(runner, cancellationToken);
        if (versions != runner.InstalledVersions)
        {
            runner.InstalledVersions = versions;
            runner.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            events.RunnerChanged(runnerId);
        }
    }

    public async Task ForgetHostKeyAsync(Guid runnerId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Runners.Where(r => r.Id == runnerId).ExecuteUpdateAsync(s => s.SetProperty(r => r.HostKeyFingerprint, (string?)null), cancellationToken);
        shell.Invalidate(runnerId);
        logs.For(runnerId).Warning("SSH host key forgotten; the next connection trusts the key it sees.");
        events.RunnerChanged(runnerId);
    }

    /// <summary>After a Manager restart, operations that were running are gone: mark those Runners so the user can retry.</summary>
    public async Task RecoverInterruptedAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var transient = new[] { RunnerState.Creating, RunnerState.Starting, RunnerState.WaitingForNetwork, RunnerState.SettingUp, RunnerState.Stopping, RunnerState.Deleting };
        var interrupted = await db.Runners.Where(r => transient.Contains(r.State)).ToListAsync(cancellationToken);
        foreach (var runner in interrupted)
        {
            runner.StateMessage = $"Interrupted ({Regex.Replace(runner.State.ToString(), "(?<!^)([A-Z])", " $1").ToLowerInvariant()}) because the Manager restarted. Use Re-run setup or Delete.";
            runner.State = RunnerState.Error;
            runner.UpdatedAt = DateTime.UtcNow;
            logs.For(runner.Id).Warning(runner.StateMessage);
        }

        await db.SaveChangesAsync(cancellationToken);
        await db.RunnerActivities.Where(a => a.FinishedAt == null).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.FinishedAt, DateTime.UtcNow)
            .SetProperty(a => a.Outcome, RunnerActivityOutcome.Interrupted)
            .SetProperty(a => a.Error, "The Manager restarted while this ran."), cancellationToken);
    }

    /// <summary>Called by the monitor when a Runner's power state changed outside the Manager (e.g. in the Proxmox UI).</summary>
    public async Task ApplyObservedStatusAsync(Guid runnerId, MachineStatus status, CancellationToken cancellationToken)
    {
        if (CurrentOperation(runnerId) is not null)
        {
            return;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var runner = await db.Runners.FirstOrDefaultAsync(r => r.Id == runnerId, cancellationToken);
        if (runner is null)
        {
            return;
        }

        var resized = ApplySize(runner, status.Size);
        switch (status.PowerState)
        {
            case MachinePowerState.Stopped when runner.State == RunnerState.Ready:
                runner.State = RunnerState.Stopped;
                runner.StateMessage = "The machine was stopped outside the Manager.";
                shell.Invalidate(runner.Id);
                await agents.MarkAllStoppedAsync(runner.Id, cancellationToken);
                break;
            case MachinePowerState.Missing when runner.State is RunnerState.Ready or RunnerState.Stopped:
                runner.State = RunnerState.Error;
                runner.StateMessage = "The machine no longer exists on the provider.";
                break;
            case MachinePowerState.Running when runner.State == RunnerState.Stopped:
                Start(runner.Id);
                return;
            case MachinePowerState.Running when runner.State == RunnerState.Ready && status.Address is not null && status.Address != runner.Host:
                logs.For(runner.Id).Info($"Address changed from {runner.Host} to {status.Address}");
                runner.Host = status.Address;
                shell.Invalidate(runner.Id);
                break;
            default:
                if (!resized) return;
                break;
        }

        runner.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        events.RunnerChanged(runner.Id);
    }

    /// <summary>The size the machine has now, when it was changed on the provider after the Runner was created.</summary>
    private bool ApplySize(Runner runner, MachineSize? size)
    {
        if (size is null) return false;
        var disk = size.DiskGb ?? runner.DiskGb;
        if ((runner.Cores, runner.MemoryMb, runner.DiskGb) == (size.Cores, size.MemoryMb, disk)) return false;
        logs.For(runner.Id).Info($"Size changed from {Text()} to {Text(size.Cores, size.MemoryMb, disk)}");
        (runner.Cores, runner.MemoryMb, runner.DiskGb) = (size.Cores, size.MemoryMb, disk);
        return true;

        string Text(int? cores = null, int? memory = null, int? diskGb = null) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{cores ?? runner.Cores} CPU, {(memory ?? runner.MemoryMb) / 1024.0:0.#} GB memory and {diskGb ?? runner.DiskGb} GB disk");
    }

    private async Task BringOnlineAsync(RunnerOperation op, IRunnerProvider provider, bool runSetup, CancellationToken cancellationToken, bool updateSystem = false)
    {
        var machine = op.Runner.ToMachine();
        if (provider.Capabilities.CanStartStop)
        {
            await op.SetStateAsync(RunnerState.Starting, "Starting the machine");
            await provider.StartMachineAsync(machine, op.Log, cancellationToken);
        }

        await op.SetStateAsync(RunnerState.WaitingForNetwork, "Waiting for an IP address");
        var address = await provider.WaitForAddressAsync(machine, op.Log, cancellationToken);
        if (address != op.Runner.Host)
        {
            shell.Invalidate(op.Runner.Id);
        }

        op.Runner.Host = address;
        await op.SaveAsync();

        // A container has no cloud-init: until the first setup succeeded, make sure the Runner Account exists.
        if (runSetup && provider.AccountBootstrapUser(machine) is { } bootstrapUser)
        {
            await op.SetStateAsync(RunnerState.WaitingForNetwork, "Creating the Runner Account");
            await setup.CreateRunnerAccountAsync(op.Runner, bootstrapUser, op.Log, SshTimeout, cancellationToken);
        }

        await op.SetStateAsync(RunnerState.WaitingForNetwork, "Waiting for SSH");
        await setup.WaitForSshAsync(op.Runner, op.Log, SshTimeout, cancellationToken);

        if (runSetup)
        {
            await op.SetStateAsync(RunnerState.SettingUp, "Installing tools and harnesses");
            await setup.RunAsync(op.Runner, op.Log, cancellationToken, updateSystem);
            await op.SaveAsync();
        }

        else
        {
            // Setup does this itself; a start brings in access changes made while the Runner was off.
            op.Log.Step("Updating the people with access");
            await users.SyncAsync(op.Runner, cancellationToken);
        }

        await op.SetStateAsync(RunnerState.Ready, null);
        op.Log.Success($"Runner is ready at {op.Runner.Host}");
        await agents.RefreshRunnerAsync(op.Runner, cancellationToken);
    }

    private IRunnerProvider GetProvider(Runner runner) =>
        FindProvider(runner.ProviderId) ?? throw new InvalidOperationException($"The provider '{runner.ProviderId}' of this Runner is not available.");

    /// <param name="replaceRunning">Cancel the operation that is running (if any) and run this one after it stopped. Used by Delete.</param>
    /// <param name="markFailed">Put the Runner in the Error state when the operation fails. Off for operations that leave it usable.</param>
    /// <returns>Completes when the operation is done: its error message, or null when it worked.</returns>
    private Task<string?> StartOperation(Guid runnerId, string name, Func<RunnerOperation, CancellationToken, Task> work, bool deleting = false, bool replaceRunning = false,
        bool markFailed = true, bool waitForUpdateCheck = false)
    {
        var operation = new Operation(name, CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping));
        Operation? previous = null;
        if (replaceRunning)
        {
            _operations.AddOrUpdate(runnerId, operation, (_, running) =>
            {
                previous = running;
                return operation;
            });
            previous?.Cancellation.Cancel();
        }
        else if (!_operations.TryAdd(runnerId, operation))
        {
            operation.Cancellation.Dispose();
            throw new InvalidOperationException($"The Runner is busy ({CurrentOperation(runnerId)?.ToLowerInvariant()}). Wait for it to finish.");
        }

        events.RunnerChanged(runnerId);
        var cancellation = operation.Cancellation.Token;
        operation.Completion = Task.Run(async () =>
        {
            var log = logs.For(runnerId);
            // A Runner that is being deleted takes its activity list with it.
            var activity = deleting ? null : await StartActivityAsync(runnerId, name);
            var outcome = RunnerActivityOutcome.Succeeded;
            var ownsMaintenance = false;
            try
            {
                if (previous?.Completion is { } running)
                {
                    await running;
                }

                await using var db = await dbFactory.CreateDbContextAsync(cancellation);
                var runner = await db.Runners.Include(r => r.Agents).FirstOrDefaultAsync(r => r.Id == runnerId, cancellation)
                    ?? throw new InvalidOperationException("The Runner no longer exists.");
                await AgentMoveCoordination.Gate.WaitAsync(cancellation);
                try
                {
                    await agents.EnsureRunnerNotMovingAsync(runnerId, cancellation, deleting);
                    AgentMoveCoordination.OperatingRunners.Add(runnerId);
                    ownsMaintenance = true;
                }
                finally { AgentMoveCoordination.Gate.Release(); }
                if (waitForUpdateCheck)
                {
                    // apt-get update owns the package-list lock. Let a check finish before installing anything.
                    var check = updateCache.WaitForCheckAsync(runnerId, cancellation);
                    if (!check.IsCompleted) log.Step("Waiting for the update check to finish");
                    await check;
                }
                await work(new RunnerOperation(db, runner, log, events), cancellation);
            }
            catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                log.Warning("Interrupted because the Manager is shutting down.");
                operation.Error = "Interrupted because the Manager is shutting down.";
                outcome = RunnerActivityOutcome.Interrupted;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                log.Warning($"{name} was cancelled.");
                operation.Error = $"{name} was cancelled.";
                outcome = RunnerActivityOutcome.Cancelled;
                if (markFailed)
                {
                    await MarkFailedAsync(runnerId, operation.Error);
                }
            }
            catch (AgentMoveBusyException ex)
            {
                log.Warning(ex.Message);
                operation.Error = ex.Message;
                outcome = RunnerActivityOutcome.Failed;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Operation} failed for runner {RunnerId}", name, runnerId);
                log.Error(ex.Message);
                operation.Error = ex.Message;
                outcome = RunnerActivityOutcome.Failed;
                if (markFailed)
                {
                    await MarkFailedAsync(runnerId, deleting ? $"Delete failed: {ex.Message}" : ex.Message);
                }
            }
            finally
            {
                if (ownsMaintenance)
                {
                    await AgentMoveCoordination.Gate.WaitAsync(CancellationToken.None);
                    try { AgentMoveCoordination.OperatingRunners.Remove(runnerId); }
                    finally { AgentMoveCoordination.Gate.Release(); }
                }
                if (activity is not null)
                {
                    await FinishActivityAsync(activity.Value, outcome, operation.Error);
                }

                // Only remove our own entry: a Delete may already have replaced it.
                _operations.TryRemove(new KeyValuePair<Guid, Operation>(runnerId, operation));
                operation.Cancellation.Dispose();
                updateCache.Request(runnerId);
                events.RunnerChanged(runnerId);
            }
        }, CancellationToken.None);
        return operation.Completion.ContinueWith(_ => operation.Error, TaskScheduler.Default);
    }

    /// <summary>Records that an operation started; null when that failed (the operation runs anyway).</summary>
    private async Task<long?> StartActivityAsync(Guid runnerId, string name)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var activity = new RunnerActivity { RunnerId = runnerId, Name = name, StartedAt = DateTime.UtcNow };
            db.RunnerActivities.Add(activity);
            await db.SaveChangesAsync();
            var old = await db.RunnerActivities.Where(a => a.RunnerId == runnerId).OrderByDescending(a => a.StartedAt).ThenByDescending(a => a.Id)
                .Skip(ActivityKept).Select(a => a.Id).ToListAsync();
            if (old.Count > 0)
            {
                await db.RunnerActivities.Where(a => old.Contains(a.Id)).ExecuteDeleteAsync();
            }

            return activity.Id;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record {Operation} for runner {RunnerId}", name, runnerId);
            return null;
        }
    }

    private async Task FinishActivityAsync(long activityId, RunnerActivityOutcome outcome, string? error)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            await db.RunnerActivities.Where(a => a.Id == activityId).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.FinishedAt, DateTime.UtcNow)
                .SetProperty(a => a.Outcome, outcome)
                .SetProperty(a => a.Error, outcome == RunnerActivityOutcome.Succeeded ? null : error));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record the end of activity {ActivityId}", activityId);
        }
    }

    private async Task MarkFailedAsync(Guid runnerId, string message)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            await db.Runners.Where(r => r.Id == runnerId).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, RunnerState.Error)
                .SetProperty(r => r.StateMessage, message)
                .SetProperty(r => r.UpdatedAt, DateTime.UtcNow));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not mark runner {RunnerId} as failed", runnerId);
        }
    }

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex RunnerName();

    private sealed class Operation(string name, CancellationTokenSource cancellation)
    {
        public string Name { get; } = name;

        public CancellationTokenSource Cancellation { get; } = cancellation;

        public Task? Completion { get; set; }

        public string? Error { get; set; }
    }

    private sealed class RunnerOperation(ManagerDbContext db, Runner runner, IRunnerLog log, ManagerEvents events)
    {
        public Runner Runner { get; } = runner;

        public IRunnerLog Log { get; } = log;

        public async Task SetStateAsync(RunnerState state, string? message)
        {
            Runner.State = state;
            Runner.StateMessage = message;
            await SaveAsync();
        }

        public async Task SaveAsync()
        {
            Runner.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            events.RunnerChanged(Runner.Id);
        }

        public async Task RemoveAsync()
        {
            db.Runners.Remove(Runner);
            await db.SaveChangesAsync();
        }
    }
}
