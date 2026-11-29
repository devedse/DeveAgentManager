# Memory guard

Every Runner gets a memory guard from setup version 8 on: [earlyoom](https://github.com/rfjakob/earlyoom), which stops
the biggest process once the Runner is nearly out of memory.

## Why

Runners usually have no swap. When their memory fills up, Linux doesn't stop anything at once: it keeps dropping the
code of running programs from memory and reading it back from disk, for every program, until nothing is left to drop.
That can take many minutes. Meanwhile the Runner uses all of its CPU, SSH doesn't answer, terminals and the desktop
freeze, and the Manager loses its connection. Often the only way out is a reset. earlyoom acts before that starts.

## What it does

| Free memory | earlyoom |
|---|---|
| below 10 % (at most 2 GB) | stops the biggest process (SIGTERM) |
| below 5 % (at most 1 GB) | kills it (SIGKILL) |

On a 34 GB Runner that is 2 GB and 1 GB; on an 8 GB Runner 0.8 GB and 0.4 GB. It checks more often as memory runs low,
up to ten times a second. It stops one process, checks again, and goes on only while memory is still low.

Which process it stops, by name (`/proc/PID/comm`):

- **First**, the biggest first: everything below. Builds, compilers, tests, Python, Java, Unreal, the processes in
  Docker containers.
- **Last resort**: `node` (pi, VS Code in the browser, Node builds), the harnesses (`claude`, `codex`, `grok`, `pi`)
  and open terminals (`tmux: client`). They count 300 points less (about 30 % of the memory less); between them the
  bigger one goes first, so a Node process that grew to gigabytes goes before a harness of a few hundred MB.
- **Never**: systemd and its services, SSH (and with it the Manager's connections), the tmux server (all agents run in
  it), the desktop (X, KasmVNC, XFCE, sound), Docker's own daemons (not the containers), package installs and earlyoom
  itself. The kernel's own threads can't be stopped anyway.

The kernel's OOM score counts too: programs started as systemd user services (such as a desktop's sound daemon) are
marked to go before others; the agents, which run in tmux, are not.

An earlyoom older than 1.8 (Debian 12) can't leave processes out: there the "never" processes are last resort as well.
They are small, so in practice they still go after everything else.

## Set once

The first setup with version 8:

- installs earlyoom (Debian and Ubuntu package);
- writes its settings to `/etc/default/earlyoom`, replacing any that were there, and records their hash in
  `/var/lib/deveagentmanager/memory-guard`;
- adds `/etc/systemd/system/earlyoom.service.d/deveagentmanager.conf`: earlyoom runs as a system user of its own
  (`earlyoom`, not root, only allowed to send signals) instead of a dynamic one, so its runtime directory
  `/run/earlyoom` is readable;
- installs `/usr/local/lib/deveagentmanager/earlyoom-stopped`, which earlyoom runs after each stop (`-N`): one line in
  `/run/earlyoom/stopped` with the time, the process ID, its user ID and its name;
- switches systemd-oomd off (disabled and masked). It stops whole groups of processes (on a Runner, an agent's terminal
  with its harness), and only after programs have been stalled for 20 to 30 seconds.

Later setups (Update all) change nothing as long as the settings are unchanged, and update the Manager's own files
when a newer setup changes them. Once the settings were changed on the Runner, for example by an agent that prefers its
own big program (`--prefer`), they stay as they are, and so does everything else of the guard. An earlyoom that was
stopped or removed on the Runner isn't started or installed again. To hand the settings back to the Manager, delete
`/var/lib/deveagentmanager/memory-guard`: the next setup sets the guard up as the first time.

Where earlyoom can't be installed or the machine doesn't run systemd, the setup log warns and setup goes on.

## Memory size changes

The percentages follow the memory size by themselves. The 2 GB and 1 GB caps are worked out when earlyoom starts, which
it does at every boot, so a VM's new size counts after its restart. A container's memory can change while it runs: when
the Manager sees a Runner's memory size change by 10 % or more, it restarts earlyoom (`systemctl try-restart`, at most
once in 10 minutes), if it runs.

## In the Portal

People who manage a Runner see the guard on its page under **Resources**:

- **Memory guard on**: with when it acts (`Stops the biggest process below 1.7 GB free`);
- **on, with this Runner's own settings**: the settings were changed on the Runner;
- **off**: earlyoom isn't running;
- **No memory guard yet**: Update all sets it up (or, if the setup is current, the setup log says why it couldn't).

Below it, the last three processes it stopped since the Runner started. The Manager reads all of this every third
status check (every 15 seconds), with the disk usage. Each stop it sees for the first time is also a warning in the
Manager's log (Manage → Manager logs): `The memory guard on Runner … stopped python3 (process …) at …`.

## Setup updates

When a newer setup adds something, Runners set up with an older one show it: a line above the cards on the Runners page,
a line on the Runner's card and its page, and a **Setup** badge on Update all, which applies it. Each line names what
the newer setup adds (`RunnerSetupService.Changes`); its help says more. Bump `SetupVersion` and add an entry to
`Changes` together.

## Tests

- `MemoryGuardTests`: the script with stand-in commands and a scratch root (first setup, unchanged, changed on the
  Runner, stopped, removed, an older earlyoom, no systemd), which names the never and last-resort patterns match, the
  stop script, the Manager's reading and its once-only log of stops, and the setup changes.
- `DeveAgentManager.Tests/Browser/runner-setup-update.mts`: the setup update on the Runners page, the cards, Update all
  and the Runner page, and the guard's states, threshold and stops, in both themes and on phones.
