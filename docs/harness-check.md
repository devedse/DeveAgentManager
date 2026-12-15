# Harness check

Every agent start first checks that the agent's harness is installed and runs, the same way for every harness. If it
doesn't, the agent's page says which harness is missing and offers to reinstall it.

## Why

The harnesses on a Runner are shared by all its agents: one install per Runner Account (`~/.npm-global` for the npm
harnesses). Claude Code also updates itself in the background, from whichever agent notices a newer version first. An
npm update first moves the installed package and its command aside, then unpacks the new one and runs its install step.
If it is cut off in between (the agent that ran it was stopped or restarted, two agents updated at the same moment), the
command is gone, or Claude Code is left with its 500-byte placeholder that only prints an error. Every agent that starts
after that exits at once: `exec: claude: not found`, exit code 127.

## What a start does

The launch file (`~/.deveagentmanager/launch/<agent>.sh`) runs, after the agent's environment and before the harness's
own script:

```bash
if ! timeout 60 claude --version </dev/null >/dev/null 2>&1; then
  tmux set-option -p @dam_harness_missing 1 2>/dev/null || true
  echo 'Claude Code isn'"'"'t installed on this Runner, or its install is broken.' >&2
  exit 127
fi
```

The pane mark (`@dam_harness_missing`) is read with the pane's state and counts as exit code 127: some tmux versions
report a pane dead well before its exit status, or leave the status empty. Every start clears it before it starts the
launch file again.

The command comes from the harness: `IHarness.Program` (the program its launch script starts: `claude`, `codex`, `grok`,
`pi`) and `IHarness.ProgramCheck` (by default `<program> --version`, which takes well under a second). A new harness
gets the check by naming its program. Exit code 127 is a shell's "command not found", which a missing command gave
before too.

## What the agent's page shows

When the agent's last start stopped with 127 (`HarnessCheck.Failed`), its state says
`Claude Code isn't installed on this Runner, or its install is broken.` (also on the dashboard's attention list), and
the agent's page offers **Reinstall Claude Code** next to **Start agent**, with help on what it does. A harness that
exits with 127 by itself gets the same offer; reinstalling then only takes a moment longer.

**Reinstall** (`POST /api/agents/{id}/harness/reinstall`, for people who can start the agent):

1. Runs the check over SSH. A harness that runs again by now (another agent's reinstall, its own update finished) isn't
   installed again.
2. Otherwise installs the harness's latest version with its install script, as a Runner operation (`Installing Claude
   Code`, in the Runner's activity, with a notification of its result), the same as the update in the Runner's
   Operations list.
3. Starts the agent.

It waits up to 80 seconds for the install. A longer install goes on by itself, and the page says to start the agent
once it's done. A Runner that is busy with another operation refuses, with its message. Other agents on the Runner
that stopped for the same reason are started again by hand (their Reinstall just starts them).

## Tests

- `LaunchScriptTests`: the check in a real tmux pane (a missing program, one that fails, one that runs), its pane mark
  and the next start clearing it, and every harness checks the program its launch script starts.
- `HarnessCheckTests`: over SSH with an isolated tmux, an agent without its harness stops with 127 and its message; once
  the program runs again, the agent starts. A marked pane counts as 127 without its exit status.
- `DeveAgentManager.Tests/Browser/harness-reinstall.mts`: the agent's page (help, busy state, a longer install,
  installed and started, other exits keep plain Start), both themes and phones.
