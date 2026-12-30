---
name: setup
description: Prepare a repository for the issue agent - writes the project profile `.claude/issue-agent.md`, creates the GitHub labels, and shows what to add to Command Center. Use for "/issue-agent:setup", or when a project should start to work on issues with agents.
---

# Set up a project

Run in the main folder of the repository. Safe to run again: it changes only what is missing or wrong.

1. **Check** `gh auth status` and the repo: `gh repo view --json nameWithOwner,visibility,defaultBranchRef`. No GitHub repo → stop and say so.
   A public repo → warn: strangers can write issues there, and an agent builds what an issue says.
2. **Read the project**: README, CLAUDE.md, package or build files, CI workflows, `.env.example`. Find out how to install, check, start and test it.
   Read only the names in `.env` files, never print a value.
3. **Try the commands** you found for install and checks. Write only commands that ran. A check that already fails: say so in the profile.
4. **Ask** what you could not find out, all in one message with a recommended answer for each. Always ask these two:
   - How to publish after the owner's yes: open a pull request (recommended), or merge into the main branch?
   - What is risky in this project (money, login, user data, migrations)?
5. **Write `.claude/issue-agent.md`** with the sections of `${CLAUDE_PLUGIN_ROOT}/examples/issue-agent.md`. Short, only what is special about this project,
   no secrets. A profile exists → show the changes you suggest and wait for a yes.
6. **Make sure git keeps it**: `git check-ignore .claude/issue-agent.md .claude/settings.json` must print nothing. `.claude/worktrees/` should be ignored.
7. **Create the labels** that are missing (`gh label list`): `agent ready`, `in progress`, `input needed`.
8. **Plugin for everyone**: `.claude/settings.json` has no `issue-agent@command-center` → suggest
   `claude plugin install issue-agent@command-center --scope project`.
9. **Auto-merge, only if the owner wants it**: Command Center can merge small issues without them. Suggest `.claude/auto-merge.json` from
   `${CLAUDE_PLUGIN_ROOT}/examples/auto-merge.json`. Put every place in `riskyPaths` / `riskyCode` where a bug costs money, data, access or trust, and go through the
   list with the owner. A project without automated tests should not use it.
10. **Finish** with:
   - the files to commit. They must be on the main branch before the first agent starts: a new worktree has only committed files. Commit and push only
     after a yes.
   - the block for Command Center, filled in. It goes into `agentQueue.projects` in `%APPDATA%\CommandCenter\settings.json`; then press Reload:
     ```json
     { "repo": "<owner/name>", "folder": "<absolute path with \\>", "startPrompt": "/issue-agent:work #{issue}" }
     ```
     Do not edit that file yourself: it holds tokens.
   - a small first issue to try by hand with `/issue-agent:work #N`, before the label `agent ready` is used.

Never add `agent ready` to an issue yourself.
