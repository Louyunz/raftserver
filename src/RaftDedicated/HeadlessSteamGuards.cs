using HarmonyLib;
using RaftDirectTransport;
using Steamworks;

namespace RaftDedicated
{
    /// <summary>
    /// Prevents Steamworks.NET from throwing InvalidOperationException on headless Linux/Wine
    /// servers running in Direct TCP mode where no Steam client is present.
    /// Completely inactive when SteamManager.Initialized is true or in PlayFab mode.
    /// </summary>
    [HarmonyPatch]
    public static class HeadlessSteamGuards
    {
        private static bool ShouldGuard =>
            Plugin.ServerConfig != null
            && Plugin.ServerConfig.Enabled
            && Plugin.ServerConfig.IsDirectTransport
            && !SteamManager.Initialized;

        [HarmonyPatch(typeof(SteamUser), nameof(SteamUser.GetSteamID))]
        [HarmonyPrefix]
        private static bool SteamUser_GetSteamID_Prefix(ref CSteamID __result)
        {
            if (!ShouldGuard) return true;
            __result = new CSteamID(DirectTransportManager.ReservedServerHostId);
            return false;
        }

        [HarmonyPatch(typeof(SteamUser), nameof(SteamUser.BLoggedOn))]
        [HarmonyPrefix]
        private static bool SteamUser_BLoggedOn_Prefix(ref bool __result)
        {
            if (!ShouldGuard) return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(SteamUserStats), nameof(SteamUserStats.RequestCurrentStats))]
        [HarmonyPrefix]
        private static bool SteamUserStats_RequestCurrentStats_Prefix(ref bool __result)
        {
            if (!ShouldGuard) return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(SteamUserStats), nameof(SteamUserStats.StoreStats))]
        [HarmonyPrefix]
        private static bool SteamUserStats_StoreStats_Prefix(ref bool __result)
        {
            if (!ShouldGuard) return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(SteamUserStats), nameof(SteamUserStats.SetAchievement))]
        [HarmonyPrefix]
        private static bool SteamUserStats_SetAchievement_Prefix(ref bool __result)
        {
            if (!ShouldGuard) return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(SteamUserStats), nameof(SteamUserStats.GetAchievement))]
        [HarmonyPrefix]
        private static bool SteamUserStats_GetAchievement_Prefix(out bool pbAchieved, ref bool __result)
        {
            pbAchieved = false;
            if (!ShouldGuard) return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(SteamFriends), nameof(SteamFriends.SetRichPresence))]
        [HarmonyPrefix]
        private static bool SteamFriends_SetRichPresence_Prefix(ref bool __result)
        {
            if (!ShouldGuard) return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(SteamFriends), nameof(SteamFriends.ClearRichPresence))]
        [HarmonyPrefix]
        private static bool SteamFriends_ClearRichPresence_Prefix()
        {
            return !ShouldGuard;
        }

        [HarmonyPatch(typeof(SteamNetworking), nameof(SteamNetworking.IsP2PPacketAvailable))]
        [HarmonyPrefix]
        private static bool SteamNetworking_IsP2PPacketAvailable_Prefix(out uint pcubMsgSize, ref bool __result)
        {
            pcubMsgSize = 0;
            if (!ShouldGuard) return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(SteamNetworking), nameof(SteamNetworking.CloseP2PSessionWithUser))]
        [HarmonyPrefix]
        private static bool SteamNetworking_CloseP2P_Prefix(ref bool __result)
        {
            if (!ShouldGuard) return true;
            __result = false;
            return false;
        }
    }
}
