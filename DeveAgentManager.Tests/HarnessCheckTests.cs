using DeveAgentManager.Core;
using DeveAgentManager.Core.Abstractions;
using DeveAgentManager.Core.Agents;
using DeveAgentManager.Core.Configuration;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Ssh;
using DeveAgentManager.Core.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DeveAgentManager.Tests;

/// <summary>
/// Every start first checks that the agent's harness runs (HarnessCheck, docs/harness-check.md). Over SSH, with a real
/// (isolated) tmux: an agent whose harness program is gone stops with 127 and says which harness is missing, the Portal
/// offers to reinstall it, and once the program runs again the agent starts.
/// </summary>
public sealed class HarnessCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = 120_000)]
    public async Task AStartWithoutItsHarnessSaysSo_AndStartsOnceItRunsAgain()
    {
        Assert.SkipWhen(!(OperatingSystem.IsLinux() && File.Exists("/usr/sbin/sshd") && File.Exists("/usr/bin/tmux")), "Requires isolated OpenSSH and tmux.");
        await using var ssh = await RunnerShellIntegrationTests.Fixture.StartAsync();
        var home = ssh.Root + "/home";
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<IHarness>(new Harness());
        collection.AddDeveAgentManagerCore(new ManagerOptions { DataDirectory = ssh.Root + "/manager", AdminPassword = "test-only-password" });
        collection.AddSingleton(ssh.Shell);
        await using var services = collection.BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<ManagerDbContext>>();
        var agents = services.GetRequiredService<AgentService>();
        var id = Guid.NewGuid();
        var agent = new Agent { Id = id, RunnerId = ssh.Runner.Id, OwnerId = User.BootstrapId, Name = "check-test",
            TmuxSession = "dam-check-test-" + id.ToString("N"), HarnessId = "test", HarnessSessionId = id.ToString(),
            WorkingDirectory = home + "/work/check", State = AgentState.Stopped,
            Project = new Project { Id = id, RunnerId = ssh.Runner.Id, OwnerId = User.BootstrapId, Name = "check-test", RootDirectory = home + "/work/check" } };
        await using (var db = await factory.CreateDbContextAsync(Ct))
        {
            await db.Database.MigrateAsync(Ct);
            ssh.Runner.OwnerId = User.BootstrapId;
            ssh.Runner.State = RunnerState.Ready;
            ssh.Runner.Harnesses = "test";
            db.Runners.Add(ssh.Runner);
            db.Agents.Add(agent);
            await db.SaveChangesAsync(Ct);
        }

        Directory.CreateDirectory(agent.WorkingDirectory);
        Directory.CreateDirectory(home + "/.deveagentmanager");
        Directory.CreateDirectory(home + "/bin");
        await File.WriteAllTextAsync(home + "/.deveagentmanager/env.sh", "# test-only environment\nexport PATH=\"$HOME/bin:$PATH\"\n", Ct);
        try
        {
            // The program is gone (an update cut off halfway): the start stops at the check and says which harness.
            await agents.StartAsync(id, cancellationToken: Ct);
            var stopped = await UntilAsync(async () =>
            {
                await agents.RefreshRunnerAsync(ssh.Runner, Ct);
                return await SavedAsync(factory, id) is { State: AgentState.Exited } saved ? saved : null;
            });
            Assert.Equal(HarnessCheck.ExitCode, stopped.ExitCode);
            Assert.Equal("Test Harness isn't installed on this Runner, or its install is broken.", stopped.StateMessage);
            Assert.True(HarnessCheck.Failed(stopped.State, stopped.ExitCode), "the Portal offers to reinstall it");
            Assert.False(await agents.HarnessRunsAsync(stopped, Ct));

            // Reinstalled (here: the program is back): the check passes, and the agent starts.
            await File.WriteAllTextAsync(home + "/bin/dam-test-harness", "#!/bin/sh\n[ \"$1\" = --version ] && exit 0\nexec sleep 600\n", Ct);
            File.SetUnixFileMode(home + "/bin/dam-test-harness", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.True(await agents.HarnessRunsAsync(stopped, Ct));
            await agents.StartAsync(id, cancellationToken: Ct);
            var running = await UntilAsync(async () =>
            {
                await agents.RefreshRunnerAsync(ssh.Runner, Ct);
                return await SavedAsync(factory, id) is { State: AgentState.Running } saved ? saved : null;
            });
            Assert.Null(running.StateMessage);
            Assert.False(HarnessCheck.Failed(running.State, running.ExitCode));
        }
        finally
        {
            await ssh.Shell.RunAsync(ssh.Runner, "tmux kill-session -t " + ShellQuote.Quote("=" + agent.TmuxSession) + " 2>/dev/null || true",
                cancellationToken: CancellationToken.None);
        }
    }

    /// <summary>The check's pane mark counts as its exit code: some tmux versions leave a dead pane's status empty.</summary>
    [Fact]
    public void AMarkedPaneIsAMissingHarnessEvenWithoutItsExitStatus()
    {
        var panes = AgentService.ParsePanes("1765000000\nmissing|1||100|1\nexited|1|1|100|\nrunning|0||100|1\nolder|1|0|100\n").Panes;
        Assert.Equal(HarnessCheck.ExitCode, panes["missing"].ExitCode);
        Assert.Equal(1, panes["exited"].ExitCode);
        Assert.Null(panes["running"].ExitCode);
        Assert.Equal(0, panes["older"].ExitCode);
    }

    private static async Task<Agent> SavedAsync(IDbContextFactory<ManagerDbContext> factory, Guid id)
    {
        await using var db = await factory.CreateDbContextAsync(Ct);
        return await db.Agents.AsNoTracking().SingleAsync(a => a.Id == id, Ct);
    }

    private static async Task<T> UntilAsync<T>(Func<Task<T?>> read) where T : class
    {
        for (var i = 0; i < 150; i++)
        {
            if (await read() is { } value) return value;
            await Task.Delay(100, Ct);
        }

        throw new TimeoutException("The condition was not met.");
    }

    private sealed class Harness : IHarness
    {
        public string Id => "test";
        public string DisplayName => "Test Harness";
        public string Description => "Used only in tests.";
        public string InstallScript => "true";
        public string VersionCommand => "true";
        public string Program => "dam-test-harness";
        public IReadOnlyList<string> ConfigFiles => [];
        public string BuildLaunchScript(HarnessLaunch launch) => "exec dam-test-harness";
    }
}
