#!/usr/bin/env bash
set -euo pipefail

GAME_DIR="${RAFT_GAME_DIR:-/data/raft}"
SAVE_DIR="${RAFT_SAVE_PATH:-/data/saves}"
WORLD_NAME="${RAFT_WORLD:-DedicatedServer}"
CONTROL_PORT="${RAFT_CONTROL_PORT:-27099}"

export WINEDLLOVERRIDES="winhttp=n,b"
export WINEDEBUG="${WINEDEBUG:--all}"
export RAFT_DEDICATED=1

# Run in foreground via exec so stdin remains attached for interactive commands
# and SIGINT/SIGTERM are handled directly by RaftServerLauncher (graceful save & stop).
# Note: Steam client (Windows version under the same WINEPREFIX) must be logged in
# with an account owning Raft so SteamUser.GetAuthSessionTicket() -> PlayFab login succeeds.
exec dotnet /app/RaftServerLauncher.dll \
  --game-dir "$GAME_DIR" \
  --save-path "$SAVE_DIR" \
  --world "$WORLD_NAME" \
  --port "$CONTROL_PORT" \
  "$@"
