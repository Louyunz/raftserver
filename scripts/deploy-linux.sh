#!/usr/bin/env bash
set -euo pipefail

# ==============================================================================
# Raft Headless Dedicated Server - Linux One-Click Deployment Script
# Supports: Debian 11/12, Ubuntu 22.04/24.04 (x86_64)
# Installs: WineHQ Staging, Xvfb, Screen, .NET 8 Runtime, non-root service user,
#           hardened systemd service, token-authed rcon.sh, and raft-console.
# ==============================================================================

SERVER_DIR="${SERVER_DIR:-/opt/raft-server}"
SERVICE_USER="${SERVICE_USER:-raft}"
WORLD_NAME="${WORLD_NAME:-1111}"
GAME_MODE="${GAME_MODE:-Normal}"
TRANSPORT="${TRANSPORT:-direct}"
DIRECT_PORT="${DIRECT_PORT:-27015}"
CONTROL_PORT="${CONTROL_PORT:-27099}"
MAX_PLAYERS="${MAX_PLAYERS:-10}"
TARGET_FPS="${TARGET_FPS:-30}"
AUTO_SAVE_MIN="${AUTO_SAVE_MIN:-10}"
PAUSE_EMPTY="${PAUSE_EMPTY:-true}"
REQUIRE_STEAM_AUTH="${REQUIRE_STEAM_AUTH:-true}"
PASSWORD="${PASSWORD:-}"
ADMIN_STEAM_IDS="${ADMIN_STEAM_IDS:-}"

if [ "$(id -u)" -ne 0 ]; then
  echo "[ERROR] Please run as root (or via sudo)."
  exit 1
fi

# Basic input validation
if [[ ! "$DIRECT_PORT" =~ ^[0-9]+$ ]] || [[ ! "$CONTROL_PORT" =~ ^[0-9]+$ ]]; then
  echo "[ERROR] DIRECT_PORT and CONTROL_PORT must be numeric."
  exit 1
fi
if [[ "$WORLD_NAME" == *"/"* ]] || [[ "$WORLD_NAME" == *"\\"* ]] || [[ "$WORLD_NAME" == *".."* ]]; then
  echo "[ERROR] WORLD_NAME must not contain path separators or '..'."
  exit 1
fi

echo "============================================================"
echo "  Raft Headless Dedicated Server - Linux One-Click Deploy"
echo "  Dir: $SERVER_DIR | User: $SERVICE_USER | World: $WORLD_NAME | Transport: $TRANSPORT ($DIRECT_PORT)"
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
  chmod 700 /tmp/dotnet-install.sh
  /tmp/dotnet-install.sh --runtime dotnet --channel 8.0 --install-dir /opt/dotnet
  ln -sf /opt/dotnet/dotnet /usr/local/bin/dotnet
  rm -f /tmp/dotnet-install.sh
else
  echo "[2/5] .NET already installed: $(dotnet --list-runtimes | head -n 1)"
fi

# 3. Create dedicated non-root user & prepare 64-bit Wine prefix
echo "[3/5] Preparing non-root user '$SERVICE_USER', $SERVER_DIR, and 64-bit Wine prefix..."
if ! id -u "$SERVICE_USER" >/dev/null 2>&1; then
  useradd --system --create-home --shell /bin/bash "$SERVICE_USER"
fi

mkdir -p "$SERVER_DIR/saves" "$SERVER_DIR/steam" "$SERVER_DIR/wineprefix"
chown -R "$SERVICE_USER:$SERVICE_USER" "$SERVER_DIR"
chmod 750 "$SERVER_DIR"

if [ ! -f "$SERVER_DIR/wineprefix/system.reg" ]; then
  su -s /bin/bash "$SERVICE_USER" -c "WINEARCH=win64 WINEPREFIX=$(printf '%q' "$SERVER_DIR/wineprefix") WINEDEBUG=-all WINEDLLOVERRIDES='mscoree=d;mshtml=d' xvfb-run -a /usr/bin/wineboot --init" || true
fi

# 4. Write restricted .env file (0600) so secrets are never on CLI or world-readable scripts
echo "[4/5] Generating .env, start_steam.sh, run.sh, rcon.sh, hardened systemd service, and raft-console..."

WINE_SERVER_DIR="Z:${SERVER_DIR//\//\\}"
ENV_FILE="$SERVER_DIR/.env"
umask 077
{
  printf 'SERVER_DIR=%s\n' "$SERVER_DIR"
  printf 'WINE_SERVER_DIR=%s\n' "$WINE_SERVER_DIR"
  printf 'RAFT_DEDICATED=1\n'
  printf 'RAFT_WORLD=%s\n' "$WORLD_NAME"
  printf 'RAFT_CREATE_IF_MISSING=true\n'
  printf 'RAFT_GAMEMODE=%s\n' "$GAME_MODE"
  printf 'RAFT_TRANSPORT=%s\n' "$TRANSPORT"
  printf 'RAFT_DIRECT_PORT=%s\n' "$DIRECT_PORT"
  printf 'RAFT_MAX_PLAYERS=%s\n' "$MAX_PLAYERS"
  printf 'RAFT_FPS=%s\n' "$TARGET_FPS"
  printf 'RAFT_AUTOSAVE_MINUTES=%s\n' "$AUTO_SAVE_MIN"
  printf 'RAFT_PAUSE_EMPTY=%s\n' "$PAUSE_EMPTY"
  printf 'RAFT_HIDE_HOST=true\n'
  printf 'RAFT_REQUIRE_STEAM_AUTH=%s\n' "$REQUIRE_STEAM_AUTH"
  printf 'RAFT_CONTROL_PORT=%s\n' "$CONTROL_PORT"
  printf 'RAFT_SAVE_PATH=%s\\saves\n' "$WINE_SERVER_DIR"
  printf 'RAFT_STATUS_FILE=%s\\server_status.json\n' "$WINE_SERVER_DIR"
  printf 'RAFT_CONTROL_TOKEN_FILE=%s\\.rcon_token\n' "$WINE_SERVER_DIR"
  if [ -n "$PASSWORD" ]; then
    printf 'RAFT_PASSWORD=%s\n' "$PASSWORD"
  fi
  if [ -n "$ADMIN_STEAM_IDS" ]; then
    printf 'RAFT_ADMINS=%s\n' "$ADMIN_STEAM_IDS"
  fi
} > "$ENV_FILE"
chown "$SERVICE_USER:$SERVICE_USER" "$ENV_FILE"
chmod 600 "$ENV_FILE"
umask 022

cat > "$SERVER_DIR/start_steam.sh" << 'EOF'
#!/usr/bin/env bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export WINEARCH=win64
export WINEPREFIX="$SCRIPT_DIR/wineprefix"
export WINEDEBUG=-all
export WINEDLLOVERRIDES="mscoree=d;mshtml=d"
cd "$SCRIPT_DIR/steam"
exec xvfb-run -a /usr/bin/wine "$SCRIPT_DIR/steam/steam.exe" \
  -noverifyfiles -nobootstrapupdate -skipinitialbootstrap -silent -no-browser -nofriendsui
EOF

cat > "$SERVER_DIR/run.sh" << 'EOF'
#!/usr/bin/env bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"
export WINEARCH=win64
export WINEPREFIX="$SCRIPT_DIR/wineprefix"
export WINEDEBUG=-all
export WINEDLLOVERRIDES="winhttp=n,b;mscoree=d;mshtml=d"
export RAFT_DEDICATED=1
mkdir -p "$SCRIPT_DIR/saves"

WINE_DIR="${WINE_SERVER_DIR:-Z:${SCRIPT_DIR//\//\\}}"
exec xvfb-run -a /usr/bin/wine "$SCRIPT_DIR/Raft.exe" \
  -batchmode -nographics -dedicated \
  -logFile "${WINE_DIR}\\raft_unity.log"
EOF

cat > "$SERVER_DIR/rcon.sh" << 'EOF'
#!/usr/bin/env bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CMD="${1:-status}"
PORT="${RAFT_CONTROL_PORT:-27099}"
TOKEN_FILE="$SCRIPT_DIR/.rcon_token"

if [ -f "$SCRIPT_DIR/.env" ] && [ -r "$SCRIPT_DIR/.env" ]; then
  PORT_FROM_ENV="$(grep -E '^RAFT_CONTROL_PORT=' "$SCRIPT_DIR/.env" | head -n1 | cut -d= -f2- || true)"
  [ -n "$PORT_FROM_ENV" ] && PORT="$PORT_FROM_ENV"
fi

TOKEN="${RAFT_CONTROL_TOKEN:-}"
if [ -z "$TOKEN" ] && [ -r "$TOKEN_FILE" ]; then
  TOKEN="$(tr -d '\r\n' < "$TOKEN_FILE")"
fi

exec 3<>/dev/tcp/127.0.0.1/"$PORT" || { echo "Server control port unreachable"; exit 1; }
printf 'AUTH %s\n' "$TOKEN" >&3
IFS= read -r auth_resp <&3 || { echo "Server closed connection during auth"; exec 3>&-; exit 1; }
auth_resp="${auth_resp%$'\r'}"
if [ "$auth_resp" != "AUTH_OK" ]; then
  echo "$auth_resp"
  exec 3>&-
  exit 1
fi

printf '%s\n' "$CMD" >&3
while IFS= read -r line <&3; do
  line="${line%$'\r'}"
  [ "$line" = "---END---" ] && break
  echo "$line"
done
exec 3>&-
EOF

cat > /etc/systemd/system/raft-server.service << EOF
[Unit]
Description=Raft Headless Dedicated Server (${TRANSPORT})
After=network.target

[Service]
Type=simple
User=${SERVICE_USER}
Group=${SERVICE_USER}
UMask=0077
NoNewPrivileges=true
WorkingDirectory=${SERVER_DIR}
EnvironmentFile=${SERVER_DIR}/.env
ExecStart=${SERVER_DIR}/run.sh
ExecStop=-${SERVER_DIR}/rcon.sh stop
Restart=on-failure
RestartSec=5
TimeoutStopSec=25

[Install]
WantedBy=multi-user.target
EOF

cat > /usr/local/bin/raft-console << EOF
#!/usr/bin/env bash
set -e
SERVER_DIR=$(printf '%q' "$SERVER_DIR")
SERVICE_USER=$(printf '%q' "$SERVICE_USER")
CONTROL_PORT=$(printf '%q' "$CONTROL_PORT")
cd "\$SERVER_DIR"

# 1. Ensure Steam client daemon is running in Wine as the dedicated non-root user
if ! pgrep -u "\$SERVICE_USER" -fi "steam\\.exe" >/dev/null 2>&1; then
  echo "[raft-console] Steam 未运行，正在以后台用户 \$SERVICE_USER 启动 Steam 客户端..."
  if [ "\$(id -u)" -eq 0 ]; then
    su -s /bin/bash "\$SERVICE_USER" -c "screen -S steam-wine -X quit 2>/dev/null || true; screen -dmS steam-wine \$SERVER_DIR/start_steam.sh"
  else
    screen -S steam-wine -X quit 2>/dev/null || true
    screen -dmS steam-wine "\$SERVER_DIR/start_steam.sh"
  fi
  for i in \$(seq 1 15); do
    if grep -q "Logged On" "\$SERVER_DIR/steam/logs/connection_log.txt" 2>/dev/null; then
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
    if (exec 3<>/dev/tcp/127.0.0.1/"\$CONTROL_PORT") 2>/dev/null; then
      exec 3>&-
      break
    fi
    sleep 1
  done
fi

exec dotnet "\$SERVER_DIR/RaftServerLauncher.dll" --attach --game-dir "\$SERVER_DIR" --port "\$CONTROL_PORT" "\$@"
EOF

chown "$SERVICE_USER:$SERVICE_USER" "$SERVER_DIR/start_steam.sh" "$SERVER_DIR/run.sh" "$SERVER_DIR/rcon.sh"
chmod 750 "$SERVER_DIR/start_steam.sh" "$SERVER_DIR/run.sh" "$SERVER_DIR/rcon.sh"
chmod 755 /usr/local/bin/raft-console
systemctl daemon-reload
systemctl enable raft-server

# 5. Open firewall port
echo "[5/5] Configuring firewall (${DIRECT_PORT}/tcp)..."
if command -v ufw >/dev/null 2>&1 && ufw status | grep -q "Status: active"; then
  ufw allow "${DIRECT_PORT}/tcp" || true
fi

echo "============================================================"
echo "  Linux server environment & hardened systemd setup complete!"
echo "  Service User: $SERVICE_USER (non-root) | Secrets: $ENV_FILE (0600)"
if [ ! -f "$SERVER_DIR/Raft.exe" ]; then
  echo "  [Next] Upload your Lite server files into $SERVER_DIR"
fi
if [ ! -f "$SERVER_DIR/steam/steam.exe" ]; then
  echo "  [Next] Place Windows Steam runtime + cached login config in $SERVER_DIR/steam"
fi
echo "  Run 'raft-console' anytime to auto-start and manage the server."
echo "============================================================"
