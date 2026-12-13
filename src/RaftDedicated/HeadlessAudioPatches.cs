using FMOD;
using FMOD.Studio;
using FMODUnity;
using HarmonyLib;
using UnityEngine;

namespace RaftDedicated
{
    /// <summary>
    /// Silences all FMOD audio calls in headless mode so StreamingAssets/*.bank and *.wav
    /// can be safely stripped in Lite server builds without throwing EventNotFoundException.
    /// </summary>
    [HarmonyPatch]
    public static class HeadlessAudioPatches
    {
        private static bool IsActive => Plugin.ServerConfig != null && Plugin.ServerConfig.Enabled;

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.LoadBank), new[] { typeof(string), typeof(bool) })]
        [HarmonyPrefix]
        private static bool LoadBank_String_Prefix() => !IsActive;

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.LoadBank), new[] { typeof(TextAsset), typeof(bool) })]
        [HarmonyPrefix]
        private static bool LoadBank_TextAsset_Prefix() => !IsActive;

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.HasBankLoaded), new[] { typeof(string) })]
        [HarmonyPrefix]
        private static bool HasBankLoaded_Prefix(ref bool __result)
        {
            if (!IsActive) return true;
            __result = true;
            return false;
        }

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.PlayOneShot), new[] { typeof(EventReference), typeof(Vector3) })]
        [HarmonyPrefix]
        private static bool PlayOneShot_Ref_Prefix() => !IsActive;

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.PlayOneShot), new[] { typeof(string), typeof(Vector3) })]
        [HarmonyPrefix]
        private static bool PlayOneShot_Str_Prefix() => !IsActive;

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.PlayOneShot), new[] { typeof(GUID), typeof(Vector3) })]
        [HarmonyPrefix]
        private static bool PlayOneShot_Guid_Prefix() => !IsActive;

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.PlayOneShotAttached), new[] { typeof(EventReference), typeof(GameObject) })]
        [HarmonyPrefix]
        private static bool PlayOneShotAttached_Ref_Prefix() => !IsActive;

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.PlayOneShotAttached), new[] { typeof(string), typeof(GameObject) })]
        [HarmonyPrefix]
        private static bool PlayOneShotAttached_Str_Prefix() => !IsActive;

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.PlayOneShotAttached), new[] { typeof(GUID), typeof(GameObject) })]
        [HarmonyPrefix]
        private static bool PlayOneShotAttached_Guid_Prefix() => !IsActive;

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.CreateInstance), new[] { typeof(EventReference) })]
        [HarmonyPrefix]
        private static bool CreateInstance_Ref_Prefix(ref EventInstance __result)
        {
            if (!IsActive) return true;
            __result = default;
            return false;
        }

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.CreateInstance), new[] { typeof(string) })]
        [HarmonyPrefix]
        private static bool CreateInstance_Str_Prefix(ref EventInstance __result)
        {
            if (!IsActive) return true;
            __result = default;
            return false;
        }

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.CreateInstance), new[] { typeof(GUID) })]
        [HarmonyPrefix]
        private static bool CreateInstance_Guid_Prefix(ref EventInstance __result)
        {
            if (!IsActive) return true;
            __result = default;
            return false;
        }

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.GetBus), new[] { typeof(string) })]
        [HarmonyPrefix]
        private static bool GetBus_Prefix(ref Bus __result)
        {
            if (!IsActive) return true;
            __result = default;
            return false;
        }

        [HarmonyPatch(typeof(RuntimeManager), nameof(RuntimeManager.GetVCA), new[] { typeof(string) })]
        [HarmonyPrefix]
        private static bool GetVCA_Prefix(ref VCA __result)
        {
            if (!IsActive) return true;
            __result = default;
            return false;
        }

        [HarmonyPatch(typeof(StudioEventEmitter), nameof(StudioEventEmitter.Play))]
        [HarmonyPrefix]
        private static bool StudioEventEmitter_Play_Prefix() => !IsActive;

        [HarmonyPatch(typeof(HapticAudio), "CreateAudioSources")]
        [HarmonyPrefix]
        private static bool HapticAudio_CreateAudioSources_Prefix() => !IsActive;
    }
}
