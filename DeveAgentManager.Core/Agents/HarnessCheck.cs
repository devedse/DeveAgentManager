using DeveAgentManager.Core.Abstractions;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Ssh;

namespace DeveAgentManager.Core.Agents;

/// <summary>
/// Every start first checks that the agent's harness is installed and runs (<see cref="IHarness.ProgramCheck"/>), the same
/// for every harness. One that is missing or broken (an update cut off halfway, a removed package) stops the start with
/// <see cref="ExitCode"/>, and the agent's page offers to reinstall it (docs/harness-check.md).
/// </summary>
public static class HarnessCheck
{
    /// <summary>The exit code of a start whose harness is missing or doesn't run, as a shell's "command not found".</summary>
    public const int ExitCode = 127;

    /// <summary>
    /// Whether the agent's last start stopped on its harness check. A harness that exits with 127 by itself counts too:
    /// reinstalling then only takes a moment longer.
    /// </summary>
    public static bool Failed(AgentState state, int? exitCode) => state == AgentState.Exited && exitCode == ExitCode;

    /// <summary>What the agent's page and its attention line say.</summary>
    public static string Message(string harnessName) => $"{harnessName} isn't installed on this Runner, or its install is broken.";

    /// <summary>
    /// The tmux pane option the check sets before it stops the start, and every start clears. The Manager reads it with
    /// the pane's state: some tmux versions report a pane dead well before its exit status, or not at all.
    /// </summary>
    public const string PaneOption = "@dam_harness_missing";

    /// <summary>Bash for the launch file: after its environment, before the harness's own script.</summary>
    public static string Script(IHarness harness) => $"""
        if ! timeout 60 {harness.ProgramCheck} </dev/null >/dev/null 2>&1; then
          tmux set-option -p {PaneOption} 1 2>/dev/null || true
          echo {ShellQuote.Quote(Message(harness.DisplayName))} >&2
          exit {ExitCode}
        fi
        """;

    /// <summary>The check by itself, over SSH: succeeds when the harness runs now.</summary>
    public static string Probe(IHarness harness) =>
        $". \"{RunnerShell.EnvScript}\"; timeout 60 {harness.ProgramCheck} </dev/null >/dev/null 2>&1";
}
