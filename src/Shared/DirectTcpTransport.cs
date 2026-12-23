using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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
        AuthFailed = 5,
        Banned = 6,
        RateLimited = 7,
        ConnectionFailed = 255
    }

    public enum DirectEventType
    {
        ServerPeerConnected,
        ServerPeerDisconnected,
        RemotePeerDisconnected,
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

    public struct AuthVerificationResult
    {
        public bool Ok;
        public string ErrorMessage;

        public static AuthVerificationResult Success() => new AuthVerificationResult { Ok = true, ErrorMessage = "" };
        public static AuthVerificationResult Fail(string msg) => new AuthVerificationResult { Ok = false, ErrorMessage = msg ?? "Authentication failed." };
    }

    public class DirectTcpTransport : IDisposable
    {
        private const uint ProtocolMagic = 0x31544652u; // "RFT1"
        private const ushort ProtocolVersion = 2;       // v2: Challenge-Response HMAC + Steam Auth Ticket
        private const int MaxPayloadBytes = 10 * 1024 * 1024;
        private const int MaxHandshakeBytes = 8 * 1024;
        private const int MaxAuthTicketBytes = 4096;
        private const int MaxPlayerNameLength = 64;
        private const int NonceBytes = 32;
        private const int MaxQueuedEvents = 4096;
        private const int MaxConnectionsPerIp = 5;
        private const int HandshakeTimeoutMs = 10000;
        private const int IdleReadTimeoutMs = 60000;
        private const int MaxAuthFailuresPerWindow = 5;
        private static readonly TimeSpan AuthFailureWindow = TimeSpan.FromMinutes(1);

        private const byte FrameClientHello = 0x01;
        private const byte FrameServerHello = 0x02;
        private const byte FrameGameData = 0x03;
        private const byte FrameKeepAlive = 0x04;
        private const byte FrameCheatSync = 0x05;
        private const byte FrameCheatCommand = 0x06;
        private const byte FrameCheatReply = 0x07;
        private const byte FrameServerChallenge = 0x08;
        private const byte FramePeerDisconnected = 0x09;

        private sealed class PeerConnection
        {
            public ulong PeerId;
            public string PlayerName;
            public IPAddress RemoteIp;
            public TcpClient Client;
            public NetworkStream Stream;
            public readonly object SendLock = new object();
            public volatile bool Closed;
        }

        private sealed class AuthFailureTracker
        {
            public int Count;
            public DateTime WindowStartUtc;
        }

        private readonly Action<string> _logInfo;
        private readonly Action<string> _logError;
        private readonly ConcurrentQueue<DirectTransportEvent> _events = new ConcurrentQueue<DirectTransportEvent>();
        private int _queuedEventCount;

        // Server state
        private TcpListener _listener;
        private Thread _acceptThread;
        private readonly ConcurrentDictionary<ulong, PeerConnection> _peers = new ConcurrentDictionary<ulong, PeerConnection>();
        private readonly ConcurrentDictionary<IPAddress, int> _connectionsByIp = new ConcurrentDictionary<IPAddress, int>();
        private readonly ConcurrentDictionary<IPAddress, AuthFailureTracker> _authFailuresByIp = new ConcurrentDictionary<IPAddress, AuthFailureTracker>();
        private readonly ConcurrentDictionary<ulong, byte> _bannedSteamIds = new ConcurrentDictionary<ulong, byte>();
        private readonly ConcurrentDictionary<IPAddress, byte> _bannedIps = new ConcurrentDictionary<IPAddress, byte>();
        private int _activeConnections;
        private int _maxConcurrentConnections = 32;

        private ulong _serverHostId;
        private string _serverPassword = "";
        private int _maxPlayers = 10;
        private Func<GameMode> _getGameMode;
        private Func<bool> _getFriendlyFire;
        private Func<ulong, byte[], AuthVerificationResult> _verifyClientAuth;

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

        public bool TryDequeueEvent(out DirectTransportEvent ev)
        {
            if (_events.TryDequeue(out ev))
            {
                Interlocked.Decrement(ref _queuedEventCount);
                return true;
            }
            return false;
        }

        private bool TryEnqueueEvent(DirectTransportEvent ev, bool isCritical = false)
        {
            int count = Interlocked.Increment(ref _queuedEventCount);
            if (!isCritical && count > MaxQueuedEvents)
            {
                Interlocked.Decrement(ref _queuedEventCount);
                return false;
            }
            _events.Enqueue(ev);
            return true;
        }

        public ICollection<ulong> GetConnectedPeerIds() => _peers.Keys;

        public IPAddress GetPeerIp(ulong peerId)
        {
            return _peers.TryGetValue(peerId, out var peer) ? peer.RemoteIp : null;
        }

        public void BanSteamId(ulong steamId)
        {
            if (steamId != 0) _bannedSteamIds[steamId] = 1;
        }

        public bool UnbanSteamId(ulong steamId) => _bannedSteamIds.TryRemove(steamId, out _);

        public void BanIp(IPAddress ip)
        {
            if (ip != null) _bannedIps[NormalizeIp(ip)] = 1;
        }

        public bool UnbanIp(IPAddress ip) => ip != null && _bannedIps.TryRemove(NormalizeIp(ip), out _);

        public ICollection<ulong> GetBannedSteamIds() => _bannedSteamIds.Keys;

        public ICollection<IPAddress> GetBannedIps() => _bannedIps.Keys;

        public void StartServer(
            int port,
            ulong serverHostId,
            string password,
            int maxPlayers,
            Func<GameMode> getGameMode,
            Func<bool> getFriendlyFire,
            Func<ulong, byte[], AuthVerificationResult> verifyClientAuth = null)
        {
            Stop();
            IsServer = true;
            ListenPort = port;
            _serverHostId = serverHostId;
            _serverPassword = password ?? "";
            _maxPlayers = Math.Max(1, maxPlayers);
            _maxConcurrentConnections = Math.Max(32, _maxPlayers * 3);
            _getGameMode = getGameMode ?? (() => GameMode.Normal);
            _getFriendlyFire = getFriendlyFire ?? (() => false);
            _verifyClientAuth = verifyClientAuth;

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
            _logInfo($"[DirectTCP] Server listening on 0.0.0.0:{port} (Protocol=v{ProtocolVersion}, HostID={serverHostId:X}, MaxPlayers={_maxPlayers}, Password={!string.IsNullOrEmpty(_serverPassword)})");
        }

        public void ConnectClient(string host, int port, ulong clientSteamId, string password, string playerName, byte[] steamAuthTicket = null)
        {
            Stop();
            IsServer = false;
            _running = true;

            string safeName = SanitizePlayerName(playerName);
            _clientThread = new Thread(() => ClientConnectionLoop(host, port, clientSteamId, password ?? "", safeName, steamAuthTicket ?? Array.Empty<byte>()))
            {
                IsBackground = true,
                Name = "RaftDirect_Client"
            };
            _clientThread.Start();
        }

        public void SendToPeer(ulong peerId, byte[] lz4Payload)
        {
            if (!_running || lz4Payload == null || lz4Payload.Length == 0 || lz4Payload.Length > MaxPayloadBytes) return;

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
            if (!_running || !IsServer || lz4Payload == null || lz4Payload.Length == 0 || lz4Payload.Length > MaxPayloadBytes) return;

            foreach (var kv in _peers)
            {
                if (excludePeerId.HasValue && kv.Key == excludePeerId.Value) continue;
                SendFrameSafe(kv.Value, FrameGameData, lz4Payload);
            }
        }

        public void SendCheatSyncToPeer(ulong peerId, byte[] payload)
        {
            if (!_running || !IsServer || payload == null || payload.Length == 0 || payload.Length > MaxPayloadBytes) return;
            if (_peers.TryGetValue(peerId, out var peer))
                SendFrameSafe(peer, FrameCheatSync, payload);
        }

        public void BroadcastCheatSync(byte[] payload)
        {
            if (!_running || !IsServer || payload == null || payload.Length == 0 || payload.Length > MaxPayloadBytes) return;
            foreach (var kv in _peers)
                SendFrameSafe(kv.Value, FrameCheatSync, payload);
        }

        public void SendCheatCommandToServer(byte[] payload)
        {
            if (!_running || IsServer || payload == null || payload.Length == 0 || payload.Length > MaxHandshakeBytes) return;
            var conn = _serverConn;
            if (conn != null && !conn.Closed)
                SendFrameSafe(conn, FrameCheatCommand, payload);
        }

        public void SendCheatReplyToPeer(ulong peerId, byte[] payload)
        {
            if (!_running || !IsServer || payload == null || payload.Length == 0 || payload.Length > MaxPayloadBytes) return;
            if (_peers.TryGetValue(peerId, out var peer))
                SendFrameSafe(peer, FrameCheatReply, payload);
        }

        public void SendKeepAlive()
        {
            if (!_running) return;
            if (!IsServer)
            {
                var conn = _serverConn;
                if (conn != null && !conn.Closed)
                    SendFrameSafe(conn, FrameKeepAlive, Array.Empty<byte>());
            }
            else
            {
                foreach (var kv in _peers)
                    SendFrameSafe(kv.Value, FrameKeepAlive, Array.Empty<byte>());
            }
        }

        public void BroadcastPeerDisconnected(ulong disconnectedPeerId)
        {
            if (!_running || !IsServer || disconnectedPeerId == 0) return;
            byte[] payload = BitConverter.GetBytes(disconnectedPeerId);
            foreach (var kv in _peers)
            {
                if (kv.Key == disconnectedPeerId) continue;
                SendFrameSafe(kv.Value, FramePeerDisconnected, payload);
            }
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
                    IPAddress remoteIp = GetRemoteIp(tcp);

                    if (remoteIp != null && _bannedIps.ContainsKey(remoteIp))
                    {
                        try { tcp.Close(); } catch { }
                        continue;
                    }

                    if (Interlocked.Increment(ref _activeConnections) > _maxConcurrentConnections)
                    {
                        Interlocked.Decrement(ref _activeConnections);
                        try { tcp.Close(); } catch { }
                        continue;
                    }

                    if (remoteIp != null)
                    {
                        int ipCount = _connectionsByIp.AddOrUpdate(remoteIp, 1, (_, c) => c + 1);
                        if (ipCount > MaxConnectionsPerIp)
                        {
                            DecrementIpCount(remoteIp);
                            Interlocked.Decrement(ref _activeConnections);
                            try { tcp.Close(); } catch { }
                            continue;
                        }
                    }

                    tcp.NoDelay = true;
                    tcp.SendTimeout = 15000;
                    var t = new Thread(() => ServerHandleClient(tcp, remoteIp))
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

        private void ServerHandleClient(TcpClient tcp, IPAddress remoteIp)
        {
            PeerConnection peer = null;
            try
            {
                var stream = tcp.GetStream();
                tcp.ReceiveTimeout = HandshakeTimeoutMs;

                // 1. Check IP rate limit before handshake
                if (remoteIp != null && IsIpRateLimited(remoteIp))
                {
                    byte[] rateResp = BuildServerHello(DirectHandshakeResult.RateLimited, _serverHostId, _getGameMode(), _getFriendlyFire(), "Too many failed attempts. Please wait.");
                    WriteFrameRaw(stream, FrameServerHello, rateResp);
                    tcp.Close();
                    return;
                }

                // 2. Send ServerChallenge with cryptographically random nonce
                byte[] nonce = GenerateRandomBytes(NonceBytes);
                byte[] challengePayload = BuildServerChallenge(nonce);
                WriteFrameRaw(stream, FrameServerChallenge, challengePayload);

                // 3. Read ClientHello with strict small handshake frame limit (prevents pre-auth 16 MB OOM DoS)
                if (!ReadFrame(stream, MaxHandshakeBytes, out byte frameType, out byte[] payload) || frameType != FrameClientHello)
                {
                    tcp.Close();
                    return;
                }

                // 4. Parse ClientHello
                uint magic;
                ushort version;
                ulong clientId;
                byte[] passwordProof;
                string playerName;
                byte[] steamTicket;

                using (var ms = new MemoryStream(payload))
                using (var br = new BinaryReader(ms, Encoding.UTF8))
                {
                    magic = br.ReadUInt32();
                    version = br.ReadUInt16();
                    clientId = br.ReadUInt64();
                    int proofLen = br.ReadInt32();
                    if (proofLen < 0 || proofLen > 128)
                        throw new IOException("Invalid password proof length.");
                    passwordProof = br.ReadBytes(proofLen);
                    if (passwordProof.Length != proofLen)
                        throw new EndOfStreamException();

                    playerName = SanitizePlayerName(br.ReadString());

                    int ticketLen = br.ReadInt32();
                    if (ticketLen < 0 || ticketLen > MaxAuthTicketBytes)
                        throw new IOException("Invalid auth ticket length.");
                    steamTicket = br.ReadBytes(ticketLen);
                    if (steamTicket.Length != ticketLen)
                        throw new EndOfStreamException();
                }

                DirectHandshakeResult result = DirectHandshakeResult.Ok;
                string errMsg = "";

                if (magic != ProtocolMagic || version != ProtocolVersion)
                {
                    result = DirectHandshakeResult.VersionMismatch;
                    errMsg = $"Protocol version mismatch (server requires DirectTCP v{ProtocolVersion}).";
                }
                else if (_bannedSteamIds.ContainsKey(clientId) || (remoteIp != null && _bannedIps.ContainsKey(remoteIp)))
                {
                    result = DirectHandshakeResult.Banned;
                    errMsg = "You are banned from this server.";
                }
                else if (!string.IsNullOrEmpty(_serverPassword))
                {
                    byte[] expectedProof = ComputePasswordProof(_serverPassword, nonce, clientId);
                    if (!FixedTimeEquals(passwordProof, expectedProof))
                    {
                        if (remoteIp != null) RecordAuthFailure(remoteIp);
                        result = DirectHandshakeResult.BadPassword;
                        errMsg = "Invalid server password.";
                    }
                }

                if (result == DirectHandshakeResult.Ok && _peers.Count >= _maxPlayers)
                {
                    result = DirectHandshakeResult.ServerFull;
                    errMsg = "Server is full.";
                }

                if (result == DirectHandshakeResult.Ok && (clientId == 0 || clientId == _serverHostId || _peers.ContainsKey(clientId)))
                {
                    result = DirectHandshakeResult.DuplicatePlayerId;
                    errMsg = "Player SteamID is already connected or invalid.";
                }

                if (result == DirectHandshakeResult.Ok && _verifyClientAuth != null)
                {
                    var authRes = _verifyClientAuth(clientId, steamTicket);
                    if (!authRes.Ok)
                    {
                        if (remoteIp != null) RecordAuthFailure(remoteIp);
                        result = DirectHandshakeResult.AuthFailed;
                        errMsg = string.IsNullOrEmpty(authRes.ErrorMessage) ? "Steam authentication failed." : authRes.ErrorMessage;
                    }
                }

                if (result == DirectHandshakeResult.Ok)
                {
                    peer = new PeerConnection
                    {
                        PeerId = clientId,
                        PlayerName = playerName,
                        RemoteIp = remoteIp,
                        Client = tcp,
                        Stream = stream
                    };

                    if (!_peers.TryAdd(clientId, peer))
                    {
                        peer = null;
                        result = DirectHandshakeResult.DuplicatePlayerId;
                        errMsg = "Player SteamID is already connected.";
                    }
                }

                // 5. Send ServerHello
                byte[] helloResp = BuildServerHello(result, _serverHostId, _getGameMode(), _getFriendlyFire(), errMsg);
                WriteFrameRaw(stream, FrameServerHello, helloResp);

                if (result != DirectHandshakeResult.Ok)
                {
                    _logInfo($"[DirectTCP] Rejected client '{playerName}' ({clientId}) from {remoteIp}: {result} ({errMsg})");
                    tcp.Close();
                    return;
                }

                // Keep a finite idle timeout (60s); client sends KeepAlive every 15s
                tcp.ReceiveTimeout = IdleReadTimeoutMs;

                _logInfo($"[DirectTCP] Client connected: '{playerName}' (SteamID={clientId}) from {remoteIp}");
                TryEnqueueEvent(new DirectTransportEvent
                {
                    Type = DirectEventType.ServerPeerConnected,
                    PeerId = clientId,
                    Message = playerName
                }, isCritical: true);

                // Read loop
                while (_running && !peer.Closed)
                {
                    if (!ReadFrame(stream, MaxPayloadBytes, out byte ft, out byte[] data))
                        break;

                    if (ft == FrameGameData)
                    {
                        if (!TryEnqueueEvent(new DirectTransportEvent
                        {
                            Type = DirectEventType.DataReceived,
                            PeerId = clientId,
                            Payload = data
                        }, isCritical: false))
                        {
                            _logError($"[DirectTCP] Event queue overflow from peer {clientId}; disconnecting to protect server.");
                            break;
                        }
                    }
                    else if (ft == FrameCheatCommand)
                    {
                        if (data.Length <= MaxHandshakeBytes)
                        {
                            TryEnqueueEvent(new DirectTransportEvent
                            {
                                Type = DirectEventType.CheatCommandReceived,
                                PeerId = clientId,
                                Payload = data
                            }, isCritical: false);
                        }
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
                    ClosePeer(peer);
                    TryEnqueueEvent(new DirectTransportEvent
                    {
                        Type = DirectEventType.ServerPeerDisconnected,
                        PeerId = peer.PeerId
                    }, isCritical: true);
                    _peers.TryRemove(peer.PeerId, out _);
                }
                else
                {
                    try { tcp.Close(); } catch { }
                }

                if (remoteIp != null) DecrementIpCount(remoteIp);
                Interlocked.Decrement(ref _activeConnections);
            }
        }

        private void ClientConnectionLoop(string host, int port, ulong clientSteamId, string password, string playerName, byte[] steamAuthTicket)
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
                tcp.ReceiveTimeout = HandshakeTimeoutMs;

                // 1. Read ServerChallenge
                if (!ReadFrame(stream, MaxHandshakeBytes, out byte challengeFt, out byte[] challengeData))
                    throw new IOException("Server closed connection before handshake challenge.");

                if (challengeFt == FrameServerHello)
                {
                    // Server rejected early (e.g., RateLimited)
                    using var earlyMs = new MemoryStream(challengeData);
                    using var earlyBr = new BinaryReader(earlyMs, Encoding.UTF8);
                    var earlyRes = (DirectHandshakeResult)earlyBr.ReadByte();
                    earlyBr.ReadUInt64();
                    earlyBr.ReadInt32();
                    earlyBr.ReadBoolean();
                    string earlyErr = earlyBr.ReadString();
                    tcp.Close();
                    TryEnqueueEvent(new DirectTransportEvent
                    {
                        Type = DirectEventType.ClientHandshakeCompleted,
                        HandshakeResult = earlyRes,
                        Message = earlyErr
                    }, isCritical: true);
                    return;
                }

                if (challengeFt != FrameServerChallenge)
                    throw new IOException("Invalid handshake challenge from server (version mismatch?).");

                uint serverMagic;
                ushort serverVersion;
                byte[] nonce;
                using (var cms = new MemoryStream(challengeData))
                using (var cbr = new BinaryReader(cms, Encoding.UTF8))
                {
                    serverMagic = cbr.ReadUInt32();
                    serverVersion = cbr.ReadUInt16();
                    int nonceLen = cbr.ReadInt32();
                    if (serverMagic != ProtocolMagic || serverVersion != ProtocolVersion || nonceLen != NonceBytes)
                        throw new IOException($"Incompatible server protocol (expected v{ProtocolVersion}).");
                    nonce = cbr.ReadBytes(nonceLen);
                    if (nonce.Length != nonceLen)
                        throw new EndOfStreamException();
                }

                // 2. Compute HMAC password proof and send ClientHello
                byte[] proof = ComputePasswordProof(password ?? "", nonce, clientSteamId);
                byte[] hello = BuildClientHello(clientSteamId, proof, playerName, steamAuthTicket);
                WriteFrameRaw(stream, FrameClientHello, hello);

                // 3. Read ServerHello
                if (!ReadFrame(stream, MaxHandshakeBytes, out byte ft, out byte[] resp) || ft != FrameServerHello)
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
                    TryEnqueueEvent(new DirectTransportEvent
                    {
                        Type = DirectEventType.ClientHandshakeCompleted,
                        HandshakeResult = result,
                        Message = errMsg
                    }, isCritical: true);
                    return;
                }

                tcp.ReceiveTimeout = IdleReadTimeoutMs;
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
                TryEnqueueEvent(new DirectTransportEvent
                {
                    Type = DirectEventType.ClientHandshakeCompleted,
                    PeerId = hostId,
                    HandshakeResult = DirectHandshakeResult.Ok,
                    GameMode = gameMode,
                    FriendlyFire = friendlyFire
                }, isCritical: true);

                // Read loop
                while (_running && !conn.Closed)
                {
                    if (!ReadFrame(stream, MaxPayloadBytes, out byte frameType, out byte[] data))
                        break;

                    if (frameType == FrameGameData)
                    {
                        TryEnqueueEvent(new DirectTransportEvent
                        {
                            Type = DirectEventType.DataReceived,
                            PeerId = hostId,
                            Payload = data
                        }, isCritical: false);
                    }
                    else if (frameType == FrameCheatSync)
                    {
                        TryEnqueueEvent(new DirectTransportEvent
                        {
                            Type = DirectEventType.CheatSyncReceived,
                            PeerId = hostId,
                            Payload = data
                        }, isCritical: false);
                    }
                    else if (frameType == FrameCheatReply)
                    {
                        TryEnqueueEvent(new DirectTransportEvent
                        {
                            Type = DirectEventType.CheatReplyReceived,
                            PeerId = hostId,
                            Payload = data
                        }, isCritical: false);
                    }
                    else if (frameType == FramePeerDisconnected && data.Length == 8)
                    {
                        ulong disconnectedId = BitConverter.ToUInt64(data, 0);
                        TryEnqueueEvent(new DirectTransportEvent
                        {
                            Type = DirectEventType.RemotePeerDisconnected,
                            PeerId = disconnectedId
                        }, isCritical: true);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!handshakeSucceeded)
                {
                    _logError($"[DirectTCP] Failed to connect: {ex.Message}");
                    TryEnqueueEvent(new DirectTransportEvent
                    {
                        Type = DirectEventType.ClientHandshakeCompleted,
                        HandshakeResult = DirectHandshakeResult.ConnectionFailed,
                        Message = ex.Message
                    }, isCritical: true);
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
                    TryEnqueueEvent(new DirectTransportEvent
                    {
                        Type = DirectEventType.ClientDisconnected,
                        PeerId = conn?.PeerId ?? 0
                    }, isCritical: true);
                }
            }
        }

        private static byte[] BuildServerChallenge(byte[] nonce)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write(ProtocolMagic);
            bw.Write(ProtocolVersion);
            bw.Write(nonce.Length);
            bw.Write(nonce);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildClientHello(ulong steamId, byte[] passwordProof, string playerName, byte[] steamAuthTicket)
        {
            byte[] proof = passwordProof ?? Array.Empty<byte>();
            byte[] ticket = steamAuthTicket ?? Array.Empty<byte>();
            if (ticket.Length > MaxAuthTicketBytes)
                Array.Resize(ref ticket, MaxAuthTicketBytes);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write(ProtocolMagic);
            bw.Write(ProtocolVersion);
            bw.Write(steamId);
            bw.Write(proof.Length);
            bw.Write(proof);
            bw.Write(SanitizePlayerName(playerName));
            bw.Write(ticket.Length);
            bw.Write(ticket);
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

        private static byte[] ComputePasswordProof(string password, byte[] nonce, ulong clientId)
        {
            byte[] key = Encoding.UTF8.GetBytes(password ?? "");
            using var hmac = new HMACSHA256(key);
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(nonce);
                bw.Write(clientId);
                bw.Write(Encoding.ASCII.GetBytes("RFT2-AUTH"));
            }
            return hmac.ComputeHash(ms.ToArray());
        }

        private static byte[] GenerateRandomBytes(int length)
        {
            byte[] buf = new byte[length];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(buf);
            return buf;
        }

        public static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static string SanitizePlayerName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Player";
            var sb = new StringBuilder(Math.Min(name.Length, MaxPlayerNameLength));
            foreach (char c in name)
            {
                if (c < 0x20 || c == 0x7F) continue; // strip CR/LF/ESC and control chars
                sb.Append(c);
                if (sb.Length >= MaxPlayerNameLength) break;
            }
            string clean = sb.ToString().Trim();
            return string.IsNullOrEmpty(clean) ? "Player" : clean;
        }

        private static IPAddress NormalizeIp(IPAddress ip)
        {
            if (ip == null) return null;
            return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        }

        private static IPAddress GetRemoteIp(TcpClient tcp)
        {
            try
            {
                if (tcp?.Client?.RemoteEndPoint is IPEndPoint ep)
                    return NormalizeIp(ep.Address);
            }
            catch { }
            return null;
        }

        private void DecrementIpCount(IPAddress ip)
        {
            if (ip == null) return;
            if (_connectionsByIp.TryGetValue(ip, out int cur))
            {
                if (cur <= 1) _connectionsByIp.TryRemove(ip, out _);
                else _connectionsByIp.TryUpdate(ip, cur - 1, cur);
            }
        }

        private bool IsIpRateLimited(IPAddress ip)
        {
            if (!_authFailuresByIp.TryGetValue(ip, out var tracker)) return false;
            lock (tracker)
            {
                if (DateTime.UtcNow - tracker.WindowStartUtc > AuthFailureWindow)
                {
                    tracker.Count = 0;
                    tracker.WindowStartUtc = DateTime.UtcNow;
                    return false;
                }
                return tracker.Count >= MaxAuthFailuresPerWindow;
            }
        }

        private void RecordAuthFailure(IPAddress ip)
        {
            var tracker = _authFailuresByIp.GetOrAdd(ip, _ => new AuthFailureTracker
            {
                Count = 0,
                WindowStartUtc = DateTime.UtcNow
            });
            lock (tracker)
            {
                if (DateTime.UtcNow - tracker.WindowStartUtc > AuthFailureWindow)
                {
                    tracker.Count = 1;
                    tracker.WindowStartUtc = DateTime.UtcNow;
                }
                else
                {
                    tracker.Count++;
                }
            }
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

        private static bool ReadFrame(NetworkStream stream, int maxBytes, out byte frameType, out byte[] payload)
        {
            frameType = 0;
            payload = null;

            byte[] header = new byte[5];
            if (!ReadExact(stream, header, 5)) return false;

            frameType = header[0];
            int len = header[1] | (header[2] << 8) | (header[3] << 16) | (header[4] << 24);
            if (len < 0 || len > maxBytes)
                throw new IOException($"Invalid frame length: {len} (max {maxBytes})");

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
