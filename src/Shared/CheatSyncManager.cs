using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UltimateWater;
using UnityEngine;
using UnityEngine.AzureSky;

namespace RaftDirectTransport
{
    public sealed class CheatWorldState
    {
        public float WaveAmplitudeMultiplier = 1f;
        public float WaveWindMultiplier = 1f;
        public float WaveFrequencyScale = 1f;
        public float WaveHorizontalScale = 1f;

        public bool TimeFrozen = false;
        public float FrozenHour = 12f;
        public float TimeSpeedMultiplier = 1f;

        public bool GodModeAll = false;
        public int HealPulseCounter = 0;
        public float GameTimeScale = 1f;
        public bool IsAdmin = false;

        public bool IsDefaultWaves =>
            Mathf.Approximately(WaveAmplitudeMultiplier, 1f)
            && Mathf.Approximately(WaveWindMultiplier, 1f)
            && Mathf.Approximately(WaveFrequencyScale, 1f)
            && Mathf.Approximately(WaveHorizontalScale, 1f);

        public byte[] ToBytes(bool isAdminForPeer)
        {
            using var ms = new MemoryStream(64);
            using var bw = new BinaryWriter(ms);
            bw.Write((byte)2); // schema version 2 (+IsAdmin)
            bw.Write(WaveAmplitudeMultiplier);
            bw.Write(WaveWindMultiplier);
            bw.Write(WaveFrequencyScale);
            bw.Write(WaveHorizontalScale);
            bw.Write(TimeFrozen);
            bw.Write(FrozenHour);
            bw.Write(TimeSpeedMultiplier);
            bw.Write(GodModeAll);
            bw.Write(HealPulseCounter);
            bw.Write(GameTimeScale);
            bw.Write(isAdminForPeer);
            return ms.ToArray();
        }

        public static CheatWorldState FromBytes(byte[] data)
        {
            if (data == null || data.Length < 10) return null;
            using var ms = new MemoryStream(data);
            using var br = new BinaryReader(ms);
            byte ver = br.ReadByte();
            if (ver != 1 && ver != 2) return null;

            var s = new CheatWorldState
            {
                WaveAmplitudeMultiplier = br.ReadSingle(),
                WaveWindMultiplier = br.ReadSingle(),
                WaveFrequencyScale = br.ReadSingle(),
                WaveHorizontalScale = br.ReadSingle(),
                TimeFrozen = br.ReadBoolean(),
                FrozenHour = br.ReadSingle(),
                TimeSpeedMultiplier = br.ReadSingle(),
                GodModeAll = br.ReadBoolean(),
                HealPulseCounter = br.ReadInt32(),
                GameTimeScale = br.ReadSingle()
            };
            if (ver >= 2 && ms.Position < ms.Length)
                s.IsAdmin = br.ReadBoolean();
            return s;
        }
    }

    /// <summary>
    /// Shared cheat & wave synchronization manager compiled into both RaftDedicated (server)
    /// and RaftDirectClient (client). Server broadcasts CheatWorldState over DirectTcpTransport
    /// FrameCheatSync (0x05), and both sides apply identical wave spectrum & world cheat parameters.
    /// </summary>
    public static class CheatSyncManager
    {
        private struct BaselineWaterData
        {
            public float WavesAmplitude;
            public float WindSpeed;
            public float WavesFrequencyScale;
            public float HorizontalDisplacementScale;
        }

        private static readonly FieldInfo F_WavesAmplitude = AccessTools.Field(typeof(WaterProfileData), "_WavesAmplitude");
        private static readonly FieldInfo F_WindSpeed = AccessTools.Field(typeof(WaterProfileData), "_WindSpeed");
        private static readonly FieldInfo F_WavesFrequencyScale = AccessTools.Field(typeof(WaterProfileData), "_WavesFrequencyScale");
        private static readonly FieldInfo F_HorizontalDisplacementScale = AccessTools.Field(typeof(WaterProfileData), "_HorizontalDisplacementScale");

        public static CheatWorldState State { get; private set; } = new CheatWorldState();
        public static Func<ulong, bool> IsAdminResolver;
        public static Func<ulong, string, string> OnServerCheatCommand;
        public static string LastServerReply { get; private set; } = "";
        public static bool LocalIsAdmin => State != null && State.IsAdmin;

        private static readonly Dictionary<int, BaselineWaterData> _waterBaselines = new Dictionary<int, BaselineWaterData>();
        private static WaterProfileBlend _cachedBlend;
        private static bool _wavesDirty;
        private static float _originalDayCycle = -1f;
        private static int _lastAppliedHealPulse;
        private static bool _godModeWasEnabled;

        public static void MarkWavesDirty()
        {
            _wavesDirty = true;
        }

        public static void BroadcastCurrentState()
        {
            _wavesDirty = true;
            ApplyWavesIfReady();

            if (DirectTransportManager.IsDirectActive && DirectTransportManager.IsServerMode
                && DirectTransportManager.Transport != null && DirectTransportManager.Transport.IsRunning)
            {
                foreach (ulong peerId in DirectTransportManager.Transport.GetConnectedPeerIds())
                {
                    bool isAdmin = IsAdminResolver != null && IsAdminResolver(peerId);
                    DirectTransportManager.Transport.SendCheatSyncToPeer(peerId, State.ToBytes(isAdmin));
                }
            }
        }

        public static void SendCurrentStateToPeer(ulong peerId)
        {
            if (DirectTransportManager.IsDirectActive && DirectTransportManager.IsServerMode
                && DirectTransportManager.Transport != null && DirectTransportManager.Transport.IsRunning)
            {
                bool isAdmin = IsAdminResolver != null && IsAdminResolver(peerId);
                DirectTransportManager.Transport.SendCheatSyncToPeer(peerId, State.ToBytes(isAdmin));
            }
        }

        public static void SendClientCheatCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return;
            if (!DirectTransportManager.IsDirectActive || DirectTransportManager.IsServerMode
                || DirectTransportManager.Transport == null || !DirectTransportManager.Transport.IsRunning)
            {
                LastServerReply = "Not connected to a Direct TCP server.";
                return;
            }
            byte[] payload = System.Text.Encoding.UTF8.GetBytes(command.Trim());
            DirectTransportManager.Transport.SendCheatCommandToServer(payload);
        }

        public static void HandleServerCheatCommand(ulong peerId, byte[] payload)
        {
            if (payload == null || payload.Length == 0) return;
            string cmd = System.Text.Encoding.UTF8.GetString(payload).Trim();
            if (string.IsNullOrEmpty(cmd)) return;

            string reply;
            try
            {
                reply = OnServerCheatCommand != null
                    ? OnServerCheatCommand(peerId, cmd)
                    : "Cheat command handler is not enabled on this server.";
            }
            catch (Exception ex)
            {
                reply = $"ERROR: {ex.Message}";
            }

            if (DirectTransportManager.Transport != null && DirectTransportManager.Transport.IsRunning)
            {
                DirectTransportManager.Transport.SendCheatReplyToPeer(peerId, System.Text.Encoding.UTF8.GetBytes(reply ?? ""));
            }
        }

        public static void OnClientCheatReplyReceived(byte[] payload)
        {
            if (payload == null) return;
            LastServerReply = System.Text.Encoding.UTF8.GetString(payload);
            DirectTransportManager.LogInfo($"[CheatReply] {LastServerReply}");
        }

        public static void OnClientCheatSyncReceived(byte[] payload)
        {
            try
            {
                var incoming = CheatWorldState.FromBytes(payload);
                if (incoming == null) return;

                State = incoming;
                _wavesDirty = true;
                ApplyWavesIfReady();

                DirectTransportManager.LogInfo(
                    $"[CheatSync] Applied server state: WaveAmp={State.WaveAmplitudeMultiplier:F2}x, " +
                    $"Wind={State.WaveWindMultiplier:F2}x, Freq={State.WaveFrequencyScale:F2}x, " +
                    $"TimeSpeed={State.TimeSpeedMultiplier:F2}x (Frozen={State.TimeFrozen}), " +
                    $"God={State.GodModeAll}, TimeScale={State.GameTimeScale:F2}x");
            }
            catch (Exception ex)
            {
                DirectTransportManager.LogError($"[CheatSync] Failed to apply sync packet: {ex.Message}");
            }
        }

        public static void ResetToDefaults()
        {
            State = new CheatWorldState();
            LastServerReply = "";
            _wavesDirty = true;
            ApplyWavesIfReady();

            try
            {
                var sky = ComponentManager<AzureSkyController>.Value;
                if (sky?.timeOfDay != null && _originalDayCycle > 0f)
                {
                    sky.timeOfDay.dayCycle = _originalDayCycle;
                }
            }
            catch { }

            if (_godModeWasEnabled)
            {
                _godModeWasEnabled = false;
                try
                {
                    var local = ComponentManager<Raft_Network>.Value?.GetLocalPlayer();
                    if (local?.Stats != null && !DirectTransportManager.IsServerMode)
                        local.Stats.IsInvurnerable = false;
                }
                catch { }
            }

            if (!DirectTransportManager.IsServerMode && Time.timeScale != 1f)
            {
                Time.timeScale = 1f;
            }
        }

        public static void TickLocalEffects(bool isPausedByServer = false)
        {
            // 1. Apply or re-apply wave overrides when WaterProfileBlend appears in MainScene
            if (_cachedBlend == null)
            {
                var found = UnityEngine.Object.FindObjectOfType<WaterProfileBlend>();
                if (found != null)
                {
                    _cachedBlend = found;
                    if (!State.IsDefaultWaves)
                        _wavesDirty = true;
                }
            }

            if (_wavesDirty && _cachedBlend != null)
            {
                ApplyWavesIfReady();
            }

            // 2. Time freeze & day/night speed control
            try
            {
                var sky = ComponentManager<AzureSkyController>.Value;
                if (sky != null && sky.timeOfDay != null)
                {
                    if (_originalDayCycle <= 0f && sky.timeOfDay.dayCycle > 0.01f)
                    {
                        _originalDayCycle = sky.timeOfDay.dayCycle;
                    }

                    if (State.TimeFrozen)
                    {
                        sky.timeOfDay.GotoTime(State.FrozenHour);
                    }
                    else if (_originalDayCycle > 0f)
                    {
                        float speed = Mathf.Clamp(State.TimeSpeedMultiplier, 0.05f, 50f);
                        float desiredCycle = _originalDayCycle / speed;
                        if (Mathf.Abs(sky.timeOfDay.dayCycle - desiredCycle) > 0.001f)
                        {
                            sky.timeOfDay.dayCycle = desiredCycle;
                        }
                    }
                }
            }
            catch { }

            // 3. God mode & one-shot heal for local player (clients own their own PlayerStats)
            try
            {
                var net = ComponentManager<Raft_Network>.Value;
                var local = net?.GetLocalPlayer();
                if (local != null && local.Stats != null)
                {
                    if (State.GodModeAll)
                    {
                        _godModeWasEnabled = true;
                        FillPlayerStats(local.Stats, invulnerable: true);
                    }
                    else if (_godModeWasEnabled)
                    {
                        _godModeWasEnabled = false;
                        if (!DirectTransportManager.IsServerMode)
                            local.Stats.IsInvurnerable = false;
                    }

                    if (State.HealPulseCounter != _lastAppliedHealPulse)
                    {
                        _lastAppliedHealPulse = State.HealPulseCounter;
                        FillPlayerStats(local.Stats, invulnerable: State.GodModeAll || DirectTransportManager.IsServerMode);
                    }
                }
            }
            catch { }

            // 4. Simulation TimeScale sync (when not paused)
            if (!isPausedByServer)
            {
                float desiredScale = Mathf.Clamp(State.GameTimeScale, 0.1f, 5f);
                if (!Mathf.Approximately(desiredScale, 1f) || (!DirectTransportManager.IsServerMode && Time.timeScale > 0f && !Mathf.Approximately(Time.timeScale, desiredScale)))
                {
                    if (Time.timeScale > 0f && !Mathf.Approximately(Time.timeScale, desiredScale))
                        Time.timeScale = desiredScale;
                }
            }
        }

        private static void FillPlayerStats(PlayerStats stats, bool invulnerable)
        {
            if (stats == null) return;
            if (invulnerable) stats.IsInvurnerable = true;
            if (stats.stat_health != null) stats.stat_health.Value = stats.stat_health.Max;
            if (stats.stat_oxygen != null) stats.stat_oxygen.Value = stats.stat_oxygen.Max;
            if (stats.stat_hunger?.Normal != null) stats.stat_hunger.Normal.Value = stats.stat_hunger.Normal.Max;
            if (stats.stat_thirst?.Normal != null) stats.stat_thirst.Normal.Value = stats.stat_thirst.Normal.Max;
        }

        public static bool ApplyWavesIfReady()
        {
            if (_cachedBlend == null)
            {
                _cachedBlend = UnityEngine.Object.FindObjectOfType<WaterProfileBlend>();
            }
            if (_cachedBlend == null || _cachedBlend._Profiles == null || _cachedBlend._Profiles.Count == 0)
            {
                return false;
            }

            try
            {
                float ampMul = Mathf.Clamp(State.WaveAmplitudeMultiplier, 0f, 15f);
                float windMul = Mathf.Clamp(State.WaveWindMultiplier, 0f, 6f);
                float freqMul = Mathf.Clamp(State.WaveFrequencyScale, 0.2f, 4f);
                float horizMul = Mathf.Clamp(State.WaveHorizontalScale, 0f, 4f);

                foreach (var profile in _cachedBlend._Profiles)
                {
                    if (profile == null || profile.Data == null) continue;
                    int id = profile.GetInstanceID();

                    if (!_waterBaselines.TryGetValue(id, out var baseData))
                    {
                        baseData = new BaselineWaterData
                        {
                            WavesAmplitude = F_WavesAmplitude != null ? (float)F_WavesAmplitude.GetValue(profile.Data) : 1f,
                            WindSpeed = F_WindSpeed != null ? (float)F_WindSpeed.GetValue(profile.Data) : 22f,
                            WavesFrequencyScale = F_WavesFrequencyScale != null ? (float)F_WavesFrequencyScale.GetValue(profile.Data) : 1f,
                            HorizontalDisplacementScale = F_HorizontalDisplacementScale != null ? (float)F_HorizontalDisplacementScale.GetValue(profile.Data) : 1f
                        };
                        _waterBaselines[id] = baseData;
                    }

                    if (F_WavesAmplitude != null)
                        F_WavesAmplitude.SetValue(profile.Data, baseData.WavesAmplitude * ampMul);
                    if (F_WindSpeed != null)
                        F_WindSpeed.SetValue(profile.Data, Mathf.Max(0.1f, baseData.WindSpeed * windMul));
                    if (F_WavesFrequencyScale != null)
                        F_WavesFrequencyScale.SetValue(profile.Data, Mathf.Clamp(baseData.WavesFrequencyScale * freqMul, 0.15f, 6f));
                    if (F_HorizontalDisplacementScale != null)
                        F_HorizontalDisplacementScale.SetValue(profile.Data, Mathf.Clamp(baseData.HorizontalDisplacementScale * horizMul, 0f, 4f));

                    profile.Data.CreateSpectrum();
                    profile.Data.Dirty = true;
                }

                _cachedBlend.OnValidate();
                _wavesDirty = false;
                return true;
            }
            catch (Exception ex)
            {
                DirectTransportManager.LogError($"[CheatSync] ApplyWavesIfReady error: {ex.Message}");
                return false;
            }
        }
    }
}
