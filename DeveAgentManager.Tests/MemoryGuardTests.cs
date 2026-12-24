using System.Diagnostics;
using System.Text.RegularExpressions;
using DeveAgentManager.Core.Runners;
using Xunit;

namespace DeveAgentManager.Tests;

/// <summary>
/// The memory guard (memory-guard.sh, docs/memory-guard.md): earlyoom set up once, with settings that stay as they are
/// once changed on the Runner; its state and stops as the Manager reads them.
/// </summary>
public sealed class MemoryGuardTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dam-memory-guard-" + Guid.NewGuid().ToString("N"));
    private string Bin => Path.Combine(_folder, "bin");
    private string Tools => Path.Combine(_folder, "tools");
    private string Root => Path.Combine(_folder, "root");
    private string Calls => Path.Combine(_folder, "calls");
    private string Settings => Path.Combine(Root, "etc/default/earlyoom");
    private string State => Path.Combine(Root, "var/lib/deveagentmanager/memory-guard");

    public MemoryGuardTests()
    {
        Directory.CreateDirectory(Bin);
        // Only these commands, so an earlyoom installed on the test machine itself stays out of it.
        Directory.CreateDirectory(Tools);
        foreach (var tool in new[] { "sh", "bash", "true", "test", "id", "whoami", "env", "sha256sum", "cut", "tee", "install", "chmod", "dirname", "basename",
                     "grep", "sed", "head", "tail", "cat", "cp", "mv", "rm", "touch", "date", "tr", "wc", "sleep" })
        {
            var path = new[] { "/usr/bin", "/bin" }.Select(d => Path.Combine(d, tool)).FirstOrDefault(File.Exists);
            if (path is not null) File.CreateSymbolicLink(Path.Combine(Tools, tool), path);
        }
        Directory.CreateDirectory(Path.Combine(Root, "run/systemd/system"));
        var log = $"echo \"$(basename \"$0\") $*\" >> '{Calls}'\n";
        Stub("sudo", "[ \"$1\" = -n ] && shift\nexec \"$@\"\n");
        // Where systemd's own lookups are switched on (nss-systemd, as in Proxmox's Debian containers), the package's
        // dynamic user "earlyoom" shows up while earlyoom runs: in plain lookups, and to useradd and groupadd.
        Stub("getent", $$"""
            case "$*" in
              "-s files passwd earlyoom") [ -e '{{_folder}}/user' ] ;;
              "-s files group earlyoom") [ -e '{{_folder}}/group' ] ;;
              "passwd earlyoom") [ -e '{{_folder}}/user' ] || [ -e '{{_folder}}/active' ] ;;
              *) exit 2 ;;
            esac

            """);
        Stub("groupadd", log + $"[ -e '{_folder}/active' ] && exit 9\ntouch '{_folder}/group'\n");
        Stub("useradd", log + $"[ -e '{_folder}/active' ] && exit 9\n[ -e '{_folder}/group' ] || exit 6\ntouch '{_folder}/user'\n");
        // Installing earlyoom puts it on the PATH and starts it (as a dynamic user); a newer earlyoom (1.8) can leave
        // processes out (--ignore).
        Stub("apt-get", log + $"case \"$*\" in *install*earlyoom*) cp '{_folder}/earlyoom' '{Bin}/earlyoom'; touch '{_folder}/active' ;; esac\n");
        var dropin = Path.Combine(Root, "etc/systemd/system/earlyoom.service.d/deveagentmanager.conf");
        Stub("systemctl", log + $$"""
            case "$*" in
              "is-active --quiet earlyoom") [ -e '{{_folder}}/active' ] || exit 3 ;;
              "is-failed --quiet earlyoom") [ -e '{{_folder}}/failed' ] || exit 1 ;;
              # With the Manager's service setting it runs as its own user: without one it stops at once (217/USER).
              "start earlyoom") rm -f '{{_folder}}/active' '{{_folder}}/failed'
                if [ -e '{{dropin}}' ] && [ ! -e '{{_folder}}/user' ]; then touch '{{_folder}}/failed'; else touch '{{_folder}}/active'; fi ;;
              "stop earlyoom") rm -f '{{_folder}}/active' ;;
              # One that keeps crashing runs as another process each time systemd restarts it.
              "show -p MainPID --value earlyoom") if [ ! -e '{{_folder}}/active' ]; then echo 0; elif [ -e '{{_folder}}/crashes' ]; then echo $$; else echo 4242; fi ;;
              "cat systemd-oomd.service"|"cat systemd-oomd.socket") [ -e '{{_folder}}/oomd' ] || exit 1 ;;
            esac

            """);
        File.WriteAllText(Path.Combine(_folder, "earlyoom"), $$"""
            #!/bin/sh
            case "$1" in
              -v) echo "earlyoom v1.8.2" ;;
              -h) echo "  --avoid REGEX             avoid killing processes matching REGEX"
                  [ -e '{{_folder}}/old' ] || echo "  --ignore REGEX            ignore processes matching REGEX" ;;
            esac

            """);
        File.SetUnixFileMode(Path.Combine(_folder, "earlyoom"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose() => Directory.Delete(_folder, true);

    private void Stub(string name, string body)
    {
        File.WriteAllText(Path.Combine(Bin, name), "#!/bin/sh\n" + body);
        File.SetUnixFileMode(Path.Combine(Bin, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private (string Output, string[] Calls) Run()
    {
        if (File.Exists(Calls)) File.Delete(Calls);
        var start = new ProcessStartInfo("bash", ["-s"]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["PATH"] = Bin + ":" + Tools;
        start.Environment["DAM_MEMORY_GUARD_ROOT"] = Root;
        start.Environment["DAM_MEMORY_GUARD_SETTLE"] = "0";
        using var process = Process.Start(start)!;
        process.StandardInput.Write(RunnerSetupService.ReadResource("memory-guard.sh"));
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output + error);
        return (output, File.Exists(Calls) ? File.ReadAllLines(Calls) : []);
    }

    private string Arguments => Regex.Match(File.ReadAllText(Settings), "^EARLYOOM_ARGS=\"(.*)\"$", RegexOptions.Multiline).Groups[1].Value;
    private string Pattern(string option) => Regex.Match(Arguments, $@"{option} (\S+)").Groups[1].Value;

    [Fact]
    public void FirstSetupInstallsEarlyoomReplacesOtherGuardsAndKeepsSshTmuxAndTheDesktop()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_folder, "oomd"), "");
        // An earlier guard of someone's own (as on a Runner an agent set up itself) is replaced the first time.
        Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
        File.WriteAllText(Settings, "EARLYOOM_ARGS=\"-m 6,3 --prefer ^(node)$\"\n");

        var (output, calls) = Run();

        Assert.Contains(calls, c => c.StartsWith("apt-get ", StringComparison.Ordinal) && c.EndsWith("install --no-install-recommends earlyoom", StringComparison.Ordinal));
        Assert.Contains("==> Setting up the memory guard (earlyoom)", output);
        Assert.Contains("Memory guard: earlyoom v1.8.2 is running.", output);
        // Below 10 % of memory (at most 2 GiB) earlyoom stops the biggest process, below 5 % (at most 1 GiB) it kills it.
        // The biggest first, by size rather than the kernel's OOM score (which puts the desktop's user services first).
        Assert.StartsWith("-r 3600 -m 10,5 -M 2097152,1048576 -N /usr/local/lib/deveagentmanager/earlyoom-stopped --sort-by-rss --avoid ^(", Arguments);
        Assert.DoesNotContain("--prefer", Arguments);
        Assert.Equal(Hash(Settings), File.ReadAllText(State).Trim());
        // systemd-oomd stops whole groups (an agent's terminal with its harness): one guard.
        foreach (var unit in new[] { "systemd-oomd.service", "systemd-oomd.socket" })
        {
            Assert.Contains($"systemctl disable --now {unit}", calls);
            Assert.Contains($"systemctl mask {unit}", calls);
        }
        Assert.Contains("systemctl daemon-reload", calls);
        Assert.Contains("systemctl enable earlyoom", calls);
        // Its own user is made once the package's dynamic one is gone (stopped), and it starts afresh, so its runtime
        // directory belongs to that user.
        Assert.True(Array.IndexOf(calls, "systemctl stop earlyoom") < Array.IndexOf(calls, "groupadd --system earlyoom"));
        Assert.Equal(new[] { "systemctl stop earlyoom", "systemctl start earlyoom" },
            calls.SkipWhile(c => !c.StartsWith("useradd", StringComparison.Ordinal)).Where(c => c.EndsWith("start earlyoom") || c.EndsWith("stop earlyoom")));

        // What earlyoom stopped reaches the Manager: a line in its runtime directory, from the script it runs (-N).
        var hook = Path.Combine(Root, "usr/local/lib/deveagentmanager/earlyoom-stopped");
        Assert.True(File.GetUnixFileMode(hook).HasFlag(UnixFileMode.OtherExecute));
        var service = File.ReadAllText(Path.Combine(Root, "etc/systemd/system/earlyoom.service.d/deveagentmanager.conf"));
        Assert.Contains("RuntimeDirectory=earlyoom", service);
        // A user of its own, so that directory is readable (a dynamic user's is private); not root.
        Assert.Contains("DynamicUser=no\nUser=earlyoom\n", service);
        Assert.Contains("useradd --system --gid earlyoom --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin earlyoom", calls);

        // Never: what keeps the Runner reachable and its agents and desktop running (names as in /proc/PID/comm).
        var never = new Regex(Pattern("--ignore"));
        foreach (var name in new[] { "systemd", "systemd-journal", "(sd-pam)", "sshd", "sshd-session", "tmux: server", "dbus-daemon", "Xvnc", "Xorg",
                     "xfce4-panel", "xfwm4", "pipewire", "dockerd", "containerd", "containerd-shim", "dpkg", "apt-get", "earlyoom", "Thunar", "wrapper-2.0",
                     "gnome-keyring-d", "ssh-agent", "gpg-agent", "dbus-launch" })
            Assert.True(never.IsMatch(name), name);
        // Last resort: Node (pi, VS Code), then the harnesses and open terminals.
        var last = new Regex(Pattern("--avoid"));
        foreach (var name in new[] { "node", "claude", "codex", "grok-native", "pi", "code-server", "tmux: client" })
            Assert.True(last.IsMatch(name), name);
        // Everything else goes first, the biggest first.
        foreach (var name in new[] { "python3", "cc1plus", "UnrealEditor", "ShaderCompileWo", "java", "dotnet", "make", "nodejs", "tmux", "claude-x", "sshd2" })
            Assert.False(never.IsMatch(name) || last.IsMatch(name), name);
    }

    [Fact]
    public void LaterSetupsLeaveSettingsChangedOnTheRunnerAndAGuardSomeoneStoppedOrRemoved()
    {
        if (OperatingSystem.IsWindows()) return;
        Run();
        var written = File.ReadAllText(Settings);

        // Unchanged: nothing is written or restarted again.
        var (output, calls) = Run();
        Assert.Equal(written, File.ReadAllText(Settings));
        Assert.DoesNotContain(calls, c => c.Contains("start") || c.StartsWith("apt-get", StringComparison.Ordinal) || c.Contains("enable"));
        Assert.Contains("Memory guard: earlyoom v1.8.2 is running.", output);

        // Changed on the Runner (an agent preferring its own big program): it stays, also through Update all.
        var own = written.Replace("--avoid ^(", "--prefer ^(UnrealEditor)$ --avoid ^(", StringComparison.Ordinal);
        File.WriteAllText(Settings, own);
        (output, calls) = Run();
        Assert.Equal(own, File.ReadAllText(Settings));
        Assert.Contains("earlyoom's settings were changed on this Runner: left as they are.", output);
        Assert.DoesNotContain(calls, c => c.Contains("start") || c.Contains("daemon-reload"));

        // Stopped on the Runner: not started again.
        File.Delete(Path.Combine(_folder, "active"));
        (output, calls) = Run();
        Assert.Contains("earlyoom isn't running on this Runner: left as it is (no memory guard).", output);
        Assert.DoesNotContain(calls, c => c.Contains("start") || c.Contains("enable"));

        // Removed from the Runner: not installed again.
        File.Delete(Path.Combine(Bin, "earlyoom"));
        (output, calls) = Run();
        Assert.Contains("earlyoom was removed from this Runner: left as it is (no memory guard).", output);
        Assert.DoesNotContain(calls, c => c.StartsWith("apt-get", StringComparison.Ordinal));
    }

    [Fact]
    public void AGuardThatStoppedWithAnErrorStartsAgainWithItsOwnUser()
    {
        if (OperatingSystem.IsWindows()) return;
        // Setup 8 where the package's dynamic user showed up in lookups: no user of its own was made, and earlyoom
        // stopped at once after its restart and stayed stopped.
        Run();
        foreach (var name in new[] { "user", "group", "active" }) File.Delete(Path.Combine(_folder, name));
        File.WriteAllText(Path.Combine(_folder, "failed"), "");
        var written = File.ReadAllText(Settings);

        var (output, calls) = Run();
        Assert.Contains("==> Updating the memory guard's settings", output);
        Assert.Contains("groupadd --system earlyoom", calls);
        Assert.Contains(calls, c => c.StartsWith("useradd --system --gid earlyoom", StringComparison.Ordinal));
        Assert.Contains("systemctl reset-failed earlyoom", calls);
        Assert.Contains("Memory guard: earlyoom v1.8.2 is running.", output);
        Assert.Equal(written, File.ReadAllText(Settings));

        // Stopped with an error for another reason: started again, nothing else changes.
        File.Delete(Path.Combine(_folder, "active"));
        File.WriteAllText(Path.Combine(_folder, "failed"), "");
        (output, calls) = Run();
        Assert.Contains("==> Starting the memory guard again: earlyoom had stopped with an error", output);
        Assert.DoesNotContain(calls, c => c.StartsWith("useradd", StringComparison.Ordinal) || c.Contains("daemon-reload"));
        Assert.Contains("Memory guard: earlyoom v1.8.2 is running.", output);

        // With settings changed on the Runner, they and its earlyoom stay as they are, also after an error.
        File.WriteAllText(Settings, written.Replace("-m 10,5", "-m 6,3", StringComparison.Ordinal));
        File.Delete(Path.Combine(_folder, "active"));
        File.WriteAllText(Path.Combine(_folder, "failed"), "");
        (output, calls) = Run();
        Assert.DoesNotContain(calls, c => c.Contains("start"));
        Assert.Contains("earlyoom isn't running on this Runner: left as it is (no memory guard).", output);
    }

    [Fact]
    public void ASetupSaysSoWhenEarlyoomDoesNotKeepRunning()
    {
        if (OperatingSystem.IsWindows()) return;
        // Active for a moment after each start, then restarted by systemd as another process.
        File.WriteAllText(Path.Combine(_folder, "crashes"), "");
        var (output, _) = Run();
        Assert.Contains("WARNING: earlyoom doesn't keep running: no memory guard.", output);
        Assert.DoesNotContain("is running", output);
    }

    [Fact]
    public void TheManagersOwnSettingsFollowANewerEarlyoomWhileUnchanged()
    {
        if (OperatingSystem.IsWindows()) return;
        // Debian 12's earlyoom can't leave processes out: those become last resort too.
        File.WriteAllText(Path.Combine(_folder, "old"), "");
        Run();
        Assert.DoesNotContain("--ignore", Arguments);
        // Before 1.8, --avoid only changes the OOM score: sorting by size would ignore it.
        Assert.DoesNotContain("--sort-by-rss", Arguments);
        Assert.Matches(new Regex(Pattern("--avoid")), "tmux: server");

        // After an upgrade to earlyoom 1.8, the next setup writes the newer settings, as nobody changed them.
        File.Delete(Path.Combine(_folder, "old"));
        var (output, calls) = Run();
        Assert.Contains("==> Updating the memory guard's settings", output);
        Assert.Matches(new Regex(Pattern("--ignore")), "tmux: server");
        Assert.Equal(Hash(Settings), File.ReadAllText(State).Trim());
        Assert.Contains("systemctl start earlyoom", calls);
        Assert.DoesNotContain(calls, c => c.Contains("oomd"));

        // So does its service setting (an earlier setup's), as long as its settings are unchanged.
        var service = Path.Combine(Root, "etc/systemd/system/earlyoom.service.d/deveagentmanager.conf");
        File.WriteAllText(service, "[Service]\nRuntimeDirectory=earlyoom\n");
        (output, calls) = Run();
        Assert.Contains("==> Updating the memory guard's settings", output);
        Assert.Contains("User=earlyoom", File.ReadAllText(service));
        Assert.DoesNotContain(calls, c => c.StartsWith("useradd", StringComparison.Ordinal));
        Assert.Contains("systemctl start earlyoom", calls);
    }

    [Fact]
    public void WithoutSystemdOrEarlyoomSetupGoesOnWithAWarning()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.Delete(Path.Combine(Root, "run/systemd"), true);
        Assert.Contains("WARNING: this machine doesn't run systemd: no memory guard.", Run().Output);

        Directory.CreateDirectory(Path.Combine(Root, "run/systemd/system"));
        Stub("apt-get", "exit 100\n");
        var (output, _) = Run();
        Assert.Contains("WARNING: earlyoom couldn't be installed: no memory guard.", output);
        Assert.False(File.Exists(State));
    }

    [Fact]
    public void TheScriptEarlyoomRunsWritesOneLinePerStoppedProcess()
    {
        if (OperatingSystem.IsWindows()) return;
        Run();
        var directory = Path.Combine(_folder, "run-earlyoom");
        Directory.CreateDirectory(directory);
        var hook = File.ReadAllText(Path.Combine(Root, "usr/local/lib/deveagentmanager/earlyoom-stopped")).Replace("/run/earlyoom", directory, StringComparison.Ordinal);
        for (var i = 0; i < 103; i++)
        {
            var start = new ProcessStartInfo("sh", ["-c", hook]) { RedirectStandardError = true };
            start.Environment["EARLYOOM_PID"] = (1000 + i).ToString();
            start.Environment["EARLYOOM_UID"] = "1000";
            start.Environment["EARLYOOM_NAME"] = i == 0 ? "evil\nname\twith tabs" : "python3";
            using var process = Process.Start(start)!;
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
        }

        // Long enough to cover what happened since the Runner started, short enough to read every few seconds.
        var lines = File.ReadAllLines(Path.Combine(directory, "stopped"));
        Assert.InRange(lines.Length, 50, 100);
        Assert.Matches(@"^\d{10} 1102 1000 python3$", lines[^1]);
        var reading = GuestUsage.Parse(string.Join('\n', lines.Select(l => GuestUsage.Marker + " stopped " + l)));
        Assert.Null(reading.MemoryGuard); // Stops alone, without the guard's state, aren't a reading.
        var withState = GuestUsage.Parse($"{GuestUsage.Marker} guard active managed\n{GuestUsage.Marker} stopped {lines[^1]}");
        Assert.Equal(1102, Assert.Single(withState.MemoryGuard!.Stops).Pid);
    }

    [Fact]
    public void TheManagerReadsTheGuardsStateAndWhatItStopped()
    {
        string Probe(string lines) => string.Join('\n', lines.Split('\n').Select(l => GuestUsage.Marker + " " + l));
        Assert.Equal("on", GuestUsage.Parse(Probe("guard active managed")).MemoryGuard!.State);
        Assert.Equal("own-settings", GuestUsage.Parse(Probe("guard active changed")).MemoryGuard!.State);
        Assert.Equal("off", GuestUsage.Parse(Probe("guard inactive managed")).MemoryGuard!.State);
        Assert.Equal("failed", GuestUsage.Parse(Probe("guard failed managed")).MemoryGuard!.State);
        Assert.Equal("off", GuestUsage.Parse(Probe("guard failed changed")).MemoryGuard!.State);
        Assert.Equal("not-set-up", GuestUsage.Parse(Probe("guard none")).MemoryGuard!.State);
        Assert.Null(GuestUsage.Parse(Probe("mem 100 50")).MemoryGuard);

        var reading = GuestUsage.Parse(Probe("guard active managed\nstopped 1764400000 4242 1000 python3\nstopped 1764400100 4300 1000 tmux: client\n"
            + "stopped 1764400200 x 1000 broken\nstopped 12 4400 1000 too-early\nstopped 1764400300 4500 1000 " + new string('n', 60)));
        var stops = reading.MemoryGuard!.Stops;
        Assert.Equal(new[] { new string('n', 40), "tmux: client", "python3" }, stops.Select(s => s.Name));
        Assert.Equal(new DateTime(2025, 11, 29, 7, 6, 40, DateTimeKind.Utc), stops[^1].At);
        Assert.Equal((4242, 1000), (stops[^1].Pid, stops[^1].Uid));

        // The probe itself runs with the usage check, and never fails it.
        Assert.Contains(GuestUsage.Marker + " guard none", GuestUsage.Script(disk: true));
        Assert.DoesNotContain("earlyoom", GuestUsage.Script(disk: false));
    }

    [Fact]
    public void EachStopIsReportedOnceAndOnlyWhenItHappenedWhileTheManagerRan()
    {
        var cache = new RunnerStatusCache();
        var runner = Guid.NewGuid();
        var before = new GuestUsage.MemoryGuardStop(DateTime.UtcNow.AddHours(-1), 10, 1000, "old");
        var now = new GuestUsage.MemoryGuardStop(DateTime.UtcNow.AddSeconds(1), 11, 1000, "python3");

        Assert.Empty(cache.SetMemoryGuard(runner, new("on", [before])));
        Assert.Equal(new[] { now }, cache.SetMemoryGuard(runner, new("on", [now, before])));
        Assert.Empty(cache.SetMemoryGuard(runner, new("on", [now, before])));
        Assert.Equal("on", cache.MemoryGuard(runner)!.State);
        // After a restart of the Runner its list starts empty; the same process ID later is another stop.
        Assert.Empty(cache.SetMemoryGuard(runner, new("on", [])));
        var again = now with { At = now.At.AddSeconds(5) };
        Assert.Equal(new[] { again }, cache.SetMemoryGuard(runner, new("on", [again])));
    }

    [Fact]
    public void ARunnerWithAnOlderSetupHearsWhatUpdateAllAdds()
    {
        Assert.Null(RunnerSetupService.ChangesSince(RunnerSetupService.SetupVersion));
        Assert.Null(RunnerSetupService.ChangesSince(null)); // Never set up: setup itself, not an update.
        var update = RunnerSetupService.ChangesSince(RunnerSetupService.SetupVersion - 1)!;
        Assert.Equal("/tmp on disk", Assert.Single(update).Title);
        Assert.Equal(new[] { "Docker", "Memory guard", "Memory guard fix", "/tmp on disk" }, RunnerSetupService.ChangesSince(6)!.Select(c => c.Title));
        Assert.Equal(RunnerSetupService.SetupVersion, RunnerSetupService.Changes.Max(c => c.Version));
        Assert.True(RunnerSetupService.ChangesSince(1)!.Count >= 5);
    }

    private static string Hash(string path) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
}
