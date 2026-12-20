using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using RaftDirectTransport;
using UnityEngine;

namespace RaftDedicated
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.raft.dedicated";
        public const string PluginName = "RaftDedicated";
        public const string PluginVersion = "1.0.0";

        public static ManualLogSource Log { get; private set; }
        public static ServerConfig ServerConfig { get; private set; }
        public static ServerController Controller { get; private set; }

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;
            ServerConfig = ServerConfig.Load(Config);

            if (!ServerConfig.Enabled)
            {
                Log.LogInfo("RaftDedicated loaded in standby mode (pass -dedicated or set RAFT_DEDICATED=1 to activate).");
                return;
            }

            Log.LogInfo("====================================================");
            Log.LogInfo($"  RaftDedicated v{PluginVersion} initializing...");
            Log.LogInfo($"  World: '{ServerConfig.WorldName}' | Mode: {ServerConfig.GameMode}");
            Log.LogInfo($"  Transport: {ServerConfig.Transport.ToUpperInvariant()}" +
                        (ServerConfig.IsDirectTransport ? $" (TCP 0.0.0.0:{ServerConfig.DirectPort}, MaxPlayers={ServerConfig.MaxPlayers})" : $" (JoinAuth={ServerConfig.JoinAuth}, Crossplay={ServerConfig.Crossplay})"));
            Log.LogInfo($"  TargetFPS: {ServerConfig.TargetFps} | IdleFPS: {ServerConfig.IdleFps} | PauseWhenEmpty: {ServerConfig.PauseWhenEmpty} | LowMemory: {ServerConfig.LowMemoryMode}");
            if (!string.IsNullOrWhiteSpace(ServerConfig.SavePath))
                Log.LogInfo($"  Custom SavePath: {ServerConfig.SavePath}");
            Log.LogInfo("====================================================");

            Application.runInBackground = true;
            Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
            Application.SetStackTraceLogType(LogType.Warning, StackTraceLogType.None);
            Application.SetStackTraceLogType(LogType.Error, StackTraceLogType.None);
            Application.SetStackTraceLogType(LogType.Assert, StackTraceLogType.None);
            AudioListener.volume = 0f;
            AudioListener.pause = true;
            GameManager.targetFrameRate = ServerConfig.TargetFps;
            Application.targetFrameRate = ServerConfig.TargetFps;

            DirectTransportManager.LogInfo = msg => Log.LogInfo(msg);
            DirectTransportManager.LogError = msg => Log.LogError(msg);
            if (ServerConfig.IsDirectTransport)
            {
                DirectTransportManager.EnableDirectServer(ServerConfig.DirectPort, ServerConfig.MaxPlayers, ServerConfig.RequireSteamAuth);
            }

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(HeadlessPatches).Assembly);
            Log.LogInfo("Harmony patches applied.");

            var go = new GameObject("RaftDedicated_Controller");
            go.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(go);
            Controller = go.AddComponent<ServerController>();
        }
    }
}
