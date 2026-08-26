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
        // we read that, then query the clean GetConnectionInfo for the current state rather than decoding
        // the large nested SteamNetConnectionInfo_t by hand.
        private static void NativeOnConnectionStatusChanged(IntPtr pCallback)
        {
            try
            {
                if (pCallback == IntPtr.Zero) return;
                uint connId = unchecked((uint)Marshal.ReadInt32(pCallback, 0));
                Connection conn = connId;   // implicit uint->Connection operator; no il2cpp instance call

                // We deliberately do NOT read ConnectionInfo here: Il2CppInterop cannot marshal the
                // ref-struct (GetConnectionInfo throws NRE, the managed event throws on the non-blittable
                // struct). The connection HANDLE at offset 0 is all we need. The first callback for a new
                // inbound peer is the Connecting transition, so on the host we accept on first sight.
                if (_isHost)
                {
                    if (_acceptedConns.Add(connId))   // Add returns false if we've already seen it
                    {
                        var r = SteamNetworkingSockets.Internal.AcceptConnection(conn);
                        _connectedClients.Add(conn);
                        MelonLogger.Msg($"[steam] HOST: inbound conn={connId} — AcceptConnection => {r}");
                        // Welcome: Steam buffers reliable messages sent during connection setup and
                        // delivers them once the connection reaches Connected.
                        HostOnConnected(conn);
                    }
                }
                else
                {
                    MelonLogger.Msg($"[steam] CLIENT: connection status changed (conn={connId})");
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[steam] status cb (conn read from " + pCallback + "): " + e);
            }
        }

        public static void StartHost()
        {
            EnsureCallbackRegistered();
            _isHost = true;
            _connectedClients.Clear();

            // Needs two-account test: Confirm if an empty struct array (size 0) works instead of null
            var emptyOpts = new Il2CppStructArray<NetKeyValue>(0);
            _hostSocket = SteamNetworkingSockets.Internal.CreateListenSocketP2P(0, 0, emptyOpts);
            _running = true;

            MelonLogger.Msg($"[steam] HOST relay socket open — friends can join steamId={SteamClient.SteamId.Value}");
        }

        public static void Connect(ulong hostSteamId)
        {
            EnsureCallbackRegistered();
            _isHost = false;

            NetIdentity hostId = default;
            NetIdentity.InternalSetSteamID64(ref hostId, hostSteamId);

            // Needs two-account test: Confirm if an empty struct array (size 0) works instead of null
            var emptyOpts = new Il2CppStructArray<NetKeyValue>(0);
            _clientConn = SteamNetworkingSockets.Internal.ConnectP2P(ref hostId, 0, 0, emptyOpts);
            _running = true;

            MelonLogger.Msg($"[steam] CLIENT connecting to host steamId={hostSteamId} via relay…");
        }


        public static void Poll()
        {
            if (!_running) return;

            // Dispatch queued connection-status changes to our native callback. This is the raw
            // ISteamNetworkingSockets pump — distinct from Facepunch's SteamClient.RunCallbacks (which
            // the game already pumps and which throws on re-entrancy), so calling this ourselves is safe
            // and guarantees our accept/connect callback fires regardless of what the game pumps.
            try { SteamNetworkingSockets.Internal.RunCallbacks(); } catch (Exception e) { MelonLogger.Warning("[steam] RunCallbacks: " + e.Message); }

            if (_isHost)
            {
                for (int i = _connectedClients.Count - 1; i >= 0; i--)
                {
                    PumpConnection(_connectedClients[i]);
                }
            }
            else
            {
                PumpConnection(_clientConn);
            }
        }

        private static void PumpConnection(Connection conn)
        {
            GCHandle pinnedPtrs = GCHandle.Alloc(_msgPtrs, GCHandleType.Pinned);
            try
            {
                int count = SteamNetworkingSockets.Internal.ReceiveMessagesOnConnection(conn, pinnedPtrs.AddrOfPinnedObject(), MaxMessages);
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
        }

        public static void Stop()
        {
            try
            {
                if (_isHost)
                {
                    foreach (var c in _connectedClients)
                    {
                        try { c.Close(false, 0, "Host stopped"); } catch { }
                    }
                    _connectedClients.Clear();
                    try { SteamNetworkingSockets.Internal.CloseListenSocket(_hostSocket); } catch { }
                    _hostSocket = default;
                }
                else
                {
                    try { _clientConn.Close(false, 0, "Client stopped"); } catch { }
                    _clientConn = default;
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[steam] Stop(): " + e.Message);
            }
            finally
            {
                _running = false;
            }
        }

        private static void HostOnConnected(Connection connection)
        {
            MelonLogger.Msg("[steam] client connected — sending Welcome");
            var w = new NetDataWriter();
            w.Put((byte)PacketType.Welcome);
            w.Put(1);
            w.Put("welcome from host");
            Send(connection, w.CopyData(), true);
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

        private static void Send(Connection connection, byte[] data, bool reliable)
        {
            try
            {
                // We use connection.SendMessage with Il2CppStructArray<byte> here. 
                // This creates a single Il2Cpp object allocation per send instead of requiring 
                // manual P/Invoke pinning (SendMessageToConnection). Fine for our packet frequency.
                var arr = new Il2CppStructArray<byte>(data);
                connection.SendMessage(arr, reliable ? SendType.Reliable : SendType.Unreliable, 0);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[steam] send: " + e.Message);
            }
        }

        public static bool IsRunning => _running;
    }
}
