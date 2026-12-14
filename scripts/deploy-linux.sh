#!/usr/bin/env bash
set -euo pipefail

# ==============================================================================
# Raft Headless Dedicated Server - Linux One-Click Deployment Script
# Supports: Debian 11/12, Ubuntu 22.04/24.04 (x86_64)
# Installs: WineHQ Staging, Xvfb, Screen, .NET 8 Runtime, systemd service,
#           rcon.sh, and raft-console (with auto-start & auto-exit).
# ==============================================================================

SERVER_DIR="${SERVER_DIR:-/opt/raft-server}"
WORLD_NAME="${WORLD_NAME:-1111}"
GAME_MODE="${GAME_MODE:-Normal}"
TRANSPORT="${TRANSPORT:-direct}"
DIRECT_PORT="${DIRECT_PORT:-27015}"
CONTROL_PORT="${CONTROL_PORT:-27099}"
MAX_PLAYERS="${MAX_PLAYERS:-10}"
TARGET_FPS="${TARGET_FPS:-30}"
AUTO_SAVE_MIN="${AUTO_SAVE_MIN:-10}"
PAUSE_EMPTY="${PAUSE_EMPTY:-true}"
PASSWORD="${PASSWORD:-}"
ADMIN_STEAM_IDS="${ADMIN_STEAM_IDS:-}"
EXTRA_ARGS="${EXTRA_ARGS:-}"

if [ "$(id -u)" -ne 0 ]; then
  echo "[ERROR] Please run as root (or via sudo)."
  exit 1
fi

echo "============================================================"
echo "  Raft Headless Dedicated Server - Linux One-Click Deploy"
echo "  Dir: $SERVER_DIR | World: $WORLD_NAME | Transport: $TRANSPORT ($DIRECT_PORT)"
echo "============================================================"

# 1. Detect OS & install dependencies + WineHQ Staging
. /etc/os-release
OS_ID="${ID,,}"
OS_CODENAME="${VERSION_CODENAME:-bookworm}"

export DEBIAN_FRONTEND=noninteractive
dpkg --add-architecture i386
apt-get update -qq
apt-get install -y -qq ca-certificates curl wget gnupg2 xvfb screen unzip

if ! command -v wine >/dev/null 2>&1 || ! wine --version | grep -qiE "wine-(9|10|11|12)"; then
  echo "[1/5] Installing WineHQ Staging (replacing older distro Wine if present)..."
  apt-get remove -y -qq wine wine64 wine32 libwine libwine:i386 2>/dev/null || true
  apt-get autoremove -y -qq || true
  mkdir -pm755 /etc/apt/keyrings
  wget -qO - https://dl.winehq.org/wine-builds/winehq.key | gpg --dearmor --yes -o /etc/apt/keyrings/winehq-archive.key
  if [ "$OS_ID" = "ubuntu" ]; then
    wget -qNP /etc/apt/sources.list.d/ "https://dl.winehq.org/wine-builds/ubuntu/dists/${OS_CODENAME}/winehq-${OS_CODENAME}.sources"
  else
    wget -qNP /etc/apt/sources.list.d/ "https://dl.winehq.org/wine-builds/debian/dists/${OS_CODENAME}/winehq-${OS_CODENAME}.sources"
  fi
  apt-get update -qq
  apt-get install -y -qq --install-recommends winehq-staging
  apt-get clean
else
  echo "[1/5] WineHQ already installed: $(wine --version)"
fi

# 2. Install lightweight .NET 8 Runtime
if ! command -v dotnet >/dev/null 2>&1; then
  echo "[2/5] Installing .NET 8 Runtime into /opt/dotnet..."
  curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
  chmod +x /tmp/dotnet-install.sh
  /tmp/dotnet-install.sh --runtime dotnet --channel 8.0 --install-dir /opt/dotnet
  ln -sf /opt/dotnet/dotnet /usr/local/bin/dotnet
  rm -f /tmp/dotnet-install.sh
else
  echo "[2/5] .NET already installed: $(dotnet --list-runtimes | head -n 1)"
fi

# 3. Prepare directories & 64-bit Wine prefix
echo "[3/5] Preparing $SERVER_DIR and 64-bit Wine prefix..."
mkdir -p "$SERVER_DIR/saves" "$SERVER_DIR/steam" "$SERVER_DIR/wineprefix"

if [ ! -f "$SERVER_DIR/wineprefix/system.reg" ]; then
  WINEARCH=win64 WINEPREFIX="$SERVER_DIR/wineprefix" WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=d;mshtml=d" \
    xvfb-run -a /usr/bin/wineboot --init || true
fi

# 4. Generate scripts, systemd unit, and raft-console
echo "[4/5] Generating start_steam.sh, run.sh, rcon.sh, systemd service, and raft-console..."

cat > "$SERVER_DIR/start_steam.sh" << EOF
#!/usr/bin/env bash
export WINEARCH=win64
export WINEPREFIX="$SERVER_DIR/wineprefix"
export WINEDEBUG=-all
export WINEDLLOVERRIDES="mscoree=d;mshtml=d"
cd "$SERVER_DIR/steam"
exec xvfb-run -a /usr/bin/wine "$SERVER_DIR/steam/steam.exe" \
  -noverifyfiles -nobootstrapupdate -skipinitialbootstrap -silent -no-browser -nofriendsui
EOF

WINE_SERVER_DIR="Z:${SERVER_DIR//\//\\}"
PASSWORD_ARG=""
if [ -n "$PASSWORD" ]; then
  PASSWORD_ARG="-password \"$PASSWORD\""
fi
ADMIN_ARG=""
if [ -n "$ADMIN_STEAM_IDS" ]; then
  ADMIN_ARG="-admins \"$ADMIN_STEAM_IDS\""
fi

cat > "$SERVER_DIR/run.sh" << EOF
#!/usr/bin/env bash
set -euo pipefail
cd "$SERVER_DIR"
export WINEARCH=win64
export WINEPREFIX="$SERVER_DIR/wineprefix"
export WINEDEBUG=-all
export WINEDLLOVERRIDES="winhttp=n,b;mscoree=d;mshtml=d"
export RAFT_DEDICATED=1
mkdir -p "$SERVER_DIR/saves"

exec xvfb-run -a /usr/bin/wine "$SERVER_DIR/Raft.exe" \\
  -batchmode -nographics -dedicated \\
  -logFile "${WINE_SERVER_DIR}\\raft_unity.log" \\
  -world "$WORLD_NAME" \\
  -create-if-missing true \\
  -gamemode "$GAME_MODE" \\
  -transport "$TRANSPORT" \\
  -direct-port "$DIRECT_PORT" \\
  -max-players "$MAX_PLAYERS" \\
  -fps "$TARGET_FPS" \\
  -autosave "$AUTO_SAVE_MIN" \\
  -pause-empty "$PAUSE_EMPTY" \\
  -hide-host true \\
  -control-port "$CONTROL_PORT" \\
  -save-path "${WINE_SERVER_DIR}\\saves" \\
  -status-file "${WINE_SERVER_DIR}\\server_status.json" \\
  ${PASSWORD_ARG} ${ADMIN_ARG} ${EXTRA_ARGS}
EOF

cat > "$SERVER_DIR/rcon.sh" << EOF
#!/usr/bin/env bash
CMD="\${1:-status}"
exec 3<>/dev/tcp/127.0.0.1/${CONTROL_PORT} || { echo "Server control port unreachable"; exit 1; }
printf '%s\n' "\$CMD" >&3
while IFS= read -r line <&3; do
  line="\${line%\$'\\r'}"
  [ "\$line" = "---END---" ] && break
  echo "\$line"
done
exec 3>&-
EOF

cat > /etc/systemd/system/raft-server.service << EOF
[Unit]
Description=Raft Headless Dedicated Server (${TRANSPORT})
After=network.target

[Service]
Type=simple
WorkingDirectory=$SERVER_DIR
ExecStart=$SERVER_DIR/run.sh
ExecStop=-$SERVER_DIR/rcon.sh stop
Restart=on-failure
RestartSec=5
TimeoutStopSec=25

[Install]
WantedBy=multi-user.target
EOF

cat > /usr/local/bin/raft-console << EOF
#!/usr/bin/env bash
set -e
cd "$SERVER_DIR"

# 1. Ensure Steam client daemon is running in Wine
if ! pgrep -fi "steam\\.exe" >/dev/null 2>&1; then
  echo "[raft-console] Steam 未运行，正在后台启动 Steam 客户端..."
  screen -S steam-wine -X quit 2>/dev/null || true
  screen -dmS steam-wine "$SERVER_DIR/start_steam.sh"
  for i in \$(seq 1 15); do
    if grep -q "Logged On" "$SERVER_DIR/steam/logs/connection_log.txt" 2>/dev/null; then
      echo "[raft-console] Steam 登录就绪。"
      break
    fi
    sleep 1
  done
fi

# 2. Auto-start raft-server if stopped
if ! systemctl is-active --quiet raft-server; then
  echo "[raft-console] raft-server 未运行，正在自动启动..."
  systemctl start raft-server
  for i in \$(seq 1 25); do
    if (exec 3<>/dev/tcp/127.0.0.1/${CONTROL_PORT}) 2>/dev/null; then
      exec 3>&-
      break
    fi
    sleep 1
  done
fi

exec dotnet "$SERVER_DIR/RaftServerLauncher.dll" --attach --game-dir "$SERVER_DIR" --port "$CONTROL_PORT" "\$@"
EOF

chmod +x "$SERVER_DIR/start_steam.sh" "$SERVER_DIR/run.sh" "$SERVER_DIR/rcon.sh" /usr/local/bin/raft-console
systemctl daemon-reload
systemctl enable raft-server

# 5. Open firewall port
echo "[5/5] Configuring firewall (${DIRECT_PORT}/tcp)..."
if command -v ufw >/dev/null 2>&1 && ufw status | grep -q "Status: active"; then
  ufw allow "${DIRECT_PORT}/tcp" || true
fi

echo "============================================================"
echo "  Linux server environment & systemd setup complete!"
if [ ! -f "$SERVER_DIR/Raft.exe" ]; then
  echo "  [Next] Upload your Lite server files into $SERVER_DIR"
fi
if [ ! -f "$SERVER_DIR/steam/steam.exe" ]; then
  echo "  [Next] Place Windows Steam runtime + cached login config in $SERVER_DIR/steam"
fi
echo "  Run 'raft-console' anytime to auto-start and manage the server."
echo "============================================================"
