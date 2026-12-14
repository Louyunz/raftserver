using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RaftServerLauncher
{
    /// <summary>
    /// Thread-safe interactive terminal that keeps a persistent input prompt at the bottom
    /// while streaming real-time server logs and command results cleanly above it.
    /// Falls back gracefully to line-based I/O when stdin/stdout is redirected.
    /// </summary>
    internal sealed class InteractiveConsole
    {
        private readonly object _lock = new();
        private readonly StringBuilder _buffer = new();
        private readonly List<string> _history = new();
        private readonly string _prompt;
        private readonly bool _interactive;
        private readonly bool _useColor;

        private int _cursor;
        private int _historyIndex = -1;
        private string _savedCurrentInput = "";
        private bool _promptVisible;
        private int _lastTotalCols;

        private static readonly string[] KnownCommands =
        {
            "help", "status", "code", "list", "save", "say ", "kick ",
            "ban ", "unban ", "banlist", "pause", "resume", "fps ", "stop", "clear",
            "wave ", "time ", "weather ", "god ", "heal", "timescale ", "cheat", "admin "
        };

        public InteractiveConsole(string prompt = "raft> ")
        {
            _prompt = prompt;
            _interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected;
            _useColor = !Console.IsOutputRedirected;
        }

        public bool IsInteractive => _interactive;

        public void ShowPrompt()
        {
            if (!_interactive) return;
            lock (_lock)
            {
                if (!_promptVisible)
                    RenderPromptUnsafe();
            }
        }

        public void HidePrompt()
        {
            if (!_interactive) return;
            lock (_lock)
            {
                ClearPromptUnsafe();
            }
        }

        public void ClearScreen()
        {
            lock (_lock)
            {
                if (_interactive)
                {
                    try { Console.Clear(); } catch { }
                    _promptVisible = false;
                    RenderPromptUnsafe();
                }
            }
        }

        public void WriteSystemLine(string message, ConsoleColor color = ConsoleColor.Cyan)
        {
            WriteLineWithColor(message, color);
        }

        public void WriteLogLine(string line)
        {
            if (line == null) return;
            string safe = SanitizeTerminalText(line);
            ConsoleColor? color = ClassifyLogColor(safe);
            WriteLineWithColor(safe, color);
        }

        private static string SanitizeTerminalText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\x1b') continue; // strip ESC to prevent ANSI terminal escape injection
                if (c < 0x20 && c != '\t') continue;
                if (c == 0x7F) continue;
                sb.Append(c);
            }
            return sb.ToString();
        }

        public void WriteCommandEcho(string command)
        {
            WriteLineWithColor($"> {command}", ConsoleColor.Cyan);
        }

        public void WriteCommandResult(string command, string result)
        {
            if (string.IsNullOrEmpty(result))
                result = "(empty response)";

            bool isError = result.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase);
            ConsoleColor color = isError ? ConsoleColor.Red : ConsoleColor.Green;

            string[] lines = result.Replace("\r\n", "\n").Split('\n');
            lock (_lock)
            {
                ClearPromptUnsafe();
                if (_useColor)
                {
                    var prev = Console.ForegroundColor;
                    Console.ForegroundColor = color;
                    foreach (var l in lines)
                        Console.WriteLine($"[Result] {l}");
                    Console.ForegroundColor = prev;
                }
                else
                {
                    foreach (var l in lines)
                        Console.WriteLine($"[Result] {l}");
                }
                Console.Out.Flush();
                RenderPromptUnsafe();
            }
        }

        public async Task RunInputLoopAsync(Func<string, Task<bool>> onCommandAsync, CancellationToken ct)
        {
            if (!_interactive)
            {
                await RunRedirectedInputLoopAsync(onCommandAsync, ct);
                return;
            }

            ShowPrompt();

            while (!ct.IsCancellationRequested)
            {
                if (!Console.KeyAvailable)
                {
                    try { await Task.Delay(25, ct); } catch (OperationCanceledException) { break; }
                    continue;
                }

                ConsoleKeyInfo key;
                try
                {
                    key = Console.ReadKey(intercept: true);
                }
                catch (InvalidOperationException)
                {
                    break;
                }

                string submitted = null;

                lock (_lock)
                {
                    switch (key.Key)
                    {
                        case ConsoleKey.Enter:
                            submitted = _buffer.ToString().Trim();
                            ClearPromptUnsafe();
                            _buffer.Clear();
                            _cursor = 0;
                            _historyIndex = -1;
                            _savedCurrentInput = "";
                            if (!string.IsNullOrEmpty(submitted))
                            {
                                if (_history.Count == 0 || _history[_history.Count - 1] != submitted)
                                    _history.Add(submitted);
                                if (_history.Count > 200)
                                    _history.RemoveAt(0);

                                if (_useColor)
                                {
                                    var prev = Console.ForegroundColor;
                                    Console.ForegroundColor = ConsoleColor.Cyan;
                                    Console.WriteLine($"> {submitted}");
                                    Console.ForegroundColor = prev;
                                }
                                else
                                {
                                    Console.WriteLine($"> {submitted}");
                                }
                            }
                            RenderPromptUnsafe();
                            break;

                        case ConsoleKey.Backspace:
                            if (_cursor > 0)
                            {
                                ClearPromptUnsafe();
                                _buffer.Remove(_cursor - 1, 1);
                                _cursor--;
                                RenderPromptUnsafe();
                            }
                            break;

                        case ConsoleKey.Delete:
                            if (_cursor < _buffer.Length)
                            {
                                ClearPromptUnsafe();
                                _buffer.Remove(_cursor, 1);
                                RenderPromptUnsafe();
                            }
                            break;

                        case ConsoleKey.LeftArrow:
                            if (_cursor > 0)
                            {
                                ClearPromptUnsafe();
                                _cursor--;
                                RenderPromptUnsafe();
                            }
                            break;

                        case ConsoleKey.RightArrow:
                            if (_cursor < _buffer.Length)
                            {
                                ClearPromptUnsafe();
                                _cursor++;
                                RenderPromptUnsafe();
                            }
                            break;

                        case ConsoleKey.Home:
                            if (_cursor != 0)
                            {
                                ClearPromptUnsafe();
                                _cursor = 0;
                                RenderPromptUnsafe();
                            }
                            break;

                        case ConsoleKey.End:
                            if (_cursor != _buffer.Length)
                            {
                                ClearPromptUnsafe();
                                _cursor = _buffer.Length;
                                RenderPromptUnsafe();
                            }
                            break;

                        case ConsoleKey.UpArrow:
                            if (_history.Count > 0)
                            {
                                ClearPromptUnsafe();
                                if (_historyIndex == -1)
                                {
                                    _savedCurrentInput = _buffer.ToString();
                                    _historyIndex = _history.Count - 1;
                                }
                                else if (_historyIndex > 0)
                                {
                                    _historyIndex--;
                                }
                                ReplaceBufferUnsafe(_history[_historyIndex]);
                                RenderPromptUnsafe();
                            }
                            break;

                        case ConsoleKey.DownArrow:
                            if (_historyIndex != -1)
                            {
                                ClearPromptUnsafe();
                                if (_historyIndex < _history.Count - 1)
                                {
                                    _historyIndex++;
                                    ReplaceBufferUnsafe(_history[_historyIndex]);
                                }
                                else
                                {
                                    _historyIndex = -1;
                                    ReplaceBufferUnsafe(_savedCurrentInput);
                                }
                                RenderPromptUnsafe();
                            }
                            break;

                        case ConsoleKey.Escape:
                            if (_buffer.Length > 0)
                            {
                                ClearPromptUnsafe();
                                _buffer.Clear();
                                _cursor = 0;
                                _historyIndex = -1;
                                RenderPromptUnsafe();
                            }
                            break;

                        case ConsoleKey.Tab:
                            HandleTabCompleteUnsafe();
                            break;

                        default:
                            if (key.KeyChar >= 32)
                            {
                                ClearPromptUnsafe();
                                _buffer.Insert(_cursor, key.KeyChar);
                                _cursor++;
                                _historyIndex = -1;
                                RenderPromptUnsafe();
                            }
                            break;
                    }
                }

                if (!string.IsNullOrEmpty(submitted))
                {
                    bool keepRunning = await onCommandAsync(submitted);
                    if (!keepRunning)
                        break;
                }
            }

            HidePrompt();
        }

        private async Task RunRedirectedInputLoopAsync(Func<string, Task<bool>> onCommandAsync, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                string line;
                try
                {
                    line = await Console.In.ReadLineAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }

                if (line == null) break;
                string trimmed = line.Trim().TrimStart('\uFEFF').Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                WriteCommandEcho(trimmed);
                bool keepRunning = await onCommandAsync(trimmed);
                if (!keepRunning) break;
            }
        }

        private void HandleTabCompleteUnsafe()
        {
            string current = _buffer.ToString();
            if (string.IsNullOrWhiteSpace(current) || current.Contains(' ')) return;

            var matches = new List<string>();
            foreach (var cmd in KnownCommands)
            {
                if (cmd.StartsWith(current, StringComparison.OrdinalIgnoreCase))
                    matches.Add(cmd);
            }

            if (matches.Count == 1)
            {
                ClearPromptUnsafe();
                ReplaceBufferUnsafe(matches[0]);
                RenderPromptUnsafe();
            }
            else if (matches.Count > 1)
            {
                ClearPromptUnsafe();
                Console.WriteLine($"[Tab] {string.Join("  ", matches)}");
                RenderPromptUnsafe();
            }
        }

        private void ReplaceBufferUnsafe(string text)
        {
            _buffer.Clear();
            _buffer.Append(text);
            _cursor = _buffer.Length;
        }

        private void WriteLineWithColor(string text, ConsoleColor? color)
        {
            lock (_lock)
            {
                ClearPromptUnsafe();
                if (_useColor && color.HasValue)
                {
                    var prev = Console.ForegroundColor;
                    Console.ForegroundColor = color.Value;
                    Console.WriteLine(text);
                    Console.ForegroundColor = prev;
                }
                else
                {
                    Console.WriteLine(text);
                }
                Console.Out.Flush();
                RenderPromptUnsafe();
            }
        }

        private void ClearPromptUnsafe()
        {
            if (!_interactive || !_promptVisible) return;

            try
            {
                int width = Math.Max(1, Console.WindowWidth);
                string bufStr = _buffer.ToString();
                int totalCols = GetDisplayWidth(_prompt) + GetDisplayWidth(bufStr);
                int cursorCols = GetDisplayWidth(_prompt) + GetDisplayWidth(bufStr.Substring(0, Math.Min(_cursor, bufStr.Length)));
                int cursorRowOffset = cursorCols / width;
                int totalRows = Math.Max(1, (totalCols / width) + 1);

                int startTop = Math.Max(0, Console.CursorTop - cursorRowOffset);
                int blankLen = Math.Max(1, width - 1);
                string blank = new string(' ', blankLen);

                for (int r = 0; r < totalRows; r++)
                {
                    int row = startTop + r;
                    if (row < Console.BufferHeight)
                    {
                        Console.SetCursorPosition(0, row);
                        Console.Write(blank);
                    }
                }
                Console.SetCursorPosition(0, startTop);
            }
            catch
            {
                int len = Math.Min(120, Math.Max(1, _lastTotalCols + 2));
                Console.Write("\r" + new string(' ', len) + "\r");
            }

            _promptVisible = false;
        }

        private void RenderPromptUnsafe()
        {
            if (!_interactive) return;

            string bufStr = _buffer.ToString();
            int width = 80;
            try { width = Math.Max(1, Console.WindowWidth); } catch { }

            if (_useColor)
            {
                var prev = Console.ForegroundColor;
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.Write(_prompt);
                Console.ForegroundColor = prev;
            }
            else
            {
                Console.Write(_prompt);
            }

            Console.Write(bufStr);
            Console.Out.Flush();

            _lastTotalCols = GetDisplayWidth(_prompt) + GetDisplayWidth(bufStr);
            _promptVisible = true;

            if (_cursor < _buffer.Length)
            {
                try
                {
                    int cursorCols = GetDisplayWidth(_prompt) + GetDisplayWidth(bufStr.Substring(0, _cursor));
                    int endRowOffset = _lastTotalCols / width;
                    int curRowOffset = cursorCols / width;
                    int targetTop = Math.Max(0, Console.CursorTop - (endRowOffset - curRowOffset));
                    int targetLeft = cursorCols % width;
                    Console.SetCursorPosition(targetLeft, targetTop);
                }
                catch { }
            }
        }

        private static ConsoleColor? ClassifyLogColor(string line)
        {
            if (line.Contains("[PERF] [CRITICAL]", StringComparison.Ordinal)
                || line.Contains("[Error", StringComparison.OrdinalIgnoreCase)
                || line.Contains("[Fatal", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Exception", StringComparison.OrdinalIgnoreCase))
                return ConsoleColor.Red;

            if (line.Contains("[PERF] [HIGH]", StringComparison.Ordinal)
                || line.Contains("[Warning", StringComparison.OrdinalIgnoreCase))
                return ConsoleColor.Yellow;

            if (line.Contains("[PERF] [RECOVERED]", StringComparison.Ordinal)
                || line.Contains("[READY]", StringComparison.Ordinal)
                || line.Contains("[CROSSPLAY]", StringComparison.Ordinal))
                return ConsoleColor.Green;

            if (line.Contains("[Launcher]", StringComparison.Ordinal))
                return ConsoleColor.Cyan;

            return null;
        }

        private static int GetDisplayWidth(string text)
        {
            int w = 0;
            foreach (char c in text)
                w += IsWideChar(c) ? 2 : 1;
            return w;
        }

        private static bool IsWideChar(char c)
        {
            return (c >= 0x1100 && c <= 0x115F)
                || (c >= 0x2E80 && c <= 0x9FFF)
                || (c >= 0xAC00 && c <= 0xD7AF)
                || (c >= 0xF900 && c <= 0xFAFF)
                || (c >= 0xFE10 && c <= 0xFE6F)
                || (c >= 0xFF00 && c <= 0xFF60)
                || (c >= 0xFFE0 && c <= 0xFFE6);
        }
    }
}
