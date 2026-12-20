param(
    [string]$RaftDir = "d:\Program Files (x86)\Steam\steamapps\common\Raft"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc  = "$root\tools\roslyn\tasks\netcore\bincore\csc.dll"
$m    = "$RaftDir\Raft_Data\Managed"
$bep  = "$root\tools\bepinex\BepInEx\core"
$ref8 = "$root\tools\netref\ref\net8.0"
$dist = "$root\dist"

Write-Host "==> Preparing dist directory: $dist"
New-Item -ItemType Directory -Force "$dist\plugin" | Out-Null
New-Item -ItemType Directory -Force "$dist\client" | Out-Null

$sharedUnityRefs = @(
    "$m\mscorlib.dll",
    "$m\netstandard.dll",
    "$m\System.dll",
    "$m\System.Core.dll",
    "$m\Assembly-CSharp.dll",
    "$m\UnityEngine.dll",
    "$m\UnityEngine.CoreModule.dll",
    "$m\UnityEngine.PhysicsModule.dll",
    "$m\UnityEngine.AnimationModule.dll",
    "$m\UnityEngine.ParticleSystemModule.dll",
    "$m\UnityEngine.TerrainModule.dll",
    "$m\UnityEngine.TextRenderingModule.dll",
    "$m\UnityEngine.AudioModule.dll",
    "$m\UnityEngine.IMGUIModule.dll",
    "$m\UnityEngine.InputLegacyModule.dll",
    "$m\UnityEngine.UI.dll",
    "$m\Unity.Collections.dll",
    "$m\Unity.Netcode.Runtime.dll",
    "$m\com.rlabrecque.steamworks.net.dll",
    "$m\PlayFab.dll",
    "$m\FMODUnity.dll",
    "$bep\BepInEx.dll",
    "$bep\0Harmony.dll"
) | ForEach-Object { "/r:$_" }

$sharedSrcs = Get-ChildItem "$root\src\Shared\*.cs" | ForEach-Object { $_.FullName }

# 1. Build RaftDedicated.dll (Server BepInEx 5 plugin)
Write-Host "==> Building RaftDedicated.dll (Server)..."
$serverSrcs = @(Get-ChildItem "$root\src\RaftDedicated\*.cs" | ForEach-Object { $_.FullName }) + $sharedSrcs
dotnet $csc /nologo /target:library /nostdlib /noconfig /langversion:latest /optimize+ "/out:$dist\plugin\RaftDedicated.dll" $sharedUnityRefs $serverSrcs
if ($LASTEXITCODE -ne 0) { throw "Failed to build RaftDedicated.dll" }

# 2. Build RaftDirectClient.dll (Client BepInEx 5 plugin)
Write-Host "==> Building RaftDirectClient.dll (Client)..."
$clientSrcs = @(Get-ChildItem "$root\src\RaftDirectClient\*.cs" | ForEach-Object { $_.FullName }) + $sharedSrcs
dotnet $csc /nologo /target:library /nostdlib /noconfig /langversion:latest /optimize+ "/out:$dist\client\RaftDirectClient.dll" $sharedUnityRefs $clientSrcs
if ($LASTEXITCODE -ne 0) { throw "Failed to build RaftDirectClient.dll" }

if (Test-Path "$root\src\RaftDirectClient\install-client.ps1") {
    Copy-Item "$root\src\RaftDirectClient\install-client.ps1" "$dist\client\install-client.ps1" -Force
}

# 3. Build RaftServerLauncher.dll (Cross-platform .NET 8 CLI)
Write-Host "==> Building RaftServerLauncher.dll..."
$net8Refs = Get-ChildItem "$ref8\*.dll" | ForEach-Object { "/r:$($_.FullName)" }
$launcherSrcs = Get-ChildItem "$root\src\RaftServerLauncher\*.cs" | ForEach-Object { $_.FullName }
dotnet $csc /nologo /target:exe /nostdlib /noconfig /langversion:latest /optimize+ "/out:$dist\RaftServerLauncher.dll" $net8Refs $launcherSrcs
if ($LASTEXITCODE -ne 0) { throw "Failed to build RaftServerLauncher.dll" }

Copy-Item "$root\src\RaftServerLauncher\RaftServerLauncher.runtimeconfig.json" "$dist\RaftServerLauncher.runtimeconfig.json" -Force

# 4. Copy BepInEx runtime into dist\bepinex
Write-Host "==> Packaging BepInEx runtime..."
if (Test-Path "$dist\bepinex") { Remove-Item "$dist\bepinex" -Recurse -Force }
Copy-Item "$root\tools\bepinex" "$dist\bepinex" -Recurse -Force

Write-Host "==> Build complete!"
Get-Item "$dist\plugin\RaftDedicated.dll", "$dist\client\RaftDirectClient.dll", "$dist\RaftServerLauncher.dll" | Format-Table Name, Length -AutoSize
