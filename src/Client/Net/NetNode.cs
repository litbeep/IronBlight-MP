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

        public bool IsRunning { get; private set; }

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
            };

            _listener.PeerDisconnectedEvent += (peer, info) =>
                Log($"peer disconnected: {info.Reason}");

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
                    break;
                }
                case PacketType.HandshakeAck:
                {
                    string msg = reader.GetString();
                    Log($"got HandshakeAck ('{msg}') — HANDSHAKE COMPLETE");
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
                default:
                    Log($"unknown packet type {(byte)type}");
                    break;
            }
        }

        private void Log(string msg) => MelonLogger.Msg($"[net:{_tag}] {msg}");
    }
}
