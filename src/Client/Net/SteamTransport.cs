using System;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime.Injection;
using Il2CppSteamworks;
using Il2CppSteamworks.Data;
using LiteNetLib.Utils;
using MelonLoader;

// Steam relay P2P transport (docs/steam-p2p-design.md). Runs the same packet protocol as the
// LiteNetLib transport but over SteamNetworkingSockets relay — zero-config connect by SteamId.
// Host opens a relay SOCKET (SocketManager); client CONNECTs to the host's SteamId
// (ConnectionManager). Inbound OnMessage bytes are marshaled and fed to the shared PacketRouter;
// outbound goes through Connection.SendMessage. Pump Receive() each frame (Poll).
//
// The game already pumps SteamClient.RunCallbacks, so we do NOT (Facepunch throws on re-entrancy);
// we only pump the socket/connection Receive() queues.

namespace IronBlightMP.Net
{
    // Host-side: accepts connections and receives messages.
    internal class CoopSocketManager : SocketManager
    {
        public CoopSocketManager(IntPtr ptr) : base(ptr) { }
        public CoopSocketManager() : base(ClassInjector.DerivedConstructorPointer<CoopSocketManager>())
            => ClassInjector.DerivedConstructorBody(this);

        public override void OnConnecting(Connection connection, ConnectionInfo info)
        {
            connection.Accept(); // let the client in
        }

        public override void OnConnected(Connection connection, ConnectionInfo info)
        {
            SteamTransport.HostOnConnected(connection);
        }

        public override void OnMessage(Connection connection, NetIdentity identity, IntPtr data, int size, long messageNum, long recvTime, int channel)
        {
            SteamTransport.OnBytes(connection, data, size);
        }
    }

    // Client-side: connects to the host and receives messages.
    internal class CoopConnectionManager : ConnectionManager
    {
        public CoopConnectionManager(IntPtr ptr) : base(ptr) { }
        public CoopConnectionManager() : base(ClassInjector.DerivedConstructorPointer<CoopConnectionManager>())
            => ClassInjector.DerivedConstructorBody(this);

        public override void OnConnected(ConnectionInfo info)
        {
            MelonLogger.Msg("[steam] connected to host");
        }

        public override void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel)
        {
            SteamTransport.OnBytes(this.Connection, data, size);
        }
    }

    /// <summary>Steam relay transport: host socket + client connection, feeding the shared router.</summary>
    internal static class SteamTransport
    {
        private static bool _registered;
        private static bool _isHost;
        private static CoopSocketManager _socket;         // host
        private static CoopConnectionManager _connection; // client

        private static void EnsureRegistered()
        {
            if (_registered) return;
            ClassInjector.RegisterTypeInIl2Cpp<CoopSocketManager>();
            ClassInjector.RegisterTypeInIl2Cpp<CoopConnectionManager>();
            _registered = true;
        }

        public static void StartHost()
        {
            EnsureRegistered();
            _isHost = true;
            _socket = SteamNetworkingSockets.CreateRelaySocket<CoopSocketManager>(0);
            MelonLogger.Msg($"[steam] HOST relay socket open — friends can join steamId={SteamClient.SteamId.Value}");
        }

        public static void Connect(ulong hostSteamId)
        {
            EnsureRegistered();
            _isHost = false;
            var id = default(SteamId);
            id.Value = hostSteamId;
            _connection = SteamNetworkingSockets.ConnectRelay<CoopConnectionManager>(id, 0);
            MelonLogger.Msg($"[steam] CLIENT connecting to host steamId={hostSteamId} via relay…");
        }

        /// <summary>Pump inbound message queues. Call every frame.</summary>
        public static void Poll()
        {
            try { _socket?.Receive(); } catch (Exception e) { MelonLogger.Warning("[steam] socket receive: " + e.Message); }
            try { _connection?.Receive(); } catch (Exception e) { MelonLogger.Warning("[steam] conn receive: " + e.Message); }
        }

        public static void Stop()
        {
            try { _socket?.Close(); } catch { }
            try { _connection?.Close(); } catch { }
            _socket = null; _connection = null;
        }

        // ---- host: on a client connecting, send Welcome (mirrors the LiteNet handshake) ----
        public static void HostOnConnected(Connection connection)
        {
            MelonLogger.Msg("[steam] client connected — sending Welcome");
            var w = new NetDataWriter();
            w.Put((byte)PacketType.Welcome);
            w.Put(1);
            w.Put("welcome from host");
            Send(connection, w.CopyData(), true);
        }

        // ---- inbound bytes → shared router ----
        public static void OnBytes(Connection connection, IntPtr data, int size)
        {
            if (size <= 0) return;
            var bytes = new byte[size];
            Marshal.Copy(data, bytes, 0, size);
            var reader = new NetDataReader(bytes);
            PacketRouter.Route(0, _isHost, reader,
                (w, reliable) => Send(connection, w.CopyData(), reliable),
                msg => MelonLogger.Msg("[steam] " + msg));
        }

        // ---- outbound ----
        public static void SendToServer(byte[] data, bool reliable)
        {
            if (_connection != null) Send(_connection.Connection, data, reliable);
        }

        public static void SendToAll(byte[] data, bool reliable)
        {
            if (_socket == null) return;
            foreach (var c in _socket.Connected) Send(c, data, reliable);
        }

        private static void Send(Connection connection, byte[] data, bool reliable)
        {
            try
            {
                var arr = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<byte>(data);
                connection.SendMessage(arr, reliable ? SendType.Reliable : SendType.Unreliable, 0);
            }
            catch (Exception e) { MelonLogger.Warning("[steam] send: " + e.Message); }
        }

        public static bool IsRunning => _socket != null || _connection != null;
    }
}
