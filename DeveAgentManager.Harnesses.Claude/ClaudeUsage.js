// Written by DeveAgentManager: Claude Code's status line command for agents. Claude Code gives it the subscription's
// limits after every reply; it saves them for the Manager and prints the user's own status line, if they have one.
const fs = require("fs");
const os = require("os");
const path = require("path");
const { spawnSync } = require("child_process");
const config = process.env.CLAUDE_CONFIG_DIR || path.join(os.homedir(), ".claude");

/** The status line Claude Code would show without this one: local project settings win over shared ones, then the user's. */
function ownStatusLine(project) {
  for (const file of [path.join(project, ".claude", "settings.local.json"), path.join(project, ".claude", "settings.json"), path.join(config, "settings.json")]) {
    try {
      const line = JSON.parse(fs.readFileSync(file, "utf8")).statusLine;
      if (line && line.type === "command" && typeof line.command === "string" && line.command.trim()) return line;
    } catch {}
  }
  return null;
}

function save(status) {
  const file = process.env.DAM_USAGE_FILE;
  const account = process.env.DAM_USAGE_ACCOUNT;
  const limits = status.rate_limits;
  if (!file || !account || !limits) return;
  const windows = [["five_hour", 300], ["seven_day", 10080]].flatMap(([name, minutes]) => {
    const limit = limits[name];
    return limit && Number.isFinite(limit.used_percentage)
      ? [{ Minutes: minutes, Used: limit.used_percentage, ResetsAt: Number.isFinite(limit.resets_at) ? Math.round(limit.resets_at) : null }] : [];
  });
  if (!windows.length) return;
  // The status line also runs without a new reply: after switching a mode, or when the 5-hour window ends and only the week
  // is left. That repeats old numbers, which others may have passed. Time spent waiting for replies means a new reading.
  const next = { Account: account, Replies: status.cost?.total_api_duration_ms ?? 0, Windows: windows };
  try {
    const before = JSON.parse(fs.readFileSync(file, "utf8"));
    const known = before.Windows.map(window => JSON.stringify(window));
    if (before.Account === account && before.Replies === next.Replies && windows.every(window => known.includes(JSON.stringify(window)))) return;
  } catch {}
  const temporary = `${file}.${process.pid}`;
  fs.writeFileSync(temporary, JSON.stringify({ At: Date.now() / 1000, ...next }), { mode: 0o600 });
  fs.renameSync(temporary, file);
}

if (process.argv[2] === "settings") {
  // For claude --settings: everything else about the user's status line (its padding) stays.
  console.log(JSON.stringify({ statusLine: { ...ownStatusLine(process.cwd()), type: "command", command: `node "${__filename}"` } }));
} else {
  const input = fs.readFileSync(0, "utf8");
  let status = {};
  try { status = JSON.parse(input); } catch {}
  try { save(status); } catch {}
  const own = ownStatusLine(status.workspace?.project_dir || process.cwd());
  if (own) {
    const shown = spawnSync("sh", ["-c", own.command], { input, encoding: "utf8", stdio: ["pipe", "pipe", "ignore"] });
    process.stdout.write(shown.stdout ?? "");
  }
}
