using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using RaftDirectTransport;

namespace RaftDedicated
{
    public class CommandRequest
    {
        public string Line;
        public Action<string> Reply;
    }

    public class CommandServer : IDisposable
    {
        private const int MaxConcurrentClients = 8;
        private const int MaxLineLength = 4096;
        private const int AuthTimeoutMs = 5000;
        private const int CommandTimeoutMs = 30000;

        private readonly int _port;
        private readonly string _tokenFilePath;
        private readonly string _authToken;
        private readonly ConcurrentQueue<CommandRequest> _queue = new ConcurrentQueue<CommandRequest>();
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;
        private int _activeClients;

        public CommandServer(int port, string tokenFilePath = null, string fixedToken = null)
        {
            _port = port;
            _tokenFilePath = tokenFilePath;
            _authToken = !string.IsNullOrWhiteSpace(fixedToken) ? fixedToken.Trim() : GenerateToken();
        }

        public void Start()
        {
            if (_port <= 0) return;
            try
            {
                WriteTokenFile();

                _listener = new TcpListener(IPAddress.Loopback, _port);
                _listener.Start();
                _running = true;
                _acceptThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "RaftDedicated_CmdAccept"
                };
                _acceptThread.Start();
                Plugin.Log.LogInfo($"[Control] Local TCP control server listening on 127.0.0.1:{_port} (Token Auth ENABLED)");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[Control] Failed to bind 127.0.0.1:{_port}: {ex.Message}");
            }
        }

        private void WriteTokenFile()
        {
            if (string.IsNullOrWhiteSpace(_tokenFilePath)) return;
            try
            {
                string dir = Path.GetDirectoryName(_tokenFilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(_tokenFilePath, _authToken + "\n", new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[Control] Failed to write RCON token file '{_tokenFilePath}': {ex.Message}");
            }
        }

        private static string GenerateToken()
        {
            byte[] bytes = new byte[32];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(bytes);
            var sb = new StringBuilder(64);
            foreach (byte b in bytes)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public bool TryDequeue(out CommandRequest req)
        {
            return _queue.TryDequeue(out req);
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    var client = _listener.AcceptTcpClient();
                    if (Interlocked.Increment(ref _activeClients) > MaxConcurrentClients)
                    {
                        Interlocked.Decrement(ref _activeClients);
                        try { client.Close(); } catch { }
                        continue;
                    }

                    var t = new Thread(() => HandleClient(client))
                    {
                        IsBackground = true,
                        Name = "RaftDedicated_CmdClient"
                    };
                    t.Start();
                }
                catch (SocketException)
                {
                    if (!_running) break;
                }
                catch (Exception ex)
                {
                    if (_running) Plugin.Log.LogWarning($"[Control] Accept error: {ex.Message}");
                }
            }
        }

        private void HandleClient(TcpClient client)
        {
            try
            {
                using (client)
                using (var stream = client.GetStream())
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                {
                    // Step 1: Mandatory first-line AUTH <token> (blocks unauthorized local users & browser CSRF/SSRF)
                    client.ReceiveTimeout = AuthTimeoutMs;
                    string authLine = ReadBoundedLine(stream, MaxLineLength);
                    if (authLine == null) return;

                    string trimmedAuth = authLine.Trim();
                    if (!trimmedAuth.StartsWith("AUTH ", StringComparison.Ordinal))
                    {
                        writer.WriteLine("ERROR: Unauthorized (AUTH required).");
                        writer.WriteLine("---END---");
                        return;
                    }

                    string providedToken = trimmedAuth.Substring(5).Trim();
                    byte[] providedBytes = Encoding.UTF8.GetBytes(providedToken);
                    byte[] expectedBytes = Encoding.UTF8.GetBytes(_authToken);
                    if (!DirectTcpTransport.FixedTimeEquals(providedBytes, expectedBytes))
                    {
                        writer.WriteLine("ERROR: Unauthorized (invalid token).");
                        writer.WriteLine("---END---");
                        return;
                    }

                    writer.WriteLine("AUTH_OK");

                    // Step 2: Process authenticated commands
                    client.ReceiveTimeout = CommandTimeoutMs;
                    string line;
                    while (_running && (line = ReadBoundedLine(stream, MaxLineLength)) != null)
                    {
                        string trimmed = line.Trim();
                        if (string.IsNullOrEmpty(trimmed)) continue;

                        using (var mre = new ManualResetEventSlim(false))
                        {
                            string response = "";
                            _queue.Enqueue(new CommandRequest
                            {
                                Line = trimmed,
                                Reply = r =>
                                {
                                    response = r ?? "";
                                    mre.Set();
                                }
                            });

                            if (mre.Wait(TimeSpan.FromSeconds(15)))
                            {
                                writer.WriteLine(response);
                                writer.WriteLine("---END---");
                            }
                            else
                            {
                                writer.WriteLine("ERROR: Command timed out.");
                                writer.WriteLine("---END---");
                            }
                        }
                    }
                }
            }
            catch
            {
                // Client disconnected, timed out, or exceeded line limit
            }
            finally
            {
                Interlocked.Decrement(ref _activeClients);
            }
        }

        private static string ReadBoundedLine(NetworkStream stream, int maxBytes)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                int b = stream.ReadByte();
                if (b < 0)
                    return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray());
                if (b == '\n')
                    return Encoding.UTF8.GetString(ms.ToArray());
                if (b == '\r')
                    continue;
                if (ms.Length >= maxBytes)
                    throw new IOException("Control command line too long.");
                ms.WriteByte((byte)b);
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
            try
            {
                if (!string.IsNullOrWhiteSpace(_tokenFilePath) && File.Exists(_tokenFilePath))
                    File.Delete(_tokenFilePath);
            }
            catch { }
        }
    }
}
