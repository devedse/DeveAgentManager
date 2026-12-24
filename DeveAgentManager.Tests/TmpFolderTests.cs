using System.Diagnostics;
using DeveAgentManager.Core.Runners;
using Xunit;

namespace DeveAgentManager.Tests;

/// <summary>
/// /tmp on disk and its cleanup (tmp-folder.sh), with stand-in commands and a scratch root: set once, only where /tmp is
/// in memory because of the system's own mount, and with the restart signal until the Runner restarted.
/// </summary>
public sealed class TmpFolderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dam-tmp-folder-" + Guid.NewGuid().ToString("N"));
    private string Bin => Path.Combine(_folder, "bin");
    private string Root => Path.Combine(_folder, "root");
    private string Calls => Path.Combine(_folder, "calls");
    private string Rule => Path.Combine(Root, "etc/tmpfiles.d/deveagentmanager-tmp.conf");
    private string RestartReasons => Path.Combine(Root, "var/run/reboot-required.pkgs");

    public TmpFolderTests()
    {
        Directory.CreateDirectory(Bin);
        Directory.CreateDirectory(Path.Combine(Root, "run/systemd/system"));
        Directory.CreateDirectory(Path.Combine(Root, "var/run"));
        Stub("sudo", "[ \"$1\" = -n ] && shift\nexec \"$@\"\n");
        Stub("stat", $"cat '{_folder}/filesystem'\n");
        Stub("systemctl", $$"""
            echo "$*" >> '{{Calls}}'
            case "$*" in
              "show -p LoadState --value tmp.mount") if [ -e '{{_folder}}/masked' ]; then echo masked; else echo loaded; fi ;;
              "show -p FragmentPath --value tmp.mount") cat '{{_folder}}/unit' ;;
              "show -p DropInPaths --value tmp.mount") cat '{{_folder}}/dropins' 2>/dev/null ;;
              "mask tmp.mount") [ ! -e '{{_folder}}/refuse' ] || exit 1; touch '{{_folder}}/masked' ;;
              *) exit 9 ;;
            esac

            """);
        Set("filesystem", "tmpfs");
        Set("unit", "/usr/lib/systemd/system/tmp.mount");
    }

    public void Dispose() => Directory.Delete(_folder, true);

    private void Set(string name, string value) => File.WriteAllText(Path.Combine(_folder, name), value + "\n");

    private void Stub(string name, string body)
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(Bin, name), "#!/bin/sh\n" + body);
        File.SetUnixFileMode(Path.Combine(Bin, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private (string Output, bool Masked) Run()
    {
        if (File.Exists(Calls)) File.Delete(Calls);
        var start = new ProcessStartInfo("bash", ["-s"]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["PATH"] = Bin + ":/usr/bin:/bin";
        start.Environment["DAM_TMP_FOLDER_ROOT"] = Root;
        using var process = Process.Start(start)!;
        process.StandardInput.Write(RunnerSetupService.ReadResource("tmp-folder.sh"));
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output + error);
        return (output, File.Exists(Calls) && File.ReadAllLines(Calls).Contains("mask tmp.mount"));
    }

    [Fact]
    public void ATmpInMemoryMovesToDiskAtTheNextRestartAndSetupAsksForThatRestartOnce()
    {
        if (OperatingSystem.IsWindows()) return;

        var (output, masked) = Run();
        Assert.True(masked);
        Assert.Contains("/tmp moves from memory to disk when the Runner restarts", output);
        Assert.True(File.Exists(Path.Combine(Root, "var/run/reboot-required")));

        // Setup again before the restart: still asks for it, with one reason.
        (output, masked) = Run();
        Assert.False(masked);
        Assert.Contains("/tmp moves from memory to disk when the Runner restarts", output);
        Assert.Equal(["tmp-on-disk"], File.ReadAllLines(RestartReasons));

        // Restarted: on disk, and nothing asks for another restart.
        File.Delete(RestartReasons);
        Set("filesystem", "ext2/ext3");
        (output, masked) = Run();
        Assert.False(masked);
        Assert.Contains("/tmp is on disk.", output);
        Assert.False(File.Exists(RestartReasons));

        // Put back in memory on the Runner: it stays there.
        File.Delete(Path.Combine(_folder, "masked"));
        Set("filesystem", "tmpfs");
        (output, masked) = Run();
        Assert.False(masked);
        Assert.Contains("/tmp was put back in memory on this Runner: left as it is.", output);
        Assert.False(File.Exists(RestartReasons));
    }

    [Theory]
    [InlineData("/run/systemd/generator/tmp.mount", "")] // /etc/fstab
    [InlineData("/etc/systemd/system/tmp.mount", "")]
    [InlineData("/usr/lib/systemd/system/tmp.mount", "/etc/systemd/system/tmp.mount.d/override.conf")]
    public void ATmpWithSettingsOfItsOwnStaysAsItIs(string unit, string dropIns)
    {
        if (OperatingSystem.IsWindows()) return;
        Set("unit", unit);
        Set("dropins", dropIns);

        var (output, masked) = Run();

        Assert.False(masked);
        Assert.Contains("by this Runner's own settings: left as it is.", output);
        Assert.False(File.Exists(RestartReasons));
    }

    [Fact]
    public void ATmpThatCannotMoveIsAWarningAndIsTriedAgainNextTime()
    {
        if (OperatingSystem.IsWindows()) return;
        Set("refuse", "");
        Assert.Contains("WARNING: /tmp couldn't be moved to disk", Run().Output);
        Assert.False(File.Exists(RestartReasons));

        File.Delete(Path.Combine(_folder, "refuse"));
        Assert.True(Run().Masked);
        Assert.True(File.Exists(RestartReasons));
    }

    [Fact]
    public void TheCleanupRuleIsWrittenOnceAlsoWhereTmpIsOnDiskAlready()
    {
        if (OperatingSystem.IsWindows()) return;
        Set("filesystem", "ext2/ext3");

        var (output, masked) = Run();
        Assert.False(masked);
        Assert.Contains("weren't used for 2d are deleted", output);
        // q, not D: a restart doesn't empty /tmp.
        Assert.Equal("q /tmp 1777 root root 2d", Assert.Single(File.ReadAllLines(Rule), l => !l.StartsWith('#')));
        // systemd takes the first rule for a path, by file name: before the system's own tmp.conf.
        Assert.True(string.CompareOrdinal(Path.GetFileName(Rule), "tmp.conf") < 0);

        // Changed or deleted on the Runner: stays that way.
        File.WriteAllText(Rule, "q /tmp 1777 root root 5d\n");
        Assert.Contains("weren't used for 5d are deleted", Run().Output);
        Assert.Equal("q /tmp 1777 root root 5d\n", File.ReadAllText(Rule));
        File.Delete(Rule);
        Assert.DoesNotContain("are deleted", Run().Output);
        Assert.False(File.Exists(Rule));
    }

    [Fact]
    public void WithoutSystemdNothingChanges()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.Delete(Path.Combine(Root, "run/systemd/system"));
        var (output, masked) = Run();
        Assert.False(masked);
        Assert.Contains("doesn't run systemd", output);
        Assert.False(File.Exists(Rule));
    }
}
