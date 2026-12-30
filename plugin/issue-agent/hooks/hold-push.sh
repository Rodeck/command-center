#!/usr/bin/env bash
# While Command Center decides about an issue (auto-merge), its agent must not push or merge.
# Command Center writes ~/.issue-agent/<owner>-<repo>/issue-<N>.hold and removes it when the owner decides again.
# This stops mistakes. It is not a wall: the agent runs as the same user.
input=$(cat)
[[ $input =~ (git[^\;\&\|]*[[:space:]]push|merge[:-]main|gh[[:space:]]+pr[[:space:]]+merge) ]] || exit 0
[[ $input =~ worktrees[\\/]+issue-([0-9]+) ]] || [[ $PWD =~ worktrees/issue-([0-9]+) ]] || exit 0
issue=${BASH_REMATCH[1]}
url=$(git remote get-url origin 2>/dev/null) || exit 0
repo=$(sed -E 's#\.git/?$##; s#^.*[:/]([^/:]+)/([^/]+)$#\1-\2#' <<<"$url" | tr '[:upper:]' '[:lower:]')
if [[ -f "$HOME/.issue-agent/$repo/issue-$issue.hold" ]]; then
  echo "Auto-merge is on for issue #$issue, so Command Center publishes it, not you. Do not push or merge in another way. Write the result file and ask for approval as usual. If the owner says yes here: ask them to switch off auto-merge for this issue in Command Center first." >&2
  exit 2
fi
exit 0
