using LiteNetLib;
using LiteNetLib.Utils;
using MelonLoader;

namespace IronBlightMP.Net
{
    /// <summary>
    /// High-level networking entry point. Runs the same packet protocol over one of two transports:
    /// LiteNetLib (localhost/direct-IP, used for dev + loopback self-test) or Steam relay P2P
    /// (zero-config invite-to-join). Send methods route through the active transport via the
    /// ToServer/ToAll/Either helpers, so they don't care which is running.
    /// </summary>
    internal static class CoopNet
    {
        private static NetNode _host;      // LiteNet host
        private static NetNode _client;    // LiteNet client
        private static bool _running;

        private static bool _steam;        // Steam transport active
        private static bool _steamHost;    // our Steam role

        /// <summary>See EnemySync/SanityHooks — one-frame guard against double-routing projectile damage.</summary>
        public static bool SuppressPlayerDamageRoute;

        public static bool IsRunning => _running;

        /// <summary>This process is the authoritative host (runs enemy AI, etc.).</summary>
        public static bool IsHost => _steam ? _steamHost : (_host != null && _client == null);

        /// <summary>This process is a client (mirrors host-authoritative state).</summary>
        public static bool IsClient => _steam ? !_steamHost : (_client != null);

        // ---- transport-agnostic send helpers ----
        private static bool ClientConnected =>
            _steam ? (!_steamHost && SteamTransport.IsRunning) : (_client != null && _client.IsConnectedToServer);
        private static bool HostActive =>
            _steam ? _steamHost : (_host != null);

        private static void ToServer(NetDataWriter w, bool reliable)
        {
            if (_steam) SteamTransport.SendToServer(w.CopyData(), reliable);
            else _client?.SendToServer(w, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Sequenced);
        }
        private static void ToAll(NetDataWriter w, bool reliable)
        {
            if (_steam) SteamTransport.SendToAll(w.CopyData(), reliable);
            else _host?.SendToAll(w, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Sequenced);
        }
        // "Either → other": client sends to the host, host sends to all clients.
        private static void Either(NetDataWriter w, bool reliable)
        {
            if (ClientConnected) ToServer(w, reliable);
            else if (HostActive) ToAll(w, reliable);
        }

        // ---- start/stop ----
        public static void StartHost(int port = NetProtocol.DefaultPort)
        {
            if (_running) return;
            MelonLogger.Msg($"[net] HOST mode — listening on udp/{port}");
            _host = new NetNode("host", isHost: true);
            _host.StartHost(port);
            _running = true;
        }

        public static void Connect(string address, int port = NetProtocol.DefaultPort)
        {
            if (_running) return;
            MelonLogger.Msg($"[net] CLIENT mode — connecting to {address}:{port}");
            _client = new NetNode("client", isHost: false);
            _client.StartClient(address, port);
            _running = true;
        }

        public static void StartLoopbackSelfTest(int port = NetProtocol.DefaultPort)
        {
            if (_running) return;
            MelonLogger.Msg("[net] loopback self-test: starting host + client in-process …");
            _host = new NetNode("host", isHost: true);
            _host.StartHost(port);
            _client = new NetNode("client", isHost: false);
            _client.StartClient("127.0.0.1", port);
            _running = true;
        }

        /// <summary>Steam relay host: open a relay socket friends can join by our SteamId.</summary>
        public static void StartSteamHost()
        {
            if (_running) return;
            _steam = true; _steamHost = true;
            SteamTransport.StartHost();
            _running = true;
        }

        /// <summary>Steam relay client: connect to a host by SteamId64.</summary>
        public static void ConnectSteam(ulong hostSteamId)
        {
            if (_running) return;
            _steam = true; _steamHost = false;
            SteamTransport.Connect(hostSteamId);
            _running = true;
        }

        public static void Poll()
        {
            if (!_running) return;
            if (_steam) { SteamTransport.Poll(); return; }
            _host?.Poll();
            _client?.Poll();
        }

        /// <summary>Best-effort "I'm leaving" so peers drop us instantly instead of waiting for the
        /// heartbeat timeout. Sent reliably right before we tear the connection down; if it doesn't flush
        /// in time (e.g. a crash never calls this), the peer's heartbeat timeout is the backstop.</summary>
        public static void SendLeave()
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerLeave);
            Either(w, true);
        }

        public static void Stop()
        {
            if (!_running) return;
            SendLeave();                 // notify peers before we close…
            _host?.Flush();              // …and force the reliable leave out before the socket tears down
            _client?.Flush();            // (Steam side flushes via CloseConnection linger=true in Stop)
            if (_steam) SteamTransport.Stop();
            _client?.Stop();
            _host?.Stop();
            _running = false;
            IronBlightMP.Sync.PlayerSync.ResetSession(); // drop avatars + re-arm join notices next session
        }

        // ---- sends (route through the active transport) ----

        public static void ReportLocalShot(int shotCount, bool aiming)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerShot); w.Put(shotCount); w.Put(aiming);
            Either(w, true);
        }

        public static void SendLocalTransform(float x, float y, float z, float yaw, byte stance = 0)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerTransform); w.Put(x); w.Put(y); w.Put(z); w.Put(yaw); w.Put(stance);
            Either(w, false); // frequent position update — unreliable
        }

        public static void SendObjectState(string guid, byte kind, int state)
        {
            if (!_running || string.IsNullOrEmpty(guid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ObjectState); w.Put(guid); w.Put(kind); w.Put(state);
            Either(w, true);
        }

        public static void SendNpcTransform(string spawnerGuid, float x, float y, float z, float yaw, bool dead, float animSpeed, bool isAttacking, bool isAttackingDoor)
        {
            if (!HostActive || string.IsNullOrEmpty(spawnerGuid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.NpcTransform); w.Put(spawnerGuid);
            w.Put(x); w.Put(y); w.Put(z); w.Put(yaw);
            w.Put(dead); w.Put(animSpeed); w.Put(isAttacking); w.Put(isAttackingDoor);
            ToAll(w, false); // frequent — unreliable
        }

        public static void RequestSpawnEnemy(float x, float y, float z)
        {
            if (!ClientConnected) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.DebugSpawnRequest); w.Put(x); w.Put(y); w.Put(z);
            ToServer(w, true);
        }

        public static void RequestKillEnemy(float x, float y, float z)
        {
            if (!ClientConnected) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.DebugKillRequest); w.Put(x); w.Put(y); w.Put(z);
            ToServer(w, true);
        }

        public static void SendPlayerDamage(float amount, int targetPeerId = 0)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerDamage);
            w.Put(amount);
            w.Put(targetPeerId);
            Either(w, true);
        }

        public static void SendSurfaceDecal(byte surfaceType, UnityEngine.Vector3 pos, UnityEngine.Vector3 normal, UnityEngine.Vector3 holeSize)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.SurfaceDecal);
            w.Put(surfaceType);
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            w.Put(normal.x); w.Put(normal.y); w.Put(normal.z);
            w.Put(holeSize.x); w.Put(holeSize.y); w.Put(holeSize.z);
            Either(w, true);
        }

        public static void SendWallBloodDecal(UnityEngine.Vector3 position, UnityEngine.Vector3 normal)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.WallBloodDecal);
            w.Put(position.x); w.Put(position.y); w.Put(position.z);
            w.Put(normal.x); w.Put(normal.y); w.Put(normal.z);
            Either(w, true);
        }

        public static void SendExplosionDecal(UnityEngine.Vector3 pos, UnityEngine.Quaternion rot)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ExplosionDecal);
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            w.Put(rot.x); w.Put(rot.y); w.Put(rot.z); w.Put(rot.w);
            Either(w, true);
        }

        public static void SendNpcDamage(string spawnerGuid, float amount)
        {
            if (!ClientConnected || string.IsNullOrEmpty(spawnerGuid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.NpcDamage); w.Put(spawnerGuid); w.Put(amount);
            ToServer(w, true);
        }

        public static void SendDowned(bool downed)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerDowned); w.Put(downed);
            Either(w, true);
        }

        public static void SendCutscene(byte action, int idx)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.Cutscene); w.Put(action); w.Put(idx);
            Either(w, true);
        }

        public static void SendScene(string sceneName)
        {
            if (!_running || string.IsNullOrEmpty(sceneName)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerScene); w.Put(sceneName);
            Either(w, true);
        }

        public static void SendItemPickup(string guid)
        {
            if (!_running || string.IsNullOrEmpty(guid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ItemPickup); w.Put(guid);
            Either(w, true);
        }

        public static void SendRevive()
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerRevive);
            Either(w, true);
        }
    }
}
