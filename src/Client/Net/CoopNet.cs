using LiteNetLib;
using LiteNetLib.Utils;
using MelonLoader;

namespace IronBlightMP.Net
{
    /// <summary>
    /// High-level networking entry point. For milestone 5 it runs an in-process loopback
    /// self-test — a host node and a client node in the same running game, connecting over
    /// localhost — which exercises the whole LiteNetLib pipeline (bind, connect, key-gated
    /// accept, packet write/read, dispatch, main-thread polling) end-to-end without needing
    /// two game instances or Steam.
    ///
    /// Next: replace the loopback with real Host()/Connect(address) entry points, then swap
    /// the transport to Steam P2P for zero-config joins (see docs/coop-sync-design.md §4).
    /// </summary>
    internal static class CoopNet
    {
        private static NetNode _host;
        private static NetNode _client;
        private static bool _running;

        /// <summary>
        /// Set true by the NPCProjectile hit patches (EnemySync) right before vanilla
        /// OnTrigger/OnCollisionEnter runs, when a projectile hit a remote avatar and we've
        /// ALREADY routed that damage to the client explicitly. The vanilla projectile also
        /// calls Player.instance.TakeDamage (the avatar is tagged "Player"), which the
        /// SanityHooks heuristic would otherwise re-route — a double hit. SanityHooks consumes
        /// this flag to suppress that host damage without routing it again. Lives for one
        /// synchronous OnTriggerEnter call stack; the patch clears it in its Postfix as a guard.
        /// </summary>
        public static bool SuppressPlayerDamageRoute;

        /// <summary>Whether networking is running (host, client, or loopback).</summary>
        public static bool IsRunning => _running;

        /// <summary>This process is the authoritative host (runs enemy AI, etc.).</summary>
        public static bool IsHost => _host != null && _client == null;

        /// <summary>This process is a client (mirrors host-authoritative state).</summary>
        public static bool IsClient => _client != null;


        /// <summary>Real host mode: listen for a remote client on this machine's port.</summary>
        public static void StartHost(int port = NetProtocol.DefaultPort)
        {
            if (_running) return;
            MelonLogger.Msg($"[net] HOST mode — listening on udp/{port}");
            _host = new NetNode("host", isHost: true);
            _host.StartHost(port);
            _running = true;
        }

        /// <summary>Real client mode: connect to a host at address:port.</summary>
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

        /// <summary>Pump both nodes. Call from Unity's main thread (MelonMod.OnUpdate).</summary>
        public static void Poll()
        {
            if (!_running) return;
            _host?.Poll();
            _client?.Poll();
        }

        public static void Stop()
        {
            if (!_running) return;
            _client?.Stop();
            _host?.Stop();
            _running = false;
        }

        /// <summary>
        /// First real sync: the local player fired, so report it to the host (client→host,
        /// host-authoritative). Called from the GunHandler.TryShoot Harmony hook. Over the
        /// loopback the host node receives it and "applies" it (logs) — proving the full
        /// hook → serialize → send → receive → apply path with a real game event.
        /// </summary>
        public static void ReportLocalShot(int shotCount, bool aiming)
        {
            if (!_running || _client == null || !_client.IsConnectedToServer) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerShot);
            w.Put(shotCount);
            w.Put(aiming);
            _client.SendToServer(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>
        /// Broadcast the local player's world transform to the peer(s). Client sends to the
        /// host; host sends to all clients. Sequenced (unreliable, drops stale) — ideal for
        /// frequent position updates.
        /// </summary>
        public static void SendLocalTransform(float x, float y, float z, float yaw)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerTransform);
            w.Put(x); w.Put(y); w.Put(z); w.Put(yaw);

            if (_client != null && _client.IsConnectedToServer)
                _client.SendToServer(w, DeliveryMethod.Sequenced);
            else if (_host != null)
                _host.SendToAll(w, DeliveryMethod.Sequenced);
        }

        /// <summary>
        /// Broadcast a change to an interactive world object (door/switch/generator…), keyed by
        /// its persistence GUID. Client sends to host; host sends to all clients. ReliableOrdered
        /// — these are discrete, must-not-drop state changes. See <see cref="Sync.WorldSync"/>.
        /// </summary>
        public static void SendObjectState(string guid, byte kind, int state)
        {
            if (!_running || string.IsNullOrEmpty(guid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ObjectState);
            w.Put(guid);
            w.Put(kind);
            w.Put(state);

            if (_client != null && _client.IsConnectedToServer)
                _client.SendToServer(w, DeliveryMethod.ReliableOrdered);
            else if (_host != null)
                _host.SendToAll(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>
        /// Host → clients: an enemy's transform + alive/dead + animSpeed + attack states, keyed by its spawner GUID. Enemies
        /// are host-authoritative (only the host runs their AI), so only the host sends these.
        /// Sequenced — frequent, drop-stale position updates.
        /// </summary>
        public static void SendNpcTransform(string spawnerGuid, float x, float y, float z, float yaw, bool dead, float animSpeed, bool isAttacking, bool isAttackingDoor)
        {
            if (_host == null || string.IsNullOrEmpty(spawnerGuid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.NpcTransform);
            w.Put(spawnerGuid);
            w.Put(x); w.Put(y); w.Put(z); w.Put(yaw);
            w.Put(dead);
            w.Put(animSpeed);
            w.Put(isAttacking);
            w.Put(isAttackingDoor);
            _host.SendToAll(w, DeliveryMethod.Sequenced);
        }

        /// <summary>Client → host: request an enemy spawn near the specified position.</summary>
        public static void RequestSpawnEnemy(float x, float y, float z)
        {
            if (_client == null || !_client.IsConnectedToServer) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.DebugSpawnRequest);
            w.Put(x); w.Put(y); w.Put(z);
            _client.SendToServer(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Client → host: request killing the nearest enemy to the specified position.</summary>
        public static void RequestKillEnemy(float x, float y, float z)
        {
            if (_client == null || !_client.IsConnectedToServer) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.DebugKillRequest);
            w.Put(x); w.Put(y); w.Put(z);
            _client.SendToServer(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Host → client: send damage to the remote player.</summary>
        public static void SendPlayerDamage(float amount)
        {
            if (_host == null) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerDamage);
            w.Put(amount);
            _host.SendToAll(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>
        /// Client → host: the local player hit an enemy (keyed by spawner GUID). Enemies are
        /// host-authoritative, so the client can't kill them directly — it reports the hit and
        /// the host applies the damage (then death mirrors back via NpcTransform). ReliableOrdered.
        /// </summary>
        public static void SendNpcDamage(string spawnerGuid, float amount)
        {
            if (_client == null || !_client.IsConnectedToServer || string.IsNullOrEmpty(spawnerGuid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.NpcDamage);
            w.Put(spawnerGuid);
            w.Put(amount);
            _client.SendToServer(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Either → other: the local player's downed state changed. ReliableOrdered.</summary>
        public static void SendDowned(bool downed)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerDowned);
            w.Put(downed);
            if (_client != null && _client.IsConnectedToServer) _client.SendToServer(w, DeliveryMethod.ReliableOrdered);
            else if (_host != null) _host.SendToAll(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Either → other: a cutscene play(0)/stop(1) + which cutscene (cutsceneIDX) so
        /// story beats stay shared. ReliableOrdered.</summary>
        public static void SendCutscene(byte action, int idx)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.Cutscene);
            w.Put(action);
            w.Put(idx);
            if (_client != null && _client.IsConnectedToServer) _client.SendToServer(w, DeliveryMethod.ReliableOrdered);
            else if (_host != null) _host.SendToAll(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Either → other: the scene I just entered, for co-location gating. ReliableOrdered.</summary>
        public static void SendScene(string sceneName)
        {
            if (!_running || string.IsNullOrEmpty(sceneName)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerScene);
            w.Put(sceneName);
            if (_client != null && _client.IsConnectedToServer) _client.SendToServer(w, DeliveryMethod.ReliableOrdered);
            else if (_host != null) _host.SendToAll(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Either → other: a world loot item was taken (keyed by its GUID) — the peer
        /// removes it so it can't be picked up twice. ReliableOrdered.</summary>
        public static void SendItemPickup(string guid)
        {
            if (!_running || string.IsNullOrEmpty(guid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ItemPickup);
            w.Put(guid);
            if (_client != null && _client.IsConnectedToServer) _client.SendToServer(w, DeliveryMethod.ReliableOrdered);
            else if (_host != null) _host.SendToAll(w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Reviver → downed peer: revive complete. ReliableOrdered.</summary>
        public static void SendRevive()
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerRevive);
            if (_client != null && _client.IsConnectedToServer) _client.SendToServer(w, DeliveryMethod.ReliableOrdered);
            else if (_host != null) _host.SendToAll(w, DeliveryMethod.ReliableOrdered);
        }
    }
}
