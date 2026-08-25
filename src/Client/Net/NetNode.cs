using System;
using LiteNetLib;
using LiteNetLib.Utils;
using MelonLoader;

namespace IronBlightMP.Net
{
    /// <summary>
    /// One LiteNetLib endpoint — either a listening host or a connecting client. Wraps the
    /// NetManager, handles the connect handshake, and dispatches received packets by
    /// <see cref="PacketType"/>. Poll() must be called on Unity's main thread every frame
    /// (LiteNetLib fires its events during PollEvents, so handlers run on the main thread —
    /// no cross-thread marshaling needed for network callbacks).
    /// </summary>
    internal sealed class NetNode
    {
        private readonly string _tag;
        private readonly bool _isHost;
        private readonly EventBasedNetListener _listener = new EventBasedNetListener();
        private readonly NetManager _mgr;
        private int _nextClientId = 1;
        private NetPeer _serverPeer;   // client side: the host we're connected to

        public bool IsRunning { get; private set; }

        /// <summary>Client side: true once connected to a host we can send to.</summary>
        public bool IsConnectedToServer => _serverPeer != null;

        public NetNode(string tag, bool isHost)
        {
            _tag = tag;
            _isHost = isHost;
            _mgr = new NetManager(_listener) { AutoRecycle = true };

            _listener.ConnectionRequestEvent += request =>
            {
                // Host side: accept only clients presenting the right key/protocol.
                if (_isHost) request.AcceptIfKey(NetProtocol.Key);
                else request.Reject();
            };

            _listener.PeerConnectedEvent += peer =>
            {
                Log($"peer connected: {peer.Address}:{peer.Port}");
                if (_isHost)
                {
                    int assignedId = _nextClientId++;
                    var w = new NetDataWriter();
                    w.Put((byte)PacketType.Welcome);
                    w.Put(assignedId);
                    w.Put("welcome from host");
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                    Log($"sent Welcome (assigned playerId={assignedId})");
                }
                else
                {
                    _serverPeer = peer; // we're the client; remember the host
                }
            };

            _listener.PeerDisconnectedEvent += (peer, info) =>
            {
                if (!_isHost) _serverPeer = null;
                Log($"peer disconnected: {info.Reason}");
            };

            _listener.NetworkErrorEvent += (endPoint, error) =>
                Log($"network error from {endPoint}: {error}");

            _listener.NetworkReceiveEvent += OnReceive;
        }

        public void StartHost(int port)
        {
            IsRunning = _mgr.Start(port);
            Log(IsRunning ? $"listening on udp/{port}" : $"FAILED to bind udp/{port}");
        }

        public void StartClient(string host, int port)
        {
            IsRunning = _mgr.Start();
            _mgr.Connect(host, port, NetProtocol.Key);
            Log($"connecting to {host}:{port} …");
        }

        public void Poll()
        {
            if (IsRunning) _mgr.PollEvents();
        }

        /// <summary>Client side: send a packet to the connected host.</summary>
        public void SendToServer(NetDataWriter writer, DeliveryMethod dm = DeliveryMethod.ReliableOrdered)
        {
            _serverPeer?.Send(writer, dm);
        }

        /// <summary>Host side: send a packet to every connected client.</summary>
        public void SendToAll(NetDataWriter writer, DeliveryMethod dm = DeliveryMethod.ReliableOrdered)
        {
            _mgr.SendToAll(writer, dm);
        }

        public void Stop()
        {
            if (!IsRunning) return;
            _mgr.Stop();
            IsRunning = false;
            Log("stopped");
        }

        private void OnReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
        {
            var type = (PacketType)reader.GetByte();
            switch (type)
            {
                case PacketType.Welcome:
                {
                    int myId = reader.GetInt();
                    string greeting = reader.GetString();
                    Log($"got Welcome (myPlayerId={myId}, '{greeting}') — sending Ack");
                    var w = new NetDataWriter();
                    w.Put((byte)PacketType.HandshakeAck);
                    w.Put("hello from client");
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                    IronBlightMP.Sync.SceneSync.OnConnected(); // (re)send our scene now we're connected
                    break;
                }
                case PacketType.HandshakeAck:
                {
                    string msg = reader.GetString();
                    Log($"got HandshakeAck ('{msg}') — HANDSHAKE COMPLETE");
                    IronBlightMP.Sync.SceneSync.OnConnected(); // (re)send our scene to the newly-connected peer
                    break;
                }
                case PacketType.Ping:
                {
                    long stamp = reader.GetLong();
                    var w = new NetDataWriter();
                    w.Put((byte)PacketType.Pong);
                    w.Put(stamp);
                    peer.Send(w, DeliveryMethod.ReliableUnordered);
                    break;
                }
                case PacketType.Pong:
                {
                    long stamp = reader.GetLong();
                    long rttMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp;
                    Log($"got Pong — round-trip {rttMs} ms");
                    break;
                }
                case PacketType.PlayerShot:
                {
                    int shotCount = reader.GetInt();
                    bool aiming = reader.GetBool();
                    // "Apply" step — for now, log. Later: play muzzle flash / recoil on the
                    // remote player's avatar (docs/coop-sync-design.md §3).
                    Log($"REMOTE peer fired — shot #{shotCount} (aiming={aiming}) " +
                        "[apply: would trigger muzzle flash on remote avatar]");
                    break;
                }
                case PacketType.PlayerTransform:
                {
                    float x = reader.GetFloat(), y = reader.GetFloat(), z = reader.GetFloat();
                    float yaw = reader.GetFloat();
                    // Apply to the remote player's avatar (spawns a doll on first sight).
                    IronBlightMP.Sync.PlayerSync.ApplyRemoteTransform(peer.Id, x, y, z, yaw);
                    break;
                }
                case PacketType.ObjectState:
                {
                    string guid = reader.GetString();
                    byte kind = reader.GetByte();
                    int state = reader.GetInt();
                    // Apply the remote world-object change to our copy of the object.
                    IronBlightMP.Sync.WorldSync.ApplyRemote(guid, kind, state);
                    break;
                }
                case PacketType.NpcTransform:
                {
                    string guid = reader.GetString();
                    float x = reader.GetFloat(), y = reader.GetFloat(), z = reader.GetFloat();
                    float yaw = reader.GetFloat();
                    bool dead = reader.GetBool();
                    float animSpeed = reader.AvailableBytes >= 4 ? reader.GetFloat() : 0f;
                    bool isAttacking = reader.AvailableBytes >= 1 ? reader.GetBool() : false;
                    bool isAttackingDoor = reader.AvailableBytes >= 1 ? reader.GetBool() : false;
                    IronBlightMP.Sync.EnemySync.ApplyRemote(guid, x, y, z, yaw, dead, animSpeed, isAttacking, isAttackingDoor);
                    break;
                }
                case PacketType.DebugSpawnRequest:
                {
                    float x = reader.GetFloat(), y = reader.GetFloat(), z = reader.GetFloat();
                    if (_isHost)
                    {
                        Log($"got DebugSpawnRequest from client near ({x:F1}, {y:F1}, {z:F1})");
                        IronBlightMP.Debugging.DebugHotkeys.SpawnEnemyNear(new UnityEngine.Vector3(x, y, z));
                    }
                    break;
                }
                case PacketType.DebugKillRequest:
                {
                    float x = reader.GetFloat(), y = reader.GetFloat(), z = reader.GetFloat();
                    if (_isHost)
                    {
                        Log($"got DebugKillRequest from client near ({x:F1}, {y:F1}, {z:F1})");
                        IronBlightMP.Debugging.DebugHotkeys.KillEnemyNear(new UnityEngine.Vector3(x, y, z));
                    }
                    break;
                }
                case PacketType.PlayerDamage:
                {
                    float amount = reader.GetFloat();
                    if (!_isHost && Il2Cpp.Player.instance != null)
                    {
                        Il2Cpp.Player.instance.TakeDamage(amount);
                    }
                    break;
                }
                case PacketType.NpcDamage:
                {
                    string guid = reader.GetString();
                    float amount = reader.GetFloat();
                    if (_isHost)
                        IronBlightMP.Sync.EnemySync.ApplyRemoteDamage(guid, amount);
                    break;
                }
                case PacketType.PlayerDowned:
                {
                    bool downed = reader.GetBool();
                    IronBlightMP.Sync.ReviveSystem.ApplyRemoteDowned(downed);
                    break;
                }
                case PacketType.PlayerRevive:
                {
                    // The teammate finished reviving us.
                    IronBlightMP.Sync.DownedState.Revive();
                    break;
                }
                case PacketType.ItemPickup:
                {
                    string guid = reader.GetString();
                    IronBlightMP.Sync.LootSync.ApplyRemotePickup(guid);
                    break;
                }
                case PacketType.PlayerScene:
                {
                    string scene = reader.GetString();
                    IronBlightMP.Sync.SceneSync.ApplyRemoteScene(scene);
                    break;
                }
                case PacketType.Cutscene:
                {
                    byte action = reader.GetByte();
                    int idx = reader.GetInt();
                    IronBlightMP.Sync.CutsceneSync.ApplyRemote(action, idx);
                    break;
                }
                default:
                    Log($"unknown packet type {(byte)type}");
                    break;
            }
        }

        private void Log(string msg) => MelonLogger.Msg($"[net:{_tag}] {msg}");
    }
}
