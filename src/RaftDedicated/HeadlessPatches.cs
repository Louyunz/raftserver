using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using PlayFab.Party;
using UnityEngine;

namespace RaftDedicated
{
    [HarmonyPatch]
    public static class HeadlessPatches
    {
        private static bool IsActive => Plugin.ServerConfig != null && Plugin.ServerConfig.Enabled;

        public static readonly string RandomHostName = GenerateRandomLetters(8);

        private static string GenerateRandomLetters(int length)
        {
            const string letters = "ABCDEFGHJKLMNPQRSTUVWXYZ";
            var rng = new System.Random();
            var chars = new char[length];
            for (int i = 0; i < length; i++)
                chars[i] = letters[rng.Next(letters.Length)];
            return new string(chars);
        }

        [HarmonyPatch(typeof(Raft_Network), "InternalAddPlayer")]
        [HarmonyPrefix]
        private static void Raft_Network_InternalAddPlayer_Prefix(Raft_Network __instance, Network_UserId steamID, RGD_Settings_Character characterSettings)
        {
            if (!IsActive || !Plugin.ServerConfig.HideHostPlayer) return;
            if (steamID == __instance.LocalSteamID)
            {
                if (characterSettings != null)
                    characterSettings.Name = RandomHostName;
                var settings = ComponentManager<Settings>.Value;
                if (settings?.Current?.character != null)
                    settings.Current.character.Name = RandomHostName;
                Plugin.Log.LogInfo($"[Host] Assigned randomized headless host name: '{RandomHostName}'");
            }
        }

        private static string GetNormalizedCustomAppPath()
        {
            string raw = Plugin.ServerConfig?.SavePath;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string full = Path.GetFullPath(raw.Trim());
            if (!full.EndsWith("\\") && !full.EndsWith("/"))
                full += Path.DirectorySeparatorChar;
            return full;
        }

        [HarmonyPatch(typeof(SaveAndLoad), "Start")]
        [HarmonyPostfix]
        private static void SaveAndLoad_Start_Postfix(SaveAndLoad __instance)
        {
            if (!IsActive) return;
            string customApp = GetNormalizedCustomAppPath();
            if (string.IsNullOrEmpty(customApp)) return;

            try
            {
                char sep = Path.DirectorySeparatorChar;
                SaveAndLoad.AppPath = customApp;
                SaveAndLoad.WorldPath = customApp + "World" + sep;
                SaveAndLoad.PlayerPath = customApp + "Player" + sep;
                SaveAndLoad.RGDUserPath = SaveAndLoad.PlayerPath + "RGD_Users.rgd";
                SaveAndLoad.BackupFolderPath = SaveAndLoad.WorldPath + SaveAndLoad.BackupFolderName;

                Directory.CreateDirectory(SaveAndLoad.AppPath);
                Directory.CreateDirectory(SaveAndLoad.WorldPath);
                Directory.CreateDirectory(SaveAndLoad.PlayerPath);
                Directory.CreateDirectory(SaveAndLoad.BackupFolderPath);

                Plugin.Log.LogInfo($"[Save] Redirected save paths to: {SaveAndLoad.AppPath}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[Save] Failed to redirect save path: {ex}");
            }
        }

        [HarmonyPatch(typeof(SaveAndLoad), nameof(SaveAndLoad.GetSettingsPath))]
        [HarmonyPrefix]
        private static bool SaveAndLoad_GetSettingsPath_Prefix(ref string __result)
        {
            if (!IsActive) return true;
            string customApp = GetNormalizedCustomAppPath();
            if (string.IsNullOrEmpty(customApp)) return true;

            char sep = Path.DirectorySeparatorChar;
            __result = customApp + "Player" + sep;
            try { Directory.CreateDirectory(__result); } catch { }
            return false;
        }

        [HarmonyPatch(typeof(BedManager), nameof(BedManager.AllPlayersSleeping))]
        [HarmonyPrefix]
        private static bool BedManager_AllPlayersSleeping_Prefix(ref bool __result)
        {
            if (!IsActive || !Plugin.ServerConfig.HideHostPlayer) return true;

            var network = ComponentManager<Raft_Network>.Value;
            if (network == null || network.remoteUsers == null)
            {
                __result = false;
                return false;
            }

            int remoteCount = 0;
            foreach (var player in network.remoteUsers.Values)
            {
                if (player == null || player.IsLocalPlayer) continue;
                remoteCount++;
                if (player.BedComponent == null || !player.BedComponent.Sleeping)
                {
                    __result = false;
                    return false;
                }
            }

            __result = remoteCount > 0;
            return false;
        }

        [HarmonyPatch(typeof(PlayerStats), "Update")]
        [HarmonyPrefix]
        private static bool PlayerStats_Update_Prefix(PlayerStats __instance)
        {
            if (!IsActive || !Plugin.ServerConfig.HideHostPlayer) return true;

            var np = __instance.GetComponent<Network_Player>();
            if (np != null && np.IsLocalPlayer)
            {
                __instance.IsInvurnerable = true;
                if (__instance.stat_health != null) __instance.stat_health.Value = __instance.stat_health.Max;
                if (__instance.stat_oxygen != null) __instance.stat_oxygen.Value = __instance.stat_oxygen.Max;
                if (__instance.stat_hunger != null && __instance.stat_hunger.Normal != null)
                    __instance.stat_hunger.Normal.Value = __instance.stat_hunger.Normal.Max;
                if (__instance.stat_thirst != null && __instance.stat_thirst.Normal != null)
                    __instance.stat_thirst.Normal.Value = __instance.stat_thirst.Normal.Max;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Network_Entity), nameof(Network_Entity.Damage))]
        [HarmonyPrefix]
        private static bool Network_Entity_Damage_Prefix(Network_Entity __instance)
        {
            if (!IsActive || !Plugin.ServerConfig.HideHostPlayer) return true;

            if (__instance is PlayerStats)
            {
                var np = __instance.GetComponent<Network_Player>();
                if (np != null && np.IsLocalPlayer)
                    return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Raft_Network), nameof(Raft_Network.GetRandomPlayer))]
        [HarmonyPrefix]
        private static bool Raft_Network_GetRandomPlayer_Prefix(Raft_Network __instance, ref Network_Player __result)
        {
            if (!IsActive || !Plugin.ServerConfig.HideHostPlayer) return true;
            if (__instance.remoteUsers == null || __instance.remoteUsers.Count <= 1) return true;

            var remotes = new List<Network_Player>();
            foreach (var kv in __instance.remoteUsers)
            {
                if (kv.Value != null && !kv.Value.IsLocalPlayer)
                    remotes.Add(kv.Value);
            }

            if (remotes.Count > 0)
            {
                __result = remotes[UnityEngine.Random.Range(0, remotes.Count)];
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Raft_Network), "OnRemotePlayerJoinedNetwork")]
        [HarmonyPostfix]
        private static void Raft_Network_OnRemotePlayerJoined_Postfix(PlayFabPlayer player)
        {
            if (!IsActive || player == null) return;
            Plugin.Log.LogInfo($"[Player] Remote player joined PlayFab network: {player.EntityKey?.Id}");
            Plugin.Controller?.MarkStatusDirty();
        }

        [HarmonyPatch(typeof(Raft_Network), "OnRemotePlayerLeftNetwork")]
        [HarmonyPostfix]
        private static void Raft_Network_OnRemotePlayerLeft_Postfix(PlayFabPlayer player)
        {
            if (!IsActive || player == null) return;
            Plugin.Log.LogInfo($"[Player] Remote player left PlayFab network: {player.EntityKey?.Id}");
            Plugin.Controller?.MarkStatusDirty();
        }

        [HarmonyPatch(typeof(GameManager), "Update")]
        [HarmonyPostfix]
        private static void GameManager_Update_Postfix()
        {
            if (!IsActive) return;
            HeadlessPerformancePatches.IsSimulationPaused = Time.timeScale == 0f;
            int target = Plugin.Controller != null
                ? Plugin.Controller.ActiveTargetFps
                : Plugin.ServerConfig.TargetFps;
            if (GameManager.targetFrameRate != target || Application.targetFrameRate != target)
            {
                GameManager.targetFrameRate = target;
                Application.targetFrameRate = target;
            }
        }
    }
}
