using DeveAgentManager.Contracts;
using DeveAgentManager.Core;
using DeveAgentManager.Core.Abstractions;
using DeveAgentManager.Core.Configuration;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Events;
using DeveAgentManager.Core.Runners;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DeveAgentManager.Tests;

/// <summary>A Runner's size follows what its provider says it has now, also when it was changed there after creation.</summary>
public sealed class RunnerSizeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASizeChangedOnTheProviderIsKeptAndToldOnce()
    {
        var data = Directory.CreateTempSubdirectory("dam-size-").FullName;
        try
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddDeveAgentManagerCore(new ManagerOptions { DataDirectory = data, AdminPassword = "test-only-password" });
            collection.AddSingleton<IHostApplicationLifetime>(new RunnerRestartTests.Lifetime());
            await using var services = collection.BuildServiceProvider();
            var factory = services.GetRequiredService<IDbContextFactory<ManagerDbContext>>();
            Runner Runner(string name, RunnerState state, int cores, int memory, int disk) => new()
            {
                Id = Guid.NewGuid(), Name = name, ProviderId = "proxmox", OwnerId = User.BootstrapId, MachineId = "30001", Host = "runner.test",
                Username = "runneruser", State = state, Cores = cores, MemoryMb = memory, DiskGb = disk, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            var running = Runner("running", RunnerState.Ready, 4, 8192, 64);
            var stopped = Runner("stopped", RunnerState.Stopped, 4, 8192, 64);
            var existing = Runner("existing", RunnerState.Ready, 0, 0, 0);
            await using (var db = await factory.CreateDbContextAsync(Ct))
            {
                await db.Database.MigrateAsync(Ct);
                db.Runners.AddRange(running, stopped, existing);
                await db.SaveChangesAsync(Ct);
            }

            var runners = services.GetRequiredService<RunnerService>();
            var changed = new List<Guid>();
            services.GetRequiredService<ManagerEvents>().Changed += e =>
            {
                if (e.Kind == ManagerEventKind.RunnerChanged) changed.Add(e.RunnerId!.Value);
            };
            async Task<(int, int, int)> Observe(Runner runner, MachinePowerState power, MachineSize? size)
            {
                await runners.ApplyObservedStatusAsync(runner.Id, new MachineStatus(power, runner.Host, Size: size), Ct);
                await using var db = await factory.CreateDbContextAsync(Ct);
                var saved = await db.Runners.SingleAsync(r => r.Id == runner.Id, Ct);
                Assert.Equal(runner.State, saved.State);
                return (saved.Cores, saved.MemoryMb, saved.DiskGb);
            }

            // The same size, as in nearly every check: nothing happens.
            Assert.Equal((4, 8192, 64), await Observe(running, MachinePowerState.Running, new(4, 8192, 64)));
            Assert.Empty(changed);

            Assert.Equal((16, 20480, 300), await Observe(running, MachinePowerState.Running, new(16, 20480, 300)));
            Assert.Equal((16, 20480, 300), await Observe(running, MachinePowerState.Running, new(16, 20480, 300)));
            Assert.Equal([running.Id], changed);

            // A stopped machine too. A disk the provider doesn't tell stays as it was, as does a size it doesn't tell.
            Assert.Equal((8, 8192, 64), await Observe(stopped, MachinePowerState.Stopped, new(8, 8192, null)));
            Assert.Equal((8, 8192, 64), await Observe(stopped, MachinePowerState.Stopped, null));
            Assert.Equal((0, 0, 0), await Observe(existing, MachinePowerState.Running, null));
            Assert.Equal([running.Id, stopped.Id], changed);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(data, recursive: true);
        }
    }
}
