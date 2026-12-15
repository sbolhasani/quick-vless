#!/bin/sh
# Entrypoint of the xray container.
#
# Runs Xray from the config the management app generates, and restarts it when the app
# changes the config's structure (for example a profile switch). User changes alone don't
# restart Xray: the app applies those through Xray's API.
#
#   config.json       written by the app — the config Xray runs
#   structure.sha256  written by the app — changes only when Xray needs a restart
#   running.sha256    written here once Xray has stayed up with that structure
set -u

R=/etc/xray/runtime
CONFIG="$R/config.json"
WANTED="$R/structure.sha256"
RUNNING="$R/running.sha256"
TOKEN="$R/restart.request"
ACK="$R/restart.applied"
HOLD="$R/routing.hold"
HOLD_ACK="$R/routing.hold.applied"
INSTANCE="$R/running.instance"
mkdir -p "$R"
xray version | head -n 1 > "$R/core.version.tmp"
mv "$R/core.version.tmp" "$R/core.version"
rm -f "$RUNNING" "$ACK" "$INSTANCE" "$HOLD_ACK"
printf '2\n' > "$R/routing.launcher"
pid=""

# Sleep in the background so a stop signal is handled straight away.
nap() {
  sleep "$1" &
  wait $!
}

stop() {
  if [ -n "$pid" ]; then
    kill "$pid" 2>/dev/null
    wait "$pid" 2>/dev/null
  fi
  rm -f "$RUNNING" "$ACK" "$INSTANCE"
  exit 0
}
trap stop TERM INT

# Acknowledge a hold only at a safe point: no process is being started.
# The app cannot modify config or restart metadata until it receives this token.
ack_hold() {
  hold_token=$(cat "$HOLD" 2>/dev/null || true)
  if [ -n "$hold_token" ]; then
    printf '%s\n' "$hold_token" > "$HOLD_ACK.tmp"
    mv "$HOLD_ACK.tmp" "$HOLD_ACK"
  fi
}

while true; do
  while [ -f "$HOLD" ] || [ ! -f "$CONFIG" ] || [ ! -f "$WANTED" ]; do
    ack_hold
    nap 1
  done
  want=$(cat "$WANTED")
  token=$(cat "$TOKEN" 2>/dev/null || true)
  rm -f "$RUNNING" "$ACK" "$INSTANCE"
  echo "xray-run: starting Xray (structure $(echo "$want" | cut -c1-12))"
  xray run -config "$CONFIG" &
  pid=$!

  nap 3
  if kill -0 "$pid" 2>/dev/null; then
    printf '%s\n' "$token" > "$ACK"
    printf '%s-%s\n' "$(date +%s)" "$pid" > "$INSTANCE"
    echo "$want" > "$RUNNING"
  fi

  while kill -0 "$pid" 2>/dev/null && [ "$(cat "$WANTED" 2>/dev/null)" = "$want" ] && [ "$(cat "$TOKEN" 2>/dev/null || true)" = "$token" ]; do
    ack_hold
    nap 2
  done

  if kill -0 "$pid" 2>/dev/null; then
    echo "xray-run: the config structure changed — restarting Xray"
    kill "$pid" 2>/dev/null
    wait "$pid" 2>/dev/null
  else
    wait "$pid" 2>/dev/null
    echo "xray-run: Xray exited with status $? — restarting it"
  fi
  rm -f "$RUNNING" "$ACK" "$INSTANCE"
  pid=""
  nap 1
done
