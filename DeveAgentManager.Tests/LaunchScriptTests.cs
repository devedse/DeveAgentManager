using DeveAgentManager.Core.Abstractions;
using DeveAgentManager.Core.Agents;
using DeveAgentManager.Core.Ssh;
using DeveAgentManager.Harnesses.Claude;
using DeveAgentManager.Harnesses.Codex;
using DeveAgentManager.Harnesses.Grok;
using DeveAgentManager.Harnesses.Pi;
using System.Diagnostics;
using System.Text;
using Xunit;

namespace DeveAgentManager.Tests;

/// <summary>
/// Runs the agent start script against a real tmux (on its own server, so it doesn't touch the user's sessions).
/// A start must never kill a harness that is still running: that is what crashed pi mid-tool-call.
/// </summary>
public sealed class LaunchScriptTests : IDisposable
{
    private readonly string _tmuxDir = Directory.CreateTempSubdirectory("dam-tmux-").FullName;
    private readonly string _work = Directory.CreateTempSubdirectory("dam-work-").FullName;
    private readonly string _home = Directory.CreateTempSubdirectory("dam-launch-home-").FullName;
    private readonly Guid _agentId = Guid.NewGuid();
    private const string SessionName = "dam-launchtest";

    public LaunchScriptTests()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".deveagentmanager"));
        File.WriteAllText(Path.Combine(_home, ".deveagentmanager", "env.sh"), "");
    }

    [Fact]
    public void Start_LeavesARunningHarnessAlone_RestartReplacesIt()
    {
        if (!HasTmux())
        {
            return;
        }

        // The "harness" exits on SIGTERM, like pi does.
        var marker = Path.Combine(_work, "starts");
        var launch = $"exec sh -c 'echo x >> {marker}; trap \"exit 0\" TERM; while :; do sleep 0.2; done'";

        Run(Script(launch, restart: false));
        WaitFor(() => Starts(marker) == 1);
        var firstPid = PanePid();
        Assert.Equal(1, Starts(marker));

        // A start that finds the harness running changes nothing, its launch file included.
        var output = Run(Script(launch + "\n# changed", restart: false));
        Assert.Contains(AgentService.AlreadyRunningMarker, output);
        Assert.Equal(firstPid, PanePid());
        Assert.Equal(1, Starts(marker));
        Assert.DoesNotContain("# changed", File.ReadAllText(LaunchFilePath));

        Run(Script(launch, restart: true));
        Assert.NotEqual(firstPid, PanePid());
        WaitFor(() => Starts(marker) == 2);

        // After the harness exits, a start runs it again.
        Tmux($"respawn-pane -k -t ={SessionName}: true");
        WaitFor(() => Tmux($"display-message -p -t ={SessionName}: '#{{pane_dead}}'").Trim() == "1");
        Run(Script(launch, restart: false));
        WaitFor(() => Starts(marker) == 3);
    }

    /// <summary>
    /// The pane runs the agent's launch file, so tmux gets one short command (it refuses commands over 16 KiB) and nothing
    /// is quoted inside quotes. The start script fits SSH.NET's packets (68,536 bytes), and every file arrives whole.
    /// </summary>
    [Theory]
    [InlineData("pi")]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("grok")]
    public void Start_KeepsThePaneCommandShort_ForEveryHarness(string harnessId)
    {
        if (!HasTmux())
        {
            return;
        }

        IHarness harness = harnessId switch { "claude" => new ClaudeHarness(), "codex" => new CodexHarness(), "grok" => new GrokHarness(), _ => new PiHarness() };
        var harnessScript = harness.BuildLaunchScript(new(Guid.NewGuid().ToString(), "size-test", _work, Model: "gpt-6-sol",
            Instructions: AgentService.LaunchInstructions, Effort: "high", AgentId: _agentId));
        // More login and runtime environment than a real start has.
        var environment = string.Concat(Enumerable.Range(0, 8).Select(i =>
            $". \"$HOME/.deveagentmanager/accounts/{Guid.NewGuid():N}/env\"; export DAM_TEST_{i}=\"{new string('x', 160)}\"; "));
        var launchFile = AgentService.LaunchFile(_agentId);
        var launch = AgentService.BuildLaunchFile(environment, "Etc/UTC", harnessScript);
        var files = harness.LaunchFiles.Append((launchFile, launch)).ToList();
        var script = AgentService.BuildStartScript(SessionName, _work, launchFile, files, restart: false);

        Assert.InRange(Encoding.UTF8.GetByteCount(RunnerShell.Wrap(script)), 0, 60_000);
        Assert.InRange(script.Split('\n').Single(l => l.StartsWith("tmux respawn-pane", StringComparison.Ordinal)).Length, 0, 200);
        Assert.DoesNotContain("'\"'\"'", script);
        Assert.DoesNotContain("'\"'\"'", launch);

        // Only the files: the pane would start the real harness.
        Run(AgentService.BuildLaunchFilesScript(files));
        foreach (var (path, content) in files)
        {
            Assert.Equal(content, File.ReadAllText(path.Replace("$HOME", _home)));
        }
    }

    /// <summary>
    /// Every start first checks that the harness runs (HarnessCheck). A missing program, or one that fails (an update cut
    /// off halfway leaves Claude Code's placeholder, which exits 1), stops the start with 127 and says why in the pane;
    /// the harness's own script doesn't run. A working one starts as before.
    /// </summary>
    [Theory]
    [InlineData("dam-test-no-such-harness", false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void Start_ChecksTheHarnessRunsFirst(string program, bool runs)
    {
        if (!HasTmux())
        {
            return;
        }

        var harness = new CheckedHarness(program);
        var marker = Path.Combine(_work, "starts");
        Run(Script(HarnessCheck.Script(harness) + $"\nexec sh -c 'echo x >> {marker}; sleep 600'", restart: false));
        if (runs)
        {
            WaitFor(() => Starts(marker) == 1);
            return;
        }

        // The check marks its pane; the Manager reads that with the pane's state (some tmux versions report a pane
        // dead long before its exit status). tmux keeps the message just above its "Pane is dead" line, in history.
        WaitFor(() => Tmux($"display-message -p -t ={SessionName}: '#{{pane_dead}}'").Trim() == "1");
        Assert.Equal("1", Tmux($"display-message -p -t ={SessionName}: '#{{{HarnessCheck.PaneOption}}}'").Trim());
        var panes = AgentService.ParsePanes(Tmux($"list-panes -a -F '#{{session_name}}|#{{pane_dead}}|#{{pane_dead_status}}|#{{window_activity}}|#{{{HarnessCheck.PaneOption}}}'")).Panes;
        Assert.Equal(HarnessCheck.ExitCode, panes[SessionName].ExitCode);
        WaitFor(() => Tmux($"capture-pane -p -S -60 -t ={SessionName}:").Contains("Test Harness isn't installed on this Runner, or its install is broken.", StringComparison.Ordinal));
        Assert.Equal(0, Starts(marker));
        Assert.True(HarnessCheck.Failed(Core.Data.AgentState.Exited, HarnessCheck.ExitCode));

        // Once the harness runs again, the next start clears the mark and starts it.
        Run(Script(HarnessCheck.Script(new CheckedHarness("true")) + $"\nexec sh -c 'echo x >> {marker}; sleep 600'", restart: false));
        WaitFor(() => Starts(marker) == 1);
        Assert.Equal("", Tmux($"display-message -p -t ={SessionName}: '#{{{HarnessCheck.PaneOption}}}'").Trim());
        Assert.False(HarnessCheck.Failed(Core.Data.AgentState.Exited, 1));
    }

    /// <summary>The check uses each real harness's own program: the one its launch script starts.</summary>
    [Fact]
    public void EveryHarnessChecksTheProgramItStarts()
    {
        foreach (var harness in new IHarness[] { new ClaudeHarness(), new CodexHarness(), new GrokHarness(), new PiHarness() })
        {
            var launch = harness.BuildLaunchScript(new(Guid.NewGuid().ToString(), "check-test", _work, AgentId: _agentId));
            Assert.Contains($"exec {harness.Program} ", launch);
            Assert.Equal($"{harness.Program} --version", harness.ProgramCheck);
            Assert.Contains($"timeout 60 {harness.Program} --version", HarnessCheck.Script(harness));
        }
    }

    private sealed class CheckedHarness(string program) : IHarness
    {
        public string Id => "test";
        public string DisplayName => "Test Harness";
        public string Description => "Used only in tests.";
        public string InstallScript => "true";
        public string VersionCommand => "true";
        public string Program => program;
        public IReadOnlyList<string> ConfigFiles => [];
        public string BuildLaunchScript(HarnessLaunch launch) => "exec sleep 600";
    }

    /// <summary>The heredoc writes content as it is: nothing in it is expanded or ends it early.</summary>
    [Fact]
    public void LaunchFiles_ArriveAsTheyAre()
    {
        if (!HasTmux())
        {
            return;
        }

        const string content = "echo '$HOME' \"$(touch \"$HOME/injected\")\" `touch \"$HOME/injected\"` \\ \\n\r\nDAM_FILE_\nEOF\n\tlast line";
        Run(AgentService.BuildLaunchFilesScript([("$HOME/odd/file.sh", content)]));
        Assert.Equal(content.ReplaceLineEndings("\n") + "\n", File.ReadAllText(Path.Combine(_home, "odd", "file.sh")));
        Assert.False(File.Exists(Path.Combine(_home, "injected")));
    }

    private string LaunchFilePath => AgentService.LaunchFile(_agentId).Replace("$HOME", _home);

    private string Script(string harnessScript, bool restart)
    {
        var launchFile = AgentService.LaunchFile(_agentId);
        return AgentService.BuildStartScript(SessionName, _work, launchFile, [(launchFile, AgentService.BuildLaunchFile("", "Etc/UTC", harnessScript))], restart);
    }

    private static int Starts(string marker) => File.Exists(marker) ? File.ReadAllLines(marker).Length : 0;

    private string PanePid() => Tmux($"display-message -p -t ={SessionName}: '#{{pane_pid}}'").Trim();

    private static void WaitFor(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), "Timed out waiting.");
            Thread.Sleep(100);
        }
    }

    private string Tmux(string arguments) => Run("tmux " + arguments);

    private string Run(string script)
    {
        var start = new ProcessStartInfo("bash", ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
        new IsolatedTmux(_tmuxDir).Configure(start);
        start.Environment["HOME"] = _home;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"exit {process.ExitCode}: {output}{error}");
        return output;
    }

    private static bool HasTmux()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("tmux", "-V") { RedirectStandardOutput = true })!;
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        try
        {
            new IsolatedTmux(_tmuxDir).StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Best effort.
        }

        Directory.Delete(_tmuxDir, true);
        Directory.Delete(_work, true);
        Directory.Delete(_home, true);
    }
}
