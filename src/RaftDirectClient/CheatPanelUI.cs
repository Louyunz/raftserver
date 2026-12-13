using System;
using System.Globalization;
using BepInEx.Configuration;
using RaftDirectTransport;
using Steamworks;
using UnityEngine;
using UnityEngine.AzureSky;

namespace RaftDirectClient
{
    /// <summary>
    /// In-game F9 Admin Cheat Control Panel for RaftDirectClient.
    /// Sends authenticated commands to RaftDedicated over DirectTcpTransport (FrameCheatCommand 0x06),
    /// where the server verifies admin SteamID64, executes, and broadcasts to all clients.
    /// </summary>
    public class CheatPanelUI : MonoBehaviour
    {
        private ConfigEntry<KeyCode> _cfgToggleKey;
        private bool _panelOpen;
        private Rect _windowRect = new Rect(40, 40, 460, 580);
        private Vector2 _scrollPos;
        private int _tabIndex; // 0 = Waves, 1 = Time/Weather, 2 = Player/Sim, 3 = Admins

        // Local UI slider state
        private float _waveAmp = 1f;
        private float _waveWind = 1f;
        private float _waveFreq = 1f;
        private float _timeHour = 12f;
        private float _timeSpeed = 1f;
        private float _timeScale = 1f;
        private string _adminTargetInput = "";
        private bool _syncedInitialSliders;

        private static readonly string[] TabNames = { "Wave / 海浪", "Time / 时间天气", "Cheat / 作弊", "Admin / 管理员" };

        public void Init(ConfigEntry<KeyCode> toggleKey)
        {
            _cfgToggleKey = toggleKey;
        }

        private void Update()
        {
            if (Raft_Network.InMenuScene || !DirectTransportManager.IsDirectActive)
            {
                if (_panelOpen)
                    SetPanelOpen(false);
                _syncedInitialSliders = false;
                return;
            }

            KeyCode key = _cfgToggleKey != null ? _cfgToggleKey.Value : KeyCode.F9;
            if (Input.GetKeyDown(key))
            {
                SetPanelOpen(!_panelOpen);
            }
            else if (_panelOpen && Input.GetKeyDown(KeyCode.Escape))
            {
                SetPanelOpen(false);
            }

            if (_panelOpen)
            {
                Helper.SetCursorVisibleAndLockState(true, CursorLockMode.None);
            }
        }

        private void SetPanelOpen(bool open)
        {
            _panelOpen = open;
            if (open)
            {
                SyncSlidersFromState();
                Helper.SetCursorVisibleAndLockState(true, CursorLockMode.None);
            }
            else if (!Raft_Network.InMenuScene && CanvasHelper.ActiveMenu == MenuType.None)
            {
                Helper.SetCursorVisibleAndLockState(false, CursorLockMode.Locked);
            }
        }

        private void SyncSlidersFromState()
        {
            var st = CheatSyncManager.State;
            if (st != null)
            {
                _waveAmp = st.WaveAmplitudeMultiplier;
                _waveWind = st.WaveWindMultiplier;
                _waveFreq = st.WaveFrequencyScale;
                _timeSpeed = st.TimeSpeedMultiplier;
                _timeScale = st.GameTimeScale;
            }
            var sky = ComponentManager<AzureSkyController>.Value;
            if (sky?.timeOfDay != null)
            {
                _timeHour = sky.timeOfDay.hour;
            }
            _syncedInitialSliders = true;
        }

        private void OnGUI()
        {
            if (!_panelOpen || Raft_Network.InMenuScene || !DirectTransportManager.IsDirectActive)
                return;

            if (!_syncedInitialSliders)
                SyncSlidersFromState();

            _windowRect = GUI.Window(
                948272,
                _windowRect,
                DrawWindow,
                "Raft Admin Control Panel (F9) — " + (CheatSyncManager.LocalIsAdmin ? "ADMIN" : "NO ACCESS"));
        }

        private void DrawWindow(int id)
        {
            GUILayout.BeginVertical();

            if (!CheatSyncManager.LocalIsAdmin)
            {
                ulong myId = SteamManager.Initialized && SteamUser.BLoggedOn() ? SteamUser.GetSteamID().m_SteamID : 0UL;
                GUILayout.Space(8);
                GUILayout.Label("You do not have server admin permission.");
                GUILayout.Label("你当前不是服务端管理员，无法修改全服作弊参数。");
                GUILayout.Space(8);
                GUILayout.Label($"Your SteamID64: {myId}");
                GUILayout.Label($"Server command to grant admin:  admin add {myId}");
                GUILayout.Space(12);
                if (GUILayout.Button("Close (F9 / Esc)", GUILayout.Height(30)))
                    SetPanelOpen(false);
                GUILayout.EndVertical();
                GUI.DragWindow();
                return;
            }

            _tabIndex = GUILayout.Toolbar(_tabIndex, TabNames, GUILayout.Height(28));
            GUILayout.Space(6);

            _scrollPos = GUILayout.BeginScrollView(_scrollPos, GUILayout.Height(435));
            switch (_tabIndex)
            {
                case 0: DrawWaveTab(); break;
                case 1: DrawTimeWeatherTab(); break;
                case 2: DrawCheatTab(); break;
                case 3: DrawAdminTab(); break;
            }
            GUILayout.EndScrollView();

            GUILayout.Space(4);
            string reply = string.IsNullOrEmpty(CheatSyncManager.LastServerReply)
                ? "Ready. Changes sync to all players immediately."
                : CheatSyncManager.LastServerReply;
            GUILayout.Box(reply, GUILayout.ExpandWidth(true), GUILayout.MinHeight(38));

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Sync Sliders")) SyncSlidersFromState();
            if (GUILayout.Button("Refresh Status")) Send("cheat");
            if (GUILayout.Button("Close (F9)")) SetPanelOpen(false);
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
            GUI.DragWindow();
        }

        private void DrawWaveTab()
        {
            var st = CheatSyncManager.State;
            GUILayout.Label($"Current Wave: Amp={st.WaveAmplitudeMultiplier:F2}x | Wind={st.WaveWindMultiplier:F2}x | Freq={st.WaveFrequencyScale:F2}x");
            GUILayout.Space(6);

            GUILayout.Label("Quick Presets / 一键海浪预设:");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Calm / 平静")) { Send("wave calm"); _waveAmp = 0.08f; _waveWind = 0.2f; _waveFreq = 1f; }
            if (GUILayout.Button("Normal / 原版")) { Send("wave reset"); _waveAmp = 1f; _waveWind = 1f; _waveFreq = 1f; }
            if (GUILayout.Button("Storm / 风暴")) { Send("wave storm"); _waveAmp = 2.5f; _waveWind = 1.8f; _waveFreq = 0.9f; }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Tsunami / 超级巨浪 (6x)", GUILayout.Height(30))) { Send("wave tsunami"); _waveAmp = 6f; _waveWind = 2.5f; _waveFreq = 0.7f; }
            if (GUILayout.Button("Mega / 灭世海啸 (10x)", GUILayout.Height(30))) { Send("wave mega"); _waveAmp = 10f; _waveWind = 3.2f; _waveFreq = 0.55f; }
            GUILayout.EndHorizontal();

            GUILayout.Space(12);
            GUILayout.Label($"Wave Amplitude (浪高倍率): {_waveAmp:F2}x");
            _waveAmp = GUILayout.HorizontalSlider(_waveAmp, 0f, 15f);

            GUILayout.Label($"Wind Speed (风速倍率): {_waveWind:F2}x");
            _waveWind = GUILayout.HorizontalSlider(_waveWind, 0.1f, 6f);

            GUILayout.Label($"Wave Frequency (浪频倍率): {_waveFreq:F2}x");
            _waveFreq = GUILayout.HorizontalSlider(_waveFreq, 0.2f, 4f);

            GUILayout.Space(8);
            if (GUILayout.Button("Apply Custom Wave / 应用自定义海浪", GUILayout.Height(32)))
            {
                Send(string.Format(CultureInfo.InvariantCulture, "wave {0:F2} {1:F2} {2:F2}", _waveAmp, _waveWind, _waveFreq));
            }
        }

        private void DrawTimeWeatherTab()
        {
            var sky = ComponentManager<AzureSkyController>.Value;
            float curHour = sky?.timeOfDay != null ? sky.timeOfDay.hour : 0f;
            var st = CheatSyncManager.State;

            GUILayout.Label($"Current Time: {curHour:F2}h | Frozen={st.TimeFrozen} | Speed={st.TimeSpeedMultiplier:F2}x");
            GUILayout.Space(4);

            GUILayout.Label("Set Time Presets / 快捷时间:");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Dawn 5:30")) Send("time dawn");
            if (GUILayout.Button("Day 8:00")) Send("time day");
            if (GUILayout.Button("Noon 12:00")) Send("time noon");
            if (GUILayout.Button("Sunset 18:30")) Send("time sunset");
            if (GUILayout.Button("Night 23:00")) Send("time night");
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label($"Custom Hour (指定时间): {_timeHour:F1}h");
            _timeHour = GUILayout.HorizontalSlider(_timeHour, 0f, 23.9f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Set Hour / 设置时间"))
                Send(string.Format(CultureInfo.InvariantCulture, "time {0:F2}", _timeHour));
            if (GUILayout.Button(st.TimeFrozen ? "Unfreeze Time / 解冻时间" : "Freeze Time / 冻结时间"))
                Send(st.TimeFrozen ? "time unfreeze" : "time freeze");
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label($"Day/Night Speed (昼夜流速倍率): {_timeSpeed:F2}x");
            _timeSpeed = GUILayout.HorizontalSlider(_timeSpeed, 0.1f, 20f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Apply Speed / 应用流速"))
                Send(string.Format(CultureInfo.InvariantCulture, "time speed {0:F2}", _timeSpeed));
            if (GUILayout.Button("Reset 1.0x"))
            {
                _timeSpeed = 1f;
                Send("time speed 1");
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(12);
            GUILayout.Label("Weather Control / 天气控制:");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Calm 平静")) Send("weather calm");
            if (GUILayout.Button("Fog 大雾")) Send("weather fog");
            if (GUILayout.Button("Storm 大浪")) Send("weather bigwaves");
            if (GUILayout.Button("Rain 下雨")) Send("weather rain");
            if (GUILayout.Button("Snow 下雪")) Send("weather snow");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Lock Weather / 锁定天气")) Send("weather lock");
            if (GUILayout.Button("Unlock Weather / 解锁天气")) Send("weather unlock");
            GUILayout.EndHorizontal();
        }

        private void DrawCheatTab()
        {
            var st = CheatSyncManager.State;

            GUILayout.Label("Player Cheats / 玩家作弊:");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(st.GodModeAll ? "God Mode: ON (Click to OFF)" : "God Mode: OFF (Click to ON)", GUILayout.Height(32)))
            {
                Send(st.GodModeAll ? "god off" : "god on");
            }
            if (GUILayout.Button("Heal All / 全员回满状态", GUILayout.Height(32)))
            {
                Send("heal");
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(12);
            GUILayout.Label($"Game Simulation Speed (全局游戏倍速): {_timeScale:F2}x (Current: {st.GameTimeScale:F2}x)");
            _timeScale = GUILayout.HorizontalSlider(_timeScale, 0.1f, 5f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Apply TimeScale / 应用倍速"))
                Send(string.Format(CultureInfo.InvariantCulture, "timescale {0:F2}", _timeScale));
            if (GUILayout.Button("0.5x")) { _timeScale = 0.5f; Send("timescale 0.5"); }
            if (GUILayout.Button("1.0x")) { _timeScale = 1f; Send("timescale 1"); }
            if (GUILayout.Button("2.0x")) { _timeScale = 2f; Send("timescale 2"); }
            GUILayout.EndHorizontal();

            GUILayout.Space(12);
            GUILayout.Label("Server Actions / 服务端快捷操作:");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Save World / 立即存档", GUILayout.Height(30))) Send("save");
            if (GUILayout.Button("Server Status / 查看状态", GUILayout.Height(30))) Send("status");
            GUILayout.EndHorizontal();
        }

        private void DrawAdminTab()
        {
            GUILayout.Label("Manage Admins / 管理员管理 (SteamID64 or Online Name):");
            _adminTargetInput = GUILayout.TextField(_adminTargetInput ?? "");

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Add Admin / 新增管理员"))
            {
                if (!string.IsNullOrWhiteSpace(_adminTargetInput))
                    Send("admin add " + _adminTargetInput.Trim());
            }
            if (GUILayout.Button("Remove Admin / 移除管理员"))
            {
                if (!string.IsNullOrWhiteSpace(_adminTargetInput))
                    Send("admin remove " + _adminTargetInput.Trim());
            }
            if (GUILayout.Button("List / 列表"))
            {
                Send("admin list");
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(10);
            GUILayout.Label("Online Players / 在线玩家快捷授权:");
            var net = ComponentManager<Raft_Network>.Value;
            if (net?.remoteUsers != null)
            {
                int count = 0;
                foreach (var kv in net.remoteUsers)
                {
                    if (kv.Value == null) continue;
                    if (kv.Key.Id == DirectTransportManager.ReservedServerHostId) continue;
                    count++;
                    GUILayout.BeginHorizontal();
                    GUILayout.Label($"{kv.Value.visualName} ({kv.Key.Id})", GUILayout.ExpandWidth(true));
                    if (GUILayout.Button("+Admin", GUILayout.Width(64)))
                        Send($"admin add {kv.Key.Id}");
                    if (GUILayout.Button("-Admin", GUILayout.Width(64)))
                        Send($"admin remove {kv.Key.Id}");
                    GUILayout.EndHorizontal();
                }
                if (count == 0)
                    GUILayout.Label("(No remote players visible)");
            }
        }

        private static void Send(string cmd)
        {
            CheatSyncManager.SendClientCheatCommand(cmd);
        }
    }
}
