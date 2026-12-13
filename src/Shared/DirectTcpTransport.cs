using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace RaftDirectTransport
{
    public enum DirectHandshakeResult : byte
    {
        Ok = 0,
        BadPassword = 1,
        ServerFull = 2,
        DuplicatePlayerId = 3,
        VersionMismatch = 4,
        ConnectionFailed = 255
    }

    public enum DirectEventType
    {
        ServerPeerConnected,
        ServerPeerDisconnected,
        ClientHandshakeCompleted,
        ClientDisconnected,
        DataReceived,
        CheatSyncReceived,
        CheatCommandReceived,
        CheatReplyReceived
    }

    public struct DirectTransportEvent
    {
        public DirectEventType Type;
        public ulong PeerId;
        public byte[] Payload;
        public DirectHandshakeResult HandshakeResult;
        public GameMode GameMode;
        public bool FriendlyFire;
        public string Message;
    }

    public class DirectTcpTransport : IDisposable
    {
        private const uint ProtocolMagic = 0x31544652u; // "RFT1"
        private const ushort ProtocolVersion = 1;
        private const int MaxPayloadBytes = 16 * 1024 * 1024;

        private const byte FrameClientHello = 0x01;
        private const byte FrameServerHello = 0x02;
        private const byte FrameGameData = 0x03;
        private const byte FrameKeepAlive = 0x04;
        private const byte FrameCheatSync = 0x05;
        private const byte FrameCheatCommand = 0x06;
        private const byte FrameCheatReply = 0x07;

        private sealed class PeerConnection
        {
            public ulong PeerId;
            public string PlayerName;
            public TcpClient Client;
            public NetworkStream Stream;
            public readonly object SendLock = new object();
            public volatile bool Closed;
        }

        private readonly Action<string> _logInfo;
        private readonly Action<string> _logError;
        private readonly ConcurrentQueue<DirectTransportEvent> _events = new ConcurrentQueue<DirectTransportEvent>();

        // Server state
        private TcpListener _listener;
        private Thread _acceptThread;
        private readonly ConcurrentDictionary<ulong, PeerConnection> _peers = new ConcurrentDictionary<ulong, PeerConnection>();
        private ulong _serverHostId;
        private string _serverPassword = "";
        private int _maxPlayers = 10;
        private Func<GameMode> _getGameMode;
        private Func<bool> _getFriendlyFire;

        // Client state
        private PeerConnection _serverConn;
        private Thread _clientThread;

        private volatile bool _running;
        public bool IsServer { get; private set; }
        public bool IsRunning => _running;
        public int ListenPort { get; private set; }

        public DirectTcpTransport(Action<string> logInfo, Action<string> logError)
        {
            _logInfo = logInfo ?? (_ => { });
            _logError = logError ?? (_ => { });
        }

        public bool TryDequeueEvent(out DirectTransportEvent ev) => _events.TryDequeue(out ev);

        public ICollection<ulong> GetConnectedPeerIds() => _peers.Keys;

        public void StartServer(int port, ulong serverHostId, string password, int maxPlayers, Func<GameMode> getGameMode, Func<bool> getFriendlyFire)
        {
            Stop();
            IsServer = true;
            ListenPort = port;
            _serverHostId = serverHostId;
            _serverPassword = password ?? "";
            _maxPlayers = Math.Max(1, maxPlayers);
            _getGameMode = getGameMode ?? (() => GameMode.Normal);
            _getFriendlyFire = getFriendlyFire ?? (() => false);

            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            _running = true;

            _acceptThread = new Thread(ServerAcceptLoop)
            {
                IsBackground = true,
                Name = "RaftDirect_Accept"
            };
            _acceptThread.Start();
            _logInfo($"[DirectTCP] Server listening on 0.0.0.0:{port} (HostID={serverHostId:X}, MaxPlayers={_maxPlayers}, Password={!string.IsNullOrEmpty(_serverPassword)})");
        }

        public void ConnectClient(string host, int port, ulong clientSteamId, string password, string playerName)
        {
            Stop();
            IsServer = false;
            _running = true;

            _clientThread = new Thread(() => ClientConnectionLoop(host, port, clientSteamId, password ?? "", playerName ?? "Player"))
            {
                IsBackground = true,
                Name = "RaftDirect_Client"
            };
            _clientThread.Start();
        }

        public void SendToPeer(ulong peerId, byte[] lz4Payload)
        {
            if (!_running || lz4Payload == null || lz4Payload.Length == 0) return;

            if (IsServer)
            {
                if (_peers.TryGetValue(peerId, out var peer))
                    SendFrameSafe(peer, FrameGameData, lz4Payload);
            }
            else
            {
                var conn = _serverConn;
                if (conn != null && !conn.Closed)
                    SendFrameSafe(conn, FrameGameData, lz4Payload);
            }
        }

        public void BroadcastFromServer(byte[] lz4Payload, ulong? excludePeerId = null)
        {
            if (!_running || !IsServer || lz4Payload == null || lz4Payload.Length == 0) return;

            foreach (var kv in _peers)
            {
                if (excludePeerId.HasValue && kv.Key == excludePeerId.Value) continue;
                SendFrameSafe(kv.Value, FrameGameData, lz4Payload);
            }
        }

        public void SendCheatSyncToPeer(ulong peerId, byte[] payload)
        {
            if (!_running || !IsServer || payload == null || payload.Length == 0) return;
            if (_peers.TryGetValue(peerId, out var peer))
                SendFrameSafe(peer, FrameCheatSync, payload);
        }

        public void BroadcastCheatSync(byte[] payload)
        {
            if (!_running || !IsServer || payload == null || payload.Length == 0) return;
            foreach (var kv in _peers)
                SendFrameSafe(kv.Value, FrameCheatSync, payload);
        }

        public void SendCheatCommandToServer(byte[] payload)
        {
            if (!_running || IsServer || payload == null || payload.Length == 0) return;
            var conn = _serverConn;
            if (conn != null && !conn.Closed)
                SendFrameSafe(conn, FrameCheatCommand, payload);
        }

        public void SendCheatReplyToPeer(ulong peerId, byte[] payload)
        {
            if (!_running || !IsServer || payload == null || payload.Length == 0) return;
            if (_peers.TryGetValue(peerId, out var peer))
                SendFrameSafe(peer, FrameCheatReply, payload);
        }

        public void DisconnectPeer(ulong peerId)
        {
            if (_peers.TryRemove(peerId, out var peer))
            {
                ClosePeer(peer);
            }
        }

        public void Stop()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
            _listener = null;

            foreach (var kv in _peers)
                ClosePeer(kv.Value);
            _peers.Clear();

            if (_serverConn != null)
            {
                ClosePeer(_serverConn);
                _serverConn = null;
            }
        }

        public void Dispose() => Stop();

        private void ServerAcceptLoop()
        {
            while (_running)
            {
                try
                {
                    var tcp = _listener.AcceptTcpClient();
                    tcp.NoDelay = true;
                    tcp.SendTimeout = 15000;
                    var t = new Thread(() => ServerHandleClient(tcp))
                    {
                        IsBackground = true,
                        Name = "RaftDirect_Peer"
                    };
                    t.Start();
                }
                catch (SocketException)
                {
                    if (!_running) break;
                }
                catch (Exception ex)
                {
                    if (_running) _logError($"[DirectTCP] Accept error: {ex.Message}");
                }
            }
        }

        private void ServerHandleClient(TcpClient tcp)
        {
            PeerConnection peer = null;
            try
            {
                var stream = tcp.GetStream();
                tcp.ReceiveTimeout = 10000;

                if (!ReadFrame(stream, out byte frameType, out byte[] payload) || frameType != FrameClientHello)
                {
                    tcp.Close();
                    return;
                }

                // Parse ClientHello
                using var ms = new MemoryStream(payload);
                using var br = new BinaryReader(ms, Encoding.UTF8);
                uint magic = br.ReadUInt32();
                ushort version = br.ReadUInt16();
                ulong clientId = br.ReadUInt64();
                string password = br.ReadString();
                string playerName = br.ReadString();

                DirectHandshakeResult result = DirectHandshakeResult.Ok;
                string errMsg = "";

                if (magic != ProtocolMagic || version != ProtocolVersion)
                {
                    result = DirectHandshakeResult.VersionMismatch;
                    errMsg = "Protocol version mismatch.";
                }
                else if (!string.IsNullOrEmpty(_serverPassword) && password != _serverPassword)
                {
                    result = DirectHandshakeResult.BadPassword;
                    errMsg = "Invalid server password.";
                }
                else if (_peers.Count >= _maxPlayers)
                {
                    result = DirectHandshakeResult.ServerFull;
                    errMsg = "Server is full.";
                }
                else if (clientId == 0 || clientId == _serverHostId || _peers.ContainsKey(clientId))
                {
                    result = DirectHandshakeResult.DuplicatePlayerId;
                    errMsg = "Player SteamID is already connected or invalid.";
                }

                // Send ServerHello
                byte[] helloResp = BuildServerHello(result, _serverHostId, _getGameMode(), _getFriendlyFire(), errMsg);
                WriteFrameRaw(stream, FrameServerHello, helloResp);

                if (result != DirectHandshakeResult.Ok)
                {
                    _logInfo($"[DirectTCP] Rejected client '{playerName}' ({clientId}): {result} ({errMsg})");
                    tcp.Close();
                    return;
                }

                tcp.ReceiveTimeout = 0;
                peer = new PeerConnection
                {
                    PeerId = clientId,
                    PlayerName = playerName,
                    Client = tcp,
                    Stream = stream
                };

                if (!_peers.TryAdd(clientId, peer))
                {
                    tcp.Close();
                    return;
                }

                _logInfo($"[DirectTCP] Client connected: '{playerName}' (SteamID={clientId}) from {tcp.Client.RemoteEndPoint}");
                _events.Enqueue(new DirectTransportEvent
                {
                    Type = DirectEventType.ServerPeerConnected,
                    PeerId = clientId,
                    Message = playerName
                });

                // Read loop
                while (_running && !peer.Closed)
                {
                    if (!ReadFrame(stream, out byte ft, out byte[] data))
                        break;

                    if (ft == FrameGameData)
                    {
                        _events.Enqueue(new DirectTransportEvent
                        {
                            Type = DirectEventType.DataReceived,
                            PeerId = clientId,
                            Payload = data
                        });
                    }
                    else if (ft == FrameCheatCommand)
                    {
                        _events.Enqueue(new DirectTransportEvent
                        {
                            Type = DirectEventType.CheatCommandReceived,
                            PeerId = clientId,
                            Payload = data
                        });
                    }
                    else if (ft == FrameKeepAlive)
                    {
                        SendFrameSafe(peer, FrameKeepAlive, Array.Empty<byte>());
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running && peer != null && !peer.Closed)
                    _logInfo($"[DirectTCP] Peer {peer.PeerId} connection ended: {ex.Message}");
            }
            finally
            {
                if (peer != null)
                {
                    _peers.TryRemove(peer.PeerId, out _);
                    ClosePeer(peer);
                    _events.Enqueue(new DirectTransportEvent
                    {
                        Type = DirectEventType.ServerPeerDisconnected,
                        PeerId = peer.PeerId
                    });
                }
                else
                {
                    try { tcp.Close(); } catch { }
                }
            }
        }

        private void ClientConnectionLoop(string host, int port, ulong clientSteamId, string password, string playerName)
        {
            PeerConnection conn = null;
            bool handshakeSucceeded = false;

            try
            {
                _logInfo($"[DirectTCP] Connecting to {host}:{port} as '{playerName}' (SteamID={clientSteamId})...");
                var tcp = new TcpClient();
                tcp.NoDelay = true;
                var ar = tcp.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(10)))
                {
                    tcp.Close();
                    throw new TimeoutException("Connection timed out after 10 seconds.");
                }
                tcp.EndConnect(ar);

                var stream = tcp.GetStream();
                tcp.ReceiveTimeout = 10000;

                // Send ClientHello
                byte[] hello = BuildClientHello(clientSteamId, password, playerName);
                WriteFrameRaw(stream, FrameClientHello, hello);

                // Read ServerHello
                if (!ReadFrame(stream, out byte ft, out byte[] resp) || ft != FrameServerHello)
                    throw new IOException("Invalid handshake response from server.");

                using var ms = new MemoryStream(resp);
                using var br = new BinaryReader(ms, Encoding.UTF8);
                var result = (DirectHandshakeResult)br.ReadByte();
                ulong hostId = br.ReadUInt64();
                GameMode gameMode = (GameMode)br.ReadInt32();
                bool friendlyFire = br.ReadBoolean();
                string errMsg = br.ReadString();

                if (result != DirectHandshakeResult.Ok)
                {
                    tcp.Close();
                    _events.Enqueue(new DirectTransportEvent
                    {
                        Type = DirectEventType.ClientHandshakeCompleted,
                        HandshakeResult = result,
                        Message = errMsg
                    });
                    return;
                }

                tcp.ReceiveTimeout = 0;
                conn = new PeerConnection
                {
                    PeerId = hostId,
                    PlayerName = "Server",
                    Client = tcp,
                    Stream = stream
                };
                _serverConn = conn;
                handshakeSucceeded = true;

                _logInfo($"[DirectTCP] Handshake OK! ServerHostID={hostId:X}, Mode={gameMode}, FriendlyFire={friendlyFire}");
                _events.Enqueue(new DirectTransportEvent
                {
                    Type = DirectEventType.ClientHandshakeCompleted,
                    PeerId = hostId,
                    HandshakeResult = DirectHandshakeResult.Ok,
                    GameMode = gameMode,
                    FriendlyFire = friendlyFire
                });

                // Read loop
                while (_running && !conn.Closed)
                {
                    if (!ReadFrame(stream, out byte frameType, out byte[] data))
                        break;

                    if (frameType == FrameGameData)
                    {
                        _events.Enqueue(new DirectTransportEvent
                        {
                            Type = DirectEventType.DataReceived,
                            PeerId = hostId,
                            Payload = data
                        });
                    }
                    else if (frameType == FrameCheatSync)
                    {
                        _events.Enqueue(new DirectTransportEvent
                        {
                            Type = DirectEventType.CheatSyncReceived,
                            PeerId = hostId,
                            Payload = data
                        });
                    }
                    else if (frameType == FrameCheatReply)
                    {
                        _events.Enqueue(new DirectTransportEvent
                        {
                            Type = DirectEventType.CheatReplyReceived,
                            PeerId = hostId,
                            Payload = data
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                if (!handshakeSucceeded)
                {
                    _logError($"[DirectTCP] Failed to connect: {ex.Message}");
                    _events.Enqueue(new DirectTransportEvent
                    {
                        Type = DirectEventType.ClientHandshakeCompleted,
                        HandshakeResult = DirectHandshakeResult.ConnectionFailed,
                        Message = ex.Message
                    });
                }
                else if (_running)
                {
                    _logInfo($"[DirectTCP] Disconnected from server: {ex.Message}");
                }
            }
            finally
            {
                if (conn != null) ClosePeer(conn);
                _serverConn = null;
                if (handshakeSucceeded)
                {
                    _events.Enqueue(new DirectTransportEvent
                    {
                        Type = DirectEventType.ClientDisconnected,
                        PeerId = conn?.PeerId ?? 0
                    });
                }
            }
        }

        private static byte[] BuildClientHello(ulong steamId, string password, string playerName)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write(ProtocolMagic);
            bw.Write(ProtocolVersion);
            bw.Write(steamId);
            bw.Write(password ?? "");
            bw.Write(playerName ?? "Player");
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildServerHello(DirectHandshakeResult result, ulong hostId, GameMode mode, bool friendlyFire, string message)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write((byte)result);
            bw.Write(hostId);
            bw.Write((int)mode);
            bw.Write(friendlyFire);
            bw.Write(message ?? "");
            bw.Flush();
            return ms.ToArray();
        }

        private void SendFrameSafe(PeerConnection peer, byte frameType, byte[] payload)
        {
            if (peer == null || peer.Closed) return;
            try
            {
                lock (peer.SendLock)
                {
                    if (peer.Closed) return;
                    WriteFrameRaw(peer.Stream, frameType, payload);
                }
            }
            catch
            {
                ClosePeer(peer);
            }
        }

        private static void WriteFrameRaw(NetworkStream stream, byte frameType, byte[] payload)
        {
            int len = payload?.Length ?? 0;
            byte[] header = new byte[5];
            header[0] = frameType;
            header[1] = (byte)(len & 0xFF);
            header[2] = (byte)((len >> 8) & 0xFF);
            header[3] = (byte)((len >> 16) & 0xFF);
            header[4] = (byte)((len >> 24) & 0xFF);
            stream.Write(header, 0, 5);
            if (len > 0)
                stream.Write(payload, 0, len);
            stream.Flush();
        }

        private static bool ReadFrame(NetworkStream stream, out byte frameType, out byte[] payload)
        {
            frameType = 0;
            payload = null;

            byte[] header = new byte[5];
            if (!ReadExact(stream, header, 5)) return false;

            frameType = header[0];
            int len = header[1] | (header[2] << 8) | (header[3] << 16) | (header[4] << 24);
            if (len < 0 || len > MaxPayloadBytes)
                throw new IOException($"Invalid frame length: {len}");

            if (len == 0)
            {
                payload = Array.Empty<byte>();
                return true;
            }

            payload = new byte[len];
            return ReadExact(stream, payload, len);
        }

        private static bool ReadExact(NetworkStream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0) return false;
                offset += read;
            }
            return true;
        }

        private static void ClosePeer(PeerConnection peer)
        {
            if (peer == null || peer.Closed) return;
            peer.Closed = true;
            try { peer.Stream?.Close(); } catch { }
            try { peer.Client?.Close(); } catch { }
        }
    }
}
