#!/bin/bash
# Switch the Gigabyte M28U and Dell P2423DE back to the PC (DisplayPort) and wake the PC.
# Runs on the Mac (Apple Silicon). Needs:  brew install m1ddc wakeonlan
#
# 1. Wake-on-LAN packet: wakes the PC if it is asleep.
# 2. DDC/CI: switches the monitors to DisplayPort.
# 3. HTTP call to Command Center on the PC: turns the PC screens on (Windows may have
#    turned them off while the Mac had the monitors, and nothing else would wake them).
set -u

PC_HOST="192.168.1.10"                   # PC's IP address
PC_MAC="00:00:00:00:00:00"               # MAC address of the PC's network card
PC_PORT=47124                            # remoteControl.port in the PC's settings.json
PC_TOKEN="PASTE_TOKEN_HERE"              # remoteControl.token in the PC's settings.json
WAKE_WAIT_SECONDS=30                     # how long to keep trying while the PC wakes up

M1DDC="$(command -v m1ddc || echo /opt/homebrew/bin/m1ddc)"
WAKEONLAN="$(command -v wakeonlan || echo /opt/homebrew/bin/wakeonlan)"
DP=15  # 0x0F = DisplayPort on both monitors

# "Name in m1ddc display list" -> input code
TARGETS=(
  "M28U|$DP"
  "P2423DE|$DP"
)

status=0

# 1. Wake the PC (harmless if it is already awake).
if [ -x "$WAKEONLAN" ]; then
  "$WAKEONLAN" "$PC_MAC" >/dev/null && echo "Wake-on-LAN sent to $PC_MAC"
else
  echo "wakeonlan not found. Install it with: brew install wakeonlan" >&2
  status=1
fi

# 2. Switch the monitors.
if [ ! -x "$M1DDC" ]; then
  echo "m1ddc not found. Install it with: brew install m1ddc" >&2
  exit 1
fi

LIST="$("$M1DDC" display list 2>&1)"

# Gigabyte first: its KVM moves keyboard and mouse together with the input.
for target in "${TARGETS[@]}"; do
  name="${target%%|*}"
  input="${target##*|}"
  # Lines look like: [1] M28U (UUID)
  num="$(echo "$LIST" | grep -i -- "$name" | head -n1 | sed -E 's/^\[([0-9]+)\].*/\1/')"
  if ! [[ "$num" =~ ^[0-9]+$ ]]; then
    echo "Display '$name' not found. m1ddc sees:" >&2
    echo "$LIST" >&2
    status=1
    continue
  fi
  if "$M1DDC" display "$num" set input "$input" >/dev/null; then
    echo "$name (display $num) -> input $input"
  else
    echo "Failed to switch $name (display $num)" >&2
    status=1
  fi
done

# 3. Ask Command Center to switch to the PC and wake the screens.
#    Retry while the PC wakes from sleep. 202 = accepted.
deadline=$((SECONDS + WAKE_WAIT_SECONDS))
while :; do
  code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 -X POST \
    -H "Authorization: Bearer $PC_TOKEN" "http://$PC_HOST:$PC_PORT/monitors/pc")"
  if [ "$code" = "202" ]; then
    echo "PC woke its screens"
    break
  fi
  if [ "$code" = "401" ]; then
    echo "PC rejected the token. Copy remoteControl.token from the PC's settings.json." >&2
    status=1
    break
  fi
  if [ "$SECONDS" -ge "$deadline" ]; then
    echo "PC did not answer within $WAKE_WAIT_SECONDS s (last HTTP code: $code)" >&2
    status=1
    break
  fi
  sleep 2
done

exit $status
