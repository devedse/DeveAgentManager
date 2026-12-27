# Usage of subscription logins

The Manager shows how much of each Claude, ChatGPT and Grok subscription is used, when it resets and how long it lasts at
this week's pace. Only logins you have *Use* or *Manage* access to are shown. API keys have no such limits.

## Where it shows

- **Usage** page: the Runway (when agents can work with each login, for 12 hours or 7 days), what used it this week, and
  how full past weeks were. A row opens the login's details: its week as a line, its 5-hour windows and its conversations.
- **Top bar**: a gauge with every login. A dot means one is waiting or runs out within a day. Phones have the page in the menu.
- **An agent's toolbar**: its login's 5-hour and weekly use. When there is no room it moves into the ⋮ menu.
- **Continue with** and **New agent**: the weekly use of every login you can choose. *Most room* marks the one with the
  least used; it is never selected by itself.
- **The bell**: a login that runs out within a day while agents use it. Dismissing hides it until the login's next week.

## Where the numbers come from

| Login | Source | How often |
| --- | --- | --- |
| Codex | ChatGPT's usage endpoint, as Codex's own `/status` asks it | every 10 minutes while agents use the login, else every 30 |
| Codex | the limits Codex writes into its session file after a reply | with every agent check (5 seconds) |
| Grok | Grok's billing endpoint, as its own `/usage` asks it | every 10 or 30 minutes, as above |
| Claude | the limits Claude Code gives its status line after a reply | with every agent check |

None of these requests use any of the subscription. The Manager sends them itself with the login it already keeps; Runners
get no new secrets. The two endpoints are not documented for other programs, so they can change. When one refuses or
answers differently, the login keeps its last numbers, its details say what went wrong, and the Manager tries again after
half an hour (or later when the provider asks for that). Readings from running agents continue meanwhile.

### Claude

The Manager's Claude logins are setup tokens, which may not ask for the limits. Claude Code does tell its status line, so
agents with a subscription login start with `claude --settings` and the Manager's status line command
(`~/.deveagentmanager/claude-usage.js` on the Runner). It saves the numbers in `dam-usage.json` in the agent's own Claude
folder and then runs your own status line command, if your settings have one, so that keeps working. No settings file is
changed.

- Without a new reply the saved numbers stay as they are. Claude Code also runs the status line when a 5-hour window ends;
  that repeats the week's old number, which other agents may have passed.
- An agent that was already running when the Manager was updated reports after its next restart.
- A login no agent uses keeps its last reading; the page says how old it is.
- Versions of Claude Code without `--settings` start as before and don't report.

## What the Manager makes of it

- The newest reading of a login counts, from whichever source. After a reset nothing is used until the next reading.
- **An early reset** (a saved reset that was used, or one by the provider) can leave the week's end as it was. The Manager
  recognizes it by the use: it drops by at least 20 points to less than half, and isn't nearly back within 5 hours. That is
  also how it tells a late reading of an idle agent, which the graph leaves out. From then on the pace, *Runs out*, the even
  pace and *What used it* count from the early reset, or from the first reading after it. Smaller lasting drops show in the
  graph and change nothing else.
- **Runs out** assumes the average pace since the week started (over), to the half hour. In the first 12 hours it needs at least
  25% used. Less than two hours before the reset counts as lasting, because the estimate isn't that precise.
- Paid credits: when the provider says work goes on after the limit, the login is not shown as waiting and gives no
  notification.
- **What used it** is an estimate. Providers only report a total, so it is split by the tokens recorded in conversations
  (docs/damagochi.md uses the same counts). Work outside the Manager is spread over them. A switch of login splits a
  conversation between both. pi can use several logins at once without saying which, so its tokens only count when it
  has exactly one.
- Agents and conversations you can't open are added up without their names. Someone with only *Use* access sees the number
  of their own agents, not other people's.
- **Past weeks** show the most that was used at once, so a full week with an early reset counts as full. They are recorded
  from the first reading on. For Codex, the Manager looks once through saved conversations of
  the last six weeks. A session file doesn't name its login: a reading belongs to the login with the same reset time, and
  an older week only counts when all its conversations belong to one login.

Points and token counts are kept for 35 days, 5-hour windows for 35 and weeks for 90.

## Security

- A Runner's reading is untrusted input. It counts only for the login its agent runs with, is bounded in size and must have
  possible values. Codex's login is recognized by the login file its process uses, Claude's by an id in its environment.
- A Codex reading from before the current process started is ignored: another login may have been in use.
- The status line file has numbers and the login's id, no secret.
- The Manager never uses a saved reset ("2 saved resets") or changes anything at the provider.

## Code and checks

`LoginUsageService` stores readings and answers the API (`/api/usage`), `LoginUsageMonitor` asks the providers,
`UsageForecast` has the arithmetic, `Scripts/agent-activity.py` reads on the Runner. In the Portal, `UsageRunway` lays out
the bars and `UsageText` has the wording. `LoginUsageTests` and `UsageRunwayTests` cover them;
`DeveAgentManager.Tests/Browser/login-usage.mts` checks every place that shows usage, on desktops and phones.
