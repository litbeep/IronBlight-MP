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
        private readonly System.Collections.Generic.Dictionary<int, int> _assigned = new System.Collections.Generic.Dictionary<int, int>();
        /// <summary>Host: the player id (1, 2, ...) this peer was given in Welcome; -1 if unknown.</summary>
        public int AssignedIdFor(int peerId) => _assigned.TryGetValue(peerId, out int id) ? id : -1;
        private NetPeer _serverPeer;   // client side: the host we're connected to

        public bool IsRunning { get; private set; }

        /// <summary>LiteNetLib transfer counters (dev: AI test bench `netstats`).</summary>
        public LiteNetLib.NetStatistics Stats { get { _mgr.EnableStatistics = true; return _mgr.Statistics; } }

        /// <summary>Client side: true once connected to a host we can send to.</summary>
        public bool IsConnectedToServer => _serverPeer != null;

        /// <summary>Host side: number of connected clients.</summary>
        public int PeerCount => _mgr.ConnectedPeersCount;

        public NetNode(string tag, bool isHost)
        {
            _tag = tag;
            _isHost = isHost;
            // MaxConnectAttempts: connection requests are only accepted during the host's main-thread
            // PollEvents, and the host can stall for ~10 s at startup (native-detour install + autoload
            // scene load). LiteNetLib's default (10 x 500 ms = 5 s) gives up before the host polls, so
            // allow ~30 s. Established connections are unaffected (pings run on LiteNetLib's own thread).
            _mgr = new NetManager(_listener) { AutoRecycle = true, MaxConnectAttempts = 60, EnableStatistics = true };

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
                    _assigned[peer.Id] = assignedId;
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
                if (!_isHost) { _serverPeer = null; CoopNet.ResetMyPlayerId(); }
                else _assigned.Remove(peer.Id);
                Log($"peer disconnected: {info.Reason}");
                Sync.PlayerSync.RemovePeer(peer.Id);   // instant avatar removal + "left" notice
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

        /// <summary>Host side: relay to every connected client EXCEPT the one it came from
        /// (so an originating client doesn't receive its own action echoed back).</summary>
        public void SendToAllExcept(int exceptPeerId, NetDataWriter writer, DeliveryMethod dm = DeliveryMethod.ReliableOrdered)
        {
            // NetManager enumerates its connected peers.
            foreach (var p in _mgr)
                if (p.Id != exceptPeerId) p.Send(writer, dm);
        }

        /// <summary>Force queued reliable packets onto the wire NOW (LiteNetLib otherwise defers them to
        /// its next update tick). Used before Stop() so a PlayerLeave actually gets sent.</summary>
        public void Flush()
        {
            if (!IsRunning) return;
            _mgr.TriggerUpdate();   // wake the logic loop to push queued reliable packets out immediately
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
            PacketRouter.Route(peer.Id, _isHost, reader,
                (w, reliable) => peer.Send(w, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.ReliableUnordered),
                Log);
        }

        private void Log(string msg) => MelonLogger.Msg($"[net:{_tag}] {msg}");
    }
}
