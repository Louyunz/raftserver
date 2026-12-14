using System;
using System.Collections;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using RaftDirectTransport;
using Steamworks;
using UnityEngine;

namespace RaftDirectClient
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class ClientPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.raft.directclient";
        public const string PluginName = "RaftDirectClient";
        public const string PluginVersion = "1.0.0";

        public static ManualLogSource Log { get; private set; }

        private ConfigEntry<string> _cfgHost;
        private ConfigEntry<int> _cfgPort;
        private ConfigEntry<bool> _cfgRememberPassword;
        private ConfigEntry<string> _cfgPassword;
        private ConfigEntry<KeyCode> _cfgToggleKey;
        private ConfigEntry<KeyCode> _cfgCheatPanelKey;
        private ConfigEntry<bool> _cfgShowMenuButton;

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;

            // Do not interfere when running in dedicated server mode
            if (HasCliFlag("-dedicated") || Environment.GetEnvironmentVariable("RAFT_DEDICATED") == "1")
            {
                Log.LogInfo("RaftDirectClient detected -dedicated server mode; staying inactive.");
                return;
            }

            _cfgHost = Config.Bind("DirectConnect", "LastHost", "127.0.0.1", "Last connected server IP or hostname.");
            _cfgPort = Config.Bind("DirectConnect", "LastPort", 27015, "Last connected server TCP port.");
            _cfgRememberPassword = Config.Bind("DirectConnect", "RememberPassword", false, "Save server password in plaintext config file (disabled by default for security).");
            _cfgPassword = Config.Bind("DirectConnect", "LastPassword", "", "Optional server password (only saved when RememberPassword=true).");
            _cfgToggleKey = Config.Bind("UI", "ToggleKey", KeyCode.F8, "Hotkey to toggle the Direct Connect overlay in Main Menu.");
            _cfgCheatPanelKey = Config.Bind("UI", "CheatPanelKey", KeyCode.F9, "Hotkey to toggle the in-game Admin Cheat Control Panel.");
            _cfgShowMenuButton = Config.Bind("UI", "ShowMenuButton", true, "Show a small Direct Connect button in the Main Menu.");

            DirectTransportManager.LogInfo = msg => Log.LogInfo(msg);
            DirectTransportManager.LogError = msg => Log.LogError(msg);

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(DirectTransportManager));

            var go = new GameObject("RaftDirectClient_UI");
            go.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(go);
            var ui = go.AddComponent<DirectConnectUI>();
            ui.Init(_cfgHost, _cfgPort, _cfgRememberPassword, _cfgPassword, _cfgToggleKey, _cfgShowMenuButton);
            var cheatUi = go.AddComponent<CheatPanelUI>();
            cheatUi.Init(_cfgCheatPanelKey);

            Log.LogInfo($"RaftDirectClient v{PluginVersion} ready! Press {_cfgToggleKey.Value} in Main Menu for Direct TCP Join, {_cfgCheatPanelKey.Value} in-game for Admin Cheat Panel.");
        }

        private static bool HasCliFlag(string flag)
        {
            foreach (string a in Environment.GetCommandLineArgs())
            {
                if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }

    public class DirectConnectUI : MonoBehaviour
    {
        private ConfigEntry<string> _cfgHost;
        private ConfigEntry<int> _cfgPort;
        private ConfigEntry<bool> _cfgRememberPassword;
        private ConfigEntry<string> _cfgPassword;
        private ConfigEntry<KeyCode> _cfgToggleKey;
        private ConfigEntry<bool> _cfgShowMenuButton;

        private string _hostInput = "127.0.0.1";
        private string _portInput = "27015";
        private string _passwordInput = "";
        private bool _panelOpen;
        private Rect _windowRect = new Rect(24, 64, 380, 290);
        private string _autoConnectTarget;
        private string _autoConnectPassword;

        public void Init(
            ConfigEntry<string> host,
            ConfigEntry<int> port,
            ConfigEntry<bool> rememberPassword,
            ConfigEntry<string> password,
            ConfigEntry<KeyCode> toggleKey,
            ConfigEntry<bool> showButton)
        {
            _cfgHost = host;
            _cfgPort = port;
            _cfgRememberPassword = rememberPassword;
            _cfgPassword = password;
            _cfgToggleKey = toggleKey;
            _cfgShowMenuButton = showButton;

            _hostInput = host.Value ?? "127.0.0.1";
            _portInput = port.Value.ToString();
            _passwordInput = rememberPassword.Value ? (password.Value ?? "") : "";

            // Check optional CLI auto-connect: -direct-connect ip:port [-direct-password pw]
            _autoConnectTarget = GetCliValue("-direct-connect");
            _autoConnectPassword = GetCliValue("-direct-password") ?? _passwordInput;
            if (!string.IsNullOrWhiteSpace(_autoConnectTarget))
            {
                StartCoroutine(AutoConnectRoutine());
            }
        }

        private IEnumerator AutoConnectRoutine()
        {
            ClientPlugin.Log.LogInfo($"[DirectClient] Auto-connect requested: {_autoConnectTarget}");
            while (ComponentManager<Raft_Network>.Value == null || !SteamManager.Initialized)
            {
                yield return null;
            }
            yield return new WaitForSecondsRealtime(1.0f);

            string host = _autoConnectTarget;
            int port = 27015;
            int colon = _autoConnectTarget.LastIndexOf(':');
            if (colon > 0 && int.TryParse(_autoConnectTarget.Substring(colon + 1), out int p))
            {
                host = _autoConnectTarget.Substring(0, colon);
                port = p;
            }

            _hostInput = host;
            _portInput = port.ToString();
            _passwordInput = _autoConnectPassword ?? "";
            TriggerConnect();
        }

        private void Update()
        {
            if (Raft_Network.InMenuScene && Input.GetKeyDown(_cfgToggleKey.Value))
            {
                _panelOpen = !_panelOpen;
            }
        }

        private void OnGUI()
        {
            if (!Raft_Network.InMenuScene) return;

            if (_cfgShowMenuButton.Value)
            {
                string label = DirectTransportManager.IsDirectActive
                    ? "Direct TCP: ACTIVE (" + _cfgToggleKey.Value + ")"
                    : "Direct TCP Join (" + _cfgToggleKey.Value + ")";
                if (GUI.Button(new Rect(Screen.width - 210, 14, 196, 32), label))
                {
                    _panelOpen = !_panelOpen;
                }
            }

            if (_panelOpen)
            {
                _windowRect = GUI.Window(948271, _windowRect, DrawWindow, "Raft Direct TCP Connect (v" + ClientPlugin.PluginVersion + ")");
            }
        }

        private void DrawWindow(int id)
        {
            GUILayout.BeginVertical();

            bool steamOk = SteamManager.Initialized && SteamUser.BLoggedOn();
            string steamText = steamOk
                ? $"SteamID: {SteamUser.GetSteamID().m_SteamID} (Achievements: ON)"
                : "Steam: NOT LOGGED IN (Launch via Steam for saves & achievements!)";
            GUILayout.Label(steamText);

            string modeText = DirectTransportManager.IsDirectActive
                ? "Transport: Direct TCP (Active)"
                : "Transport: Original PlayFab / Steam (Default)";
            GUILayout.Label(modeText);

            GUILayout.Space(6);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Server IP:", GUILayout.Width(80));
            _hostInput = GUILayout.TextField(_hostInput);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("TCP Port:", GUILayout.Width(80));
            _portInput = GUILayout.TextField(_portInput);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Password:", GUILayout.Width(80));
            _passwordInput = GUILayout.PasswordField(_passwordInput, '*');
            GUILayout.EndHorizontal();

            GUILayout.Space(8);

            GUI.enabled = !DirectTransportManager.IsConnecting && steamOk;
            if (GUILayout.Button(DirectTransportManager.IsConnecting ? "Connecting..." : "Connect via Direct TCP", GUILayout.Height(30)))
            {
                TriggerConnect();
            }
            GUI.enabled = true;

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Reset to PlayFab Mode"))
            {
                DirectTransportManager.StopDirectSession();
            }
            if (GUILayout.Button("Close"))
            {
                _panelOpen = false;
            }
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(DirectTransportManager.LastStatusMessage))
            {
                GUILayout.Space(6);
                GUILayout.Label("Status: " + DirectTransportManager.LastStatusMessage);
            }

            GUILayout.EndVertical();
            GUI.DragWindow();
        }

        private void TriggerConnect()
        {
            string host = (_hostInput ?? "").Trim();
            if (string.IsNullOrEmpty(host))
            {
                ClientPlugin.Log.LogWarning("Server IP is empty.");
                return;
            }
            if (!int.TryParse((_portInput ?? "").Trim(), out int port) || port < 1 || port > 65535)
            {
                ClientPlugin.Log.LogWarning("Invalid TCP port.");
                return;
            }

            _cfgHost.Value = host;
            _cfgPort.Value = port;
            _cfgPassword.Value = _cfgRememberPassword.Value ? (_passwordInput ?? "") : "";

            DirectTransportManager.StartDirectClientJoin(host, port, _passwordInput ?? "");
        }

        private static string GetCliValue(string key)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    return args[i + 1];
                if (args[i].StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                    return args[i].Substring(key.Length + 1);
            }
            return null;
        }
    }
}
