param(
    [string]$RaftDir = ""
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

if ([string]::IsNullOrWhiteSpace($RaftDir)) {
    foreach ($guess in @(
        "D:\Program Files (x86)\Steam\steamapps\common\Raft",
        "C:\Program Files (x86)\Steam\steamapps\common\Raft"
    )) {
        if (Test-Path "$guess\Raft.exe") { $RaftDir = $guess; break }
    }
}

if ([string]::IsNullOrWhiteSpace($RaftDir) -or -not (Test-Path "$RaftDir\Raft.exe")) {
    throw "Raft.exe not found. Please run: .\install-client.ps1 -RaftDir 'C:\Path\To\Raft'"
}

$bepSrc = Join-Path (Split-Path -Parent $here) "bepinex"
if (Test-Path $bepSrc) {
    Copy-Item "$bepSrc\*" $RaftDir -Recurse -Force
}

$pluginsDir = Join-Path $RaftDir "BepInEx\plugins"
New-Item -ItemType Directory -Force $pluginsDir | Out-Null
Get-ChildItem -Path $here -Filter "*.dll" | ForEach-Object {
    Copy-Item $_.FullName (Join-Path $pluginsDir $_.Name) -Force
    Write-Host "[OK] Installed $($_.Name) into $pluginsDir"
}

$cfgDir = Join-Path $RaftDir "BepInEx\config"
New-Item -ItemType Directory -Force $cfgDir | Out-Null
$bepCfg = Join-Path $cfgDir "BepInEx.cfg"
if (Test-Path $bepCfg) {
    (Get-Content $bepCfg -Raw).Replace("HideManagerGameObject = false", "HideManagerGameObject = true") | Set-Content $bepCfg -NoNewline
} else {
    "[Chainloader]`nHideManagerGameObject = true`n" | Set-Content $bepCfg -NoNewline
}

Write-Host "[OK] Installed RaftDirectClient.dll into $pluginsDir"
Write-Host "Launch Raft normally via Steam, then press F8 (or click 'Direct TCP Join') in the Main Menu!"
