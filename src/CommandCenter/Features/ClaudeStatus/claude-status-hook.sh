#!/usr/bin/env bash
# Claude Code hook -> Command Center tray status.
# Reads the hook JSON from stdin and writes the latest event of the session to
#   %APPDATA%\CommandCenter\claude\sessions\<session_id>.json
# It must never fail or block Claude, so it always exits 0.

input=$(cat)

# First match only: top-level fields come before tool input/output in the payload.
field() {
    printf '%s' "$input" | grep -o "\"$1\" *: *\"[^\"]*\"" | head -n 1 | sed 's/^"[^"]*" *: *"//; s/"$//'
}

sid=$(field session_id)
event=$(field hook_event_name)
case "$sid" in '' | *[!A-Za-z0-9_-]*) exit 0 ;; esac
[ -n "$event" ] || exit 0

ntype=""
[ "$event" = "Notification" ] && ntype=$(field notification_type)
# "Waiting for your input" after 60 s idle: not news, and it would overwrite "done".
case "$ntype" in idle_prompt | auth_success) exit 0 ;; esac

tool=""
case "$event" in PreToolUse | PostToolUse) tool=$(field tool_name) ;; esac
cwd=$(field cwd)
# The app reads the session title (ai-title / custom-title) from the transcript.
transcript=$(field transcript_path)

dir="${APPDATA:-$HOME/AppData/Roaming}/CommandCenter/claude/sessions"
mkdir -p "$dir" 2>/dev/null || exit 0
printf '{"event":"%s","cwd":"%s","notificationType":"%s","tool":"%s","transcript":"%s"}\n' \
    "$event" "$cwd" "$ntype" "$tool" "$transcript" > "$dir/$sid.tmp" 2>/dev/null \
    && mv -f "$dir/$sid.tmp" "$dir/$sid.json" 2>/dev/null
exit 0
