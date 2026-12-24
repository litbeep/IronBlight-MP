using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppSteamworks;
using Il2CppSteamworks.Data;
using LiteNetLib.Utils;
using MelonLoader;

namespace IronBlightMP.Net
{
    /// <summary>
    /// Steam relay P2P transport. Re-written to use the raw ISteamNetworkingSockets API 
    /// (via SteamNetworkingSockets.Internal) to avoid Il2CppInterop struct-marshalling bugs 
    /// when subclassing SocketManager/ConnectionManager.
    /// </summary>
    internal static unsafe class SteamTransport
    {
        private static bool _isHost;
        private static Socket _hostSocket;
        private static Connection _clientConn;
        private static readonly List<Connection> _connectedClients = new List<Connection>();
        private static readonly HashSet<uint> _acceptedConns = new HashSet<uint>();
        private struct StatusEvent { public uint Handle, ListenSocket; public ulong SteamId; public int State, RawType, RawSize, RawState; public ulong RawId; public bool Decoded, ListenMatch; }
        private static readonly List<StatusEvent> _statusEvents = new List<StatusEvent>();
        private static Connection _activeConn;
        private static uint _activeHandle, _kickConn;
        private static ulong _activeSteamId;
        private static bool _running;

        private const int MaxMessages = 32;
        private static IntPtr[] _msgPtrs = new IntPtr[MaxMessages];

        private static bool _statusCallbackRegistered;

        // Raw unmanaged callback: void(SteamNetConnectionStatusChangedCallback_t*). We register this
        // as a native function pointer instead of subscribing to the managed
        // SteamNetworkingSockets.OnConnectionStatusChanged event — that event is
        // Action<Connection, ConnectionInfo>, and Il2CppInterop CANNOT marshal a managed delegate whose
        // parameter is the non-blittable ConnectionInfo struct (throws ArgumentException in
        // DelegateSupport.ConvertDelegate). A raw C function pointer sidesteps il2cpp delegate marshalling
        // entirely; we then read the connection handle out of the native callback struct by offset (the
        // same by-offset technique the receive pump uses for NetMsg).
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnConnStatusChanged(IntPtr pCallback);
        private static FnConnStatusChanged _nativeStatusCb;   // GC root — Steam holds the fn pointer

        private static void EnsureCallbackRegistered()
        {
            if (_statusCallbackRegistered) return;

            _nativeStatusCb = NativeOnConnectionStatusChanged;   // keep the delegate alive
            IntPtr fnPtr = Marshal.GetFunctionPointerForDelegate(_nativeStatusCb);
            // k_ESteamNetworkingConfig_Callback_ConnectionStatusChanged (201), global scope, ptr value.
            bool ok = SteamNetworkingUtils.Internal.SetGlobalConfigValuePtr(NetConfig.Callback_ConnectionStatusChanged, fnPtr);
            MelonLogger.Msg($"[steam] registered native connection-status callback (ok={ok})");

            _statusCallbackRegistered = true;
        }

        // Native entry point — invoked by Steam during callback dispatch (see RunCallbacks in Poll).
        // The native SteamNetConnectionStatusChangedCallback_t begins with m_hConn (uint32) at offset 0;
        // The callback is decoded from fixed native offsets and queued for main-thread processing.
        private static void NativeOnConnectionStatusChanged(IntPtr pCallback)
        {
            try
            {
                if (pCallback == IntPtr.Zero) return;
                // SteamNetConnectionStatusChangedCallback_t: m_hConn @0; SteamNetConnectionInfo_t m_info @8.
                // SteamNetworkingIdentity fields inside m_info: m_eType @8, m_cbSize @12, m_steamID64 @16.
                uint handle = unchecked((uint)Marshal.ReadInt32(pCallback, 0));
                int type = Marshal.ReadInt32(pCallback, 8), size = Marshal.ReadInt32(pCallback, 12);
                ulong id = unchecked((ulong)Marshal.ReadInt64(pCallback, 16));
                uint listen = unchecked((uint)Marshal.ReadInt32(pCallback, 152));
                int state = Marshal.ReadInt32(pCallback, 184);
                bool validId = type == 16 && size == 8 && (id >> 56) == 1 && ((id >> 52) & 15) == 1 && (uint)id != 0 && ((id >> 32) & 0xfffff) <= 4;
                bool validState = state >= -3 && state <= 5;
                _statusEvents.Add(new StatusEvent { Handle = handle, ListenSocket = listen, SteamId = validId ? id : 0, State = validState ? state : int.MinValue, Decoded = validState && validId, ListenMatch = listen == (uint)_hostSocket, RawType = type, RawSize = size, RawState = state, RawId = id });
            }
            catch (Exception e) { MelonLogger.Warning("[steam] status cb (conn read from " + pCallback + "): " + e); }
        }

        public static void StartHost()
        {
            EnsureCallbackRegistered();
            RaiseSendBuffer();
            _backlog.Clear();
            _isHost = true;
            _connectedClients.Clear();
            _activeConn = default; _activeHandle = 0; _activeSteamId = 0; _kickConn = 0; _kickPending = false; _statusEvents.Clear();

            // Needs two-account test: Confirm if an empty struct array (size 0) works instead of null
            var emptyOpts = new Il2CppStructArray<NetKeyValue>(0);
            _hostSocket = SteamNetworkingSockets.Internal.CreateListenSocketP2P(0, 0, emptyOpts);
            _running = true;

            MelonLogger.Msg($"[steam] HOST relay socket open — friends can join steamId={SteamClient.SteamId.Value}");
        }

        public static void Connect(ulong hostSteamId)
        {
            EnsureCallbackRegistered();
            RaiseSendBuffer();
            _backlog.Clear();
            _isHost = false;
            ClientLost = false;

            NetIdentity hostId = default;
            NetIdentity.InternalSetSteamID64(ref hostId, hostSteamId);

            // Needs two-account test: Confirm if an empty struct array (size 0) works instead of null
            var emptyOpts = new Il2CppStructArray<NetKeyValue>(0);
            _clientConn = SteamNetworkingSockets.Internal.ConnectP2P(ref hostId, 0, 0, emptyOpts);
            _running = true;

            MelonLogger.Msg($"[steam] CLIENT connecting to host steamId={hostSteamId} via relay… (conn={(uint)_clientConn})");
        }


        private static bool _kickPending;
        /// <summary>Host: drop the connected client(s) on the next poll (single-client today). Never from inside the receive loop.</summary>
        public static void KickClients() { if (_isHost && _activeHandle != 0) { _kickConn = _activeHandle; _kickPending = true; } }

        public static void Poll()
        {
            if (!_running) return;
            // Dispatch queued connection-status changes to our native callback. This is the raw
            // ISteamNetworkingSockets pump — distinct from Facepunch's SteamClient.RunCallbacks (which
            // the game already pumps and which throws on re-entrancy), so calling this ourselves is safe
            // and guarantees our accept/connect callback fires regardless of what the game pumps.
            try { SteamNetworkingSockets.Internal.RunCallbacks(); } catch (Exception e) { MelonLogger.Warning("[steam] RunCallbacks: " + e.Message); }
            ProcessStatusEvents();
            if (!_running) return;
            if (_kickPending)
            {
                uint target = _kickConn; _kickPending = false; _kickConn = 0;
                if (target != 0 && target == _activeHandle)
                {
                    Connection c = target;
                    MelonLogger.Msg($"[steam] kicking connection {target} (handshake rejected)");
                    try { SteamNetworkingSockets.Internal.CloseConnection(c, 0, "version mismatch", true); } catch { }
                    RemoveConn(target); _activeHandle = 0; _activeConn = default; _activeSteamId = 0;
                    DropPeerZeroState("kick");
                }
            }

            if (_isHost)
            {
                for (int i = _connectedClients.Count - 1; i >= 0; i--)
                {
                    Connection c = _connectedClients[i];
                    if (!PumpConnection(c))
                    {
                        // Steam invalidated the handle (peer closed/dropped). Close + forget it so we
                        // stop pumping/sending to a zombie; a reconnect gets a fresh handle + re-accept.
                        uint cid = c;   // implicit Connection->uint32
                        MelonLogger.Msg($"[steam] connection {cid} dropped — pruning");
                        try { SteamNetworkingSockets.Internal.CloseConnection(c, 0, "dropped", false); } catch { }
                        _connectedClients.RemoveAt(i);
                        _backlog.Remove(cid);
                        if (cid == _activeHandle) { _activeHandle = 0; _activeConn = default; _activeSteamId = 0; DropPeerZeroState("prune"); }
                    }
                }
            }
            else
            {
                if (!PumpConnection(_clientConn))
                {
                    try { SteamNetworkingSockets.Internal.CloseConnection(_clientConn, 0, "host connection lost", false); } catch { }
                    _clientConn = default;
                    ClientConnectionLost();
                }
            }
            if (!_running) return;
            if (_isHost) foreach (var c in _connectedClients) FlushBacklog(c);
            else FlushBacklog(_clientConn);
        }

        private static void RemoveConn(uint handle) { _connectedClients.RemoveAll(x => (uint)x == handle); _backlog.Remove(handle); }

        private static void DropPeerZeroState(string reason)
        {
            CoopNet.ClearRejectedPeer(0);
            IronBlightMP.Sync.KeyItemSync.HostOnPeerLeft(0);
            IronBlightMP.Sync.BikeSync.HostOnPeerLeft(0);
            IronBlightMP.Sync.PlayerColors.HostOnPeerLeft(0);
            IronBlightMP.Sync.PlayerSync.RemovePeer(0);
            MelonLogger.Msg($"[steam] peer 0 state cleared ({reason})");
        }

        private static void ProcessStatusEvents()
        {
            if (_statusEvents.Count == 0) return;
            var events = _statusEvents.ToArray(); _statusEvents.Clear();
            foreach (var ev in events)
            {
                Connection conn = ev.Handle;
                if (ev.Decoded) MelonLogger.Msg($"[steam] status conn={ev.Handle} state={ev.State} listen-match={ev.ListenMatch} steamId={ev.SteamId}");
                else MelonLogger.Warning($"[steam] status conn={ev.Handle} NOT decoded (raw: idType={ev.RawType} cb={ev.RawSize} id={ev.RawId} listen={ev.ListenSocket} state={ev.RawState}) - check the callback layout");
                if (_isHost)
                {
                    // Trusted = identity + state decoded AND the listen socket matches ours (proves the layout).
                    bool trusted = ev.Decoded && ev.ListenMatch;
                    if (ev.Handle == _activeHandle)
                    {
                        if (trusted && _activeSteamId == 0 && ev.SteamId != 0) _activeSteamId = ev.SteamId;
                        if (trusted && (ev.State == 4 || ev.State == 5))   // untrusted: the negative-receive prune is the fallback
                        {
                            MelonLogger.Msg($"[steam] connection {ev.Handle} ended (state {ev.State}) — pruning");
                            try { SteamNetworkingSockets.Internal.CloseConnection(conn, 0, "closed", false); } catch { }   // Steam keeps the handle until we close it
                            RemoveConn(ev.Handle); _activeHandle = 0; _activeConn = default; _activeSteamId = 0;
                            DropPeerZeroState("prune");
                        }
                        continue;
                    }
                    if (!_acceptedConns.Add(ev.Handle)) continue;
                    bool stateKnown = ev.State != int.MinValue;
                    bool layoutValidated = stateKnown && ev.ListenMatch;
                    if (stateKnown && !ev.ListenMatch && ev.SteamId != 0)
                    {
                        MelonLogger.Msg($"[steam] ignoring status for conn={ev.Handle} from an old listen socket");
                        try { SteamNetworkingSockets.Internal.CloseConnection(conn, 0, "session full", false); } catch { }
                        continue;
                    }
                    if (layoutValidated && ev.State != 1)
                    {
                        try { SteamNetworkingSockets.Internal.CloseConnection(conn, 0, "not connecting", false); } catch { }
                        continue;
                    }
                    if (_activeHandle != 0 && !(trusted && ev.State == 1 && ev.SteamId != 0 && ev.SteamId == _activeSteamId))
                    {
                        MelonLogger.Msg($"[steam] HOST: refusing conn={ev.Handle} (steamId={ev.SteamId}): a client is already connected");
                        try { SteamNetworkingSockets.Internal.CloseConnection(conn, 0, "session full", false); } catch { }
                        continue;
                    }
                    if (_activeHandle != 0)
                    {
                        var replacement = SteamNetworkingSockets.Internal.AcceptConnection(conn);
                        if (replacement != Result.OK) { MelonLogger.Msg($"[steam] replacement accept failed: keeping conn={_activeHandle}"); try { SteamNetworkingSockets.Internal.CloseConnection(conn, 0, "replacement accept failed", false); } catch { } continue; }
                        uint old = _activeHandle; Connection oldConn = _activeConn;
                        try { SteamNetworkingSockets.Internal.CloseConnection(oldConn, 0, "superseded", false); } catch { }
                        RemoveConn(old); DropPeerZeroState("supersede");
                        if (_kickConn == old) { _kickConn = 0; _kickPending = false; }
                        _activeHandle = ev.Handle; _activeConn = conn; _activeSteamId = ev.SteamId; _connectedClients.Add(conn);   // trusted here
                        MelonLogger.Msg($"[steam] HOST: conn={ev.Handle} replaces stale conn={old} for the same steamId"); HostOnConnected(conn); continue;
                    }
                    if (!layoutValidated) MelonLogger.Warning($"[steam] HOST: status layout not validated for conn={ev.Handle}; admitting first client");
                    var accepted = SteamNetworkingSockets.Internal.AcceptConnection(conn);
                    if (accepted != Result.OK) { try { SteamNetworkingSockets.Internal.CloseConnection(conn, 0, "accept failed", false); } catch { } continue; }
                    _activeHandle = ev.Handle; _activeConn = conn; _activeSteamId = trusted ? ev.SteamId : 0; _connectedClients.Add(conn);
                    MelonLogger.Msg($"[steam] HOST: inbound conn={ev.Handle} — AcceptConnection => {accepted}"); HostOnConnected(conn);
                }
                else if (ev.Decoded && ev.Handle == (uint)_clientConn && (ev.State == 4 || ev.State == 5))   // undecoded: negative-receive fallback
                {
                    if (ev.State == 4) CoopSession.OnHostLeft();   // closed by the host; its PlayerLeave may still be unread and goes with the handle
                    try { SteamNetworkingSockets.Internal.CloseConnection(_clientConn, 0, "host connection lost", false); } catch { }
                    _clientConn = default; ClientConnectionLost();
                }
            }
        }

        private static void ClientConnectionLost()
        {
            MelonLogger.Msg("[steam] host connection lost");
            ClientLost = true;   // CoopSession tears the session down even if it never saw the connection up
            IronBlightMP.Sync.PlayerSync.RemovePeer(0); CoopNet.ResetMyPlayerId(); IronBlightMP.Sync.EnemySync.OnDisconnected(); _running = false;
        }

        // Returns false if the connection handle is no longer valid (Steam returns a negative count),
        // signalling the caller to prune it.
        private static bool PumpConnection(Connection conn)
        {
            GCHandle pinnedPtrs = GCHandle.Alloc(_msgPtrs, GCHandleType.Pinned);
            try
            {
                int count = SteamNetworkingSockets.Internal.ReceiveMessagesOnConnection(conn, pinnedPtrs.AddrOfPinnedObject(), MaxMessages);
                if (count < 0) return false;   // handle invalid → connection is gone
                for (int i = 0; i < count; i++)
                {
                    IntPtr pMsg = _msgPtrs[i];
                    
                    // Direct offset read to avoid Il2Cpp marshaling errors
                    // DataPtr @0, DataSize @8
                    IntPtr pData = Marshal.ReadIntPtr(pMsg, 0);
                    int cbData = Marshal.ReadInt32(pMsg, 8);
                    
                    if (cbData > 0)
                    {
                        byte[] payload = new byte[cbData];
                        Marshal.Copy(pData, payload, 0, cbData);
                        OnBytes(conn, payload);
                    }

                    // Prefer direct NetMsg.InternalRelease over delegate to free memory cleanly
                    NetMsg.InternalRelease((NetMsg*)pMsg);
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[steam] receive loop: " + e.Message);
            }
            finally
            {
                pinnedPtrs.Free();
            }
            return true;
        }

        public static void HostLeft()
        {
            if (_isHost || !_running) return;
            try { SteamNetworkingSockets.Internal.CloseConnection(_clientConn, 0, "host left", false); } catch { }
            _running = false;
        }

        public static void Stop()
        {
            try
            {
                // Host: no linger. The close would wait behind everything reliable that is still going out (a save takes
                // seconds), and a client whose session ends needs none of it. Client: linger, the host wants its last changes.
                // Use the static CloseConnection (not the value-type Connection.Close instance method,
                // which hits the same il2cpp value-type-instance pitfall as Connection.Id's setter).
                if (_isHost)
                {
                    foreach (var c in _connectedClients)
                    {
                        try { SteamNetworkingSockets.Internal.CloseConnection(c, 0, "Host stopped", false); } catch { }
                    }
                    _connectedClients.Clear();
                    _acceptedConns.Clear();
                    _activeConn = default; _activeHandle = 0; _activeSteamId = 0;
                    try { SteamNetworkingSockets.Internal.CloseListenSocket(_hostSocket); } catch { }
                    _hostSocket = default;
                }
                else
                {
                    try { SteamNetworkingSockets.Internal.CloseConnection(_clientConn, 0, "Client stopped", true); } catch { }
                    _clientConn = default;
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[steam] Stop(): " + e.Message);
            }
            finally
            {
                _statusEvents.Clear(); _kickConn = 0; _kickPending = false;
                _activeConn = default; _activeHandle = 0; _activeSteamId = 0;
                _running = false;
            }
        }

        private static void HostOnConnected(Connection connection)
        {
            MelonLogger.Msg("[steam] client connected — sending Welcome");
            var w = new NetDataWriter();
            w.Put((byte)PacketType.Welcome);
            w.Put(1);
            w.Put(NetProtocol.Key);
            Send(connection, w.CopyData(), true);
            Sync.EnemyHost.WantFullRoster();
        }

        private static void OnBytes(Connection connection, byte[] bytes)
        {
            var reader = new NetDataReader(bytes);
            PacketRouter.Route(0, _isHost, reader,
                (w, reliable) => Send(connection, w.CopyData(), reliable),
                msg => MelonLogger.Msg("[steam] " + msg));
        }

        public static void SendToServer(byte[] data, bool reliable)
        {
            if (!_isHost)
            {
                Send(_clientConn, data, reliable);
            }
        }

        public static void SendToAll(byte[] data, bool reliable)
        {
            if (_isHost)
            {
                foreach (var c in _connectedClients)
                {
                    Send(c, data, reliable);
                }
            }
        }

        // Steam refuses a message (LimitExceeded) while more than its send buffer, 512 KB by default, waits to go out.
        // A long campaign's save is bigger than that. Refused reliable messages wait here and go out first, in order.
        private const int SendBufferBytes = 4 * 1024 * 1024;
        private static readonly Dictionary<uint, Queue<byte[]>> _backlog = new Dictionary<uint, Queue<byte[]>>();
        private static readonly HashSet<Result> _sendErrors = new HashSet<Result>();

        private static void RaiseSendBuffer()
        {
            try
            {
                bool ok = SteamNetworkingUtils.Internal.SetGlobalConfigValueInt32(NetConfig.SendBufferSize, SendBufferBytes);
                MelonLogger.Msg($"[steam] send buffer {SendBufferBytes / 1024} KB (ok={ok})");
            }
            catch (Exception e) { MelonLogger.Warning("[steam] send buffer: " + e.Message); }
        }

        private static void Send(Connection connection, byte[] data, bool reliable)
        {
            if (!reliable) { TrySend(connection, data, false); return; }
            uint id = connection;
            if (_backlog.TryGetValue(id, out var waiting) && waiting.Count > 0) { waiting.Enqueue(data); return; }
            if (TrySend(connection, data, true)) return;
            if (waiting == null) _backlog[id] = waiting = new Queue<byte[]>();
            waiting.Enqueue(data);
            MelonLogger.Msg($"[steam] send buffer full (conn={id}): reliable messages wait");
        }

        /// <summary>False only when Steam's buffer is full: the message was not taken and has to be sent again.</summary>
        private static bool TrySend(Connection connection, byte[] data, bool reliable)
        {
            try
            {
                // We use connection.SendMessage with Il2CppStructArray<byte> here. 
                // This creates a single Il2Cpp object allocation per send instead of requiring 
                // manual P/Invoke pinning (SendMessageToConnection). Fine for our packet frequency.
                var arr = new Il2CppStructArray<byte>(data);
                Result result = connection.SendMessage(arr, reliable ? SendType.Reliable : SendType.Unreliable, 0);
                if (result == Result.LimitExceeded) return false;
                if (reliable && result != Result.OK && _sendErrors.Add(result))
                    MelonLogger.Warning($"[steam] a reliable message was not sent: {result}");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[steam] send: " + e.Message);
            }
            return true;
        }

        private static void FlushBacklog(Connection connection)
        {
            uint id = connection;
            if (!_backlog.TryGetValue(id, out var waiting) || waiting.Count == 0) return;
            while (waiting.Count > 0)
            {
                if (!TrySend(connection, waiting.Peek(), true)) return;
                waiting.Dequeue();
            }
            _backlog.Remove(id);
            MelonLogger.Msg($"[steam] send buffer drained (conn={id})");
        }

        /// <summary>Client: the host connection ended (or never came up) since the last Connect().</summary>
        public static bool ClientLost { get; private set; }
        public static bool IsRunning => _running;
        public static int ClientCount => _connectedClients.Count;
    }
}
