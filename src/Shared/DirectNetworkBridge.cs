using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Steamworks;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RaftDirectTransport
{
    /// <summary>
    /// Bridges Raft_Network to DirectTcpTransport when Direct mode is active.
    /// When IsDirectActive == false, all Raft_Network methods fall through to original PlayFab Party untouched!
    /// </summary>
    [HarmonyPatch]
    public static class DirectTransportManager
    {
        // Reserved host ID ("RAFTSRV1" in hex) so the headless host never collides with any real SteamID64
        public const ulong ReservedServerHostId = 0x5241465453525631UL;

        public static bool IsDirectActive { get; private set; }
        public static bool IsServerMode { get; private set; }
        public static int ConfiguredServerPort { get; set; } = 27015;
        public static int ConfiguredMaxPlayers { get; set; } = 10;
        public static bool RequireSteamAuth { get; set; } = true;
        public static string LastStatusMessage { get; private set; } = "";
        public static bool IsConnecting { get; private set; }

        public static DirectTcpTransport Transport { get; private set; }
        public static Action<string> LogInfo = msg => Debug.Log(msg);
        public static Action<string> LogError = msg => Debug.LogError(msg);
        public static Action OnPeersChanged;
        public static Action<DirectTcpTransport> OnServerTransportStarted;

        private static byte[] _decompressScratch;
        private static byte[] DecompressScratch => _decompressScratch ??= new byte[10485760];
        [ThreadStatic] private static byte[] _compressScratch;
        private static readonly ConcurrentQueue<Action> _mainThreadActions = new ConcurrentQueue<Action>();
        private static readonly HashSet<ulong> _worldRequestedPeers = new HashSet<ulong>();
        private static readonly HashSet<ulong> _playerJoinedPeers = new HashSet<ulong>();
        private static readonly HashSet<ulong> _steamAuthedPeers = new HashSet<ulong>();
        private static HAuthTicket _activeClientAuthTicket = HAuthTicket.Invalid;
        private static float _keepAliveTimer;

        // Cached reflection members for Raft_Network private fields & methods
        private static readonly FieldInfo F_isHost = AccessTools.Field(typeof(Raft_Network), "isHost");
        private static readonly FieldInfo F_hostID = AccessTools.Field(typeof(Raft_Network), "hostID");
        private static readonly FieldInfo F_localSteamID = AccessTools.Field(typeof(Raft_Network), "localSteamID");
        private static readonly FieldInfo F_connectedToHost = AccessTools.Field(typeof(Raft_Network), "connectedToHost");
        private static readonly FieldInfo F_startScene = AccessTools.Field(typeof(Raft_Network), "startScene");
        private static readonly FieldInfo F_worldLoadedCoroutine = AccessTools.Field(typeof(Raft_Network), "worldLoadedCoroutine");
        private static readonly FieldInfo F_totalBytesSent = AccessTools.Field(typeof(Raft_Network), "totalBytesSent");
        private static readonly FieldInfo F_lastSecondBytes = AccessTools.Field(typeof(Raft_Network), "lastSecondBytes");
        private static readonly FieldInfo F_maxBytePackage = AccessTools.Field(typeof(Raft_Network), "maxBytePackage");

        private static readonly MethodInfo M_ParseLocalMessage = AccessTools.Method(typeof(Raft_Network), "ParseLocalMessage");
        private static readonly MethodInfo M_HandleMessage = AccessTools.Method(typeof(Raft_Network), "HandleMessage");
        private static readonly MethodInfo M_OnIncommingConnection = AccessTools.Method(typeof(Raft_Network), "OnIncommingConnection");
        private static readonly MethodInfo M_SendWorld = AccessTools.Method(typeof(Raft_Network), "SendWorld");
        private static readonly MethodInfo M_WorldHasBeenLoaded = AccessTools.Method(typeof(Raft_Network), "WorldHasBeenLoaded");
        private static readonly MethodInfo M_ForceLeaveSession = AccessTools.Method(typeof(Raft_Network), "ForceLeaveSession");
        private static readonly MethodInfo M_OnDisconnect = AccessTools.Method(typeof(Raft_Network), "OnDisconnect");
        private static readonly MethodInfo M_LoadScene = AccessTools.Method(typeof(Raft_Network), "LoadScene");

        public static void EnableDirectServer(int port, int maxPlayers, bool requireSteamAuth = true)
        {
            ConfiguredServerPort = port;
            ConfiguredMaxPlayers = maxPlayers;
            RequireSteamAuth = requireSteamAuth;
            IsServerMode = true;
            IsDirectActive = true;
            LastStatusMessage = $"Direct TCP server configured on port {port}";
        }

        public static void StartDirectClientJoin(string host, int port, string password)
        {
            var net = ComponentManager<Raft_Network>.Value;
            if (net == null)
            {
                LastStatusMessage = "Raft_Network not ready yet.";
                return;
            }

            ulong steamId = GetRealLocalSteamId();
            string playerName = GetLocalPlayerName();

            StopDirectSession();
            IsServerMode = false;
            IsDirectActive = true;
            IsConnecting = true;
            LastStatusMessage = $"Connecting to {host}:{port}...";

            // Use real SteamID64 as Network_UserId so saves & achievements remain 100% authentic!
            F_localSteamID.SetValue(net, new Network_UserId(steamId));

            // Acquire Steam Auth Session Ticket on main thread to prove SteamID ownership to server
            byte[] authTicket = AcquireLocalSteamAuthTicket();

            Transport = new DirectTcpTransport(LogInfo, LogError);
            Transport.ConnectClient(host, port, steamId, password ?? "", playerName, authTicket);
        }

        public static void StopDirectSession()
        {
            IsConnecting = false;
            CancelLocalSteamAuthTicket();

            if (IsServerMode && SteamManager.Initialized)
            {
                foreach (ulong peerId in _steamAuthedPeers)
                {
                    try { SteamUser.EndAuthSession(new CSteamID(peerId)); } catch { }
                }
            }
            _steamAuthedPeers.Clear();
            _worldRequestedPeers.Clear();
            _playerJoinedPeers.Clear();

            if (Transport != null)
            {
                Transport.Dispose();
                Transport = null;
            }
            if (!IsServerMode)
            {
                IsDirectActive = false;
                CheatSyncManager.ResetToDefaults();
            }
        }

        public static ulong GetRealLocalSteamId()
        {
            if (SteamManager.Initialized && SteamUser.BLoggedOn())
                return SteamUser.GetSteamID().m_SteamID;
            return 0UL;
        }

        private static string GetLocalPlayerName()
        {
            try
            {
                if (SteamManager.Initialized && SteamUser.BLoggedOn())
                    return DirectTcpTransport.SanitizePlayerName(SteamFriends.GetPersonaName());
            }
            catch { }
            return "Player";
        }

        private static byte[] AcquireLocalSteamAuthTicket()
        {
            CancelLocalSteamAuthTicket();
            try
            {
                if (SteamManager.Initialized && SteamUser.BLoggedOn())
                {
                    byte[] buf = new byte[1024];
                    var identity = new SteamNetworkingIdentity();
                    HAuthTicket handle = SteamUser.GetAuthSessionTicket(buf, buf.Length, out uint len, ref identity);
                    if (handle != HAuthTicket.Invalid && len > 0 && len <= buf.Length)
                    {
                        _activeClientAuthTicket = handle;
                        byte[] ticket = new byte[len];
                        Buffer.BlockCopy(buf, 0, ticket, 0, (int)len);
                        return ticket;
                    }
                }
            }
            catch (Exception ex)
            {
                LogError($"[DirectTCP] Failed to acquire Steam auth ticket: {ex.Message}");
            }
            return Array.Empty<byte>();
        }

        private static void CancelLocalSteamAuthTicket()
        {
            if (_activeClientAuthTicket != HAuthTicket.Invalid)
            {
                try
                {
                    if (SteamManager.Initialized)
                        SteamUser.CancelAuthTicket(_activeClientAuthTicket);
                }
                catch { }
                _activeClientAuthTicket = HAuthTicket.Invalid;
            }
        }

        private static AuthVerificationResult VerifyClientSteamAuthFromBgThread(ulong clientSteamId, byte[] ticket)
        {
            var result = AuthVerificationResult.Fail("Steam authentication timed out.");
            using var mre = new ManualResetEventSlim(false);

            _mainThreadActions.Enqueue(() =>
            {
                try
                {
                    if (!SteamManager.Initialized)
                    {
                        if (RequireSteamAuth)
                        {
                            result = AuthVerificationResult.Fail("Server requires Steam authentication, but Steam is not initialized on server.");
                        }
                        else
                        {
                            LogInfo($"[DirectTCP] Warning: Steam not initialized; accepting SteamID {clientSteamId} without ticket (RequireSteamAuth=false).");
                            result = AuthVerificationResult.Success();
                        }
                        return;
                    }

                    if (ticket == null || ticket.Length == 0)
                    {
                        if (RequireSteamAuth)
                        {
                            result = AuthVerificationResult.Fail("Missing Steam auth ticket. Launch Raft via Steam.");
                        }
                        else
                        {
                            result = AuthVerificationResult.Success();
                        }
                        return;
                    }

                    var cSteamId = new CSteamID(clientSteamId);
                    if (!cSteamId.IsValid())
                    {
                        result = AuthVerificationResult.Fail("Invalid SteamID64.");
                        return;
                    }

                    EBeginAuthSessionResult authRes = SteamUser.BeginAuthSession(ticket, ticket.Length, cSteamId);
                    if (authRes == EBeginAuthSessionResult.k_EBeginAuthSessionResultOK)
                    {
                        _steamAuthedPeers.Add(clientSteamId);
                        result = AuthVerificationResult.Success();
                    }
                    else
                    {
                        result = AuthVerificationResult.Fail($"Steam auth ticket rejected ({authRes}).");
                    }
                }
                catch (Exception ex)
                {
                    result = AuthVerificationResult.Fail($"Steam auth verification error: {ex.Message}");
                }
                finally
                {
                    mre.Set();
                }
            });

            mre.Wait(TimeSpan.FromSeconds(5));
            return result;
        }

        public static byte[] SerializeAndCompress(Message message)
        {
            using (FastBufferWriter writer = new FastBufferWriter(256, Allocator.Temp, 10485760))
            {
                message.SerializeFast(writer);
                byte[] raw = writer.ToArray();
                int bound = LZ4Unity.CompressBound(raw.Length);
                byte[] comp;
                if (bound <= 2 * 1024 * 1024)
                {
                    if (_compressScratch == null || _compressScratch.Length < bound)
                    {
                        int newSize = Math.Max(4096, bound);
                        _compressScratch = new byte[newSize];
                    }
                    comp = _compressScratch;
                }
                else
                {
                    comp = new byte[bound];
                }
                int compLen = LZ4Unity.Compress(raw, ref comp);
                byte[] result = new byte[compLen];
                Buffer.BlockCopy(comp, 0, result, 0, compLen);
                return result;
            }
        }

        public static void RecordBytes(Raft_Network net, int num)
        {
            float total = (float)F_totalBytesSent.GetValue(net) + num;
            float last = (float)F_lastSecondBytes.GetValue(net) + num;
            float max = (float)F_maxBytePackage.GetValue(net);
            F_totalBytesSent.SetValue(net, total);
            F_lastSecondBytes.SetValue(net, last);
            if (num > max) F_maxBytePackage.SetValue(net, (float)num);
        }

        public static void PumpEvents(Raft_Network net)
        {
            // Always drain main-thread verification actions
            while (_mainThreadActions.TryDequeue(out var act))
            {
                try { act(); } catch (Exception ex) { LogError($"[DirectTCP] Main-thread action error: {ex.Message}"); }
            }

            if (!IsDirectActive || Transport == null) return;

            // Periodic keepalive (every 15s) to keep healthy connections alive under 60s idle timeout
            _keepAliveTimer += Time.unscaledDeltaTime;
            if (_keepAliveTimer >= 15f)
            {
                _keepAliveTimer = 0f;
                if (!IsServerMode && Transport.IsRunning)
                    Transport.SendKeepAlive();
            }

            while (Transport.TryDequeueEvent(out var ev))
            {
                switch (ev.Type)
                {
                    case DirectEventType.ServerPeerConnected:
                        HandleServerPeerConnected(net, ev.PeerId);
                        break;

                    case DirectEventType.ServerPeerDisconnected:
                        HandleServerPeerDisconnected(net, ev.PeerId);
                        break;

                    case DirectEventType.RemotePeerDisconnected:
                        HandleRemotePeerDisconnected(net, ev.PeerId);
                        break;

                    case DirectEventType.ClientHandshakeCompleted:
                        HandleClientHandshake(net, ev);
                        break;

                    case DirectEventType.ClientDisconnected:
                        HandleClientDisconnected(net, ev.PeerId);
                        break;

                    case DirectEventType.DataReceived:
                        HandleIncomingData(net, ev.PeerId, ev.Payload);
                        break;

                    case DirectEventType.CheatSyncReceived:
                        CheatSyncManager.OnClientCheatSyncReceived(ev.Payload);
                        break;

                    case DirectEventType.CheatCommandReceived:
                        CheatSyncManager.HandleServerCheatCommand(ev.PeerId, ev.Payload);
                        break;

                    case DirectEventType.CheatReplyReceived:
                        CheatSyncManager.OnClientCheatReplyReceived(ev.Payload);
                        break;
                }
            }
        }

        private static void HandleServerPeerConnected(Raft_Network net, ulong peerId)
        {
            var userId = new Network_UserId(peerId);
            LogInfo($"[DirectTCP] Peer {peerId} joined — sending InitiateResult(Success, {GameManager.GameMode})");
            net.SendP2P(userId, new Message_InitiateConnectionResult(Messages.InitiateResult, InitiateResult.Success, GameManager.GameMode), EP2PSend.k_EP2PSendReliable, NetworkChannel.Channel_Session);
            CheatSyncManager.SendCurrentStateToPeer(peerId);
            OnPeersChanged?.Invoke();
        }

        private static void HandleServerPeerDisconnected(Raft_Network net, ulong peerId)
        {
            _worldRequestedPeers.Remove(peerId);
            _playerJoinedPeers.Remove(peerId);
            if (_steamAuthedPeers.Remove(peerId) && SteamManager.Initialized)
            {
                try { SteamUser.EndAuthSession(new CSteamID(peerId)); } catch { }
            }

            var userId = new Network_UserId(peerId);
            LogInfo($"[DirectTCP] Peer {peerId} disconnected.");
            if (!GameManager.IsLeavingGame)
            {
                M_OnDisconnect.Invoke(net, new object[] { userId, DisconnectReason.SelfDisconnected, true });
                Transport?.BroadcastPeerDisconnected(peerId);
            }
            OnPeersChanged?.Invoke();
        }

        private static void HandleRemotePeerDisconnected(Raft_Network net, ulong peerId)
        {
            if (IsServerMode || peerId == 0 || peerId == ReservedServerHostId) return;

            var userId = new Network_UserId(peerId);
            LogInfo($"[DirectTCP] Remote peer {peerId} disconnected — cleaning up player.");
            if (!GameManager.IsLeavingGame && net != null && net.remoteUsers != null && net.remoteUsers.ContainsKey(userId))
            {
                M_OnDisconnect.Invoke(net, new object[] { userId, DisconnectReason.SelfDisconnected, false });
            }
        }

        private static void HandleClientHandshake(Raft_Network net, DirectTransportEvent ev)
        {
            IsConnecting = false;
            if (ev.HandshakeResult != DirectHandshakeResult.Ok)
            {
                LastStatusMessage = $"Connection failed: {ev.HandshakeResult} ({ev.Message})";
                LogError($"[DirectTCP] {LastStatusMessage}");
                StopDirectSession();
                return;
            }

            LastStatusMessage = "Connected! Loading world...";
            F_isHost.SetValue(net, false);
            net.gameManagerStartCalled = false;
            F_worldLoadedCoroutine.SetValue(net, null);
            Raft_Network.CurrentRequestJoinAuthSetting = RequestJoinAuthSetting.INVITE_ONLY;
            F_hostID.SetValue(net, new Network_UserId(ev.PeerId));
            F_connectedToHost.SetValue(net, true);
            GameModeValueManager.SelectCurrentGameMode(ev.GameMode);
            GameManager.FriendlyFire = ev.FriendlyFire;
            GameManager.Crossplay = false;

            M_LoadScene.Invoke(net, new object[] { Raft_Network.GameSceneName });
        }

        private static void HandleClientDisconnected(Raft_Network net, ulong hostId)
        {
            IsConnecting = false;
            LastStatusMessage = "Disconnected from server.";
            if (!GameManager.IsLeavingGame)
            {
                M_OnDisconnect.Invoke(net, new object[] { new Network_UserId(hostId), DisconnectReason.HostDisconnected, true });
            }
            StopDirectSession();
        }

        private static void HandleIncomingData(Raft_Network net, ulong senderId, byte[] compressed)
        {
            if (compressed == null || compressed.Length == 0) return;

            try
            {
                byte[] buf = DecompressScratch;
                int decompLen = LZ4Unity.Decompress(compressed, ref buf);
                if (decompLen <= 0 || decompLen > buf.Length)
                {
                    LogError($"[DirectTCP] LZ4 decompress returned invalid length {decompLen} from {senderId}");
                    return;
                }

                using (FastBufferReader reader = new FastBufferReader(buf, Allocator.Temp, decompLen))
                {
                    if (!reader.TryBeginRead(decompLen))
                    {
                        LogError($"[DirectTCP] FastBufferReader.TryBeginRead({decompLen}) failed");
                        return;
                    }

                    Message message = FastMessageDeserializer.DeserializeMessage<Message>(reader);
                    if (message == null) return;

                    var remoteId = new Network_UserId(senderId);
                    if (message.Type == Messages.Compound)
                    {
                        var compound = message as Message_Compound;
                        if (compound?.messages != null)
                        {
                            foreach (Message sub in compound.messages)
                            {
                                if (sub != null) DispatchDirectMessage(net, sub, remoteId);
                            }
                        }
                        return;
                    }

                    DispatchDirectMessage(net, message, remoteId);
                }
            }
            catch (Exception ex)
            {
                LogError($"[DirectTCP] Error handling packet from {senderId}: {ex.Message}");
            }
        }

        private static void DispatchDirectMessage(Raft_Network net, Message message, Network_UserId fromId)
        {
            bool isHost = Raft_Network.IsHost;

            switch (message.Type)
            {
                case Messages.KickUser:
                    // SECURITY: Only clients may accept KickUser from the server!
                    if (isHost)
                    {
                        LogError($"[DirectTCP] Security: Ignored unauthorized KickUser message from client {fromId.Id}.");
                        return;
                    }
                    M_ForceLeaveSession.Invoke(net, new object[] { LeaveSessionReason.Blocked, 0 });
                    return;

                case Messages.InitiateResult:
                {
                    // SECURITY: Only clients may accept InitiateResult from the server!
                    if (isHost)
                    {
                        LogError($"[DirectTCP] Security: Ignored unauthorized InitiateResult message from client {fromId.Id}.");
                        return;
                    }
                    var res = message as Message_InitiateConnectionResult;
                    if (res != null && !GameManager.IsLeavingGame)
                    {
                        if (res.result == InitiateResult.Fail)
                        {
                            M_ForceLeaveSession.Invoke(net, new object[] { LeaveSessionReason.Blocked, 0 });
                            return;
                        }
                        F_connectedToHost.SetValue(net, true);
                        F_hostID.SetValue(net, fromId);
                    }
                    break;
                }

                case Messages.NetworkVersion:
                {
                    // SECURITY: Only clients may be disconnected by server's NetworkVersion check!
                    if (isHost)
                    {
                        LogError($"[DirectTCP] Security: Ignored unauthorized NetworkVersion message from client {fromId.Id}.");
                        return;
                    }
                    var nv = message as Message_NetworkVersion;
                    if (nv != null && !GameManager.IsLeavingGame && nv.version != Raft_Network.Version)
                    {
                        M_ForceLeaveSession.Invoke(net, new object[] { LeaveSessionReason.MissmatchVersion, 0 });
                        return;
                    }
                    break;
                }

                case Messages.RequestWorld:
                    if (isHost)
                    {
                        // SECURITY: Prevent repeated RequestWorld amplification DoS
                        if (!_worldRequestedPeers.Add(fromId.Id))
                        {
                            LogError($"[DirectTCP] Security: Ignored duplicate RequestWorld from client {fromId.Id}.");
                            return;
                        }
                        LogInfo($"[DirectTCP] Sending world snapshot to SteamID {fromId.Id}...");
                        net.StartCoroutine((IEnumerator)M_SendWorld.Invoke(net, new object[] { fromId }));
                    }
                    break;

                case Messages.PlayerJoined:
                {
                    var pj = message as Message_PlayerJoined;
                    if (pj != null && isHost)
                    {
                        if (!_playerJoinedPeers.Add(fromId.Id))
                        {
                            LogError($"[DirectTCP] Security: Ignored duplicate PlayerJoined from client {fromId.Id}.");
                            return;
                        }
                        if (pj.characterSettings != null)
                            pj.characterSettings.Name = DirectTcpTransport.SanitizePlayerName(pj.characterSettings.Name);

                        LogInfo($"[DirectTCP] PlayerJoined from SteamID {fromId.Id} ('{pj.characterSettings?.Name}')");
                        net.SendP2P(fromId, new Message_NetworkVersion(Messages.NetworkVersion, Raft_Network.Version), EP2PSend.k_EP2PSendReliable, NetworkChannel.Channel_Session);
                        if (SceneManager.GetActiveScene().name == Raft_Network.GameSceneName)
                        {
                            M_OnIncommingConnection.Invoke(net, new object[] { fromId, pj.characterSettings });
                        }
                    }
                    break;
                }
            }

            object[] handleArgs = { message, fromId, false };
            M_HandleMessage.Invoke(net, handleArgs);
            bool worldReceived = (bool)handleArgs[2];

            NetworkUpdateManager.DeserializeSingleMessage(message, fromId);

            if (!isHost && worldReceived && F_worldLoadedCoroutine.GetValue(net) == null)
            {
                LogInfo("[DirectTCP] World received! Starting post-world-load coroutine...");
                var co = net.StartCoroutine((IEnumerator)M_WorldHasBeenLoaded.Invoke(net, null));
                F_worldLoadedCoroutine.SetValue(net, co);
            }
        }

        // =================== HARMONY PATCHES ===================

        [HarmonyPatch(typeof(Raft_Network), "Platform_HostGame")]
        [HarmonyPrefix]
        private static bool Platform_HostGame_Prefix(Raft_Network __instance)
        {
            if (!IsDirectActive || !IsServerMode) return true;

            // Use reserved server HostID so real SteamID clients never collide
            var hostUid = new Network_UserId(ReservedServerHostId);
            F_localSteamID.SetValue(__instance, hostUid);
            F_hostID.SetValue(__instance, hostUid);
            F_connectedToHost.SetValue(__instance, true);

            Transport?.Dispose();
            Transport = new DirectTcpTransport(LogInfo, LogError);
            Transport.StartServer(
                ConfiguredServerPort,
                ReservedServerHostId,
                GameManager.Password ?? "",
                ConfiguredMaxPlayers,
                () => GameManager.GameMode,
                () => GameManager.FriendlyFire,
                VerifyClientSteamAuthFromBgThread);
            OnServerTransportStarted?.Invoke(Transport);

            var startScene = (Scene)F_startScene.GetValue(__instance);
            if (startScene.name != Raft_Network.GameSceneName)
            {
                M_LoadScene.Invoke(__instance, new object[] { Raft_Network.GameSceneName });
            }
            return false;
        }

        [HarmonyPatch(typeof(Raft_Network), "Platform_Update")]
        [HarmonyPostfix]
        private static void Platform_Update_Postfix(Raft_Network __instance)
        {
            if (!IsDirectActive) return;
            PumpEvents(__instance);
            if (!IsServerMode)
            {
                CheatSyncManager.TickLocalEffects();
            }
        }

        [HarmonyPatch(typeof(Raft_Network), "Platform_LeaveGame")]
        [HarmonyPrefix]
        private static bool Platform_LeaveGame_Prefix(Raft_Network __instance)
        {
            if (!IsDirectActive) return true;
            StopDirectSession();
            __instance.CleanupState();
            return false;
        }

        [HarmonyPatch(typeof(Raft_Network), "Platform_Shutdown")]
        [HarmonyPrefix]
        private static bool Platform_Shutdown_Prefix()
        {
            if (!IsDirectActive) return true;
            StopDirectSession();
            return false;
        }

        [HarmonyPatch(typeof(Raft_Network), nameof(Raft_Network.OnPlayFabSignedIn))]
        [HarmonyPrefix]
        private static bool OnPlayFabSignedIn_Prefix()
        {
            // Don't let late PlayFab login overwrite our Direct SteamID / ReservedHostId while Direct session is active
            if (IsDirectActive)
            {
                Raft_Network.SignedIntoPlayfab = true;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Raft_Network), nameof(Raft_Network.SendP2P), new[] { typeof(Network_UserId), typeof(Message), typeof(EP2PSend), typeof(NetworkChannel) })]
        [HarmonyPrefix]
        private static bool SendP2P_Prefix(Raft_Network __instance, Network_UserId steamID, Message message)
        {
            if (!IsDirectActive) return true;

            if (steamID == __instance.LocalSteamID)
            {
                M_ParseLocalMessage.Invoke(__instance, new object[] { message, steamID });
                return false;
            }

            if (Transport != null && Transport.IsRunning)
            {
                byte[] comp = SerializeAndCompress(message);
                Transport.SendToPeer(steamID.Id, comp);
                RecordBytes(__instance, comp.Length);
            }
            return false;
        }

        [HarmonyPatch(typeof(Raft_Network), nameof(Raft_Network.RPC), new[] { typeof(Message), typeof(Target), typeof(EP2PSend), typeof(NetworkChannel) })]
        [HarmonyPrefix]
        private static bool RPC_Prefix(Raft_Network __instance, Message message, Target target)
        {
            if (!IsDirectActive) return true;

            if (target == Target.All)
            {
                M_ParseLocalMessage.Invoke(__instance, new object[] { message, __instance.LocalSteamID });
            }

            if (Transport != null && Transport.IsRunning)
            {
                byte[] comp = SerializeAndCompress(message);
                if (Transport.IsServer)
                    Transport.BroadcastFromServer(comp);
                else
                    Transport.SendToPeer(__instance.HostID.Id, comp);
                RecordBytes(__instance, comp.Length);
            }
            return false;
        }

        [HarmonyPatch(typeof(Raft_Network), nameof(Raft_Network.RPCExclude), new[] { typeof(Message), typeof(Target), typeof(Network_UserId), typeof(EP2PSend), typeof(NetworkChannel) })]
        [HarmonyPrefix]
        private static bool RPCExclude_Prefix(Raft_Network __instance, Message message, Network_UserId excludeID)
        {
            if (!IsDirectActive) return true;

            if (Transport != null && Transport.IsRunning)
            {
                byte[] comp = SerializeAndCompress(message);
                if (Transport.IsServer)
                    Transport.BroadcastFromServer(comp, excludeID.Id);
                else if (excludeID != __instance.HostID)
                    Transport.SendToPeer(__instance.HostID.Id, comp);
                RecordBytes(__instance, comp.Length);
            }
            return false;
        }

        [HarmonyPatch(typeof(Raft_Network), nameof(Raft_Network.GetPlatformSpecificId))]
        [HarmonyPrefix]
        private static bool GetPlatformSpecificId_Prefix(Network_UserId networkId, ref ulong __result)
        {
            if (!IsDirectActive) return true;
            // In Direct TCP mode, real clients use their SteamID64 directly!
            __result = networkId.Id == ReservedServerHostId ? 0UL : networkId.Id;
            return false;
        }

        [HarmonyPatch(typeof(Raft_Network), "SetupPlayerNetworkState")]
        [HarmonyPrefix]
        private static bool SetupPlayerNetworkState_Prefix(Raft_Network __instance, Network_Player networkPlayer, Network_UserId steamID)
        {
            if (!IsDirectActive) return true;
            if (networkPlayer == null || networkPlayer.characterSettings.Platform != 0) return false;

            if (steamID == __instance.LocalSteamID)
            {
                if (SteamManager.Initialized && SteamUser.BLoggedOn())
                    networkPlayer.SetSmallSteamProfile(SteamUser.GetSteamID());
            }
            else if (steamID.Id != ReservedServerHostId && SteamManager.Initialized)
            {
                networkPlayer.RetrieveAvatar(steamID.Id, Raft_Network.WorldHasBeenRecieved);
            }
            return false;
        }

        [HarmonyPatch(typeof(Raft_Network), "AddPlayer", new[] { typeof(Message_Player_Create) })]
        [HarmonyPrefix]
        private static void AddPlayer_Message_Prefix(Raft_Network __instance, Message_Player_Create msg)
        {
            if (!IsDirectActive || IsServerMode || msg == null || __instance?.remoteUsers == null) return;

            if (__instance.remoteUsers.TryGetValue(msg.UserId, out var existing) && existing != null)
            {
                if (existing.BehaviourIndex == msg.BehaviourIndex) return;

                LogInfo($"[DirectTCP] Replacing stale player {msg.UserId.Id} (old BehaviourIndex={existing.BehaviourIndex}, new={msg.BehaviourIndex}) to prevent desync.");
                try
                {
                    if (existing.RessurectComponent != null && existing.RessurectComponent.IsCarrying)
                        existing.RessurectComponent.StopCarryingPlayer(true);

                    NetworkUpdateManager.RemoveBehaviour(existing);
                    var netComponents = existing.GetComponentsInChildren<MonoBehaviour_ID_Network>(true);
                    foreach (var nc in netComponents)
                    {
                        if (nc is MonoBehaviour_Network netBehaviour)
                            NetworkUpdateManager.RemoveBehaviour(netBehaviour);
                        else
                            NetworkIDManager.RemoveNetworkID(nc);
                    }
                    UnityEngine.Object.Destroy(existing.gameObject);
                }
                catch (Exception ex)
                {
                    LogError($"[DirectTCP] Error cleaning up stale player {msg.UserId.Id}: {ex.Message}");
                }
                __instance.remoteUsers.Remove(msg.UserId);
            }
            else if (__instance.remoteUsers.ContainsKey(msg.UserId))
            {
                __instance.remoteUsers.Remove(msg.UserId);
            }
        }

        [HarmonyPatch(typeof(Raft_Network), "AddPlayer", new[] { typeof(Message_Player_Create) })]
        [HarmonyPostfix]
        private static void AddPlayer_Message_Postfix(Raft_Network __instance, Message_Player_Create msg)
        {
            if (!IsDirectActive || msg == null) return;
            if (msg.UserId.Id != ReservedServerHostId) return;

            var hostPlayer = __instance.GetPlayerFromID(msg.UserId);
            if (hostPlayer == null) return;

            try
            {
                foreach (var r in hostPlayer.GetComponentsInChildren<Renderer>(true))
                    r.enabled = false;
                foreach (var c in hostPlayer.GetComponentsInChildren<Collider>(true))
                    c.enabled = false;
                if (hostPlayer.playerNameTextMesh != null)
                    hostPlayer.playerNameTextMesh.gameObject.SetActive(false);
                LogInfo("[DirectTCP] Hid headless server host player on client.");
            }
            catch { }
        }
    }
}
