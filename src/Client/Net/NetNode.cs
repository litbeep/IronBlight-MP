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

        // Dev (bench): receive-side network simulation (LiteNetLib's built-in one had no effect here).
        private bool _simOn; private int _simMin, _simMax, _simLoss, _simReorder;
        /// <summary>Bench: send enemy snapshots as plain Unreliable (no LiteNetLib sequencing), like the Steam transport, so reordering reaches the app.</summary>
        public static bool SimUnsequenced;
        private readonly Random _simRng = new Random(1234);
        private struct Held { public long Due; public int PeerId; public NetPeer Peer; public DeliveryMethod Dm; public byte[] Data; }
        private readonly System.Collections.Generic.List<Held> _held = new System.Collections.Generic.List<Held>();
        private long _lastDue;
        private static long NowMs() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency;
        public void Simulate(bool on, int minMs, int maxMs, int lossPct, int reorderPct = 0)
        { _simOn = on; _simMin = minMs; _simMax = Math.Max(minMs, maxMs); _simLoss = lossPct; _simReorder = reorderPct; if (!on) FlushHeld(); }
        public string SimState => $"on={_simOn} one-way {_simMin}-{_simMax}ms loss={_simLoss}% reorder={_simReorder}% unseq={SimUnsequenced} held={_held.Count}";
        private void FlushHeld() { var l = _held.ToArray(); _held.Clear(); foreach (var h in l) Deliver(h.Peer, h.Data); }

        /// <summary>Client side: true once connected to a host we can send to.</summary>
        public bool IsConnectedToServer => _serverPeer != null;

        /// <summary>Host side: number of connected clients.</summary>
        public int PeerCount => _mgr.ConnectedPeersCount;

        public NetNode(string tag, bool isHost)
        {
            _tag = tag;
            _isHost = isHost;
            // MaxConnectAttempts: connection requests are only accepted during the host's main-thread
            // PollEvents, and the host can stall for ~10 s at startup (autoload scene load). LiteNetLib's
            // default (10 x 500 ms = 5 s) gives up before the host polls, so allow ~30 s. Established
            // connections are unaffected (pings run on LiteNetLib's own thread).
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
                    w.Put(NetProtocol.Key);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                    Log($"sent Welcome (assigned playerId={assignedId})");
                    Sync.EnemyHost.WantFullRoster();   // a joiner needs the ids and the corpses now, not at the next 10 s refresh
                }
                else
                {
                    _serverPeer = peer; // we're the client; remember the host
                }
            };

            _listener.PeerDisconnectedEvent += (peer, info) =>
            {
                if (!_isHost && info.Reason == DisconnectReason.RemoteConnectionClose) CoopSession.OnHostLeft();
                if (!_isHost) { _serverPeer = null; CoopNet.ResetMyPlayerId(); Sync.EnemySync.OnDisconnected(); }
                else { _assigned.Remove(peer.Id); CoopNet.ClearRejectedPeer(peer.Id); }
                Log($"peer disconnected: {info.Reason}");
                if (_isHost) Sync.KeyItemSync.HostOnPeerLeft(peer.Id);   // before RemovePeer: the name is still known
                if (_isHost) Sync.BikeSync.HostOnPeerLeft(peer.Id);
                if (_isHost) Sync.PlayerColors.HostOnPeerLeft(peer.Id);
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
            if (_held.Count > 0)
            {
                long now = NowMs();
                for (int i = 0; i < _held.Count;)
                {
                    if (_held[i].Due <= now) { var h = _held[i]; _held.RemoveAt(i); Deliver(h.Peer, h.Data); }
                    else i++;
                }
            }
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

        /// <summary>Host side: send to ONE connected client (by LiteNetLib peer id).</summary>
        public void SendTo(int peerId, NetDataWriter writer, DeliveryMethod dm = DeliveryMethod.ReliableOrdered)
        {
            foreach (var p in _mgr)
                if (p.Id == peerId) { p.Send(writer, dm); return; }
        }

        /// <summary>Host side: disconnect ONE client (by LiteNetLib peer id).</summary>
        public void Disconnect(int peerId)
        {
            foreach (var p in _mgr)
                if (p.Id == peerId) { p.Disconnect(); return; }
        }

        /// <summary>Host side: ids of the connected clients.</summary>
        public void GetPeerIds(System.Collections.Generic.List<int> into)
        {
            foreach (var p in _mgr) into.Add(p.Id);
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
            _serverPeer = null;
            IsRunning = false;
            Log("stopped");
        }

        private void OnReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
        {
            if (_simOn)
            {
                bool reliable = deliveryMethod == DeliveryMethod.ReliableOrdered || deliveryMethod == DeliveryMethod.ReliableUnordered;
                bool lost = _simLoss > 0 && _simRng.Next(100) < _simLoss;
                if (lost && (!reliable || _simLoss >= 100)) return;   // 100 % = a dead link, else a reliable packet only comes later
                long due = NowMs() + _simMin + _simRng.Next(_simMax - _simMin + 1) + (lost ? 250 : 0);
                if (!reliable && _simReorder > 0 && _simRng.Next(100) < _simReorder) due += 60 + _simRng.Next(120);   // arrives after later packets
                if (deliveryMethod == DeliveryMethod.ReliableOrdered) { if (due < _lastDue) due = _lastDue; _lastDue = due; }
                _held.Add(new Held { Due = due, Peer = peer, Data = reader.GetRemainingBytes() });
                return;
            }
            Route(peer, reader);
        }
        private void Deliver(NetPeer peer, byte[] data) => Route(peer, new NetDataReader(data));
        private void Route(NetPeer peer, NetDataReader reader)
        {
            PacketRouter.Route(peer.Id, _isHost, reader,
                (w, reliable) => peer.Send(w, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.ReliableUnordered),
                Log);
        }

        private void Log(string msg) => MelonLogger.Msg($"[net:{_tag}] {msg}");
    }
}
