#!/usr/bin/env bash
# DeveAgentManager: the memory guard (part of every setup, after docker-setup.sh; see docs/memory-guard.md). Runs as the
# Runner Account over SSH.
#
# earlyoom stops the biggest process once the Runner is nearly out of memory. Without it, a Runner without swap whose
# memory fills up keeps dropping and re-reading programs' code for many minutes before Linux's own OOM killer acts:
# 100 % CPU, no SSH, no terminals, no desktop, until someone resets it.
#
# Set once. The first setup installs earlyoom, writes its settings and switches systemd-oomd off. Later setups only
# update the settings while they are still the Manager's own (unchanged since it wrote them): settings changed on the
# Runner, and an earlyoom someone stopped or removed, stay as they are.
set -euo pipefail

step() { printf '\n==> %s\n' "$*"; }

# Tests only: a scratch directory that stands in for /.
root="${DAM_MEMORY_GUARD_ROOT:-}"
conf="$root/etc/default/earlyoom"
state="$root/var/lib/deveagentmanager/memory-guard"
hook_path=/usr/local/lib/deveagentmanager/earlyoom-stopped
hook="$root$hook_path"
dropin="$root/etc/systemd/system/earlyoom.service.d/deveagentmanager.conf"
# Tests only: how long earlyoom must keep running after a start to count as running.
settle="${DAM_MEMORY_GUARD_SETTLE:-2}"

if [ "$(id -u)" -eq 0 ]; then
  SUDO=""
elif sudo -n true 2>/dev/null; then
  SUDO="sudo -n"
else
  echo "ERROR: $(whoami) needs passwordless sudo to set up the memory guard." >&2
  exit 10
fi

if ! command -v systemctl >/dev/null 2>&1 || [ ! -d "$root/run/systemd/system" ]; then
  echo "WARNING: this machine doesn't run systemd: no memory guard."
  exit 0
fi

apt_get() {
  $SUDO env DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=l apt-get -q -y \
    -o DPkg::Lock::Timeout=600 \
    -o Dpkg::Options::=--force-confdef \
    -o Dpkg::Options::=--force-confold "$@"
}

hash_of() { $SUDO sha256sum "$1" 2>/dev/null | cut -d' ' -f1; }
same() { [ "$($SUDO cat "$1" 2>/dev/null)" = "$2" ]; } # same <path> <content>

first=true
if $SUDO test -f "$state"; then first=false; fi
if $first && ! command -v earlyoom >/dev/null 2>&1; then
  step "Installing earlyoom"
  if ! apt_get install --no-install-recommends earlyoom; then
    echo "WARNING: earlyoom couldn't be installed: no memory guard."
    exit 0
  fi
fi
if ! command -v earlyoom >/dev/null 2>&1; then
  echo "earlyoom was removed from this Runner: left as it is (no memory guard)."
  exit 0
fi

# Who earlyoom stops. It matches the process name (the 15 characters in /proc/PID/comm; "." stands for a space).
#   Never: systemd and its services, SSH (and with it the Manager's connections), the tmux server (all agents run in
#   it), the desktop and its helpers (keyring, SSH and GPG agents, file manager, panel plugins), Docker's own daemons
#   (not the containers) and package installs.
never='systemd|systemd-.*|.sd-pam.|init|sshd|sshd-session|sshd-auth|dbus-daemon|dbus-broker|dbus-broker-lau|polkitd|cron|atd'
never+='|agetty|login|rsyslogd|chronyd|qemu-ga|tmux:.server|Xorg|Xwayland|Xvnc|vncserver|lightdm|gdm.*|sddm|xfce4-.*|xfwm4'
never+='|xfdesktop|xfsettingsd|xfconfd|pipewire.*|wireplumber|pulseaudio|dockerd|containerd|containerd-shim|docker-proxy'
never+='|Thunar|wrapper-2.0|dbus-launch|gnome-keyring-d|ssh-agent|gpg-agent|earlyoom|apt|apt-get|dpkg|unattended-upgr'
#   Last resort: Node (pi, VS Code, Node builds), the agents' harnesses and the open terminals. They count as 3 GiB
#   smaller, and a harness is usually a few hundred MB: a Node process that grew to gigabytes goes first.
last='node|claude|codex|grok|grok-native|pi|pi-rpc|code-server|tmux:.client'
# Everything else goes first, the biggest first: builds, compilers, tests, Unreal, the processes in Docker containers.
# By size (--sort-by-rss), not the kernel's OOM score: systemd marks every user service (the desktop's) to go first, so
# its small helpers would go before a big build. The score only decides between processes of the same size.
if earlyoom -h 2>&1 | grep -q -- '--ignore REGEX'; then
  choice="--sort-by-rss --avoid ^($last)\$ --ignore ^($never)\$"
else
  # An earlyoom from before 1.8 (Debian 12) can't leave processes out: they become last resort too. They're small, so
  # they still go after everything else.
  choice="--avoid ^($last|$never)\$"
fi

# Below 10 % free memory (at most 2 GiB) earlyoom stops the biggest process, below 5 % (at most 1 GiB) it kills it. The
# percentages follow the memory size by themselves; the 2 GiB cap is worked out when earlyoom starts, and the Manager
# restarts it when a Runner's memory size changes while it runs (a container's can).
settings="# DeveAgentManager's memory guard (memory-guard.sh, docs/memory-guard.md). The Manager writes this file once and
# updates it only while it is unchanged: once it was changed on this Runner, it stays as it is.
EARLYOOM_ARGS=\"-r 3600 -m 10,5 -M 2097152,1048576 -N $hook_path $choice\""

hook_script='#!/bin/sh
# DeveAgentManager'"'"'s memory guard (memory-guard.sh): earlyoom runs this after it stopped a process (-N). One line for the
# Manager in /run/earlyoom/stopped: when, the process ID, its user ID and its name.
log=/run/earlyoom/stopped
[ -d /run/earlyoom ] || exit 0
name=$(printf "%s" "${EARLYOOM_NAME:-}" | tr -c "[:print:]" " " | cut -c1-40)
printf "%s %s %s %s\n" "$(date +%s)" "${EARLYOOM_PID:-0}" "${EARLYOOM_UID:-0}" "$name" >> "$log"
if [ "$(wc -l < "$log")" -gt 100 ]; then tail -n 50 "$log" > "$log.new" && mv "$log.new" "$log"; fi'

# earlyoom runs as a user of its own rather than a dynamic one: systemd keeps a dynamic user's runtime directory
# private, and the Manager reads what earlyoom stopped there. Same limits: not root, only allowed to send signals.
dropin_text='# DeveAgentManager'"'"'s memory guard (memory-guard.sh): a directory for the processes earlyoom stopped, which the
# Manager reads (/run/earlyoom/stopped, written by /usr/local/lib/deveagentmanager/earlyoom-stopped).
[Service]
DynamicUser=no
User=earlyoom
Group=earlyoom
RuntimeDirectory=earlyoom
RuntimeDirectoryMode=0755
RuntimeDirectoryPreserve=yes'

write() { # write <path> <mode> <content>
  $SUDO install -d -m 0755 "$(dirname "$1")"
  printf '%s\n' "$3" | $SUDO tee "$1" >/dev/null
  $SUDO chmod "$2" "$1"
}

# Only /etc/passwd counts: where systemd's own lookups are switched on (nss-systemd, as in Proxmox's Debian
# containers), the package's dynamic user shows up as "earlyoom" while earlyoom runs, and is gone once it stops.
has_user() { getent -s files passwd earlyoom >/dev/null 2>&1; }

install_files() {
  if ! has_user; then
    # Stopped first, so its dynamic user and group are gone: useradd and groupadd check names the same way.
    $SUDO systemctl stop earlyoom >/dev/null 2>&1 || true
    if ! getent -s files group earlyoom >/dev/null 2>&1; then $SUDO groupadd --system earlyoom; fi
    $SUDO useradd --system --gid earlyoom --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin earlyoom
  fi
  write "$hook" 0755 "$hook_script"
  write "$dropin" 0644 "$dropin_text"
  write "$conf" 0644 "$settings"
  $SUDO install -d -m 0755 "$(dirname "$state")"
  hash_of "$conf" | $SUDO tee "$state" >/dev/null
  $SUDO chmod 0644 "$state"
  $SUDO systemctl daemon-reload
}

# Starts earlyoom afresh: its runtime directory from a run as another user (the package's dynamic user, before these
# settings) would keep that owner, and earlyoom couldn't write what it stopped there. The list of stops starts empty.
restart_fresh() {
  $SUDO systemctl stop earlyoom || true
  $SUDO rm -rf "$root/run/earlyoom" "$root/run/private/earlyoom"
  # A guard that failed before may have used up its starts: systemd would refuse this one.
  $SUDO systemctl reset-failed earlyoom >/dev/null 2>&1 || true
  $SUDO systemctl start earlyoom || true
  started=true
}

# earlyoom runs and keeps running. One that can't start (a missing user, wrong settings) is "active" for a moment after
# each start, until systemd gives up restarting it.
running() {
  local pid
  if $started; then sleep "$settle"; fi
  $SUDO systemctl is-active --quiet earlyoom || return 1
  pid=$($SUDO systemctl show -p MainPID --value earlyoom 2>/dev/null) || return 1
  if $started; then sleep "$settle"; fi
  [ "${pid:-0}" != 0 ] && $SUDO systemctl is-active --quiet earlyoom \
    && [ "$($SUDO systemctl show -p MainPID --value earlyoom 2>/dev/null)" = "$pid" ]
}

started=false

if $first; then
  step "Setting up the memory guard (earlyoom)"
  install_files
  # One memory guard: systemd-oomd stops whole groups of processes, such as an agent's terminal with its harness, and
  # only after programs have been stalled for a while.
  for unit in systemd-oomd.service systemd-oomd.socket; do
    if $SUDO systemctl cat "$unit" >/dev/null 2>&1; then
      $SUDO systemctl disable --now "$unit" >/dev/null 2>&1 || true
      $SUDO systemctl mask "$unit" >/dev/null 2>&1 || true
      echo "Switched off $unit: earlyoom is the memory guard."
    fi
  done
  $SUDO systemctl enable earlyoom >/dev/null 2>&1 || true
  restart_fresh
elif [ "$(hash_of "$conf")" = "$($SUDO cat "$state" 2>/dev/null)" ]; then
  # The Manager's guard runs, or it stopped with an error (nobody stops it that way): it keeps running. One stopped on
  # the Runner stays stopped.
  keep=false
  if $SUDO systemctl is-active --quiet earlyoom || $SUDO systemctl is-failed --quiet earlyoom; then keep=true; fi
  if ! has_user || ! same "$conf" "$settings" || ! same "$hook" "$hook_script" || ! same "$dropin" "$dropin_text"; then
    step "Updating the memory guard's settings"
    install_files
    if $keep; then restart_fresh; fi
  elif $SUDO systemctl is-failed --quiet earlyoom; then
    step "Starting the memory guard again: earlyoom had stopped with an error"
    restart_fresh
  fi
else
  echo "earlyoom's settings were changed on this Runner: left as they are."
fi

if running; then
  echo "Memory guard: earlyoom $(earlyoom -v 2>&1 | head -n 1 | sed 's/^earlyoom //') is running."
elif $started; then
  echo "WARNING: earlyoom doesn't keep running: no memory guard."
  $SUDO systemctl status earlyoom --no-pager -l 2>&1 | tail -n 8 || true
else
  echo "earlyoom isn't running on this Runner: left as it is (no memory guard)."
fi
