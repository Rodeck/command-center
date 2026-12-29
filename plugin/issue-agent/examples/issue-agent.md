# Issue agent profile

`/issue-agent:setup` writes this file for your project. By hand: copy it to `.claude/issue-agent.md` in your repository and change it.

## Repo
`me/my-app`, main branch `main`.

## Setup
In a new worktree: `npm ci`. Copy `.env.example` to `.env`. Never copy real secrets.

## Checks
Run at the same time: `npm test`, `npm run lint`, `npm run build`.

## Run
`npm run dev -- --port <free port>` in the background. Ready when it prints `listening`.

## Test
Playwright, headless. Log in as `test@example.com` (made by `npm run seed`).
Screenshots: desktop 1440x900 and phone 360x740.

## Risky
Always test size `full`: payments, login and permissions, database migrations, anything that deletes user data.

## Publish
Push the branch and open a pull request with `Closes #N`. Never merge.

## Clean up
Stop the dev server. Remove the worktree after the pull request is merged.
