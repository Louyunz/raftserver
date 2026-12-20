using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using RaftDirectTransport;
using Steamworks;
using UnityEngine;
using UnityEngine.AzureSky;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

namespace RaftDedicated
{
    public class ServerController : MonoBehaviour
    {
        private enum BootState
        {
            WaitingForSteamAndPlayFab,
            LoadingWorld,
            WaitingForWorldReady,
            Running,
            ShuttingDown
        }

        private BootState _state = BootState.WaitingForSteamAndPlayFab;
        private CommandServer _cmdServer;
        private string _lastWorldCode = "";
        private float _statusWriteTimer;
        private float _autoSaveTimer;
        private bool _statusDirty = true;
        private bool _manualPause;
        private bool _hostPlayerHidden;
        private bool _isPausedByEmpty;
        private bool _weatherLocked;
        private readonly HashSet<ulong> _adminSteamIds = new HashSet<ulong>();
        private string _adminsFilePath;
        private DateTime _startedUtc;

        // Logic frame / load monitoring
        private enum LoadLevel { Normal, High, Critical }
        private long _perfLastFrameTicks;
        private long _perfWindowStartTicks;
        private int _perfWindowFrames;
        private double _perfWindowMaxFrameMs;
        private TimeSpan _perfLastCpuTime;
        private DateTime _perfSuppressUntilUtc = DateTime.MinValue;
        private DateTime _perfLastAlertUtc = DateTime.MinValue;
        private int _perfConsecutiveLowWindows;
        private bool _perfWasPaused;
        private LoadLevel _loadLevel = LoadLevel.Normal;
        private double _lastActualFps;
        private double _lastAvgFrameMs;
        private double _lastMaxFrameMs;
        private double _lastCpuCorePct;
        private double _lastMemMb;

        private void Awake()
        {
            _startedUtc = DateTime.UtcNow;
            LoadAdmins();
            CheatSyncManager.IsAdminResolver = IsAdmin;
            CheatSyncManager.OnServerCheatCommand = HandleClientCheatCommand;
            _cmdServer = new CommandServer(
                Plugin.ServerConfig.ControlPort,
                Plugin.ServerConfig.ControlTokenFile,
                Plugin.ServerConfig.ControlToken);
            _cmdServer.Start();
            DirectTransportManager.OnServerTransportStarted = ApplyBanListToTransport;
            WriteStatusFile("initializing");
        }

        private void Start()
        {
            StartCoroutine(BootSequence());
        }

        private void OnDestroy()
        {
            _cmdServer?.Dispose();
            WriteStatusFile("stopped");
        }

        public void MarkStatusDirty()
        {
            _statusDirty = true;
        }

        public int ActiveTargetFps
        {
            get
            {
                int target = Plugin.ServerConfig.TargetFps;
                if (_state == BootState.Running && (_manualPause || _isPausedByEmpty || Time.timeScale == 0f))
                    return Mathf.Clamp(Plugin.ServerConfig.IdleFps, 2, target);
                return target;
            }
        }

        private void ApplyActiveTargetFps()
        {
            HeadlessPerformancePatches.IsSimulationPaused = Time.timeScale == 0f;
            int target = ActiveTargetFps;
            if (GameManager.targetFrameRate != target || Application.targetFrameRate != target)
            {
                GameManager.targetFrameRate = target;
                Application.targetFrameRate = target;
            }
        }

        private IEnumerator BootSequence()
        {
            bool isDirect = Plugin.ServerConfig.IsDirectTransport;
            DirectTransportManager.OnPeersChanged = () => _statusDirty = true;

            Plugin.Log.LogInfo(isDirect
                ? "[Boot] Direct TCP mode: waiting for Raft_Network & SaveAndLoad..."
                : "[Boot] PlayFab mode: waiting for SteamManager & PlayFab login...");
            float waitLogTimer = 0f;

            while (ComponentManager<Raft_Network>.Value == null
                   || ComponentManager<SaveAndLoad>.Value == null
                   || (!isDirect && (!SteamManager.Initialized || !Raft_Network.SignedIntoPlayfab)))
            {
                waitLogTimer += Time.unscaledDeltaTime;
                if (waitLogTimer >= 10f)
                {
                    waitLogTimer = 0f;
                    Plugin.Log.LogInfo($"[Boot] Still waiting... Steam={SteamManager.Initialized}, PlayFab={Raft_Network.SignedIntoPlayfab}, Net={ComponentManager<Raft_Network>.Value != null}, Save={ComponentManager<SaveAndLoad>.Value != null}");
                }
                yield return null;
            }

            // Give SaveAndLoad.Start() a couple frames to initialize paths
            yield return null;
            yield return null;

            string steamId = SteamManager.Initialized ? SteamUser.GetSteamID().m_SteamID.ToString() : "(none)";
            Plugin.Log.LogInfo($"[Boot] Ready! Transport={Plugin.ServerConfig.Transport}, SteamID={steamId}");

            HeadlessPerformancePatches.ApplyHeadlessQualitySettings();

            _state = BootState.LoadingWorld;
            WriteStatusFile("loading_world");

            if (!TryStartHostWorld())
            {
                Plugin.Log.LogError("[Boot] Failed to load or create world. Shutting down.");
                WriteStatusFile("error_world_not_found");
                Application.Quit();
                yield break;
            }

            _state = BootState.WaitingForWorldReady;
            Plugin.Log.LogInfo("[Boot] Hosting initiated. Waiting for MainScene & landmarks to finish loading...");

            while (!Raft_Network.WorldHasBeenRecieved || Raft_Network.InMenuScene)
            {
                yield return null;
            }

            _state = BootState.Running;
            HeadlessPerformancePatches.ApplyHeadlessQualitySettings();
            HeadlessPerformancePatches.StripSceneVisuals(SceneManager.GetActiveScene());
            HeadlessPerformancePatches.RequestMemoryTrim("post-boot", force: true);
            ResetPerfMonitor(suppressSeconds: 5.0);
            Plugin.Log.LogInfo("====================================================");
            Plugin.Log.LogInfo($"[READY] Raft Dedicated Server is LIVE!");
            Plugin.Log.LogInfo($"[READY] World: {SaveAndLoad.CurrentGameFileName} | Mode: {GameManager.GameMode}");
            if (isDirect)
                Plugin.Log.LogInfo($"[READY] Direct TCP Listening: 0.0.0.0:{Plugin.ServerConfig.DirectPort}");
            else
                Plugin.Log.LogInfo($"[READY] Steam Host ID: {steamId}");
            Plugin.Log.LogInfo("====================================================");
            _statusDirty = true;
            WriteStatusFile("running");
        }

        private bool TryStartHostWorld()
        {
            var cfg = Plugin.ServerConfig;
            var saveAndLoad = ComponentManager<SaveAndLoad>.Value;
            var network = ComponentManager<Raft_Network>.Value;

            saveAndLoad.CreateNecessaryLoadDirectories();
            saveAndLoad.ConvertAllOldSavesToNewFormat();

            string safeWorldName = SanitizeWorldName(cfg.WorldName);
            if (string.IsNullOrEmpty(safeWorldName))
            {
                Plugin.Log.LogError($"[Save] Invalid WorldName '{cfg.WorldName}' (must not contain path separators or traversal characters).");
                return false;
            }

            Plugin.Log.LogInfo($"[Save] Scanning worlds in: {SaveAndLoad.WorldPath}");
            RGD_Game loadedWorld = FindWorldSave(safeWorldName, out string matchedFolderName);

            if (loadedWorld != null)
            {
                Plugin.Log.LogInfo($"[Save] Found original save '{matchedFolderName}' (Mode={loadedWorld.mode}, SaveVersion={loadedWorld.versionNumber}, PlayTime={TimeSpan.FromSeconds(loadedWorld.timePlayedSeconds):hh\\:mm\\:ss})");
                SaveAndLoad.WorldToLoad = loadedWorld;
                GameModeValueManager.SelectCurrentGameMode(loadedWorld.mode);
                GameManager.IsInNewGame = false;
            }
            else if (cfg.CreateIfMissing)
            {
                Plugin.Log.LogInfo($"[Save] World '{safeWorldName}' not found. Creating new {cfg.GameMode} world...");
                GameModeValueManager.SelectCurrentGameMode(cfg.GameMode);
                GameManager.IsInNewGame = true;
                SaveAndLoad.CurrentGameFileName = safeWorldName;
            }
            else
            {
                Plugin.Log.LogError($"[Save] World '{safeWorldName}' not found in '{SaveAndLoad.WorldPath}' and CreateIfMissing=false.");
                return false;
            }

            GameManager.FriendlyFire = cfg.FriendlyFire;
            GameManager.Crossplay = cfg.Crossplay;

            Plugin.Log.LogInfo($"[Network] Calling Raft_Network.HostGame(auth={cfg.JoinAuth}, hasPassword={!string.IsNullOrEmpty(cfg.Password)}, crossplay={cfg.Crossplay})");
            network.HostGame(cfg.JoinAuth, cfg.Password ?? "");
            return true;
        }

        private RGD_Game FindWorldSave(string worldName, out string matchedFolder)
        {
            matchedFolder = null;
            if (string.IsNullOrWhiteSpace(SaveAndLoad.WorldPath) || !Directory.Exists(SaveAndLoad.WorldPath))
                return null;

            var worldRoot = new DirectoryInfo(SaveAndLoad.WorldPath);
            DirectoryInfo[] dirs = worldRoot.GetDirectories();
            var available = new List<string>();

            DirectoryInfo targetDir = null;
            foreach (var dir in dirs)
            {
                if (dir.Name == SaveAndLoad.BackupFolderName) continue;
                available.Add(dir.Name);
                if (string.Equals(dir.Name, worldName, StringComparison.OrdinalIgnoreCase))
                {
                    targetDir = dir;
                }
            }

            if (available.Count > 0)
                Plugin.Log.LogInfo($"[Save] Available worlds: {string.Join(", ", available)}");

            if (targetDir == null) return null;

            matchedFolder = targetDir.Name;
            return SaveAndLoad.GetLatestRGDGameFromBackupFolders(targetDir, out _);
        }

        private void Update()
        {
            ProcessCommands();

            if (_state == BootState.Running)
            {
                MonitorWorldCode();
                MaintainHostGhostPlayer();
                MaintainEmptyPause();
                HandleAutoSave();
                MonitorServerPerformance();
                CheatSyncManager.TickLocalEffects(_manualPause || _isPausedByEmpty);
                if (_weatherLocked)
                {
                    var wm = ComponentManager<WeatherManager>.Value;
                    if (wm != null && wm.WeatherTimer < 3600f)
                        wm.WeatherTimer = 99999f;
                }
            }

            _statusWriteTimer += Time.unscaledDeltaTime;
            if (_statusDirty || _statusWriteTimer >= 5f)
            {
                _statusWriteTimer = 0f;
                _statusDirty = false;
                WriteStatusFile(_state.ToString().ToLowerInvariant());
            }
        }

        private void MonitorWorldCode()
        {
            var net = ComponentManager<Raft_Network>.Value;
            if (net == null) return;

            string code = net.WorldCode ?? "";
            if (!string.IsNullOrEmpty(code) && code != _lastWorldCode)
            {
                _lastWorldCode = code;
                Plugin.Log.LogInfo("****************************************************");
                Plugin.Log.LogInfo($"[CROSSPLAY] WORLD CODE: {code}");
                Plugin.Log.LogInfo("****************************************************");
                _statusDirty = true;
            }
        }

        private void MaintainHostGhostPlayer()
        {
            if (!Plugin.ServerConfig.HideHostPlayer) return;

            var net = ComponentManager<Raft_Network>.Value;
            var local = net?.GetLocalPlayer();
            if (local == null) return;

            if (!_hostPlayerHidden)
            {
                try
                {
                    if (local.Stats != null)
                        local.Stats.IsInvurnerable = true;
                    if (local.Camera != null) local.Camera.enabled = false;
                    if (local.HandCamera != null) local.HandCamera.enabled = false;
                    if (local.PersonController != null) local.PersonController.enabled = false;

                    var cc = local.GetComponent<CharacterController>();
                    if (cc != null) cc.enabled = false;

                    foreach (var listener in local.GetComponentsInChildren<AudioListener>(true))
                        listener.enabled = false;

                    foreach (var r in local.GetComponentsInChildren<Renderer>(true))
                        r.enabled = false;

                    if (local.playerNameTextMesh != null)
                        local.playerNameTextMesh.gameObject.SetActive(false);

                    _hostPlayerHidden = true;
                    Plugin.Log.LogInfo($"[Host] Headless host player '{local.visualName}' set to invisible ghost mode (parked at Y=300).");
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[Host] Partial ghost setup warning: {ex.Message}");
                    _hostPlayerHidden = true;
                }
            }

            // Keep the headless host parked high above the raft so it's out of sight for all clients
            var raft = SingletonGeneric<GameManager>.Singleton?.raftTransform;
            Vector3 targetPos = raft != null
                ? new Vector3(raft.position.x, 300f, raft.position.z)
                : new Vector3(0f, 300f, 0f);
            if ((local.transform.position - targetPos).sqrMagnitude > 4f)
            {
                local.transform.position = targetPos;
            }
        }

        private void MaintainEmptyPause()
        {
            if (_manualPause)
            {
                if (Time.timeScale != 0f) Time.timeScale = 0f;
                ApplyActiveTargetFps();
                return;
            }

            if (!Plugin.ServerConfig.PauseWhenEmpty) return;

            int remoteCount = GetRemotePlayerCount();
            if (remoteCount == 0 && !_isPausedByEmpty)
            {
                _isPausedByEmpty = true;
                Time.timeScale = 0f;
                ApplyActiveTargetFps();
                Plugin.Log.LogInfo($"[Sim] 0 remote players online — world simulation paused (IdleFPS={ActiveTargetFps}).");
                HeadlessPerformancePatches.RequestMemoryTrim("empty-idle");
                _statusDirty = true;
            }
            else if (remoteCount > 0 && _isPausedByEmpty)
            {
                _isPausedByEmpty = false;
                Time.timeScale = Mathf.Clamp(CheatSyncManager.State.GameTimeScale, 0.1f, 5f);
                ApplyActiveTargetFps();
                Plugin.Log.LogInfo($"[Sim] {remoteCount} player(s) online — world simulation resumed (TargetFPS={ActiveTargetFps}).");
                _statusDirty = true;
            }
        }

        private void HandleAutoSave()
        {
            int mins = Plugin.ServerConfig.AutoSaveMinutes;
            if (mins <= 0) return;

            _autoSaveTimer += Time.unscaledDeltaTime;
            if (_autoSaveTimer >= mins * 60f)
            {
                _autoSaveTimer = 0f;
                PerformSave();
            }
        }

        private void ResetPerfMonitor(double suppressSeconds)
        {
            long now = Stopwatch.GetTimestamp();
            _perfLastFrameTicks = now;
            _perfWindowStartTicks = now;
            _perfWindowFrames = 0;
            _perfWindowMaxFrameMs = 0;
            _perfConsecutiveLowWindows = 0;
            _perfSuppressUntilUtc = DateTime.UtcNow.AddSeconds(suppressSeconds);
            try { _perfLastCpuTime = Process.GetCurrentProcess().TotalProcessorTime; } catch { }
        }

        private static double MeasureMemoryMb()
        {
            try
            {
                long ws = Process.GetCurrentProcess().WorkingSet64;
                if (ws > 0)
                    return ws / (1024.0 * 1024.0);
            }
            catch { }

            try
            {
                long unityAlloc = Profiler.GetTotalAllocatedMemoryLong();
                if (unityAlloc > 0)
                    return unityAlloc / (1024.0 * 1024.0);
            }
            catch { }

            return GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        }

        private void MonitorServerPerformance()
        {
            bool isPaused = Time.timeScale == 0f;
            long nowTicks = Stopwatch.GetTimestamp();
            if (_perfLastFrameTicks == 0)
            {
                ResetPerfMonitor(suppressSeconds: 2.0);
                return;
            }

            if (isPaused)
            {
                _perfWasPaused = true;
                if (_loadLevel != LoadLevel.Normal)
                {
                    _loadLevel = LoadLevel.Normal;
                    _statusDirty = true;
                }

                _perfWindowFrames++;
                _perfLastFrameTicks = nowTicks;
                double pausedWindowSec = (nowTicks - _perfWindowStartTicks) / (double)Stopwatch.Frequency;
                if (pausedWindowSec >= 2.0)
                {
                    double pausedCpu = 0.0;
                    try
                    {
                        TimeSpan curCpu = Process.GetCurrentProcess().TotalProcessorTime;
                        double cpuDeltaMs = (curCpu - _perfLastCpuTime).TotalMilliseconds;
                        _perfLastCpuTime = curCpu;
                        pausedCpu = Math.Max(0.0, cpuDeltaMs / (pausedWindowSec * 1000.0) * 100.0);
                    }
                    catch { }

                    _lastActualFps = _perfWindowFrames / pausedWindowSec;
                    _lastAvgFrameMs = (pausedWindowSec * 1000.0) / Math.Max(1, _perfWindowFrames);
                    _lastMaxFrameMs = _lastAvgFrameMs;
                    _lastCpuCorePct = pausedCpu;
                    _lastMemMb = MeasureMemoryMb();

                    _perfWindowStartTicks = nowTicks;
                    _perfWindowFrames = 0;
                    _perfWindowMaxFrameMs = 0;
                }
                return;
            }

            if (_perfWasPaused)
            {
                _perfWasPaused = false;
                ResetPerfMonitor(suppressSeconds: 2.0);
                return;
            }

            double frameMs = (nowTicks - _perfLastFrameTicks) * 1000.0 / Stopwatch.Frequency;
            _perfLastFrameTicks = nowTicks;

            DateTime nowUtc = DateTime.UtcNow;
            if (nowUtc < _perfSuppressUntilUtc)
            {
                _perfWindowStartTicks = nowTicks;
                _perfWindowFrames = 0;
                _perfWindowMaxFrameMs = 0;
                try { _perfLastCpuTime = Process.GetCurrentProcess().TotalProcessorTime; } catch { }
                return;
            }

            _perfWindowFrames++;
            if (frameMs > _perfWindowMaxFrameMs)
                _perfWindowMaxFrameMs = frameMs;

            double windowSec = (nowTicks - _perfWindowStartTicks) / (double)Stopwatch.Frequency;
            if (windowSec < 2.0) return;

            double actualFps = _perfWindowFrames / windowSec;
            double avgFrameMs = (windowSec * 1000.0) / Math.Max(1, _perfWindowFrames);
            double maxFrameMs = _perfWindowMaxFrameMs;

            double cpuCorePct = 0.0;
            try
            {
                var proc = Process.GetCurrentProcess();
                TimeSpan curCpu = proc.TotalProcessorTime;
                double cpuDeltaMs = (curCpu - _perfLastCpuTime).TotalMilliseconds;
                _perfLastCpuTime = curCpu;
                cpuCorePct = Math.Max(0.0, cpuDeltaMs / (windowSec * 1000.0) * 100.0);
            }
            catch { }
            double memMb = MeasureMemoryMb();

            _lastActualFps = actualFps;
            _lastAvgFrameMs = avgFrameMs;
            _lastMaxFrameMs = maxFrameMs;
            _lastCpuCorePct = cpuCorePct;
            _lastMemMb = memMb;

            // Reset sampling window
            _perfWindowStartTicks = nowTicks;
            _perfWindowFrames = 0;
            _perfWindowMaxFrameMs = 0;

            int targetFps = Math.Max(5, Plugin.ServerConfig.TargetFps);
            double targetFrameMs = 1000.0 / targetFps;
            double highSpikeMs = Math.Max(220.0, targetFrameMs * 5.0);
            double critSpikeMs = Math.Max(500.0, targetFrameMs * 10.0);

            bool lowFps = actualFps < targetFps * 0.70;
            bool critFps = actualFps < targetFps * 0.45;
            bool highCpu = cpuCorePct >= 95.0 && actualFps < targetFps * 0.85;

            if (lowFps || highCpu)
                _perfConsecutiveLowWindows++;
            else
                _perfConsecutiveLowWindows = 0;

            LoadLevel detected = LoadLevel.Normal;
            string reason = "";

            if ((critFps && _perfConsecutiveLowWindows >= 2) || maxFrameMs >= critSpikeMs)
            {
                detected = LoadLevel.Critical;
                reason = maxFrameMs >= critSpikeMs ? "严重单帧卡顿" : "逻辑帧率严重下降";
            }
            else if (_perfConsecutiveLowWindows >= 2 || maxFrameMs >= highSpikeMs)
            {
                detected = LoadLevel.High;
                if (maxFrameMs >= highSpikeMs) reason = "逻辑帧卡顿峰值";
                else if (highCpu) reason = "主线程 CPU 负载过高";
                else reason = "逻辑帧率持续偏低";
            }

            if (detected != LoadLevel.Normal)
            {
                bool escalated = detected > _loadLevel;
                bool cooldownElapsed = (nowUtc - _perfLastAlertUtc).TotalSeconds >= 10.0;

                if (escalated || cooldownElapsed)
                {
                    _perfLastAlertUtc = nowUtc;
                    string tag = detected == LoadLevel.Critical ? "CRITICAL" : "HIGH";
                    string msg = $"[PERF] [{tag}] 服务端高负载告警 ({reason}): " +
                                 $"FPS={actualFps:F1}/{targetFps}, AvgFrame={avgFrameMs:F1}ms, MaxFrame={maxFrameMs:F1}ms, " +
                                 $"CPU={cpuCorePct:F0}%, Mem={memMb:F0}MB, Players={GetRemotePlayerCount()}";
                    if (detected == LoadLevel.Critical)
                        Plugin.Log.LogError(msg);
                    else
                        Plugin.Log.LogWarning(msg);
                }

                if (_loadLevel != detected)
                {
                    _loadLevel = detected;
                    _statusDirty = true;
                }
            }
            else if (_loadLevel != LoadLevel.Normal)
            {
                double recoverSpikeMs = Math.Max(150.0, targetFrameMs * 3.5);
                if (actualFps >= targetFps * 0.85 && maxFrameMs < recoverSpikeMs)
                {
                    _loadLevel = LoadLevel.Normal;
                    _statusDirty = true;
                    Plugin.Log.LogInfo(
                        $"[PERF] [RECOVERED] 服务端负载已恢复正常: " +
                        $"FPS={actualFps:F1}/{targetFps}, AvgFrame={avgFrameMs:F1}ms, MaxFrame={maxFrameMs:F1}ms, " +
                        $"CPU={cpuCorePct:F0}%, Mem={memMb:F0}MB");
                }
            }
        }

        private int GetRemotePlayerCount()
        {
            var net = ComponentManager<Raft_Network>.Value;
            if (net == null || net.remoteUsers == null) return 0;
            int count = 0;
            foreach (var kv in net.remoteUsers)
            {
                if (kv.Value != null && !kv.Value.IsLocalPlayer)
                    count++;
            }
            return count;
        }

        private string PerformSave()
        {
            var save = ComponentManager<SaveAndLoad>.Value;
            if (save == null || _state != BootState.Running)
                return "Server is not in running state; cannot save yet.";

            try
            {
                ResetPerfMonitor(suppressSeconds: 2.5);
                save.SaveGame(sendRemoteMessage: true);
                Plugin.Log.LogInfo($"[Save] World '{SaveAndLoad.CurrentGameFileName}' saved successfully.");
                return $"Saved world '{SaveAndLoad.CurrentGameFileName}'.";
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[Save] Save failed: {ex}");
                return $"ERROR: Save failed: {ex.Message}";
            }
        }

        private void ProcessCommands()
        {
            if (_cmdServer == null) return;
            while (_cmdServer.TryDequeue(out var req))
            {
                string reply;
                try
                {
                    reply = ExecuteCommand(req.Line);
                }
                catch (Exception ex)
                {
                    reply = $"ERROR: {ex.Message}";
                }
                req.Reply?.Invoke(reply);
            }
        }

        private string ExecuteCommand(string line)
        {
            string[] parts = line.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return "";
            string cmd = parts[0].ToLowerInvariant();
            string arg = parts.Length > 1 ? parts[1].Trim() : "";

            switch (cmd)
            {
                case "help":
                    return "Server: status, code, list, save, say <msg>, kick <name|id>, ban <name|id|ip>, unban <id|ip>, banlist, pause, resume, fps <5-120>, admin <list|add|remove>, stop\n" +
                           "Cheats: wave <amp|calm|normal|storm|tsunami|mega|reset>, time <0-24|day|noon|sunset|night|freeze|unfreeze|speed <n>>, " +
                           "weather <calm|fog|bigwaves|rain|snow|snowrough|lock|unlock>, god <on|off>, heal, timescale <0.1-5>, cheat";

                case "status":
                {
                    var net = ComponentManager<Raft_Network>.Value;
                    var uptime = DateTime.UtcNow - _startedUtc;
                    string transportInfo = Plugin.ServerConfig.IsDirectTransport
                        ? $"DirectTCP:{Plugin.ServerConfig.DirectPort}"
                        : $"PlayFab(Code={(string.IsNullOrEmpty(net?.WorldCode) ? "none" : net.WorldCode)})";
                    return $"State={_state} | Transport={transportInfo} | World={SaveAndLoad.CurrentGameFileName} | Mode={GameManager.GameMode} | " +
                           $"RemotePlayers={GetRemotePlayerCount()} | " +
                           $"Paused={Time.timeScale == 0f} | FPS={_lastActualFps:F1}/{GameManager.targetFrameRate} (Avg={_lastAvgFrameMs:F1}ms, Max={_lastMaxFrameMs:F1}ms) | " +
                           $"CPU={_lastCpuCorePct:F0}% | Mem={_lastMemMb:F0}MB | Load={_loadLevel} | Uptime={uptime:hh\\:mm\\:ss}";
                }

                case "code":
                {
                    var net = ComponentManager<Raft_Network>.Value;
                    string code = net?.WorldCode ?? "";
                    return string.IsNullOrEmpty(code)
                        ? "No Crossplay World Code yet (ensure Crossplay=true and wait a few seconds)."
                        : $"World Code: {code}";
                }

                case "list":
                {
                    var net = ComponentManager<Raft_Network>.Value;
                    if (net == null || net.remoteUsers == null) return "No players.";
                    var sb = new StringBuilder();
                    int n = 0;
                    foreach (var kv in net.remoteUsers)
                    {
                        if (kv.Value == null) continue;
                        string role = kv.Value.IsLocalPlayer ? "[HOST]" : "[PLAYER]";
                        string idStr = Plugin.ServerConfig.IsDirectTransport ? kv.Key.Id.ToString() : kv.Key.Id.ToString("X");
                        sb.AppendLine($"{role} Name='{kv.Value.visualName}' ID={idStr}");
                        n++;
                    }
                    return n == 0 ? "No players." : sb.ToString().TrimEnd();
                }

                case "save":
                    return PerformSave();

                case "say":
                {
                    if (string.IsNullOrWhiteSpace(arg)) return "Usage: say <message>";
                    var chat = ComponentManager<ChatManager>.Value;
                    var net = ComponentManager<Raft_Network>.Value;
                    if (chat == null || net == null) return "ChatManager not ready.";
                    chat.SendChatMessage("[Server] " + arg, net.LocalSteamID);
                    Plugin.Log.LogInfo($"[Chat] [Server] {arg}");
                    return $"Broadcasted: {arg}";
                }

                case "kick":
                {
                    if (string.IsNullOrWhiteSpace(arg)) return "Usage: kick <playerName|entityId>";
                    var net = ComponentManager<Raft_Network>.Value;
                    if (net == null) return "Network not ready.";
                    foreach (var kv in net.remoteUsers)
                    {
                        if (kv.Value == null || kv.Value.IsLocalPlayer) continue;
                        string hexId = kv.Key.Id.ToString("X");
                        string decId = kv.Key.Id.ToString();
                        if (string.Equals(kv.Value.visualName, arg, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(hexId, arg, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(decId, arg, StringComparison.OrdinalIgnoreCase))
                        {
                            net.SendP2P(kv.Key, new Message(Messages.KickUser), EP2PSend.k_EP2PSendReliable, NetworkChannel.Channel_Game);
                            if (DirectTransportManager.IsDirectActive)
                                DirectTransportManager.Transport?.DisconnectPeer(kv.Key.Id);
                            Plugin.Log.LogInfo($"[Admin] Kicked player '{kv.Value.visualName}' ({decId}).");
                            return $"Kicked '{kv.Value.visualName}' ({decId}).";
                        }
                    }
                    return $"Player '{arg}' not found.";
                }

                case "ban":
                {
                    if (string.IsNullOrWhiteSpace(arg)) return "Usage: ban <playerName|steamId|ip>";
                    var transport = DirectTransportManager.Transport;
                    if (transport == null || !DirectTransportManager.IsDirectActive)
                        return "Ban list is only supported in Direct TCP mode.";

                    var net = ComponentManager<Raft_Network>.Value;
                    if (net != null && net.remoteUsers != null)
                    {
                        foreach (var kv in net.remoteUsers)
                        {
                            if (kv.Value == null || kv.Value.IsLocalPlayer) continue;
                            string hexId = kv.Key.Id.ToString("X");
                            string decId = kv.Key.Id.ToString();
                            if (string.Equals(kv.Value.visualName, arg, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(hexId, arg, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(decId, arg, StringComparison.OrdinalIgnoreCase))
                            {
                                var ip = transport.GetPeerIp(kv.Key.Id);
                                transport.BanSteamId(kv.Key.Id);
                                if (ip != null) transport.BanIp(ip);
                                SaveBanListFromTransport(transport);
                                net.SendP2P(kv.Key, new Message(Messages.KickUser), EP2PSend.k_EP2PSendReliable, NetworkChannel.Channel_Game);
                                transport.DisconnectPeer(kv.Key.Id);
                                Plugin.Log.LogInfo($"[Admin] Banned player '{kv.Value.visualName}' (SteamID={decId}, IP={ip}).");
                                return $"Banned '{kv.Value.visualName}' (SteamID={decId}, IP={ip}).";
                            }
                        }
                    }

                    if (ulong.TryParse(arg, out ulong rawId) && rawId != 0)
                    {
                        transport.BanSteamId(rawId);
                        SaveBanListFromTransport(transport);
                        transport.DisconnectPeer(rawId);
                        Plugin.Log.LogInfo($"[Admin] Banned SteamID {rawId}.");
                        return $"Banned SteamID {rawId}.";
                    }

                    if (System.Net.IPAddress.TryParse(arg, out var parsedIp))
                    {
                        transport.BanIp(parsedIp);
                        SaveBanListFromTransport(transport);
                        Plugin.Log.LogInfo($"[Admin] Banned IP {parsedIp}.");
                        return $"Banned IP {parsedIp}.";
                    }

                    return $"Player/SteamID/IP '{arg}' not found or invalid.";
                }

                case "unban":
                {
                    if (string.IsNullOrWhiteSpace(arg)) return "Usage: unban <steamId|ip>";
                    var transport = DirectTransportManager.Transport;
                    if (transport == null || !DirectTransportManager.IsDirectActive)
                        return "Ban list is only supported in Direct TCP mode.";

                    bool removed = false;
                    if (ulong.TryParse(arg, out ulong rawId))
                        removed = transport.UnbanSteamId(rawId);
                    else if (System.Net.IPAddress.TryParse(arg, out var parsedIp))
                        removed = transport.UnbanIp(parsedIp);

                    if (removed)
                    {
                        SaveBanListFromTransport(transport);
                        Plugin.Log.LogInfo($"[Admin] Unbanned '{arg}'.");
                        return $"Unbanned '{arg}'.";
                    }
                    return $"'{arg}' was not in the ban list.";
                }

                case "banlist":
                {
                    var transport = DirectTransportManager.Transport;
                    if (transport == null || !DirectTransportManager.IsDirectActive)
                        return "Ban list is only supported in Direct TCP mode.";

                    var sb = new StringBuilder();
                    foreach (var id in transport.GetBannedSteamIds())
                        sb.AppendLine($"SteamID: {id}");
                    foreach (var ip in transport.GetBannedIps())
                        sb.AppendLine($"IP: {ip}");
                    return sb.Length == 0 ? "Ban list is empty." : sb.ToString().TrimEnd();
                }

                case "pause":
                    _manualPause = true;
                    Time.timeScale = 0f;
                    ApplyActiveTargetFps();
                    _statusDirty = true;
                    return $"Simulation paused (Time.timeScale = 0, IdleFPS = {ActiveTargetFps}).";

                case "resume":
                    _manualPause = false;
                    _isPausedByEmpty = false;
                    Time.timeScale = Mathf.Clamp(CheatSyncManager.State.GameTimeScale, 0.1f, 5f);
                    ApplyActiveTargetFps();
                    _statusDirty = true;
                    return $"Simulation resumed (Time.timeScale = {Time.timeScale:F2}, TargetFPS = {ActiveTargetFps}).";

                case "fps":
                {
                    if (!int.TryParse(arg, out int fps) || fps < 5 || fps > 120)
                        return "Usage: fps <5-120>";
                    Plugin.ServerConfig.TargetFps = fps;
                    ApplyActiveTargetFps();
                    return $"Target FPS set to {fps} (active now: {ActiveTargetFps}).";
                }

                case "gc":
                case "trim":
                    HeadlessPerformancePatches.RequestMemoryTrim("rcon", force: true);
                    return $"Memory trim requested (current reported: {MeasureMemoryMb():F0} MB).";

                case "mem":
                case "memory":
                    return HeadlessPerformancePatches.GetMemoryBreakdownReport();

                case "wave":
                case "waves":
                    return ExecuteWaveCommand(arg);

                case "time":
                    return ExecuteTimeCommand(arg);

                case "weather":
                    return ExecuteWeatherCommand(arg);

                case "admin":
                case "admins":
                    return ExecuteAdminCommand(arg);

                case "god":
                {
                    string v = arg.ToLowerInvariant();
                    if (string.IsNullOrEmpty(v))
                        return $"GodModeAll = {(CheatSyncManager.State.GodModeAll ? "ON" : "OFF")} (Usage: god <on|off>)";
                    if (v == "on" || v == "1" || v == "true")
                        CheatSyncManager.State.GodModeAll = true;
                    else if (v == "off" || v == "0" || v == "false")
                        CheatSyncManager.State.GodModeAll = false;
                    else
                        return "Usage: god <on|off>";
                    CheatSyncManager.BroadcastCurrentState();
                    Plugin.Log.LogInfo($"[Cheat] GodModeAll set to {CheatSyncManager.State.GodModeAll}");
                    return $"GodModeAll = {(CheatSyncManager.State.GodModeAll ? "ON (all players invulnerable & full stats)" : "OFF")}";
                }

                case "heal":
                {
                    CheatSyncManager.State.HealPulseCounter++;
                    CheatSyncManager.BroadcastCurrentState();
                    Plugin.Log.LogInfo("[Cheat] Broadcasted full heal to all players.");
                    return "Restored full health, hunger, thirst & oxygen for all players.";
                }

                case "timescale":
                {
                    if (string.IsNullOrWhiteSpace(arg))
                        return $"GameTimeScale = {CheatSyncManager.State.GameTimeScale:F2}x (Usage: timescale <0.1-5.0>)";
                    if (!float.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out float ts) || ts < 0.1f || ts > 5.0f)
                        return "Usage: timescale <0.1-5.0> (1.0 = normal)";
                    CheatSyncManager.State.GameTimeScale = ts;
                    if (!_manualPause && !_isPausedByEmpty)
                        Time.timeScale = ts;
                    CheatSyncManager.BroadcastCurrentState();
                    Plugin.Log.LogInfo($"[Cheat] GameTimeScale set to {ts:F2}x");
                    return $"GameTimeScale set to {ts:F2}x (synced to all Direct TCP clients).";
                }

                case "cheat":
                case "cheats":
                {
                    var st = CheatSyncManager.State;
                    var sky = ComponentManager<AzureSkyController>.Value;
                    var wm = ComponentManager<WeatherManager>.Value;
                    float curHour = sky?.timeOfDay != null ? sky.timeOfDay.hour : 0f;
                    string weatherStr = wm != null ? wm.GetCurrentWeatherType().ToString() : "unknown";
                    return $"[Cheats] Wave: Amp={st.WaveAmplitudeMultiplier:F2}x, Wind={st.WaveWindMultiplier:F2}x, Freq={st.WaveFrequencyScale:F2}x | " +
                           $"Time: {curHour:F2}h (Frozen={st.TimeFrozen}, Speed={st.TimeSpeedMultiplier:F2}x) | " +
                           $"Weather: {weatherStr} (Locked={_weatherLocked}) | " +
                           $"GodMode={st.GodModeAll} | TimeScale={st.GameTimeScale:F2}x";
                }

                case "stop":
                case "quit":
                case "shutdown":
                    if (_state != BootState.ShuttingDown)
                    {
                        StartCoroutine(GracefulShutdown());
                    }
                    return "Saving world and shutting down server...";

                default:
                    return $"Unknown command '{cmd}'. Type 'help' for commands.";
            }
        }

        private string ExecuteWaveCommand(string arg)
        {
            var st = CheatSyncManager.State;
            if (string.IsNullOrWhiteSpace(arg) || arg.Equals("status", StringComparison.OrdinalIgnoreCase))
            {
                return $"Wave: Amp={st.WaveAmplitudeMultiplier:F2}x, Wind={st.WaveWindMultiplier:F2}x, " +
                       $"Freq={st.WaveFrequencyScale:F2}x, Horiz={st.WaveHorizontalScale:F2}x\n" +
                       "Usage: wave <0-15> [wind 0-6] [freq 0.2-4] | wave <calm|normal|storm|tsunami|mega|reset>";
            }

            string[] tokens = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string sub = tokens[0].ToLowerInvariant();
            bool switchToBigWavesWeather = false;

            switch (sub)
            {
                case "reset":
                case "normal":
                case "default":
                    st.WaveAmplitudeMultiplier = 1f;
                    st.WaveWindMultiplier = 1f;
                    st.WaveFrequencyScale = 1f;
                    st.WaveHorizontalScale = 1f;
                    break;

                case "calm":
                case "flat":
                    st.WaveAmplitudeMultiplier = 0.08f;
                    st.WaveWindMultiplier = 0.2f;
                    st.WaveFrequencyScale = 1f;
                    st.WaveHorizontalScale = 0.2f;
                    ComponentManager<WeatherManager>.Value?.SetWeather(UniqueWeatherType.Calm, instant: true);
                    break;

                case "storm":
                    st.WaveAmplitudeMultiplier = 2.5f;
                    st.WaveWindMultiplier = 1.8f;
                    st.WaveFrequencyScale = 0.9f;
                    st.WaveHorizontalScale = 1.4f;
                    switchToBigWavesWeather = true;
                    break;

                case "super":
                case "tsunami":
                    st.WaveAmplitudeMultiplier = 6.0f;
                    st.WaveWindMultiplier = 2.5f;
                    st.WaveFrequencyScale = 0.7f;
                    st.WaveHorizontalScale = 1.8f;
                    switchToBigWavesWeather = true;
                    break;

                case "mega":
                case "extreme":
                    st.WaveAmplitudeMultiplier = 10.0f;
                    st.WaveWindMultiplier = 3.2f;
                    st.WaveFrequencyScale = 0.55f;
                    st.WaveHorizontalScale = 2.2f;
                    switchToBigWavesWeather = true;
                    break;

                default:
                    if (!float.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float amp) || amp < 0f || amp > 15f)
                        return "Usage: wave <0-15> [wind 0-6] [freq 0.2-4] | wave <calm|normal|storm|tsunami|mega|reset>";
                    st.WaveAmplitudeMultiplier = amp;
                    if (tokens.Length >= 2 && float.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float wind))
                        st.WaveWindMultiplier = Mathf.Clamp(wind, 0.05f, 6f);
                    else
                        st.WaveWindMultiplier = amp > 1f ? Mathf.Clamp(1f + (amp - 1f) * 0.3f, 1f, 3.5f) : Mathf.Clamp(amp, 0.1f, 1f);
                    if (tokens.Length >= 3 && float.TryParse(tokens[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float freq))
                        st.WaveFrequencyScale = Mathf.Clamp(freq, 0.2f, 4f);
                    else
                        st.WaveFrequencyScale = amp >= 4f ? 0.7f : 1f;
                    st.WaveHorizontalScale = Mathf.Clamp(amp > 1f ? 1f + (amp - 1f) * 0.15f : amp, 0f, 2.5f);
                    if (amp >= 2.5f)
                        switchToBigWavesWeather = true;
                    break;
            }

            if (switchToBigWavesWeather)
            {
                ComponentManager<WeatherManager>.Value?.SetWeather(UniqueWeatherType.BigWaves, instant: true);
            }

            CheatSyncManager.BroadcastCurrentState();
            string msg = $"Wave updated: Amp={st.WaveAmplitudeMultiplier:F2}x, Wind={st.WaveWindMultiplier:F2}x, Freq={st.WaveFrequencyScale:F2}x, Horiz={st.WaveHorizontalScale:F2}x (synced to all clients)";
            Plugin.Log.LogInfo("[Cheat] " + msg);
            return msg;
        }

        private string ExecuteTimeCommand(string arg)
        {
            var sky = ComponentManager<AzureSkyController>.Value;
            if (sky == null || sky.timeOfDay == null)
                return "AzureSkyController not ready yet.";

            var st = CheatSyncManager.State;
            if (string.IsNullOrWhiteSpace(arg) || arg.Equals("status", StringComparison.OrdinalIgnoreCase))
            {
                return $"Time: {sky.timeOfDay.hour:F2}h | Day={WorldManager.DayCounter} | Frozen={st.TimeFrozen} | Speed={st.TimeSpeedMultiplier:F2}x\n" +
                       "Usage: time <0-24> | time <dawn|day|noon|sunset|night> | time <freeze|unfreeze> | time speed <0.1-20>";
            }

            string[] tokens = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string sub = tokens[0].ToLowerInvariant();

            switch (sub)
            {
                case "freeze":
                case "lock":
                    st.TimeFrozen = true;
                    st.FrozenHour = sky.timeOfDay.hour;
                    CheatSyncManager.BroadcastCurrentState();
                    Plugin.Log.LogInfo($"[Cheat] Time frozen at {st.FrozenHour:F2}h");
                    return $"Time frozen at {st.FrozenHour:F2}h.";

                case "unfreeze":
                case "unlock":
                    st.TimeFrozen = false;
                    CheatSyncManager.BroadcastCurrentState();
                    Plugin.Log.LogInfo("[Cheat] Time unfrozen.");
                    return $"Time unfrozen (speed={st.TimeSpeedMultiplier:F2}x).";

                case "speed":
                {
                    if (tokens.Length < 2 || !float.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float spd) || spd < 0.05f || spd > 50f)
                        return "Usage: time speed <0.05-50> (1.0 = normal, 0 = use 'time freeze')";
                    st.TimeFrozen = false;
                    st.TimeSpeedMultiplier = spd;
                    CheatSyncManager.BroadcastCurrentState();
                    Plugin.Log.LogInfo($"[Cheat] Time speed set to {spd:F2}x");
                    return $"Day/night speed set to {spd:F2}x.";
                }

                case "dawn":
                case "sunrise":
                    return SetTimeHour(sky, 5.5f);
                case "day":
                case "morning":
                    return SetTimeHour(sky, 8.0f);
                case "noon":
                    return SetTimeHour(sky, 12.0f);
                case "sunset":
                case "dusk":
                    return SetTimeHour(sky, 18.5f);
                case "night":
                case "midnight":
                    return SetTimeHour(sky, 23.0f);

                default:
                    if (!float.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float hour) || hour < 0f || hour > 24f)
                        return "Usage: time <0-24> | time <dawn|day|noon|sunset|night> | time <freeze|unfreeze> | time speed <0.1-20>";
                    return SetTimeHour(sky, hour >= 24f ? 0f : hour);
            }
        }

        private string SetTimeHour(AzureSkyController sky, float hour)
        {
            sky.timeOfDay.GotoTime(hour);
            if (CheatSyncManager.State.TimeFrozen)
            {
                CheatSyncManager.State.FrozenHour = hour;
                CheatSyncManager.BroadcastCurrentState();
            }
            Plugin.Log.LogInfo($"[Cheat] World time set to {hour:F2}h.");
            return $"World time set to {hour:F2}h (Frozen={CheatSyncManager.State.TimeFrozen}).";
        }

        private string ExecuteWeatherCommand(string arg)
        {
            var wm = ComponentManager<WeatherManager>.Value;
            if (wm == null) return "WeatherManager not ready yet.";

            if (string.IsNullOrWhiteSpace(arg) || arg.Equals("status", StringComparison.OrdinalIgnoreCase))
            {
                return $"Weather: {wm.GetCurrentWeatherType()} | Locked={_weatherLocked}\n" +
                       "Usage: weather <default|calm|fog|bigwaves|rain|snow|snowrough> | weather <lock|unlock>";
            }

            string sub = arg.Trim().ToLowerInvariant();
            if (sub == "lock" || sub == "freeze")
            {
                _weatherLocked = true;
                wm.WeatherTimer = 99999f;
                Plugin.Log.LogInfo($"[Cheat] Weather locked at {wm.GetCurrentWeatherType()}.");
                return $"Weather locked at {wm.GetCurrentWeatherType()}.";
            }
            if (sub == "unlock" || sub == "unfreeze")
            {
                _weatherLocked = false;
                wm.WeatherTimer = 300f;
                Plugin.Log.LogInfo("[Cheat] Weather unlocked.");
                return "Weather unlocked.";
            }

            if (sub == "storm") sub = "bigwaves";
            if (Enum.TryParse<UniqueWeatherType>(sub, ignoreCase: true, out var wt))
            {
                wm.SetWeather(wt, instant: true);
                if (_weatherLocked) wm.WeatherTimer = 99999f;
                Plugin.Log.LogInfo($"[Cheat] Weather set to {wt}.");
                return $"Weather changed to {wt} (Locked={_weatherLocked}).";
            }

            return "Unknown weather. Available: default, calm, fog, bigwaves (storm), rain, snow, snowrough, lock, unlock";
        }

        private void LoadAdmins()
        {
            _adminSteamIds.Clear();
            ParseAdminIdList(Plugin.ServerConfig?.AdminSteamIds);

            try
            {
                string cfgDir = Path.Combine(BepInEx.Paths.BepInExRootPath, "config");
                Directory.CreateDirectory(cfgDir);
                _adminsFilePath = Path.Combine(cfgDir, "raft_admins.txt");
                if (File.Exists(_adminsFilePath))
                {
                    foreach (string line in File.ReadAllLines(_adminsFilePath, Encoding.UTF8))
                    {
                        string trimmed = line.Trim();
                        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("#")) continue;
                        ParseAdminIdList(trimmed);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[Admin] Failed to load raft_admins.txt: {ex.Message}");
            }

            Plugin.Log.LogInfo($"[Admin] Loaded {_adminSteamIds.Count} admin SteamID(s).");
        }

        private void ParseAdminIdList(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (string token in raw.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (ulong.TryParse(token.Trim(), out ulong id) && id > 0)
                    _adminSteamIds.Add(id);
            }
        }

        private void SaveAdminsFile()
        {
            if (string.IsNullOrEmpty(_adminsFilePath)) return;
            try
            {
                var lines = new List<string> { "# RaftDedicated Admin SteamID64 list (one per line)" };
                foreach (ulong id in _adminSteamIds)
                    lines.Add(id.ToString());
                File.WriteAllLines(_adminsFilePath, lines, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[Admin] Failed to save raft_admins.txt: {ex.Message}");
            }
        }

        private bool IsAdmin(ulong steamId)
        {
            return steamId > 0 && _adminSteamIds.Contains(steamId);
        }

        private string HandleClientCheatCommand(ulong peerId, string line)
        {
            if (!IsAdmin(peerId))
            {
                Plugin.Log.LogWarning($"[Admin] Denied cheat command from non-admin SteamID {peerId}: '{line}'");
                return "Permission denied: you are not a server admin.";
            }

            string[] parts = line.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return "";
            string cmd = parts[0].ToLowerInvariant();

            switch (cmd)
            {
                case "wave":
                case "waves":
                case "time":
                case "weather":
                case "god":
                case "heal":
                case "timescale":
                case "cheat":
                case "cheats":
                case "admin":
                case "admins":
                case "list":
                case "status":
                case "save":
                    Plugin.Log.LogInfo($"[Admin:{peerId}] Executed: {line}");
                    return ExecuteCommand(line);
                default:
                    return $"Command '{cmd}' is not allowed from remote client.";
            }
        }

        private bool TryResolvePlayerSteamId(string target, out ulong steamId, out string playerName)
        {
            steamId = 0;
            playerName = null;
            if (string.IsNullOrWhiteSpace(target)) return false;

            string t = target.Trim();
            if (ulong.TryParse(t, out ulong parsedId) && parsedId >= 76561190000000000UL)
            {
                steamId = parsedId;
                var net = ComponentManager<Raft_Network>.Value;
                if (net?.remoteUsers != null)
                {
                    foreach (var kv in net.remoteUsers)
                    {
                        if (kv.Value != null && !kv.Value.IsLocalPlayer && kv.Key.Id == parsedId)
                        {
                            playerName = kv.Value.visualName;
                            break;
                        }
                    }
                }
                return true;
            }

            var network = ComponentManager<Raft_Network>.Value;
            if (network?.remoteUsers != null)
            {
                foreach (var kv in network.remoteUsers)
                {
                    if (kv.Value == null || kv.Value.IsLocalPlayer) continue;
                    if (string.Equals(kv.Value.visualName, t, StringComparison.OrdinalIgnoreCase))
                    {
                        steamId = kv.Key.Id;
                        playerName = kv.Value.visualName;
                        return true;
                    }
                }
            }
            return false;
        }

        private string ExecuteAdminCommand(string arg)
        {
            if (string.IsNullOrWhiteSpace(arg) || arg.Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                if (_adminSteamIds.Count == 0)
                    return "No admins configured. Use: admin add <SteamID64|PlayerName>";

                var net = ComponentManager<Raft_Network>.Value;
                var sb = new StringBuilder();
                sb.AppendLine($"Admins ({_adminSteamIds.Count}):");
                foreach (ulong id in _adminSteamIds)
                {
                    string onlineName = null;
                    if (net?.remoteUsers != null)
                    {
                        foreach (var kv in net.remoteUsers)
                        {
                            if (kv.Value != null && !kv.Value.IsLocalPlayer && kv.Key.Id == id)
                            {
                                onlineName = kv.Value.visualName;
                                break;
                            }
                        }
                    }
                    sb.AppendLine(onlineName != null ? $"  - {id} ({onlineName} [ONLINE])" : $"  - {id}");
                }
                return sb.ToString().TrimEnd();
            }

            string[] tokens = arg.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            string sub = tokens[0].ToLowerInvariant();
            string target = tokens.Length > 1 ? tokens[1].Trim() : "";

            if (sub == "add")
            {
                if (string.IsNullOrWhiteSpace(target))
                    return "Usage: admin add <SteamID64|OnlinePlayerName>";
                if (!TryResolvePlayerSteamId(target, out ulong id, out string name))
                    return $"Could not resolve '{target}' to a valid SteamID64 or online player.";

                bool added = _adminSteamIds.Add(id);
                SaveAdminsFile();
                CheatSyncManager.BroadcastCurrentState();
                string label = name != null ? $"{name} ({id})" : id.ToString();
                Plugin.Log.LogInfo($"[Admin] Added admin: {label}");
                return added ? $"Added admin: {label} (F9 panel unlocked immediately if online)." : $"{label} is already an admin.";
            }

            if (sub == "remove" || sub == "del" || sub == "rm")
            {
                if (string.IsNullOrWhiteSpace(target))
                    return "Usage: admin remove <SteamID64|OnlinePlayerName>";
                if (!TryResolvePlayerSteamId(target, out ulong id, out string name))
                    return $"Could not resolve '{target}' to a valid SteamID64 or online player.";

                bool removed = _adminSteamIds.Remove(id);
                SaveAdminsFile();
                CheatSyncManager.BroadcastCurrentState();
                string label = name != null ? $"{name} ({id})" : id.ToString();
                Plugin.Log.LogInfo($"[Admin] Removed admin: {label}");
                return removed ? $"Removed admin: {label}." : $"{label} is not an admin.";
            }

            return "Usage: admin <list | add <SteamID64|PlayerName> | remove <SteamID64|PlayerName>>";
        }

        private IEnumerator GracefulShutdown()
        {
            _state = BootState.ShuttingDown;
            WriteStatusFile("shutting_down");
            Plugin.Log.LogInfo("[Shutdown] Graceful shutdown requested. Saving world...");

            Time.timeScale = 1f;
            var save = ComponentManager<SaveAndLoad>.Value;
            if (save != null && !Raft_Network.InMenuScene && Raft_Network.WorldHasBeenRecieved)
            {
                try
                {
                    save.SaveGame(sendRemoteMessage: true);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError($"[Shutdown] Error saving game: {ex}");
                }
            }

            yield return new WaitForSecondsRealtime(1.5f);

            try
            {
                if (DirectTransportManager.IsDirectActive)
                    DirectTransportManager.StopDirectSession();
            }
            catch { }

            var net = ComponentManager<Raft_Network>.Value;
            if (net != null)
            {
                try
                {
                    net.CleanupState();
                }
                catch { }
            }

            _cmdServer?.Dispose();
            Plugin.Log.LogInfo("[Shutdown] Exiting Raft process.");
            WriteStatusFile("stopped");
            Application.Quit();

            // Fallback in case Unity batchmode/Wine hangs after Application.Quit()
            yield return new WaitForSecondsRealtime(2f);
            Environment.Exit(0);
        }

        private void WriteStatusFile(string state)
        {
            string path = Plugin.ServerConfig?.StatusFile;
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                var net = ComponentManager<Raft_Network>.Value;
                string worldCode = net?.WorldCode ?? "";
                string worldName = SaveAndLoad.CurrentGameFileName ?? Plugin.ServerConfig.WorldName ?? "";
                string steamId = SteamManager.Initialized ? SteamUser.GetSteamID().m_SteamID.ToString() : "";
                int remotePlayers = GetRemotePlayerCount();

                var sb = new StringBuilder();
                sb.Append("{\n");
                sb.Append($"  \"state\": \"{EscapeJson(state)}\",\n");
                sb.Append($"  \"transport\": \"{EscapeJson(Plugin.ServerConfig.Transport)}\",\n");
                sb.Append($"  \"directPort\": {Plugin.ServerConfig.DirectPort},\n");
                sb.Append($"  \"worldName\": \"{EscapeJson(worldName)}\",\n");
                sb.Append($"  \"gameMode\": \"{EscapeJson(GameManager.GameMode.ToString())}\",\n");
                sb.Append($"  \"worldCode\": \"{EscapeJson(worldCode)}\",\n");
                sb.Append($"  \"steamHostId\": \"{EscapeJson(steamId)}\",\n");
                sb.Append($"  \"remotePlayers\": {remotePlayers},\n");
                sb.Append($"  \"paused\": {(Time.timeScale == 0f ? "true" : "false")},\n");
                sb.Append($"  \"targetFps\": {GameManager.targetFrameRate},\n");
                sb.Append($"  \"actualFps\": {_lastActualFps.ToString("F1", CultureInfo.InvariantCulture)},\n");
                sb.Append($"  \"avgFrameMs\": {_lastAvgFrameMs.ToString("F1", CultureInfo.InvariantCulture)},\n");
                sb.Append($"  \"maxFrameMs\": {_lastMaxFrameMs.ToString("F1", CultureInfo.InvariantCulture)},\n");
                sb.Append($"  \"cpuCorePct\": {_lastCpuCorePct.ToString("F0", CultureInfo.InvariantCulture)},\n");
                sb.Append($"  \"memoryMb\": {_lastMemMb.ToString("F0", CultureInfo.InvariantCulture)},\n");
                sb.Append($"  \"loadLevel\": \"{_loadLevel.ToString().ToLowerInvariant()}\",\n");
                sb.Append($"  \"savePath\": \"{EscapeJson(SaveAndLoad.WorldPath ?? "")}\",\n");
                sb.Append($"  \"updatedUtc\": \"{DateTime.UtcNow:O}\"\n");
                sb.Append("}\n");

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch
            {
                // Non-fatal
            }
        }

        private static string SanitizeWorldName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string trimmed = raw.Trim();
            if (trimmed == "." || trimmed == ".." || trimmed.Contains("..")
                || trimmed.Contains("/") || trimmed.Contains("\\"))
                return null;
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                if (trimmed.IndexOf(c) >= 0) return null;
            }
            return trimmed;
        }

        private string GetBanListPath()
        {
            string statusPath = Plugin.ServerConfig?.StatusFile;
            string dir = !string.IsNullOrWhiteSpace(statusPath) ? Path.GetDirectoryName(statusPath) : BepInEx.Paths.BepInExRootPath;
            return Path.Combine(string.IsNullOrEmpty(dir) ? BepInEx.Paths.BepInExRootPath : dir, "banlist.txt");
        }

        private void ApplyBanListToTransport(DirectTcpTransport transport)
        {
            if (transport == null) return;
            string path = GetBanListPath();
            if (!File.Exists(path)) return;
            try
            {
                foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith("#")) continue;
                    if (line.StartsWith("steam:", StringComparison.OrdinalIgnoreCase)
                        && ulong.TryParse(line.Substring(6).Trim(), out ulong sid))
                    {
                        transport.BanSteamId(sid);
                    }
                    else if (line.StartsWith("ip:", StringComparison.OrdinalIgnoreCase)
                        && System.Net.IPAddress.TryParse(line.Substring(3).Trim(), out var ip))
                    {
                        transport.BanIp(ip);
                    }
                }
                Plugin.Log.LogInfo($"[Admin] Loaded ban list from {path}.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[Admin] Failed to load ban list: {ex.Message}");
            }
        }

        private void SaveBanListFromTransport(DirectTcpTransport transport)
        {
            if (transport == null) return;
            try
            {
                string path = GetBanListPath();
                var sb = new StringBuilder();
                sb.AppendLine("# RaftDedicated Ban List (steam:<SteamID64> or ip:<IPAddress>)");
                foreach (var sid in transport.GetBannedSteamIds())
                    sb.AppendLine($"steam:{sid}");
                foreach (var ip in transport.GetBannedIps())
                    sb.AppendLine($"ip:{ip}");
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[Admin] Failed to save ban list: {ex.Message}");
            }
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n");
        }
    }
}
