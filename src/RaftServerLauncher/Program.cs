using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace RaftServerLauncher
{
    public class LauncherConfig
    {
        public string GameDir { get; set; } = "";
        public string WorldName { get; set; } = "DedicatedServer";
        public bool CreateIfMissing { get; set; } = true;
        public string SavePath { get; set; } = "";
        public string GameMode { get; set; } = "Normal";
        public string Password { get; set; } = "";
        public string JoinAuth { get; set; } = "AllowFriends";
        public bool Crossplay { get; set; } = true;
        public bool FriendlyFire { get; set; } = false;
        public string Transport { get; set; } = "playfab";
        public int DirectPort { get; set; } = 27015;
        public int MaxPlayers { get; set; } = 10;
        public int TargetFps { get; set; } = 30;
        public int AutoSaveMinutes { get; set; } = 10;
        public bool PauseWhenEmpty { get; set; } = false;
        public bool HideHostPlayer { get; set; } = true;
        public int ControlPort { get; set; } = 27099;
        public string AdminSteamIds { get; set; } = "";
        public string WineBinary { get; set; } = "wine";
        public string WinePrefix { get; set; } = "";
        public bool AutoRestart { get; set; } = false;
    }

    internal static class Program
    {
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private static async Task<int> Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            try { Console.InputEncoding = Encoding.UTF8; } catch { }
            var cli = ParseArgs(args);

            if (cli.ContainsKey("help") || cli.ContainsKey("h"))
            {
                PrintHelp();
                return 0;
            }

            string configPath = cli.TryGetValue("config", out string cp)
                ? Path.GetFullPath(cp)
                : Path.Combine(AppContext.BaseDirectory, "server.json");

            var cfg = LoadOrCreateConfig(configPath);
            ApplyCliOverrides(cfg, cli);

            // Single-shot RCON command mode: --send "status"
            if (cli.TryGetValue("send", out string sendCmd))
            {
                if (!string.IsNullOrWhiteSpace(cfg.GameDir) && !Path.IsPathRooted(cfg.GameDir))
                    cfg.GameDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, cfg.GameDir));
                string reply = await SendControlCommandAsync(cfg.ControlPort, sendCmd, ResolveRconToken(cfg));
                Console.WriteLine(reply);
                return reply.StartsWith("ERROR:") ? 1 : 0;
            }

            // Interactive attach mode: --console / --attach
            if (cli.ContainsKey("console") || cli.ContainsKey("attach"))
            {
                if (!string.IsNullOrWhiteSpace(cfg.GameDir) && !Path.IsPathRooted(cfg.GameDir))
                    cfg.GameDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, cfg.GameDir));
                return await RunAttachConsoleAsync(cfg);
            }

            // List saves mode
            if (cli.ContainsKey("list-saves"))
            {
                ListSaves(cfg);
                return 0;
            }

            // Import original save mode
            if (cli.TryGetValue("import-save", out string importSrc))
            {
                return ImportSave(cfg, importSrc);
            }

            // Build standalone Lite headless server directory (strips ~6.5 GB of .resS & audio)
            if (cli.TryGetValue("build-lite", out string liteOutDir))
            {
                return BuildLiteServer(cfg, liteOutDir);
            }

            // Resolve relative GameDir against launcher directory
            if (!string.IsNullOrWhiteSpace(cfg.GameDir) && !Path.IsPathRooted(cfg.GameDir))
            {
                cfg.GameDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, cfg.GameDir));
            }

            // Validate GameDir
            if (string.IsNullOrWhiteSpace(cfg.GameDir) || !File.Exists(Path.Combine(cfg.GameDir, "Raft.exe")))
            {
                Console.Error.WriteLine($"[ERROR] Raft.exe not found in GameDir: '{cfg.GameDir}'");
                Console.Error.WriteLine("Set GameDir in server.json or pass --game-dir <path/to/Raft>");
                return 1;
            }

            // Install / update BepInEx & RaftDedicated.dll
            if (!cli.ContainsKey("no-install"))
            {
                InstallRuntimeFiles(cfg.GameDir);
            }

            if (cli.ContainsKey("install-only"))
            {
                Console.WriteLine("[OK] BepInEx and RaftDedicated.dll installed.");
                return 0;
            }

            // Run server loop
            using var cts = new CancellationTokenSource();
            bool shutdownRequested = false;
            InteractiveConsole activeUi = null;
            Process activeProc = null;

            void RequestShutdown(string reason)
            {
                if (!shutdownRequested)
                {
                    shutdownRequested = true;
                    string msg = $"[Launcher] {reason} — requesting graceful save & shutdown... (Press Ctrl+C again to force kill)";
                    if (activeUi != null) activeUi.WriteSystemLine(msg, ConsoleColor.Yellow);
                    else Console.WriteLine("\n" + msg);

                    _ = Task.Run(async () =>
                    {
                        string reply = await SendControlCommandAsync(cfg.ControlPort, "stop", ResolveRconToken(cfg));
                        if (activeUi != null) activeUi.WriteCommandResult("stop", reply);
                        else Console.WriteLine($"[Result] {reply}");
                        cts.Cancel();
                    });
                }
                else
                {
                    string msg = "[Launcher] Force kill requested — terminating Raft process...";
                    if (activeUi != null) activeUi.WriteSystemLine(msg, ConsoleColor.Red);
                    else Console.WriteLine("\n" + msg);
                    try { activeProc?.Kill(entireProcessTree: true); } catch { }
                    cts.Cancel();
                }
            }

            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                RequestShutdown("Ctrl+C received");
            };

            PosixSignalRegistration sigTermReg = null;
            try
            {
                sigTermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    RequestShutdown("SIGTERM received");
                });
            }
            catch { }

            AppDomain.CurrentDomain.ProcessExit += (s, e) =>
            {
                if (!shutdownRequested)
                {
                    shutdownRequested = true;
                    try { SendControlCommandAsync(cfg.ControlPort, "stop", ResolveRconToken(cfg)).GetAwaiter().GetResult(); } catch { }
                }
            };

            try
            {
                do
                {
                    int exitCode = await RunSingleSessionAsync(
                        cfg,
                        cts.Token,
                        ui => activeUi = ui,
                        proc => activeProc = proc,
                        () => shutdownRequested = true);
                    activeUi = null;
                    activeProc = null;
                    Console.WriteLine($"[Launcher] Raft process exited with code {exitCode}.");
                    if (shutdownRequested || cts.IsCancellationRequested || !cfg.AutoRestart)
                        return shutdownRequested ? 0 : exitCode;

                    Console.WriteLine("[Launcher] AutoRestart enabled — restarting in 5 seconds...");
                    try { await Task.Delay(5000, cts.Token); } catch { break; }
                } while (!cts.IsCancellationRequested);
            }
            finally
            {
                sigTermReg?.Dispose();
            }

            return 0;
        }

        private static async Task<int> RunAttachConsoleAsync(LauncherConfig cfg)
        {
            string bepLog = !string.IsNullOrWhiteSpace(cfg.GameDir)
                ? Path.Combine(cfg.GameDir, "BepInEx", "LogOutput.log")
                : "";

            var ui = new InteractiveConsole("raft> ");
            using var cts = new CancellationTokenSource();

            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            ui.WriteSystemLine("============================================================");
            ui.WriteSystemLine($"  Raft Dedicated Server Interactive Console (Attach Mode)");
            ui.WriteSystemLine($"  Control Port: 127.0.0.1:{cfg.ControlPort}");
            if (!string.IsNullOrEmpty(bepLog))
                ui.WriteSystemLine($"  Log File:     {bepLog}");
            ui.WriteSystemLine("  Type 'help' for commands, 'detach'/'exit' or Ctrl+C to leave console.");
            ui.WriteSystemLine("============================================================");

            // Show recent tail of log if present, then follow live
            long startOffset = 0;
            if (!string.IsNullOrEmpty(bepLog) && File.Exists(bepLog))
            {
                try
                {
                    var fi = new FileInfo(bepLog);
                    startOffset = Math.Max(0, fi.Length - 8192);
                }
                catch { }
            }

            // Probe server status immediately
            string initStatus = await SendControlCommandAsync(cfg.ControlPort, "status", ResolveRconToken(cfg), cts.Token);
            ui.WriteCommandResult("status", initStatus);

            Task tailTask = !string.IsNullOrEmpty(bepLog)
                ? TailLogAsync(bepLog, startOffset, ui, cts.Token, skipFirstPartialLine: startOffset > 0)
                : Task.CompletedTask;

            // Monitor server liveness so attach console exits automatically when the server stops
            string statusFile = Path.Combine(cfg.GameDir, "server_status.json");
            bool sawRunning = !initStatus.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase);
            var monitorTask = Task.Run(async () =>
            {
                int consecutiveFailures = 0;
                while (!cts.IsCancellationRequested)
                {
                    try { await Task.Delay(1500, cts.Token); } catch { break; }
                    if (sawRunning && IsGracefulStopStatus(statusFile))
                    {
                        await Task.Delay(400);
                        ui.WriteSystemLine("[Console] Server stopped. Exiting console.", ConsoleColor.Yellow);
                        cts.Cancel();
                        break;
                    }
                    bool alive = await IsControlPortOpenAsync(cfg.ControlPort);
                    if (alive)
                    {
                        sawRunning = true;
                        consecutiveFailures = 0;
                    }
                    else if (sawRunning)
                    {
                        consecutiveFailures++;
                        if (consecutiveFailures >= 2)
                        {
                            await Task.Delay(300);
                            ui.WriteSystemLine("[Console] Server stopped (control port closed). Exiting console.", ConsoleColor.Yellow);
                            cts.Cancel();
                            break;
                        }
                    }
                }
            });

            await ui.RunInputLoopAsync(async cmd =>
            {
                if (cmd.Equals("detach", StringComparison.OrdinalIgnoreCase)
                    || cmd.Equals("exit", StringComparison.OrdinalIgnoreCase))
                {
                    ui.WriteSystemLine("[Console] Detached from server console (server keeps running).");
                    return false;
                }
                bool keepRunning = await ExecuteInteractiveCommandAsync(cfg, cmd, ui, cts.Token, () =>
                {
                    sawRunning = true;
                });
                if (!keepRunning)
                {
                    // Wait briefly for server to finish saving & flushing shutdown logs before exiting console
                    ui.WriteSystemLine("[Console] Waiting for server to finish saving and exit...", ConsoleColor.Yellow);
                    for (int i = 0; i < 30; i++)
                    {
                        await Task.Delay(500);
                        if (!await IsControlPortOpenAsync(cfg.ControlPort)) break;
                    }
                    ui.WriteSystemLine("[Console] Server stopped. Exiting console.", ConsoleColor.Green);
                    return false;
                }
                return true;
            }, cts.Token);

            cts.Cancel();
            try { await Task.WhenAny(Task.WhenAll(tailTask, monitorTask), Task.Delay(400)); } catch { }
            ui.HidePrompt();
            return 0;
        }

        private static async Task<bool> IsControlPortOpenAsync(int port)
        {
            if (port <= 0) return false;
            try
            {
                using var client = new TcpClient();
                using var cts = new CancellationTokenSource(500);
                await client.ConnectAsync("127.0.0.1", port, cts.Token);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static async Task<int> RunSingleSessionAsync(
            LauncherConfig cfg,
            CancellationToken ct,
            Action<InteractiveConsole> setActiveUi = null,
            Action<Process> setActiveProc = null,
            Action onGracefulStopRequested = null)
        {
            string logDir = Path.Combine(cfg.GameDir, "BepInEx");
            string bepLog = Path.Combine(logDir, "LogOutput.log");
            string unityLog = Path.Combine(AppContext.BaseDirectory, "raft_unity.log");
            string statusFile = Path.Combine(AppContext.BaseDirectory, "server_status.json");

            var raftArgs = new List<string>
            {
                "-batchmode",
                "-nographics",
                "-dedicated",
                "-logFile", unityLog,
                "-world", cfg.WorldName,
                "-create-if-missing", cfg.CreateIfMissing ? "true" : "false",
                "-gamemode", cfg.GameMode,
                "-join-auth", cfg.JoinAuth,
                "-crossplay", cfg.Crossplay ? "true" : "false",
                "-friendly-fire", cfg.FriendlyFire ? "true" : "false",
                "-transport", cfg.Transport,
                "-direct-port", cfg.DirectPort.ToString(),
                "-max-players", cfg.MaxPlayers.ToString(),
                "-fps", cfg.TargetFps.ToString(),
                "-autosave", cfg.AutoSaveMinutes.ToString(),
                "-pause-empty", cfg.PauseWhenEmpty ? "true" : "false",
                "-hide-host", cfg.HideHostPlayer ? "true" : "false",
                "-control-port", cfg.ControlPort.ToString(),
                "-status-file", statusFile
            };

            // Security: pass password via environment variable instead of CLI args (prevents exposure in `ps aux`)
            if (!string.IsNullOrWhiteSpace(cfg.AdminSteamIds))
            {
                raftArgs.Add("-admins");
                raftArgs.Add(cfg.AdminSteamIds);
            }
            if (!string.IsNullOrWhiteSpace(cfg.SavePath))
            {
                string fullSavePath = Path.GetFullPath(cfg.SavePath);
                Directory.CreateDirectory(fullSavePath);
                raftArgs.Add("-save-path");
                raftArgs.Add(fullSavePath);
            }

            var psi = new ProcessStartInfo
            {
                WorkingDirectory = cfg.GameDir,
                UseShellExecute = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };

            if (!string.IsNullOrEmpty(cfg.Password))
            {
                psi.Environment["RAFT_PASSWORD"] = cfg.Password;
            }

            bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            if (isWindows)
            {
                psi.FileName = Path.Combine(cfg.GameDir, "Raft.exe");
                foreach (var a in raftArgs) psi.ArgumentList.Add(a);
            }
            else
            {
                // Linux / macOS via Wine
                psi.FileName = string.IsNullOrWhiteSpace(cfg.WineBinary) ? "wine" : cfg.WineBinary;
                psi.ArgumentList.Add(Path.Combine(cfg.GameDir, "Raft.exe"));
                foreach (var a in raftArgs) psi.ArgumentList.Add(a);

                psi.Environment["WINEDLLOVERRIDES"] = "winhttp=n,b";
                if (!string.IsNullOrWhiteSpace(cfg.WinePrefix))
                    psi.Environment["WINEPREFIX"] = cfg.WinePrefix;
            }

            psi.Environment["RAFT_DEDICATED"] = "1";

            var ui = new InteractiveConsole("raft> ");
            setActiveUi?.Invoke(ui);

            ui.WriteSystemLine("============================================================");
            ui.WriteSystemLine($"  Raft Headless Dedicated Server ({(isWindows ? "Windows" : "Unix/Wine")})");
            ui.WriteSystemLine($"  World: {cfg.WorldName} | Mode: {cfg.GameMode} | Transport: {cfg.Transport.ToUpperInvariant()}" +
                               (cfg.Transport.Equals("direct", StringComparison.OrdinalIgnoreCase) ? $" (TCP :{cfg.DirectPort})" : $" (Crossplay: {cfg.Crossplay})"));
            ui.WriteSystemLine($"  Control Port: 127.0.0.1:{cfg.ControlPort}");
            ui.WriteSystemLine("  Interactive console active: type 'help' for commands, 'clear' to clear, 'stop' or Ctrl+C to save & exit.");
            ui.WriteSystemLine("============================================================");

            // Remember previous log size so we only tail new output
            long initialLogOffset = 0;
            if (File.Exists(bepLog))
            {
                try { File.WriteAllText(bepLog, ""); } catch { initialLogOffset = new FileInfo(bepLog).Length; }
            }

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                Console.Error.WriteLine("[ERROR] Failed to start Raft process.");
                return 1;
            }
            setActiveProc?.Invoke(proc);

            ui.WriteSystemLine($"[Launcher] Started PID {proc.Id} — streaming live logs and listening for commands...");

            using var sessionCts = new CancellationTokenSource();
            var tailTask = TailLogAsync(bepLog, initialLogOffset, ui, sessionCts.Token);
            bool stopWatchdogStarted = false;

            void NotifyStopAccepted()
            {
                onGracefulStopRequested?.Invoke();
                if (!stopWatchdogStarted)
                {
                    stopWatchdogStarted = true;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(20), sessionCts.Token);
                            if (!proc.HasExited)
                            {
                                ui.WriteSystemLine("[Launcher] Raft process did not exit within 20s after 'stop' — forcing termination...", ConsoleColor.Red);
                                proc.Kill(entireProcessTree: true);
                            }
                        }
                        catch { }
                    });
                }
            }

            var consoleTask = ui.RunInputLoopAsync(
                cmd => ExecuteInteractiveCommandAsync(cfg, cmd, ui, sessionCts.Token, NotifyStopAccepted),
                sessionCts.Token);

            await proc.WaitForExitAsync();
            // Give BepInEx a brief moment to flush final shutdown log lines
            await Task.Delay(250);
            sessionCts.Cancel();

            // Also detect graceful stop triggered externally (e.g. via --send "stop")
            if (IsGracefulStopStatus(statusFile))
            {
                onGracefulStopRequested?.Invoke();
            }

            try { await Task.WhenAny(Task.WhenAll(tailTask, consoleTask), Task.Delay(600)); } catch { }
            ui.HidePrompt();
            return proc.ExitCode;
        }

        private static bool IsGracefulStopStatus(string statusFile)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(statusFile) || !File.Exists(statusFile)) return false;
                string json = File.ReadAllText(statusFile, Encoding.UTF8);
                return json.Contains("\"state\": \"stopped\"", StringComparison.OrdinalIgnoreCase)
                    || json.Contains("\"state\": \"shutting_down\"", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static async Task<bool> ExecuteInteractiveCommandAsync(
            LauncherConfig cfg,
            string cmd,
            InteractiveConsole ui,
            CancellationToken ct,
            Action onStopAccepted = null)
        {
            if (cmd.Equals("clear", StringComparison.OrdinalIgnoreCase)
                || cmd.Equals("cls", StringComparison.OrdinalIgnoreCase))
            {
                ui.ClearScreen();
                return true;
            }

            string reply = await SendControlCommandAsync(cfg.ControlPort, cmd, ResolveRconToken(cfg), ct);

            if (cmd.Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                const string localHint = "Local console: clear/cls, Tab autocomplete, Up/Down history, Ctrl+C graceful stop";
                if (reply.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
                {
                    reply = "Server commands (available once booted): status, code, list, save, say <msg>, kick <name|id>, ban <name|id|ip>, unban <id|ip>, banlist, pause, resume, fps <5-120>, admin <list|add|remove>, stop\n"
                          + "Cheat commands: wave <amp|calm|normal|storm|tsunami|mega|reset>, time <0-24|day|noon|sunset|night|freeze|unfreeze|speed <n>>, weather <calm|fog|bigwaves|rain|snow|lock|unlock>, god <on|off>, heal, timescale <0.1-5>, cheat\n"
                          + localHint;
                }
                else
                {
                    reply = reply + "\n" + localHint;
                }
            }

            ui.WriteCommandResult(cmd, reply);

            bool isStopCmd = cmd.Equals("stop", StringComparison.OrdinalIgnoreCase)
                || cmd.Equals("quit", StringComparison.OrdinalIgnoreCase)
                || cmd.Equals("shutdown", StringComparison.OrdinalIgnoreCase);
            if (isStopCmd && !reply.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            {
                onStopAccepted?.Invoke();
            }

            return true;
        }

        private static async Task TailLogAsync(
            string logPath,
            long startOffset,
            InteractiveConsole ui,
            CancellationToken ct,
            bool skipFirstPartialLine = false)
        {
            long pos = startOffset;
            var pending = new StringBuilder();
            bool skippingFirst = skipFirstPartialLine;
            DateTime lastReadUtc = DateTime.UtcNow;

            void EmitChunk(string text)
            {
                if (string.IsNullOrEmpty(text)) return;
                pending.Append(text);
                lastReadUtc = DateTime.UtcNow;

                while (true)
                {
                    int nl = -1;
                    for (int i = 0; i < pending.Length; i++)
                    {
                        if (pending[i] == '\n') { nl = i; break; }
                    }
                    if (nl < 0) break;

                    string line = pending.ToString(0, nl).TrimEnd('\r');
                    pending.Remove(0, nl + 1);

                    if (skippingFirst)
                    {
                        skippingFirst = false;
                        continue;
                    }

                    ui.WriteLogLine(line);
                }
            }

            void ReadAvailable()
            {
                try
                {
                    if (!File.Exists(logPath)) return;
                    using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (fs.Length < pos)
                    {
                        pos = 0; // log truncated/recreated
                        pending.Clear();
                        skippingFirst = false;
                    }
                    if (fs.Length > pos)
                    {
                        fs.Seek(pos, SeekOrigin.Begin);
                        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                        string text = sr.ReadToEnd();
                        pos = fs.Position;
                        EmitChunk(text);
                    }
                }
                catch { }
            }

            while (!ct.IsCancellationRequested)
            {
                ReadAvailable();

                // Flush a trailing partial line if no newline arrives shortly
                if (pending.Length > 0 && (DateTime.UtcNow - lastReadUtc).TotalMilliseconds >= 300)
                {
                    string rem = pending.ToString().TrimEnd('\r');
                    pending.Clear();
                    if (!skippingFirst && rem.Length > 0)
                        ui.WriteLogLine(rem);
                    skippingFirst = false;
                }

                try { await Task.Delay(80, ct); } catch { break; }
            }

            // Final drain on cancellation/exit so shutdown logs are never truncated
            ReadAvailable();
            if (pending.Length > 0)
            {
                string rem = pending.ToString().TrimEnd('\r');
                pending.Clear();
                if (!skippingFirst && rem.Length > 0)
                    ui.WriteLogLine(rem);
            }
        }

        private static string ResolveRconToken(LauncherConfig cfg)
        {
            string envToken = Environment.GetEnvironmentVariable("RAFT_CONTROL_TOKEN");
            if (!string.IsNullOrWhiteSpace(envToken)) return envToken.Trim();

            var candidates = new List<string>();
            string envFile = Environment.GetEnvironmentVariable("RAFT_CONTROL_TOKEN_FILE");
            if (!string.IsNullOrWhiteSpace(envFile)) candidates.Add(envFile);
            if (!string.IsNullOrWhiteSpace(cfg?.GameDir))
            {
                candidates.Add(Path.Combine(cfg.GameDir, ".rcon_token"));
                candidates.Add(Path.Combine(cfg.GameDir, "BepInEx", ".rcon_token"));
            }
            candidates.Add(Path.Combine(AppContext.BaseDirectory, ".rcon_token"));

            foreach (string path in candidates)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        string t = File.ReadAllText(path, Encoding.UTF8).Trim();
                        if (!string.IsNullOrEmpty(t)) return t;
                    }
                }
                catch { }
            }
            return "";
        }

        private static async Task<string> SendControlCommandAsync(int port, string command, string authToken = "", CancellationToken ct = default)
        {
            if (port <= 0) return "ERROR: ControlPort is disabled.";
            try
            {
                using var client = new TcpClient();
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                await client.ConnectAsync("127.0.0.1", port, connectCts.Token);

                using var stream = client.GetStream();
                using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                using var reader = new StreamReader(stream, Encoding.UTF8);

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(20));

                await writer.WriteLineAsync("AUTH " + (authToken ?? ""));
                string authResp = await reader.ReadLineAsync(readCts.Token);
                if (!string.Equals(authResp?.Trim(), "AUTH_OK", StringComparison.Ordinal))
                {
                    return string.IsNullOrEmpty(authResp) ? "ERROR: RCON authentication failed." : authResp;
                }

                await writer.WriteLineAsync(command);

                var sb = new StringBuilder();
                while (true)
                {
                    string line = await reader.ReadLineAsync(readCts.Token);
                    if (line == null || line == "---END---") break;
                    sb.AppendLine(line);
                }
                return sb.ToString().TrimEnd();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return "ERROR: Command cancelled (server exiting).";
            }
            catch (Exception ex)
            {
                return $"ERROR: Could not reach server control port 127.0.0.1:{port} ({ex.Message})";
            }
        }

        private static void InstallRuntimeFiles(string gameDir)
        {
            string baseDir = AppContext.BaseDirectory;
            string bepSrc = Path.Combine(baseDir, "bepinex");
            string pluginSrc = Path.Combine(baseDir, "plugin", "RaftDedicated.dll");

            if (Directory.Exists(bepSrc))
            {
                CopyDirectory(bepSrc, gameDir, overwrite: false);
                // Always ensure BepInEx core & doorstop are present
                string winhttpDst = Path.Combine(gameDir, "winhttp.dll");
                if (!File.Exists(winhttpDst) && File.Exists(Path.Combine(bepSrc, "winhttp.dll")))
                    File.Copy(Path.Combine(bepSrc, "winhttp.dll"), winhttpDst, true);
            }

            if (File.Exists(pluginSrc))
            {
                string pluginDir = Path.Combine(gameDir, "BepInEx", "plugins");
                Directory.CreateDirectory(pluginDir);
                File.Copy(pluginSrc, Path.Combine(pluginDir, "RaftDedicated.dll"), overwrite: true);
                Console.WriteLine($"[Install] Updated {Path.Combine(pluginDir, "RaftDedicated.dll")}");
            }
            else
            {
                Console.WriteLine($"[Warn] Plugin not found at {pluginSrc}; assuming already installed in GameDir.");
            }

            // Ensure BepInEx HideManagerGameObject = true for Unity 2021 stability
            try
            {
                string cfgDir = Path.Combine(gameDir, "BepInEx", "config");
                Directory.CreateDirectory(cfgDir);
                string bepCfg = Path.Combine(cfgDir, "BepInEx.cfg");
                if (File.Exists(bepCfg))
                {
                    string text = File.ReadAllText(bepCfg, Encoding.UTF8);
                    if (text.Contains("HideManagerGameObject = false"))
                    {
                        text = text.Replace("HideManagerGameObject = false", "HideManagerGameObject = true");
                        File.WriteAllText(bepCfg, text, new UTF8Encoding(false));
                    }
                }
                else
                {
                    File.WriteAllText(bepCfg, "[Chainloader]\nHideManagerGameObject = true\n", new UTF8Encoding(false));
                }
            }
            catch { }
        }

        private static void ListSaves(LauncherConfig cfg)
        {
            var roots = new List<(string Label, string WorldDir)>();

            if (!string.IsNullOrWhiteSpace(cfg.SavePath))
            {
                roots.Add(("Custom SavePath", Path.Combine(Path.GetFullPath(cfg.SavePath), "World")));
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                string localLow = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", "Redbeet Interactive", "Raft", "User");
                if (Directory.Exists(localLow))
                {
                    foreach (var userDir in Directory.GetDirectories(localLow, "User_*"))
                    {
                        string w = Path.Combine(userDir, "World");
                        if (Directory.Exists(w))
                            roots.Add(($"Steam Original ({Path.GetFileName(userDir)})", w));
                    }
                }
            }

            if (roots.Count == 0)
            {
                Console.WriteLine("No save directories found.");
                return;
            }

            foreach (var (label, worldDir) in roots)
            {
                Console.WriteLine($"\n=== {label}: {worldDir} ===");
                if (!Directory.Exists(worldDir))
                {
                    Console.WriteLine("  (directory does not exist yet)");
                    continue;
                }

                foreach (var dir in Directory.GetDirectories(worldDir))
                {
                    string name = Path.GetFileName(dir);
                    if (name == "OldSaveSystem-Backup") continue;
                    var backups = Directory.GetDirectories(dir);
                    string latest = "(no backups)";
                    foreach (var b in backups)
                    {
                        if (b.EndsWith("-Latest", StringComparison.OrdinalIgnoreCase))
                        {
                            latest = Path.GetFileName(b);
                            break;
                        }
                    }
                    Console.WriteLine($"  - {name,-24}  Latest: {latest} ({backups.Length} backup(s))");
                }
            }
        }

        private static int ImportSave(LauncherConfig cfg, string sourcePath)
        {
            sourcePath = Path.GetFullPath(sourcePath);
            if (!Directory.Exists(sourcePath) && !File.Exists(sourcePath))
            {
                Console.Error.WriteLine($"[ERROR] Import source not found: {sourcePath}");
                return 1;
            }

            string targetSaveRoot = !string.IsNullOrWhiteSpace(cfg.SavePath)
                ? Path.GetFullPath(cfg.SavePath)
                : Path.Combine(AppContext.BaseDirectory, "saves");

            string targetWorldRoot = Path.Combine(targetSaveRoot, "World");
            Directory.CreateDirectory(targetWorldRoot);

            if (File.Exists(sourcePath) && sourcePath.EndsWith(".rgd", StringComparison.OrdinalIgnoreCase))
            {
                string worldName = Path.GetFileNameWithoutExtension(sourcePath);
                string timestamp = DateTime.Now.ToString("yyyy.MM.dd-H.mm") + "-Latest";
                string dstDir = Path.Combine(targetWorldRoot, worldName, timestamp);
                Directory.CreateDirectory(dstDir);
                File.Copy(sourcePath, Path.Combine(dstDir, worldName + ".rgd"), overwrite: true);
                Console.WriteLine($"[OK] Imported .rgd file as world '{worldName}' into {dstDir}");
            }
            else if (Directory.Exists(sourcePath))
            {
                string worldName = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string dstDir = Path.Combine(targetWorldRoot, worldName);
                CopyDirectory(sourcePath, dstDir, overwrite: true);
                Console.WriteLine($"[OK] Imported world folder '{worldName}' into {dstDir}");
            }
            else
            {
                Console.Error.WriteLine("[ERROR] Source must be a Raft world folder or a .rgd save file.");
                return 1;
            }

            return 0;
        }

        private static int BuildLiteServer(LauncherConfig cfg, string outDir)
        {
            if (string.IsNullOrWhiteSpace(cfg.GameDir) || !File.Exists(Path.Combine(cfg.GameDir, "Raft.exe")))
            {
                Console.Error.WriteLine($"[ERROR] Raft.exe not found in source GameDir: '{cfg.GameDir}'");
                return 1;
            }

            string srcRoot = Path.GetFullPath(cfg.GameDir);
            string dstRoot = Path.GetFullPath(outDir);
            if (string.Equals(srcRoot.TrimEnd('\\', '/'), dstRoot.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("[ERROR] --build-lite output directory must be different from GameDir.");
                return 1;
            }

            Console.WriteLine($"[Lite] Building standalone stripped Raft server...");
            Console.WriteLine($"[Lite] Source: {srcRoot}");
            Console.WriteLine($"[Lite] Target: {dstRoot}");

            Directory.CreateDirectory(dstRoot);

            long totalSourceBytes = 0;
            long copiedBytes = 0;
            long skippedBytes = 0;
            int copiedFiles = 0;
            int skippedFiles = 0;

            foreach (string srcFile in Directory.EnumerateFiles(srcRoot, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(srcRoot, srcFile);
                string relNorm = rel.Replace('\\', '/');
                long size = new FileInfo(srcFile).Length;
                totalSourceBytes += size;

                // Skip .git, existing BepInEx from source (we install fresh from dist), and crash handler
                if (relNorm.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)
                    || relNorm.Equals(".gitignore", StringComparison.OrdinalIgnoreCase)
                    || relNorm.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase)
                    || relNorm.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase)
                    || relNorm.Equals("doorstop_config.ini", StringComparison.OrdinalIgnoreCase)
                    || relNorm.Equals(".doorstop_version", StringComparison.OrdinalIgnoreCase)
                    || relNorm.Equals("UnityCrashHandler64.exe", StringComparison.OrdinalIgnoreCase))
                {
                    skippedBytes += size;
                    skippedFiles++;
                    continue;
                }

                // Strip *.resS (6.4 GB of streamed textures/audio/video)
                if (relNorm.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                {
                    skippedBytes += size;
                    skippedFiles++;
                    continue;
                }

                // Strip StreamingAssets audio banks & wav files (149 MB)
                if (relNorm.StartsWith("Raft_Data/StreamingAssets/", StringComparison.OrdinalIgnoreCase)
                    && (relNorm.EndsWith(".bank", StringComparison.OrdinalIgnoreCase)
                        || relNorm.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)))
                {
                    skippedBytes += size;
                    skippedFiles++;
                    continue;
                }

                string dstFile = Path.Combine(dstRoot, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                File.Copy(srcFile, dstFile, overwrite: true);
                copiedBytes += size;
                copiedFiles++;
            }

            // Ensure empty StreamingAssets directory exists
            Directory.CreateDirectory(Path.Combine(dstRoot, "Raft_Data", "StreamingAssets"));

            // Install BepInEx + RaftDedicated.dll into lite server
            InstallRuntimeFiles(dstRoot);

            // Copy launcher + runtimeconfig + self-contained server.json into lite server
            string baseDir = AppContext.BaseDirectory;
            string launcherDll = Path.Combine(baseDir, "RaftServerLauncher.dll");
            string launcherCfg = Path.Combine(baseDir, "RaftServerLauncher.runtimeconfig.json");
            if (File.Exists(launcherDll)) File.Copy(launcherDll, Path.Combine(dstRoot, "RaftServerLauncher.dll"), true);
            if (File.Exists(launcherCfg)) File.Copy(launcherCfg, Path.Combine(dstRoot, "RaftServerLauncher.runtimeconfig.json"), true);

            var liteCfg = new LauncherConfig
            {
                GameDir = ".",
                WorldName = cfg.WorldName,
                CreateIfMissing = cfg.CreateIfMissing,
                SavePath = "./saves",
                GameMode = cfg.GameMode,
                Password = cfg.Password,
                JoinAuth = cfg.JoinAuth,
                Crossplay = cfg.Crossplay,
                FriendlyFire = cfg.FriendlyFire,
                Transport = cfg.Transport,
                DirectPort = cfg.DirectPort,
                MaxPlayers = cfg.MaxPlayers,
                TargetFps = cfg.TargetFps,
                AutoSaveMinutes = cfg.AutoSaveMinutes,
                PauseWhenEmpty = cfg.PauseWhenEmpty,
                HideHostPlayer = cfg.HideHostPlayer,
                ControlPort = cfg.ControlPort
            };
            File.WriteAllText(Path.Combine(dstRoot, "server.json"), JsonSerializer.Serialize(liteCfg, JsonOpts), new UTF8Encoding(false));
            Directory.CreateDirectory(Path.Combine(dstRoot, "saves"));

            double srcMb = totalSourceBytes / (1024.0 * 1024.0);
            double dstMb = copiedBytes / (1024.0 * 1024.0);
            double savedMb = skippedBytes / (1024.0 * 1024.0);
            double pct = totalSourceBytes > 0 ? (skippedBytes * 100.0 / totalSourceBytes) : 0;

            Console.WriteLine("============================================================");
            Console.WriteLine($"[Lite] Done! Copied {copiedFiles} core files, stripped {skippedFiles} media files.");
            Console.WriteLine($"[Lite] Original: {srcMb:N1} MB  ->  Lite Core: {dstMb:N1} MB  (Saved {savedMb:N1} MB / {pct:N1}%)");
            Console.WriteLine($"[Lite] Run standalone server with:");
            Console.WriteLine($"       cd \"{dstRoot}\" && dotnet RaftServerLauncher.dll --no-install");
            Console.WriteLine("============================================================");
            return 0;
        }

        private static void CopyDirectory(string src, string dst, bool overwrite)
        {
            Directory.CreateDirectory(dst);
            foreach (var file in Directory.GetFiles(src))
            {
                string target = Path.Combine(dst, Path.GetFileName(file));
                if (overwrite || !File.Exists(target))
                    File.Copy(file, target, overwrite);
            }
            foreach (var dir in Directory.GetDirectories(src))
            {
                CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)), overwrite);
            }
        }

        private static LauncherConfig LoadOrCreateConfig(string path)
        {
            if (File.Exists(path))
            {
                try
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    var cfg = JsonSerializer.Deserialize<LauncherConfig>(json, JsonOpts);
                    if (cfg != null) return cfg;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Warn] Failed to parse {path}: {ex.Message}. Using defaults.");
                }
            }

            var def = new LauncherConfig();
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                string[] guesses =
                {
                    @"D:\Program Files (x86)\Steam\steamapps\common\Raft",
                    @"C:\Program Files (x86)\Steam\steamapps\common\Raft"
                };
                foreach (var g in guesses)
                {
                    if (File.Exists(Path.Combine(g, "Raft.exe")))
                    {
                        def.GameDir = g;
                        break;
                    }
                }
            }

            try
            {
                File.WriteAllText(path, JsonSerializer.Serialize(def, JsonOpts), new UTF8Encoding(false));
                Console.WriteLine($"[Config] Created default config at: {path}");
            }
            catch { }

            return def;
        }

        private static Dictionary<string, string> ParseArgs(string[] args)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (!a.StartsWith("-")) continue;
                string key = a.TrimStart('-');
                int eq = key.IndexOf('=');
                if (eq >= 0)
                {
                    dict[key.Substring(0, eq)] = key.Substring(eq + 1);
                }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("-"))
                {
                    dict[key] = args[++i];
                }
                else
                {
                    dict[key] = "true";
                }
            }
            return dict;
        }

        private static void ApplyCliOverrides(LauncherConfig cfg, Dictionary<string, string> cli)
        {
            if (cli.TryGetValue("game-dir", out var v)) cfg.GameDir = v;
            if (cli.TryGetValue("world", out v)) cfg.WorldName = v;
            if (cli.TryGetValue("save-path", out v)) cfg.SavePath = v;
            if (cli.TryGetValue("mode", out v)) cfg.GameMode = v;
            if (cli.TryGetValue("password", out v)) cfg.Password = v;
            if (cli.TryGetValue("auth", out v)) cfg.JoinAuth = v;
            if (cli.TryGetValue("crossplay", out v) && bool.TryParse(v, out var b)) cfg.Crossplay = b;
            if (cli.TryGetValue("friendly-fire", out v) && bool.TryParse(v, out b)) cfg.FriendlyFire = b;
            if (cli.TryGetValue("transport", out v)) cfg.Transport = v.Trim().ToLowerInvariant();
            if (cli.TryGetValue("direct-port", out v) && int.TryParse(v, out var dp)) cfg.DirectPort = dp;
            if (cli.TryGetValue("max-players", out v) && int.TryParse(v, out var mp)) cfg.MaxPlayers = mp;
            if (cli.TryGetValue("pause-empty", out v) && bool.TryParse(v, out b)) cfg.PauseWhenEmpty = b;
            if (cli.TryGetValue("fps", out v) && int.TryParse(v, out var n)) cfg.TargetFps = n;
            if (cli.TryGetValue("port", out v) && int.TryParse(v, out n)) cfg.ControlPort = n;
            if (cli.TryGetValue("admins", out v)) cfg.AdminSteamIds = v;
            if (cli.TryGetValue("wine", out v)) cfg.WineBinary = v;
        }

        private static void PrintHelp()
        {
            Console.WriteLine(@"Raft Headless Cross-Platform Dedicated Server Launcher

Usage:
  dotnet RaftServerLauncher.dll [options]

Options:
  --config <file>        Path to server.json (default: ./server.json)
  --game-dir <dir>       Path to Raft installation directory containing Raft.exe
  --world <name>         Original Raft world name to load or create
  --save-path <dir>      Custom save root directory (empty = default Steam Raft save folder)
  --mode <mode>          GameMode for new world: Normal, Easy, Hardcore, Creative, Peaceful
  --password <pw>        Optional world password
  --auth <mode>          AllowFriends, AllowAll, InviteOnly
  --crossplay <bool>     Enable Crossplay World Code (default: true)
  --transport <mode>     Network transport: playfab (default) or direct (TCP/IP)
  --direct-port <n>      TCP port for Direct transport (default: 27015)
  --max-players <n>      Max players for Direct transport (default: 10)
  --fps <n>              Server simulation FPS (default: 30)
  --pause-empty <bool>   Pause world simulation when 0 remote players connected
  --port <n>             Local TCP control port (default: 27099)
  --wine <binary>        Wine binary on Linux/macOS (default: wine)
  --install-only         Install BepInEx & RaftDedicated.dll and exit
  --no-install           Skip copying BepInEx & plugin before launch
  --list-saves           List all available original Raft world saves
  --import-save <path>   Import an original Raft world folder or .rgd file into SavePath
  --build-lite <dir>     Build a standalone stripped server (~800 MB, removes .resS & audio)
  --console / --attach   Attach interactive console (live logs + commands) to a running server
  --send <cmd>           Send a command to a running server (e.g. --send ""status"", --send ""save"", --send ""stop"")
");
        }
    }
}
