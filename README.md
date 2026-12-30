# Command Center

Windows desktop app (.NET 9, WPF) for desk, home and 3D-printer controls.
Starts with Windows in the tray, runs actions from global shortcuts, and shows status.

Built for one desk (two monitors, a KVM and a Mac), so expect to change `settings.json` for yours. The parts that work anywhere:
the [Claude Code status](#claude-code-status), the [phone dashboard](#phone-dashboard) and the
[agent queue](#agents-queue-for-github-issues) for GitHub issues.

## Security: read this first

- **Trusted home network only.** The app listens on port 47124 on all network cards, with plain HTTP. The data needs a token, but
  someone on the same network could read the token on its way. `GET /hello` tells the PC's name without a token.
  Never open the port to the internet. Turn it off with `"remoteControl": { "enabled": false }`.
- **The agent queue runs code on your PC from issue text.** It starts Claude Code in `auto` permission mode. In a public
  repository strangers can write that text, and the author can still change it after you set the label. Use the queue only for
  repositories where you trust everyone who can write issues.
- **Secrets stay in `%APPDATA%\CommandCenter`**, never in the code.

## Features (v0.1)

- **Monitor switching over DDC/CI.** One shortcut moves both monitors (and the Gigabyte KVM's
  keyboard/mouse) to the Mac. Another brings them back.
- **Return watch.** After "Switch to Mac", the app keeps reading the Gigabyte's input. When it
  is back on the PC, the app moves the Dell back too.
- **Claude Code status in the tray.** The tray icon shows what Claude Code is doing (see below).
- **Project search.** Type a project name in the box at the top. Enter opens it in VS Code.
- Tray icon with all actions, start with Windows, single instance, activity log.

| Shortcut | Action |
|---|---|
| `Ctrl+Alt+M` | Switch to Mac: Gigabyte → USB-C (`0x10`), Dell → HDMI (`0x11`) |
| `Ctrl+Alt+P` | Switch to PC: both → DisplayPort (`0x0F`) |
| `Alt+T` | Open Command Center (action `app.open`) |

On the Mac, use [`mac/switch-to-pc.sh`](mac/README.md) to switch back.

## Project search

`Alt+T` (or the tray icon) opens the window with the cursor in the search box.

- Lists only the folders directly inside your projects folder (hidden and `.name` folders are left out).
- Every typed word must match the name: whole name > start of name > start of a word
  (`center`, `Mirror`) > anywhere > letters in order (`cmdc` → `command-center`) > small typo
  (`weatherstations` → `weatherstation`: 1 typo allowed from 5 letters, 2 from 9).
- `↑` `↓` choose, `Enter` or a click opens the project in VS Code and hides the window.
  `Esc` clears the text, a second `Esc` hides the window.
- The folder list is read again each time the window opens.
- VS Code is found from the `code` command on PATH, or the default install folders.

Settings: `"projects": { "root": "D:\\projects" }`. Default: the `projects` folder in your user folder.

## Claude Code status

| Tray icon | Meaning |
|---|---|
| App icon | No Claude session is active |
| Blue dot | Claude is working |
| **Flashing orange "!"** | Claude needs you (permission prompt, question, plan approval) |
| Steady orange dot | Still needs you, but you clicked the icon |
| Green dot | Claude finished. Click the icon to clear it |

- Left-click the icon to stop the flashing and clear "done". A new question starts the flashing again.
- Right-click shows each session (project folder, state, how long ago).
- With several sessions, the most urgent state wins: needs you > done > working.
- "Working" with no event for 20 min turns idle (crashed or closed session).
  "Done" and "needs you" turn idle after 8 h.

How it works: Claude Code hooks in `~/.claude/settings.json` (`UserPromptSubmit`, `PreToolUse` for
`AskUserQuestion|ExitPlanMode`, `PostToolUse`, `Notification`, `Stop`, `SessionEnd`) run
`bash "C:/Users/<you>/AppData/Local/Programs/CommandCenter/claude-status-hook.sh"`.
The script writes the latest event of each session to `%APPDATA%\CommandCenter\claude\sessions\<id>.json`.
The app reads that folder every second. The script always exits 0, so it never blocks Claude.

Settings: `"claudeStatus": { "enabled": true, "flashIntervalMs": 500 }`.

On Windows 10, new tray icons go to the hidden `^` area. Drag the icon onto the taskbar once.

## Agents (queue for GitHub issues)

The AGENTS section starts Claude Code background agents for the issues of one or more GitHub repositories and shows what each one does.
**It is off until you switch it on.** The switch is saved, so it stays on after a restart of the app.

- Put the label **`agent ready`** on an issue. There is one queue for all projects. Order: `priority: P1`, `P2`, `P3`,
  no priority; then the oldest issue.
- The app sets `in progress`, removes `agent ready` and runs `claude --bg -n issue-<N> --permission-mode auto "<startPrompt>"`
  in the project folder. One start at a time.
- **Parallel**: how many agents work at the same time. **Open at most**: working + waiting for you; at this number no new
  agent starts. Both count all projects together. Lower numbers never stop a running agent, and neither does switching the queue off.
- Each project has its own switch. Off: no new agents there; its running agents go on and still count.
- **Open** opens the session in a terminal, where you answer and approve. The app never answers or approves, and merges only with
  [auto-merge](#auto-merge-small-issues-without-you).

| Row | Meaning |
|---|---|
| Orange | Needs you: a question, a permission prompt, the approval at the end |
| Teal | Working |
| Grey | In the queue, or stopped |
| Green | Finished (the last 5 ended sessions are shown) |
| Red | Ended with an error |

Claude reports "done" after every finished turn, so the app also looks at the issue: still open with `in progress` or
`input needed` = needs you. Sessions belong to an issue by name (`issue-12`) or worktree folder (`issue-12-…`), so agents
you start by hand are shown and counted too.

If a start goes wrong, that project switches itself off and says why in ACTIVITY; the other projects go on. The queue does not look at your Claude usage limits.
It reads Claude's list every 10 s and GitHub every 60 s, only while the queue is on or the window is open.
Needs `claude` and `gh`, both signed in. `ANTHROPIC_API_KEY` is not passed on, so agents use the subscription.

Settings (press Reload after a change):

```json
"agentQueue": {
  "enabled": false, "maxWorking": 1, "maxOpen": 3,
  "projects": [
    { "repo": "me/my-app", "folder": "D:\\projects\\my-app" },
    { "repo": "me/my-site", "folder": "D:\\projects\\my-site", "startPrompt": "/my-own-skill #{issue}" }
  ]
}
```

Each project can also have `enabled` (true), `startPrompt` (`/issue-agent:work #{issue}`, the first message of the agent),
`readyLabel` (`agent ready`) and `permissionMode` (`auto`). The folders must not be inside each other.
Settings of older versions, with `repo` and `folder` directly in `agentQueue`, become the first project.

### Auto-merge: small issues without you

**Off at first.** The app can merge a small, clear issue without your approval, e.g. at night. A program decides, not the agent.

1. The project has a gate file `.claude/auto-merge.json` on its main branch ([example](plugin/issue-agent/examples/auto-merge.json)): size limits, risky places, checks.
2. Press **Allow merge** in the issue's row. An issue that can never merge as it is written now, e.g. size M, has no button and shows the reason. The app checks at once if the issue is clear enough (`Size: S`, a `Files:` line, acceptance criteria, nothing that
   needs your decision) and says in ACTIVITY what is missing. If the issue text changes later, the permission is void.
3. The agent works as always. When it asks for approval, the app builds **one commit** from its files on top of the newest main branch and checks exactly that commit in a
   folder of its own (`%LOCALAPPDATA%\CommandCenter\checks`):
   - size, only files the issue names, no risky place, no risky code (whole files are searched), no removed or skipped test;
   - the project's checks, run by the app, not by the agent;
   - a separate reviewer without write access, started by the app;
   - what the agent reported: tester result, no open problem.
4. All good and the switch **Merge allowed issues when every check passes** is on: the app pushes that commit (never with force), closes the issue, stops the agent and
   removes its worktree. Anything else, also an error or a doubt: it asks you, with the reasons in the row and as a comment on the issue.

**Start with the switch off**: the app then says "would merge", and you see if you agree. An old "would merge" is not merged when you switch it on; take the permission back and
give it again for a new check. `"maxMergesPerDay": 10` in `agentQueue` limits all projects together. Each merge is one commit, so `git revert` undoes it.
History: `%APPDATA%\CommandCenter\agents\auto-merge.jsonl`.

What it cannot do:

- The agent runs as your Windows user. The plugin's hook stops its pushes while the app is in charge, which prevents mistakes, but it is not a wall.
- The tester's result comes from the agent. Risky places and the checks do not depend on it.
- It does not know if a change is a good idea. Never connect the main branch to an automatic release if you use this.

### The agent itself: `issue-agent` plugin

The app only starts agents. What an agent does is in the Claude Code plugin [`plugin/issue-agent`](plugin/issue-agent/skills/work/SKILL.md):

1. reads the issue, works in its own git worktree, asks its questions first;
2. builds, runs the project's checks, and has a `tester` and a `reviewer` agent look at the result;
3. asks you once for approval. The agent publishes nothing before your yes.

Everything special about your project is in one file, `.claude/issue-agent.md` in your repository: checks, how to run and test the app, what is risky,
how to publish. Start from [the example](plugin/issue-agent/examples/issue-agent.md).

**Add a project**, in its folder:

```powershell
claude plugin marketplace add Rodeck/command-center --scope project
claude plugin install issue-agent@command-center --scope project
```

Then start `claude` there and run `/issue-agent:setup`. It reads the project, asks what it cannot find out, writes the profile, creates the labels and
shows the block for `agentQueue.projects`. Commit `.claude/issue-agent.md` and `.claude/settings.json` before the first agent starts.

## Phone dashboard

A phone on the same network shows every Claude session as a tile: session title, repo · branch,
state (needs you / working / done / idle), the current tool or why Claude waits, and how long ago.

- Open `http://<pc ip>:47124/#token=<remoteControl.token>` once. The token is saved on the phone and
  removed from the address bar. The log shows the URL at start ("Phone dashboard: ...").
- Tap the page to go full screen. It asks the PC for data every 2 s.
- Title: the newest `custom-title` (from `/rename`) or `ai-title` in the session transcript. Until
  Claude names the session, the tile shows the project folder.
- Repo and branch come from the `.git` folder of the session's folder (worktrees too). Repo name is
  the last part of the `origin` URL, else the folder name.
- **PC IP changed:** after 3 failed calls the page tries the addresses it knew, then
  `pc`, `pc.local`, `pc.lan`, then every address in the same `/24` network. It keeps running from
  the new address. A full page reload at a new IP needs the new URL (or a fixed IP for the PC in the router).
- Server routes (same port as remote control): `GET /` page and `GET /hello` without token,
  `GET /api/claude` with token. All answers allow any origin, preflight allows only `GET`.

- **Screen off:** with no keyboard/mouse input on the PC for `phoneDashboard.screenOffAfterIdleSeconds`
  (default 300, 0 = never), or no answer from the PC for 1 min, the page goes black (the Android app also
  sets the backlight to minimum). The next input brings it back within about 2 s. A tap shows it for 1 min.
- **Footer values** (`phoneDashboard.stats`, shown as pills): Prometheus metrics read with `ssh <sshHost> curl <url>`, using
  your SSH keys. Polled only while a phone has the page open. Example (players on a game server):
  `{ "label": "Players online", "sshHost": "my-server", "url": "http://127.0.0.1:9464/metrics",
  "metric": "game_online_players{kind=\"player\"}", "pollSeconds": 30 }`.
- An open page reloads itself when the PC app serves a newer version of it.
- **Tasks** (EnchNotes, my own notes app; off by default): two rows of small labels above the footer. Row 1 "Today": open todo items due today
  and late ones (orange border). Row 2: the rest due by the end of this month. A row that does not fit scrolls
  like a news ticker. Items without a due date are left out.
  Read from the EnchNotes MCP server (`list_todo_lists`, `get_todo_list`) every `enchNotes.pollMinutes`
  (default 5) while a phone has the page open.
  Sign in once: tray menu → **Connect EnchNotes**. It uses OAuth in the browser (the app registers itself,
  PKCE, a one-time redirect to `127.0.0.1`), with scope `read` only. The token is refreshed by itself and kept in
  `%APPDATA%\CommandCenter\enchnotes-token.json`. Settings:
  `"enchNotes": { "enabled": true, "server": "https://notes.example.com", "pollMinutes": 5 }`.

Set up with adb (tried on a Galaxy S21): landscape lock
`settings put system accelerometer_rotation 0` + `user_rotation 1`, screen on while charging
`settings put global stay_on_while_plugged_in 7`, no dimming `settings put system screen_off_timeout 2147483647`
("stay on" alone still dims the screen after the timeout).

### Android launcher app (`android/`)

A small app that shows the dashboard full screen in landscape and keeps the screen on while it is open.
On start it tries the last PC address, then every address of the phone's Wi-Fi network
that answers `GET /hello` as Command Center. So it also works after the PC's IP changed and the phone restarted.

```powershell
.\android\build.ps1        # no Gradle: aapt2 + javac + d8 + apksigner from the Android SDK
adb -s <phone> install -r android\build\command-center-dashboard.apk
adb -s <phone> shell am start -n com.commandcenter.dashboard/.MainActivity --es token <remoteControl.token>
```

Extras: `--es url http://<ip>:47124` sets the address, `--ez pin true` asks to put an icon on the home screen.
Keep `android\build\debug.keystore`: an update signed with another key will not install over the old app.

## Install / update

```powershell
.\scripts\install.ps1
```

Builds a Release version to `%LOCALAPPDATA%\Programs\CommandCenter`, adds it to Windows
startup (`HKCU\...\Run`, starts in the tray), and starts it.

## Settings

`%APPDATA%\CommandCenter\settings.json` (open it from the app, then press **Reload**).

- `monitorProfiles`: lists of `{ model, input, label }`. `model` is the name from the monitor's
  DDC capabilities (shown in the Displays panel). `input` is the VCP `0x60` code.
- `monitorProfiles[].requests`: HTTP calls made after the switch, e.g.
  `{ "method": "POST", "url": "http://<mac>:47123/monitors/mac", "bearerToken": "...", "delayMs": 0 }`.
  Used to make the Mac wake its displays. Keep tokens only in `settings.json`, not in the code.
- `returnWatch`: which monitor to watch and which profile to run when it is back on the PC.
- `hotkeys`: `{ "keys": "Ctrl+Alt+M", "action": "monitors.mac" }`. Actions are `monitors.<profile id>`.

Log: `%APPDATA%\CommandCenter\logs\app.log`.

## Monitor notes (measured on this PC)

| Monitor | DDC/CI | PC input | Mac input |
|---|---|---|---|
| Gigabyte M28U | yes | DP `0x0F` | USB-C `0x10` (it reports wrong codes in its capabilities) |
| Dell P2423DE | yes | DP `0x0F` | HDMI `0x11` |
| Acer K242HL | no | – | – |

- Keep **Auto Input Switch off** in the Gigabyte menu, or it jumps back to the Mac.
- After switching back, the Gigabyte USB hub needs ~5 s before keyboard and mouse work. That is
  the monitor, not the app.
- After "Switch to PC" (by hand or by the return watch), the app turns the PC's screens on
  (power request "display required" for 10 s, plus a 1-pixel mouse nudge). Without it, screens that
  Windows turned off while the Mac had them stay black, because keyboard and mouse may still be on the Mac.
- Gigabyte Control Center (GCC) shows "A new device has been found … (ucMonitor.Sidekick)" when the
  monitor comes back. That is GCC, not this app.

## Development

```powershell
dotnet build
dotnet test
```

Code layout: `Displays/` (DDC/CI), `Features/MonitorSwitch/`, `Features/ClaudeStatus/`, `Features/AgentQueue/`, `Features/EnchNotes/`, `Features/PhoneDashboard/`, `Core/` (shortcuts, autostart, log),
`Settings/`, `ViewModels/`, `Themes/`.

## License

[MIT](LICENSE)
