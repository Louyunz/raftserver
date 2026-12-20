using System;
using System.IO;
using BepInEx.Configuration;

namespace RaftDedicated
{
    public class ServerConfig
    {
        public bool Enabled { get; set; }
        public string WorldName { get; set; } = "DedicatedServer";
        public bool CreateIfMissing { get; set; } = true;
        public string SavePath { get; set; } = "";
        public GameMode GameMode { get; set; } = GameMode.Normal;
        public string Password { get; set; } = "";
        public RequestJoinAuthSetting JoinAuth { get; set; } = RequestJoinAuthSetting.ALLOW_FRIENDS;
        public bool Crossplay { get; set; } = true;
        public bool FriendlyFire { get; set; } = false;
        public string Transport { get; set; } = "playfab";
        public int DirectPort { get; set; } = 27015;
        public int MaxPlayers { get; set; } = 10;
        public bool RequireSteamAuth { get; set; } = true;
        public bool IsDirectTransport => string.Equals(Transport, "direct", StringComparison.OrdinalIgnoreCase);
        public int TargetFps { get; set; } = 30;
        public int IdleFps { get; set; } = 4;
        public bool LowMemoryMode { get; set; } = true;
        public bool IdleGcEnabled { get; set; } = true;
        public int AutoSaveMinutes { get; set; } = 10;
        public bool PauseWhenEmpty { get; set; } = false;
        public bool HideHostPlayer { get; set; } = true;
        public int ControlPort { get; set; } = 27099;
        public string ControlToken { get; set; } = "";
        public string ControlTokenFile { get; set; } = "";
        public string StatusFile { get; set; } = "";
        public string AdminSteamIds { get; set; } = "";

        public static ServerConfig Load(ConfigFile cfg)
        {
            var c = new ServerConfig();

            var enabledEntry = cfg.Bind("General", "ForceDedicatedMode", false,
                "Always run in dedicated server mode even without -dedicated CLI flag or RAFT_DEDICATED=1 env var.");
            var worldNameEntry = cfg.Bind("World", "WorldName", "DedicatedServer",
                "Name of the original Raft world save to load (or create if CreateIfMissing is true).");
            var createEntry = cfg.Bind("World", "CreateIfMissing", true,
                "If true, creates a new world with WorldName when no matching save is found.");
            var savePathEntry = cfg.Bind("World", "SavePath", "",
                "Optional custom save root directory (contains World/ and Player/). Leave empty to use the default Steam user Raft save folder.");
            var modeEntry = cfg.Bind("World", "GameMode", "Normal",
                "GameMode for newly created worlds: Normal, Easy, Hardcore, Creative, Peaceful.");

            var passwordEntry = cfg.Bind("Network", "Password", "",
                "Optional server password.");
            var authEntry = cfg.Bind("Network", "JoinAuth", "AllowFriends",
                "Join authorization: AllowFriends, AllowAll, InviteOnly.");
            var crossplayEntry = cfg.Bind("Network", "Crossplay", true,
                "Enable PlayFab Crossplay world code (supports both Steam friends join and World Code join).");
            var ffEntry = cfg.Bind("Network", "FriendlyFire", false,
                "Allow friendly fire between players.");
            var transportEntry = cfg.Bind("Network", "Transport", "playfab",
                "Network transport: 'playfab' (original PlayFab Party + Steam) or 'direct' (Direct TCP/IP).");
            var directPortEntry = cfg.Bind("Network", "DirectPort", 27015,
                "TCP listen port when Transport=direct.");
            var maxPlayersEntry = cfg.Bind("Network", "MaxPlayers", 10,
                "Maximum simultaneous players in Direct TCP mode.");
            var requireSteamAuthEntry = cfg.Bind("Network", "RequireSteamAuth", true,
                "Require valid Steam Auth Session Ticket in Direct TCP mode to prevent SteamID spoofing.");

            var fpsEntry = cfg.Bind("Performance", "TargetFps", 30,
                "Server simulation tick rate / target FPS (recommended: 20-60).");
            var idleFpsEntry = cfg.Bind("Performance", "IdleFps", 4,
                "Reduced target FPS while the server is paused/empty (recommended: 2-6) to minimize idle CPU usage.");
            var lowMemEntry = cfg.Bind("Performance", "LowMemoryMode", true,
                "Enable aggressive headless memory & render stripping (lowest QualitySettings, skip MeshCombiner, disable render-only components, clear lightmaps).");
            var idleGcEntry = cfg.Bind("Performance", "IdleGcEnabled", true,
                "Trigger Resources.UnloadUnusedAssets() + GC after world boot and when transitioning to empty-idle state.");
            var autoSaveEntry = cfg.Bind("Performance", "AutoSaveMinutes", 10,
                "Auto-save interval in minutes (0 to disable extra timer).");
            var pauseEmptyEntry = cfg.Bind("Performance", "PauseWhenEmpty", false,
                "Pause world simulation (Time.timeScale = 0) when 0 remote players are connected.");
            var hideHostEntry = cfg.Bind("Performance", "HideHostPlayer", true,
                "Make the headless host player invulnerable, invisible, and ignored by sleep/AI targeting.");

            var portEntry = cfg.Bind("Control", "ControlPort", 27099,
                "Localhost TCP control port for the cross-platform launcher & RCON commands (0 to disable).");
            var statusFileEntry = cfg.Bind("Control", "StatusFile", "",
                "Path to write server_status.json. Defaults to <BepInEx>/raft_server_status.json.");
            var adminsEntry = cfg.Bind("Admin", "AdminSteamIds", "",
                "Comma-separated SteamID64 list of server admins who can use the in-game F9 cheat panel and manage admins.");

            c.Enabled = enabledEntry.Value || HasCliFlag("-dedicated") || EnvBool("RAFT_DEDICATED");
            c.WorldName = GetOverride("-world", "RAFT_WORLD", worldNameEntry.Value);
            c.CreateIfMissing = ParseBool(GetOverride("-create-if-missing", "RAFT_CREATE_IF_MISSING", createEntry.Value.ToString()), createEntry.Value);
            c.SavePath = GetOverride("-save-path", "RAFT_SAVE_PATH", savePathEntry.Value);
            c.GameMode = ParseGameMode(GetOverride("-gamemode", "RAFT_GAMEMODE", modeEntry.Value));
            c.Password = GetOverride("-password", "RAFT_PASSWORD", passwordEntry.Value);
            c.JoinAuth = ParseJoinAuth(GetOverride("-join-auth", "RAFT_JOIN_AUTH", authEntry.Value));
            c.Crossplay = ParseBool(GetOverride("-crossplay", "RAFT_CROSSPLAY", crossplayEntry.Value.ToString()), crossplayEntry.Value);
            c.FriendlyFire = ParseBool(GetOverride("-friendly-fire", "RAFT_FRIENDLY_FIRE", ffEntry.Value.ToString()), ffEntry.Value);
            c.Transport = GetOverride("-transport", "RAFT_TRANSPORT", transportEntry.Value).Trim().ToLowerInvariant();
            c.DirectPort = ParseInt(GetOverride("-direct-port", "RAFT_DIRECT_PORT", directPortEntry.Value.ToString()), 27015, 1, 65535);
            c.MaxPlayers = ParseInt(GetOverride("-max-players", "RAFT_MAX_PLAYERS", maxPlayersEntry.Value.ToString()), 10, 1, 64);
            c.RequireSteamAuth = ParseBool(GetOverride("-require-steam-auth", "RAFT_REQUIRE_STEAM_AUTH", requireSteamAuthEntry.Value.ToString()), requireSteamAuthEntry.Value);
            c.TargetFps = ParseInt(GetOverride("-fps", "RAFT_FPS", fpsEntry.Value.ToString()), 30, 5, 120);
            c.IdleFps = ParseInt(GetOverride("-idle-fps", "RAFT_IDLE_FPS", idleFpsEntry.Value.ToString()), 4, 2, 30);
            c.LowMemoryMode = ParseBool(GetOverride("-low-memory", "RAFT_LOW_MEMORY", lowMemEntry.Value.ToString()), lowMemEntry.Value);
            c.IdleGcEnabled = ParseBool(GetOverride("-idle-gc", "RAFT_IDLE_GC", idleGcEntry.Value.ToString()), idleGcEntry.Value);
            c.AutoSaveMinutes = ParseInt(GetOverride("-autosave", "RAFT_AUTOSAVE_MINUTES", autoSaveEntry.Value.ToString()), 10, 0, 1440);
            c.PauseWhenEmpty = ParseBool(GetOverride("-pause-empty", "RAFT_PAUSE_EMPTY", pauseEmptyEntry.Value.ToString()), pauseEmptyEntry.Value);
            c.HideHostPlayer = ParseBool(GetOverride("-hide-host", "RAFT_HIDE_HOST", hideHostEntry.Value.ToString()), hideHostEntry.Value);
            c.ControlPort = ParseInt(GetOverride("-control-port", "RAFT_CONTROL_PORT", portEntry.Value.ToString()), 27099, 0, 65535);
            c.ControlToken = Environment.GetEnvironmentVariable("RAFT_CONTROL_TOKEN") ?? "";
            c.ControlTokenFile = GetOverride("-control-token-file", "RAFT_CONTROL_TOKEN_FILE", "");
            c.StatusFile = GetOverride("-status-file", "RAFT_STATUS_FILE", statusFileEntry.Value);
            c.AdminSteamIds = GetOverride("-admins", "RAFT_ADMINS", adminsEntry.Value);

            if (string.IsNullOrWhiteSpace(c.StatusFile))
            {
                c.StatusFile = Path.Combine(BepInEx.Paths.BepInExRootPath, "raft_server_status.json");
            }
            if (string.IsNullOrWhiteSpace(c.ControlTokenFile))
            {
                string statusDir = Path.GetDirectoryName(c.StatusFile);
                c.ControlTokenFile = Path.Combine(string.IsNullOrEmpty(statusDir) ? BepInEx.Paths.BepInExRootPath : statusDir, ".rcon_token");
            }

            return c;
        }

        private static bool HasCliFlag(string flag)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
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

        private static string GetOverride(string cliKey, string envKey, string fallback)
        {
            string cli = GetCliValue(cliKey);
            if (cli != null) return cli;
            string env = Environment.GetEnvironmentVariable(envKey);
            if (!string.IsNullOrEmpty(env)) return env;
            return fallback ?? "";
        }

        private static bool EnvBool(string envKey)
        {
            string val = Environment.GetEnvironmentVariable(envKey);
            return ParseBool(val, false);
        }

        private static bool ParseBool(string val, bool fallback)
        {
            if (string.IsNullOrWhiteSpace(val)) return fallback;
            val = val.Trim().ToLowerInvariant();
            if (val == "1" || val == "true" || val == "yes" || val == "on") return true;
            if (val == "0" || val == "false" || val == "no" || val == "off") return false;
            return fallback;
        }

        private static int ParseInt(string val, int fallback, int min, int max)
        {
            if (int.TryParse(val, out int result))
            {
                if (result < min) return min;
                if (result > max) return max;
                return result;
            }
            return fallback;
        }

        private static GameMode ParseGameMode(string val)
        {
            if (Enum.TryParse<GameMode>(val, true, out var mode) && mode != GameMode.None)
                return mode;
            return GameMode.Normal;
        }

        private static RequestJoinAuthSetting ParseJoinAuth(string val)
        {
            if (string.IsNullOrWhiteSpace(val)) return RequestJoinAuthSetting.ALLOW_FRIENDS;
            switch (val.Trim().ToLowerInvariant().Replace("_", ""))
            {
                case "allowall":
                case "all":
                case "public":
                    return RequestJoinAuthSetting.ALLOW_ALL;
                case "inviteonly":
                case "invite":
                    return RequestJoinAuthSetting.INVITE_ONLY;
                case "allownone":
                case "none":
                    return RequestJoinAuthSetting.ALLOW_NONE;
                default:
                    return RequestJoinAuthSetting.ALLOW_FRIENDS;
            }
        }
    }
}
