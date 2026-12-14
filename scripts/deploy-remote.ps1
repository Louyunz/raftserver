param(
    [Parameter(Mandatory = $true)]
    [string]$ServerHost,

    [string]$SshUser = "root",
    [string]$SshKey = "",
    [string]$RemoteDir = "/opt/raft-server",
    [string]$RaftDir = "d:\Program Files (x86)\Steam\steamapps\common\Raft",
    [string]$World = "1111",
    [string]$GameMode = "Normal",
    [string]$Transport = "direct",
    [int]$DirectPort = 27015,
    [int]$ControlPort = 27099,
    [int]$MaxPlayers = 10,
    [int]$TargetFps = 30,
    [string]$Password = "",
    [string]$Admins = "",
    [bool]$PauseEmpty = $true,
    [switch]$SkipBuild,
    [switch]$UpdatePluginOnly,
    [switch]$UploadSteamRuntime
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$dist = Join-Path $root "dist"
$lite = Join-Path $root "lite_server"
$deploySh = Join-Path $root "scripts\deploy-linux.sh"

$sshArgs = @("-o", "StrictHostKeyChecking=no")
if (-not [string]::IsNullOrWhiteSpace($SshKey)) {
    $sshArgs += @("-i", $SshKey)
}
$target = "$SshUser@$ServerHost"

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Raft One-Click Remote Deploy -> $target ($RemoteDir)" -ForegroundColor Cyan
Write-Host "  World=$World | Transport=$Transport | Port=$DirectPort" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

# 1. Build plugin, client & launcher
if (-not $SkipBuild) {
    Write-Host "`n[1/4] Building RaftDedicated, RaftDirectClient & RaftServerLauncher..." -ForegroundColor Yellow
    & "$root\build.ps1" -RaftDir $RaftDir
    if ($LASTEXITCODE -ne 0) { throw "Build failed." }
}

if ($UpdatePluginOnly) {
    Write-Host "`n[Hot Update] Uploading RaftDedicated.dll & RaftServerLauncher.dll..." -ForegroundColor Yellow
    & scp @sshArgs "$dist\plugin\RaftDedicated.dll" "${target}:${RemoteDir}/BepInEx/plugins/RaftDedicated.dll"
    & scp @sshArgs "$dist\RaftServerLauncher.dll" "$dist\RaftServerLauncher.runtimeconfig.json" "${target}:${RemoteDir}/"
    & ssh @sshArgs $target "systemctl restart raft-server && sleep 10 && systemctl is-active raft-server && dotnet ${RemoteDir}/RaftServerLauncher.dll --send status || true"
    Write-Host "`n[OK] Hot update complete!" -ForegroundColor Green
    exit 0
}

# 2. Build Lite server locally if missing
if (-not (Test-Path "$lite\Raft.exe")) {
    Write-Host "`n[2/4] Generating ~870 MB Lite server..." -ForegroundColor Yellow
    dotnet "$dist\RaftServerLauncher.dll" --game-dir $RaftDir --build-lite $lite --world $World --pause-empty ($PauseEmpty.ToString().ToLower())
    if ($LASTEXITCODE -ne 0) { throw "Failed to generate lite_server." }
} else {
    Write-Host "`n[2/4] Updating existing lite_server with latest binaries..." -ForegroundColor Yellow
    Copy-Item "$dist\plugin\RaftDedicated.dll" "$lite\BepInEx\plugins\RaftDedicated.dll" -Force
    Copy-Item "$dist\RaftServerLauncher.dll" "$lite\RaftServerLauncher.dll" -Force
    Copy-Item "$dist\RaftServerLauncher.runtimeconfig.json" "$lite\RaftServerLauncher.runtimeconfig.json" -Force
}

# 3. Upload Lite server via tar+SSH
Write-Host "`n[3/4] Streaming Lite server to ${target}:${RemoteDir}..." -ForegroundColor Yellow
Remove-Item "$lite\raft_unity.log","$lite\BepInEx\LogOutput.log" -EA 0
$sshCmdStr = "ssh " + (($sshArgs | ForEach-Object { if ($_ -match '\s') { "`"$_`"" } else { $_ } }) -join " ") + " $target"
cmd /c "tar -czf - -C `"$lite`" . | $sshCmdStr `"mkdir -p $RemoteDir && tar -xzf - -C $RemoteDir`""
if ($LASTEXITCODE -ne 0) { throw "Lite server upload failed." }

# Optional: upload clean local Steam runtime (excludes steamapps/userdata/config)
if ($UploadSteamRuntime) {
    $steamDir = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $RaftDir))
    if (Test-Path "$steamDir\steam.exe") {
        Write-Host "`n[3.5/4] Streaming clean Steam runtime binaries (excluding userdata/config/steamapps)..." -ForegroundColor Yellow
        cmd /c "tar -czf - -C `"$steamDir`" --exclude=steamapps --exclude=userdata --exclude=config --exclude=logs --exclude=appcache --exclude=depotcache --exclude=dumps --exclude=htmlcache --exclude=package --exclude=music --exclude=controller_base --exclude=tenfoot --exclude=ubuntu12_32 --exclude=ubuntu12_64 --exclude=vrclient . | $sshCmdStr `"mkdir -p $RemoteDir/steam && tar -xzf - -C $RemoteDir/steam`""
    } else {
        Write-Warning "steam.exe not found at $steamDir; skipping Steam runtime upload."
    }
}

# 4. Upload & run deploy-linux.sh remotely
Write-Host "`n[4/4] Running deploy-linux.sh on remote server..." -ForegroundColor Yellow
& scp @sshArgs $deploySh "${target}:${RemoteDir}/deploy-linux.sh"
$envPrefix = "SERVER_DIR='$RemoteDir' WORLD_NAME='$World' GAME_MODE='$GameMode' TRANSPORT='$Transport' DIRECT_PORT='$DirectPort' CONTROL_PORT='$ControlPort' MAX_PLAYERS='$MaxPlayers' TARGET_FPS='$TargetFps' PAUSE_EMPTY='$($PauseEmpty.ToString().ToLower())' PASSWORD='$Password' ADMIN_STEAM_IDS='$Admins'"
& ssh @sshArgs $target "sed -i 's/\r$//' ${RemoteDir}/deploy-linux.sh && chmod +x ${RemoteDir}/deploy-linux.sh && $envPrefix bash ${RemoteDir}/deploy-linux.sh"

Write-Host "`n============================================================" -ForegroundColor Green
Write-Host "  Deployment finished!" -ForegroundColor Green
Write-Host "  SSH into $ServerHost and run 'raft-console' to start & manage." -ForegroundColor Green
Write-Host "============================================================" -ForegroundColor Green
