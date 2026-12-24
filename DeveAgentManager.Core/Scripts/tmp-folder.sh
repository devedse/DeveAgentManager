#!/usr/bin/env bash
# DeveAgentManager: /tmp on disk, cleaned up after a day or two (part of every setup, after memory-guard.sh). Runs as the
# Runner Account over SSH.
#
# Debian 13 keeps /tmp in memory (systemd's tmp.mount, up to half of it). Agents fill it with gigabytes of scratch files,
# and Runners usually have little memory and no swap. Without that mount /tmp is a folder on disk. It moves at the next
# restart: agents, terminals and the desktop have files and sockets open in it.
#
# Both parts are set once. A /tmp with settings of its own (/etc/fstab, a changed tmp.mount), one put back in memory later
# and a changed or removed cleanup rule stay as they are.
set -euo pipefail

# Tests only: a scratch directory that stands in for /.
root="${DAM_TMP_FOLDER_ROOT:-}"
state="$root/var/lib/deveagentmanager"
# Read before Debian's own tmp.conf, whatever folder that is in: for /tmp the first rule counts. /var/tmp keeps its own.
rule="$root/etc/tmpfiles.d/deveagentmanager-tmp.conf"

if [ "$(id -u)" -eq 0 ]; then
  SUDO=""
elif sudo -n true 2>/dev/null; then
  SUDO="sudo -n"
else
  echo "ERROR: $(whoami) needs passwordless sudo to set up /tmp." >&2
  exit 10
fi

if ! command -v systemctl >/dev/null 2>&1 || [ ! -d "$root/run/systemd/system" ]; then
  echo "This machine doesn't run systemd: /tmp stays as it is."
  exit 0
fi
$SUDO install -d -m 0755 "$state" "$(dirname "$rule")"

if ! $SUDO test -f "$state/tmp-cleanup"; then
  $SUDO tee "$rule" >/dev/null <<'RULE'
# DeveAgentManager (tmp-folder.sh): systemd deletes files in /tmp that weren't used for 2 days; it looks once a day. Not 1
# day: Linux records reads of a file on disk only once a day, so a file used an hour ago could be deleted. A restart
# doesn't empty /tmp. Setup writes this file once: change or delete it as you like.
q /tmp 1777 root root 2d
RULE
  $SUDO chmod 0644 "$rule"
  $SUDO touch "$state/tmp-cleanup"
fi
if $SUDO test -f "$rule"; then echo "Cleanup: files in /tmp that weren't used for $($SUDO awk '$2 == "/tmp" { print $6 }' "$rule") are deleted."; fi

if [ "$(stat -f -c %T /tmp)" != tmpfs ]; then
  echo "/tmp is on disk."
  exit 0
fi

property() { systemctl show -p "$1" --value tmp.mount 2>/dev/null || true; }

if [ "$(property LoadState)" != masked ]; then
  if $SUDO test -f "$state/tmp-on-disk"; then
    echo "/tmp was put back in memory on this Runner: left as it is."
    exit 0
  fi
  # Only the system's own mount: one from /etc/fstab or /etc/systemd is someone's choice.
  unit="$(property FragmentPath)"
  if [ -n "$(property DropInPaths)" ] || { [ "$unit" != /usr/lib/systemd/system/tmp.mount ] && [ "$unit" != /lib/systemd/system/tmp.mount ]; }; then
    echo "/tmp is in memory by this Runner's own settings: left as it is."
    exit 0
  fi
  if ! $SUDO systemctl mask tmp.mount; then
    echo "WARNING: /tmp couldn't be moved to disk: it stays in memory."
    exit 0
  fi
  $SUDO touch "$state/tmp-on-disk"
fi

# The system's own restart signal, which Restart's badge and the Runner page show. A restart clears it.
$SUDO sh -c 'touch "$1/reboot-required"; grep -qxF tmp-on-disk "$1/reboot-required.pkgs" 2>/dev/null || echo tmp-on-disk >> "$1/reboot-required.pkgs"' sh "$root/var/run"
echo "/tmp moves from memory to disk when the Runner restarts, which clears what is in it now."
