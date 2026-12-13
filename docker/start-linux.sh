#!/usr/bin/env bash
set -euo pipefail

GAME_DIR="${RAFT_GAME_DIR:-/data/raft}"
SAVE_DIR="${RAFT_SAVE_PATH:-/data/saves}"
WORLD_NAME="${RAFT_WORLD:-DedicatedServer}"
CONTROL_PORT="${RAFT_CONTROL_PORT:-27099}"

export WINEDLLOVERRIDES="winhttp=n,b"
export WINEDEBUG="${WINEDEBUG:--all}"
export RAFT_DEDICATED=1

graceful_stop() {
  echo "[Linux] Signal received — sending graceful stop..."
  dotnet /app/RaftServerLauncher.dll --port "$CONTROL_PORT" --send "stop" || true
  wait "$SERVER_PID" 2>/dev/null || true
  exit 0
}

trap graceful_stop SIGINT SIGTERM

# Note: Steam client (Windows version under the same WINEPREFIX) must be logged in
# with an account owning Raft so SteamUser.GetAuthSessionTicket() -> PlayFab login succeeds.
dotnet /app/RaftServerLauncher.dll \
  --game-dir "$GAME_DIR" \
  --save-path "$SAVE_DIR" \
  --world "$WORLD_NAME" \
  --port "$CONTROL_PORT" \
  "$@" &

SERVER_PID=$!
wait "$SERVER_PID"
