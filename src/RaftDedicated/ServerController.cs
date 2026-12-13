using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using RaftDirectTransport;
using Steamworks;
using UnityEngine;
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
        private DateTime _startedUtc;

        private void Awake()
        {
            _startedUtc = DateTime.UtcNow;
            _cmdServer = new CommandServer(Plugin.ServerConfig.ControlPort);
            _cmdServer.Start();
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

            Plugin.Log.LogInfo($"[Save] Scanning worlds in: {SaveAndLoad.WorldPath}");
            RGD_Game loadedWorld = FindWorldSave(cfg.WorldName, out string matchedFolderName);

            if (loadedWorld != null)
            {
                Plugin.Log.LogInfo($"[Save] Found original save '{matchedFolderName}' (Mode={loadedWorld.mode}, SaveVersion={loadedWorld.versionNumber}, PlayTime={TimeSpan.FromSeconds(loadedWorld.timePlayedSeconds):hh\\:mm\\:ss})");
                SaveAndLoad.WorldToLoad = loadedWorld;
                GameModeValueManager.SelectCurrentGameMode(loadedWorld.mode);
                GameManager.IsInNewGame = false;
            }
            else if (cfg.CreateIfMissing)
            {
                Plugin.Log.LogInfo($"[Save] World '{cfg.WorldName}' not found. Creating new {cfg.GameMode} world...");
                GameModeValueManager.SelectCurrentGameMode(cfg.GameMode);
                GameManager.IsInNewGame = true;
                SaveAndLoad.CurrentGameFileName = cfg.WorldName.TrimEnd();
            }
            else
            {
                Plugin.Log.LogError($"[Save] World '{cfg.WorldName}' not found in '{SaveAndLoad.WorldPath}' and CreateIfMissing=false.");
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
                return;
            }

            if (!Plugin.ServerConfig.PauseWhenEmpty) return;

            int remoteCount = GetRemotePlayerCount();
            if (remoteCount == 0 && !_isPausedByEmpty)
            {
                _isPausedByEmpty = true;
                Time.timeScale = 0f;
                Plugin.Log.LogInfo("[Sim] 0 remote players online — world simulation paused.");
                _statusDirty = true;
            }
            else if (remoteCount > 0 && _isPausedByEmpty)
            {
                _isPausedByEmpty = false;
                Time.timeScale = 1f;
                Plugin.Log.LogInfo($"[Sim] {remoteCount} player(s) online — world simulation resumed.");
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
                    return "Commands: status, code, list, save, say <msg>, kick <name|id>, pause, resume, fps <5-120>, stop";

                case "status":
                {
                    var net = ComponentManager<Raft_Network>.Value;
                    var uptime = DateTime.UtcNow - _startedUtc;
                    string transportInfo = Plugin.ServerConfig.IsDirectTransport
                        ? $"DirectTCP:{Plugin.ServerConfig.DirectPort}"
                        : $"PlayFab(Code={(string.IsNullOrEmpty(net?.WorldCode) ? "none" : net.WorldCode)})";
                    return $"State={_state} | Transport={transportInfo} | World={SaveAndLoad.CurrentGameFileName} | Mode={GameManager.GameMode} | " +
                           $"RemotePlayers={GetRemotePlayerCount()} | " +
                           $"Paused={Time.timeScale == 0f} | TargetFPS={GameManager.targetFrameRate} | Uptime={uptime:hh\\:mm\\:ss}";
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

                case "pause":
                    _manualPause = true;
                    Time.timeScale = 0f;
                    _statusDirty = true;
                    return "Simulation paused (Time.timeScale = 0).";

                case "resume":
                    _manualPause = false;
                    _isPausedByEmpty = false;
                    Time.timeScale = 1f;
                    _statusDirty = true;
                    return "Simulation resumed (Time.timeScale = 1).";

                case "fps":
                {
                    if (!int.TryParse(arg, out int fps) || fps < 5 || fps > 120)
                        return "Usage: fps <5-120>";
                    Plugin.ServerConfig.TargetFps = fps;
                    GameManager.targetFrameRate = fps;
                    Application.targetFrameRate = fps;
                    return $"Target FPS set to {fps}.";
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

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n");
        }
    }
}
