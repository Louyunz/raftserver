using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace RaftDedicated
{
    public class CommandRequest
    {
        public string Line;
        public Action<string> Reply;
    }

    public class CommandServer : IDisposable
    {
        private readonly int _port;
        private readonly ConcurrentQueue<CommandRequest> _queue = new ConcurrentQueue<CommandRequest>();
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;

        public CommandServer(int port)
        {
            _port = port;
        }

        public void Start()
        {
            if (_port <= 0) return;
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, _port);
                _listener.Start();
                _running = true;
                _acceptThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "RaftDedicated_CmdAccept"
                };
                _acceptThread.Start();
                Plugin.Log.LogInfo($"[Control] Local TCP control server listening on 127.0.0.1:{_port}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[Control] Failed to bind 127.0.0.1:{_port}: {ex.Message}");
            }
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
            using (client)
            {
                try
                {
                    using (var stream = client.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                    {
                        string line;
                        while (_running && (line = reader.ReadLine()) != null)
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
                    // Client disconnected
                }
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
        }
    }
}
