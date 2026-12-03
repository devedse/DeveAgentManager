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

Which process it stops: the biggest (by memory in use, `--sort-by-rss`), by name (`/proc/PID/comm`):

- **First**, the biggest first: everything below. Builds, compilers, tests, Python, Java, Unreal, the processes in
  Docker containers.
- **Last resort**: `node` (pi, VS Code in the browser, Node builds), the harnesses (`claude`, `codex`, `grok`, `pi`)
  and open terminals (`tmux: client`). They count as 3 GB smaller than they are, so a Node process that grew to
  gigabytes goes before a harness of a few hundred MB, and before a program more than 3 GB smaller than it.
- **Never**: systemd and its services, SSH (and with it the Manager's connections), the tmux server (all agents run in
  it), the desktop (X, KasmVNC, XFCE, sound) and its helpers (keyring, SSH and GPG agents, file manager, panel plugins),
  Docker's own daemons (not the containers), package installs and earlyoom itself. The kernel's own threads can't be
  stopped anyway.

By size, not by the kernel's OOM score: systemd marks every user service to go first (`oom_score_adj` 200), and the
desktop is one. By score, earlyoom would stop a dozen of the desktop's small helpers before a 2 GB build. The score only
decides between processes of the same size.

An earlyoom older than 1.8 (Debian 12) can't leave processes out or sort by size with `--avoid`: there it goes by the
OOM score, the "never" processes are last resort as well, and last resort counts 300 points less (about 30 % of the
memory).

## Set once

The first setup with version 8:

- installs earlyoom (Debian and Ubuntu package);
- writes its settings to `/etc/default/earlyoom`, replacing any that were there, and records their hash in
  `/var/lib/deveagentmanager/memory-guard`;
- adds `/etc/systemd/system/earlyoom.service.d/deveagentmanager.conf`: earlyoom runs as a system user of its own
  (`earlyoom`, not root, only allowed to send signals) instead of a dynamic one, so its runtime directory
  `/run/earlyoom` is readable. Setup makes that user when `/etc/passwd` doesn't have it, after stopping earlyoom: where
  systemd's own user lookups are on (`passwd: files systemd`, as in Proxmox's Debian containers), the package's dynamic
  user shows up as `earlyoom` while it runs, and is gone once it stops;
- installs `/usr/local/lib/deveagentmanager/earlyoom-stopped`, which earlyoom runs after each stop (`-N`): one line in
  `/run/earlyoom/stopped` with the time, the process ID, its user ID and its name;
- switches systemd-oomd off (disabled and masked). It stops whole groups of processes (on a Runner, an agent's terminal
  with its harness), and only after programs have been stalled for 20 to 30 seconds.

Setup says earlyoom runs only once it keeps running for a few seconds: one that can't start (a missing user, wrong
settings) is active for a moment after each start, until systemd gives up. Otherwise the setup log warns.

Later setups (Update all) change nothing as long as the settings are unchanged, and update the Manager's own files
when a newer setup changes them. An earlyoom with the Manager's settings that stopped with an error (a failed unit,
which nobody stops on purpose) starts again. Setup 9 does this for Runners where setup 8 left it without its user. Once the settings were changed on the Runner, for example by an agent that prefers its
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
- **failed**: earlyoom stopped with an error, with the Manager's settings: Update all starts it again. The Runner's card
  on the Runners page says so too, and the Manager's log warns once;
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
  Runner, stopped, removed, failed for want of its user or otherwise, one that doesn't keep running, an older earlyoom,
  no systemd; the stand-ins show the package's dynamic user while earlyoom runs, as systemd's lookups do), which names the never and last-resort patterns match, the
  stop script, the Manager's reading and its once-only log of stops, and the setup changes.
- `DeveAgentManager.Tests/Browser/runner-setup-update.mts`: the setup update on the Runners page, the cards, Update all
  and the Runner page, and the guard's states, threshold and stops, in both themes and on phones.
