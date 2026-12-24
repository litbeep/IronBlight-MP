using System;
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
        internal static string NetSim(bool? on, int min, int max, int loss, int reorder = 0, bool? unseq = null)
        {
            var n = _host ?? _client;
            if (n == null) return "no LiteNetLib node";
            if (unseq.HasValue) NetNode.SimUnsequenced = unseq.Value;
            if (on.HasValue) n.Simulate(on.Value, min, max, loss, reorder);
            return n.SimState;
        }
        internal static LiteNetLib.NetStatistics LiteStats => (_host ?? _client)?.Stats;
        private static bool _running;

        private static bool _steam;        // Steam transport active
        private static bool _steamHost;    // our Steam role

        public static bool IsRunning => _running;
        /// <summary>Steam client whose host connection ended or failed (HasPeer may never have been true).</summary>
        public static bool ClientTransportLost => _steam && !_steamHost && SteamTransport.ClientLost;

        /// <summary>Player numbering: -1 none, 0 = the host, 1+ = a client's id from Welcome.</summary>
        public const int HostPlayerId = 0;
        /// <summary>Client: the id the host assigned in Welcome (-1 until then / after disconnect).</summary>
        public static int MyPlayerId { get; private set; } = -1;
        internal static void SetMyPlayerId(int id) => MyPlayerId = id;
        /// <summary>Client: the host said goodbye. Steam gives no other prompt notice, so stop counting it as a peer.</summary>
        internal static void HostLeft() { if (_steam && !_steamHost) SteamTransport.HostLeft(); }

        internal static void ResetMyPlayerId()
        {
            _hostVerified = false;   // the host link is gone: its next Welcome must verify again
            MyPlayerId = -1;
            Sync.DifficultySync.Clear();
            Sync.PlaytimeSync.Clear();
            Sync.PressureSync.OnSessionEnded();
            Sync.PunchCardSync.OnSessionEnded();
        }
        /// <summary>Host: assigned player id for the peer key PlayerSync uses (LiteNetLib peer.Id; Steam: 0 = the one client, id 1).</summary>
        public static int AssignedPlayerId(int peerKey) => _steam ? 1 : (_host != null ? _host.AssignedIdFor(peerKey) : -1);

        /// <summary>Client side: identifies the host we connected to (steam_ID / lan_ADDR_PORT);
        /// names the per-host save folder (SaveSync). Null when not a client.</summary>
        public static string RemoteKey { get; private set; }

        /// <summary>True when there is a connected remote peer (host: at least 1 client; client: linked to host).</summary>
        public static bool HasPeer => !_running ? false
            : _steam ? (_steamHost ? SteamTransport.ClientCount > 0 : SteamTransport.IsRunning)
            : (_client != null ? _client.IsConnectedToServer : (_host != null && _host.PeerCount > 0));

        /// <summary>Send a pre-built packet reliably to the peer(s) (client to host, host to clients).</summary>
        public static void SendReliable(NetDataWriter w) { if (_running) { Sync.VisualHistory.Record(w); Either(w, true); } }

        /// <summary>This process is the authoritative host (runs enemy AI, etc.).</summary>
        public static bool IsHost => _steam ? _steamHost : (_host != null && _client == null);

        /// <summary>This process is a client (mirrors host-authoritative state).</summary>
        public static bool IsClient => _steam ? !_steamHost : (_client != null);

        /// <summary>Dev loopback: host and client run in this one process (no separate peer state to compare).</summary>
        public static bool IsLoopback => !_steam && _host != null && _client != null;

        /// <summary>Send calls made (each is one Steam message; LiteNetLib may merge several into one datagram).</summary>
        public static long MessagesSent;

        // ---- transport-agnostic send helpers ----
        private static bool ClientConnected =>
            _steam ? (!_steamHost && SteamTransport.IsRunning) : (_client != null && _client.IsConnectedToServer);
        private static bool HostActive =>
            _steam ? _steamHost : (_host != null);

        private static void ToServer(NetDataWriter w, bool reliable)
        {
            MessagesSent++;
            if (_steam) SteamTransport.SendToServer(w.CopyData(), reliable);
            else _client?.SendToServer(w, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Sequenced);
        }
        private static void ToAll(NetDataWriter w, bool reliable)
        {
            MessagesSent++;
            if (_steam) SteamTransport.SendToAll(w.CopyData(), reliable);
            else _host?.SendToAll(w, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Sequenced);
        }
        // Host-side relay of a client's action to the OTHER clients (never back to the origin).
        // exceptPeerId is the transport peer id the packet arrived on.
        private static void ToAllExcept(int exceptPeerId, NetDataWriter w, bool reliable)
        {
            // Steam transport is single-client today; the only peer is the origin, so relaying
            // "all except origin" is a no-op. Revisit when Steam supports >2 peers.
            if (_steam) return;
            _host?.SendToAllExcept(exceptPeerId, w, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Sequenced);
        }
        // Send a built packet: exceptPeerId < 0 = normal origination (Either); >= 0 = host relay
        // that skips the originating peer.
        private static void Deliver(NetDataWriter w, bool reliable, int exceptPeerId)
        {
            Sync.VisualHistory.Record(w);   // host: remember persistent marks for a rejoining client, even with no peer now
            if (exceptPeerId >= 0) ToAllExcept(exceptPeerId, w, reliable);
            else Either(w, reliable);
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
            _running = true; _rejectedSelf = false; ClearVerified();
        }

        public static void Connect(string address, int port = NetProtocol.DefaultPort)
        {
            if (_running) return;
            MelonLogger.Msg($"[net] CLIENT mode — connecting to {address}:{port}");
            _client = new NetNode("client", isHost: false);
            RemoteKey = $"lan_{address}_{port}";
            CoopSession.OnConnecting();
            _client.StartClient(address, port);
            _running = true; _rejectedSelf = false; ClearVerified();
        }

        public static void StartLoopbackSelfTest(int port = NetProtocol.DefaultPort)
        {
            if (_running) return;
            MelonLogger.Msg("[net] loopback self-test: starting host + client in-process …");
            _host = new NetNode("host", isHost: true);
            _host.StartHost(port);
            _client = new NetNode("client", isHost: false);
            _client.StartClient("127.0.0.1", port);
            _running = true; _rejectedSelf = false; ClearVerified();
        }

        /// <summary>Steam relay host: open a relay socket friends can join by our SteamId.</summary>
        public static void StartSteamHost()
        {
            if (_running) return;
            _steam = true; _steamHost = true;
            SteamTransport.StartHost();
            _running = true; _rejectedSelf = false; ClearVerified();
        }

        /// <summary>Steam relay client: connect to a host by SteamId64.</summary>
        public static void ConnectSteam(ulong hostSteamId)
        {
            if (_running) return;
            _steam = true; _steamHost = false;
            RemoteKey = "steam_" + hostSteamId;
            CoopSession.OnConnecting();
            SteamTransport.Connect(hostSteamId);
            _running = true; _rejectedSelf = false; ClearVerified();
        }

        // Handshake rejected (version mismatch): leave the session from the next poll, never from inside a receive callback.
        private static bool _leaveRequested;
        internal static void RequestLeave()
        {
            _leaveRequested = true; _rejectedSelf = true;   // teardown waits for the next poll; packets from the host stop being dispatched now
            MelonLogger.Msg("[net] handshake rejected: ignoring further packets from the host");
        }

        // Rejected sources: PacketRouter.Dispatch drops everything from them until the physical teardown is done.
        private static bool _rejectedSelf;                                                  // client: the host was rejected
        private static readonly System.Collections.Generic.HashSet<int> _rejectedPeers = new System.Collections.Generic.HashSet<int>();   // host: kicked peer ids
        internal static bool IsRejected(bool fromHost, int peerId) => fromHost ? _rejectedPeers.Contains(peerId) : _rejectedSelf;
        // Handshake verification: nothing but Welcome / HandshakeAck is dispatched from a source until its key check passed.
        private static bool _hostVerified;                                                  // client: a Welcome with our protocol key arrived
        private static readonly System.Collections.Generic.HashSet<int> _verifiedPeers = new System.Collections.Generic.HashSet<int>();   // host: peers whose HandshakeAck passed
        private static readonly System.Collections.Generic.HashSet<string> _unverifiedLogged = new System.Collections.Generic.HashSet<string>();
        internal static bool IsVerified(bool fromHost, int peerId) => fromHost ? _verifiedPeers.Contains(peerId) : _hostVerified;
        internal static void MarkVerified(bool fromHost, int peerId)
        {
            if (fromHost) _verifiedPeers.Add(peerId); else _hostVerified = true;
            _unverifiedLogged.RemoveWhere(k => k.StartsWith((fromHost ? "p" + peerId : "h") + ":"));
        }
        internal static void ClearVerifiedPeer(int peerId)
        {
            if (_verifiedPeers.Remove(peerId)) MelonLogger.Msg($"[net] peer {peerId} gone: its handshake verification is cleared");
            _unverifiedLogged.RemoveWhere(k => k.StartsWith("p" + peerId + ":"));
        }
        private static void ClearVerified() { _hostVerified = false; _verifiedPeers.Clear(); _unverifiedLogged.Clear(); }
        internal static void NoteUnverifiedDrop(bool fromHost, int peerId, PacketType type)
        {
            if (_unverifiedLogged.Add((fromHost ? "p" + peerId : "h") + ":" + type))
                MelonLogger.Msg($"[net] dropping {type} from {(fromHost ? "peer " + peerId : "the host")}: handshake not verified yet");
        }
        internal static void ClearRejectedPeer(int peerId)
        {
            ClearVerifiedPeer(peerId);
            if (_rejectedPeers.Remove(peerId)) MelonLogger.Msg($"[net] rejected peer {peerId} is gone: accepting packets from that id again");
        }

        /// <summary>Host: drop one peer (the router's transport peer id; Steam is single-client today, so it drops the client).</summary>
        internal static void KickPeer(int peerId)
        {
            if (!_running || !IsHost) return;
            if (_rejectedPeers.Add(peerId)) MelonLogger.Msg($"[net] peer {peerId} rejected: ignoring its packets until it is disconnected");
            if (_steam) SteamTransport.KickClients(); else _host?.Disconnect(peerId);
        }

        public static void Poll()
        {
            if (!_running) return;
            if (_leaveRequested)
            {
                _leaveRequested = false;
                MelonLogger.Msg("[net] leaving the co-op session (handshake rejected)");
                CoopSession.LeaveLobby();
                if (_running) Stop();
                return;
            }
            if (_steam) SteamTransport.Poll();
            else { _host?.Poll(); _client?.Poll(); }
            WatchHost();
        }

        // Client: a host that crashed or lost its network sends no PlayerLeave, and on Steam nothing else says so.
        // Ping it, and after this long without any packet from it, leave the same way a PlayerLeave would.
        private const float HostSilenceDefault = 60f;   // a level load stalls the host's main thread ~27 s on the bench
        private static float _hostRx, _nextPing;
        private static bool _watchHost;
        private static float _hostSilence;

        /// <summary>Client: realtimeSinceStartup of the last packet from the host.</summary>
        internal static float LastHostPacket => _hostRx;

        internal static void NoteHostPacket() { _hostRx = UnityEngine.Time.realtimeSinceStartup; _watchHost = true; }

        private static void WatchHost()
        {
            if (!IsClient) return;
            if (!HasPeer) { _watchHost = false; return; }
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now >= _nextPing)
            {
                _nextPing = now + 2f;
                var w = new NetDataWriter();
                w.Put((byte)PacketType.Ping); w.Put(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                Either(w, false);
            }
            if (_hostSilence <= 0f)
                _hostSilence = float.TryParse(Environment.GetEnvironmentVariable("IBMP_HOST_TIMEOUT"), out var s) && s > 0f ? s : HostSilenceDefault;
            if (!_watchHost || now - _hostRx < _hostSilence) return;
            _watchHost = false;
            MelonLoader.MelonLogger.Msg($"[net] no packet from the host for {_hostSilence:0}s: disconnecting");
            Sync.PlayerSync.RemovePeer(0);
            if (_steam) SteamTransport.HostLeft(); else _client?.Stop();
            ResetMyPlayerId();
            Sync.EnemySync.OnDisconnected();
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
            IronBlightMP.Sync.LiveBag.OnNetStopped();    // while HasPeer still tells whether the link was up
            IronBlightMP.Sync.ElevatorSync.OnSessionEnding();   // a rider must end up outside before the session goes
            SendLeave();                 // notify peers before we close…
            _host?.Flush();              // …and force the reliable leave out before the socket tears down
            _client?.Flush();            // (Steam side flushes via CloseConnection linger=true in Stop)
            if (_steam) SteamTransport.Stop();
            _client?.Stop();
            _host?.Stop();
            IronBlightMP.Sync.EnemySync.Shutdown();      // while IsClient still says who we were
            IronBlightMP.Sync.VisualHistory.Clear();
            _running = false; _rejectedSelf = false; _rejectedPeers.Clear(); ClearVerified();
            _watchHost = false;          // else a same-process rejoin is dropped at once on the previous session's last-packet time
            ResetMyPlayerId();
            IronBlightMP.Sync.NpcRangeTrigger.ClearCaches();
            IronBlightMP.Sync.SaveSync.OnNetStopped();   // restore the real save folder before RemoteKey clears
            Sync.UnlockSync.OnSessionEnded();
            Sync.LootZoneSync.OnSessionEnded();
            Sync.DropSync.OnSessionEnded();
            Sync.BikeSync.OnSessionEnded();
            Sync.PlayerColors.OnSessionEnded();
            Sync.PlayerSoundSync.OnSessionEnded();
            Sync.EnemyLoot.OnSessionEnded();
            RemoteKey = null;
            IronBlightMP.Sync.PlayerSync.ResetSession(); // drop avatars + re-arm join notices next session
            _host = null; _client = null; _steam = _steamHost = false;   // IsHost / IsClient are false from here on
        }

        // ---- sends (route through the active transport) ----

        public static void ReportLocalShot(int shotCount, bool aiming)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerShot); w.Put(shotCount); w.Put(aiming); w.Put(-1);
            Either(w, true);
        }

        /// <summary>Host relay of a client's shot to the OTHER clients, stamped with the shooter's key.</summary>
        public static void RelayShot(int shotCount, bool aiming, int sourceKey, int exceptPeerId)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerShot); w.Put(shotCount); w.Put(aiming); w.Put(sourceKey);
            Deliver(w, true, exceptPeerId);
        }

        public static void SendWeaponState(byte id, ushort flags, byte attach, int sourceKey = -1, int exceptPeerId = -1)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.WeaponState); w.Put(id); w.Put(flags); w.Put(attach); w.Put(sourceKey);
            Deliver(w, true, exceptPeerId);
        }

        public static void SendPlayerSound(byte id, byte op, float pitch, float volume, int sourceKey = -1, int exceptPeerId = -1)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerSound);
            w.Put(id);
            w.Put(op);
            w.Put(pitch);
            w.Put(volume);
            w.Put(sourceKey);
            Deliver(w, true, exceptPeerId);
        }

        public static void SendInventory(byte[] body, int length, int sourceKey = -1, int exceptPeerId = -1)
        {
            if (!_running || body == null || length < 0 || length > body.Length) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.InventoryState);
            w.Put(sourceKey);
            w.Put(length);
            if (length > 0) w.Put(body, 0, length);
            Deliver(w, true, exceptPeerId);
        }

        public static void BeginFpAnim(NetDataWriter w, byte wid, int sourceKey, byte n)
        {
            w.Put((byte)PacketType.FpAnim); w.Put(wid); w.Put(sourceKey); w.Put(n);
        }

        public static void SendFpAnimPacket(NetDataWriter w)
        {
            if (!_running) return;
            Either(w, false);   // ~15 Hz sample stream: unreliable, the next one supersedes it
        }

        public static void RelayFpAnim(byte wid, IronBlightMP.Sync.FpAnimSync.AnimSample[] a, int sourceKey, int exceptPeerId)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            IronBlightMP.Sync.FpAnimSync.Write(w, wid, sourceKey, a);
            Deliver(w, false, exceptPeerId);
        }

        public static void SendLocalTransform(float x, float y, float z, float yaw, byte stance = 0, float pitch = 0f, in Sync.BikePose? bike = null)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerTransform); w.Put(x); w.Put(y); w.Put(z); w.Put(yaw); w.Put(stance); w.Put(pitch);
            if ((stance & Sync.PlayerSync.StanceBike) != 0 && bike.HasValue)
            {
                var b = bike.Value;
                w.Put(b.Color);
                w.Put(b.Euler.x); w.Put(b.Euler.y); w.Put(b.Euler.z);
                w.Put(b.Steer); w.Put(b.Speed); w.Put(b.Light);
                w.Put((byte)((b.Pedalling ? 1 : 0) | (b.Braking ? 2 : 0)));
                w.Put(b.Crash);
                w.Put(b.Time);
            }
            Either(w, false); // frequent position update — unreliable
        }

        public static void SendObjectState(string guid, byte kind, int state)
        {
            if (!_running || string.IsNullOrEmpty(guid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ObjectState); w.Put(guid); w.Put(kind); w.Put(state);
            Either(w, true);
        }

        public static void SendObjectStateTo(int peerId, string guid, byte kind, int state)
        {
            if (!_running || !IsHost || string.IsNullOrEmpty(guid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ObjectState); w.Put(guid); w.Put(kind); w.Put(state);
            SendToPeer(peerId, w);
        }

        /// <summary>Host: pass a client's world change on to the other clients.</summary>
        internal static void RelayObjectState(string guid, byte kind, int state, int exceptPeerId)
        {
            if (!_running || !IsHost || string.IsNullOrEmpty(guid)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ObjectState); w.Put(guid); w.Put(kind); w.Put(state);
            ToAllExcept(exceptPeerId, w, true);
        }

        /// <summary>Host: one batched enemy snapshot (unreliable; the transport may reorder it, the receiver drops stale ones).</summary>
        public static void SendNpcSnapshot(NetDataWriter w)
        {
            if (!HostActive) return;
            if (!_steam && _host != null && NetNode.SimUnsequenced) _host.SendToAll(w, DeliveryMethod.Unreliable);
            else ToAll(w, false);
        }

        /// <summary>Client: ask the host for the enemy roster (unknown id / epoch).</summary>
        /// <summary>Host: pass a received packet on to every other client.</summary>
        public static void RelayReliable(int exceptPeerId, byte[] data)
        {
            if (!_running || data == null) return;
            Sync.VisualHistory.Record(data);
            var w = new NetDataWriter();
            w.Put(data);
            ToAllExcept(exceptPeerId, w, true);
        }

        public static void SendNpcStagger(string guid, byte first, byte second)
        {
            if (!ClientConnected) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.NpcStagger); w.Put(guid); w.Put(first); w.Put(second);
            SendReliable(w);
        }

        public static void SendNpcRosterRequest()
        {
            if (!ClientConnected) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.NpcRosterReq);
            ToServer(w, true);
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

        /// <summary>PlayerDamage flags: bit0 die at sickness >= 1.0 (a finished bite / a landed punch), bit1 enemy source
        /// (ignored by a downed / god-mode client), bit2 clamp sickness to 1.0 (bite; punches and projectiles do not).</summary>
        public const int PdDieCheck = 1, PdEnemy = 2, PdClamp = 4;

        public static void SendPlayerDamage(float amount, int targetPeerId = 0, float sickness = 0f, int flags = 0)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerDamage);
            w.Put(amount);
            w.Put(targetPeerId);
            // Trailing (protocol /7): sickness delta + flags (Pd*).
            w.Put(sickness);
            w.Put((byte)flags);
            Either(w, true);
        }

        public static void SendBulletImpacts(System.Collections.Generic.IList<IronBlightMP.Sync.ImpactSync.Entry> impacts, int sourceKey = -1, int exceptPeerId = -1)
        {
            if (!_running || impacts == null || impacts.Count == 0) return;
            int count = impacts.Count > IronBlightMP.Sync.ImpactSync.MaxBatch ? IronBlightMP.Sync.ImpactSync.MaxBatch : impacts.Count;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.BulletImpacts);
            w.Put(sourceKey);
            w.Put((byte)count);
            for (int i = 0; i < count; i++)
            {
                var e = impacts[i];
                w.Put(e.Kind);
                w.Put(e.Pos.x); w.Put(e.Pos.y); w.Put(e.Pos.z);
                w.Put(e.Rot.x); w.Put(e.Rot.y); w.Put(e.Rot.z); w.Put(e.Rot.w);
            }
            Deliver(w, true, exceptPeerId);
        }

        public static void SendSurfaceDecal(byte surfaceType, UnityEngine.Vector3 pos, UnityEngine.Vector3 normal, UnityEngine.Vector3 holeSize, int exceptPeerId = -1)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.SurfaceDecal);
            w.Put(surfaceType);
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            w.Put(normal.x); w.Put(normal.y); w.Put(normal.z);
            w.Put(holeSize.x); w.Put(holeSize.y); w.Put(holeSize.z);
            Deliver(w, true, exceptPeerId);
        }

        public static void SendWallBloodDecal(UnityEngine.Vector3 position, UnityEngine.Vector3 normal, int exceptPeerId = -1)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.WallBloodDecal);
            w.Put(position.x); w.Put(position.y); w.Put(position.z);
            w.Put(normal.x); w.Put(normal.y); w.Put(normal.z);
            Deliver(w, true, exceptPeerId);
        }

        public static void SendExplosionDecal(UnityEngine.Vector3 pos, UnityEngine.Quaternion rot, int exceptPeerId = -1)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ExplosionDecal);
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            w.Put(rot.x); w.Put(rot.y); w.Put(rot.z); w.Put(rot.w);
            Deliver(w, true, exceptPeerId);
        }

        // sourceKey identifies the shooter's avatar so >2 players can route the spawn to the
        // right doll. 0 = "the direct sender" (receiver falls back to the transport peer id, which
        // is correct for 2-player). The host re-stamps this with the origin peer id when relaying.
        // exceptPeerId: pass the origin transport peer id when the HOST is relaying, so the packet
        // isn't echoed back to the client that fired it (default -1 = normal origination).
        public static void SendCasingEjection(byte weaponId, byte casingType, UnityEngine.Vector3 pos, UnityEngine.Quaternion rot, UnityEngine.Vector3 vel, UnityEngine.Vector3 angVel, int sourceKey = 0, int exceptPeerId = -1)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.CasingEjection);
            w.Put(weaponId);
            w.Put(casingType);
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            w.Put(rot.x); w.Put(rot.y); w.Put(rot.z); w.Put(rot.w);
            w.Put(vel.x); w.Put(vel.y); w.Put(vel.z);
            w.Put(angVel.x); w.Put(angVel.y); w.Put(angVel.z);
            w.Put(sourceKey);
            Deliver(w, false, exceptPeerId); // Unreliable sequenced or fast UDP
        }

        public static void SendFlashlight(bool on, float intensity, int sourceKey = 0, int exceptPeerId = -1, bool reliable = false)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.FlashlightState);
            w.Put(on);
            w.Put(intensity);
            w.Put(sourceKey);
            Deliver(w, reliable, exceptPeerId);
        }

        public static void SendMagazineEjection(byte weaponId, bool isExtended, UnityEngine.Vector3 pos, UnityEngine.Quaternion rot, UnityEngine.Vector3 vel, int sourceKey = 0, int exceptPeerId = -1)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.MagazineEjection);
            w.Put(weaponId);
            w.Put(isExtended);
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            w.Put(rot.x); w.Put(rot.y); w.Put(rot.z); w.Put(rot.w);
            w.Put(vel.x); w.Put(vel.y); w.Put(vel.z);
            w.Put(sourceKey);
            Deliver(w, true, exceptPeerId);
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

        // name = the CutsceneManager's GameObject name: a scene has SEVERAL managers (e.g. Dormitory:
        // "Cutscene - Intro", "Cutscene - Enter Car 1", "Cutscene - Leave Dormitory"), each idx 0.
        public static void SendCutscene(byte action, int idx, string name)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.Cutscene); w.Put(action); w.Put(idx); w.Put(name ?? "");
            Either(w, true);
        }

        // Host-only heartbeat of the playing cutscene's timeline (the iterator's elapsed), unreliable-sequenced.
        public static void SendCutsceneTime(string name, int idx, float elapsed, float rate)
        {
            if (!_running || !IsHost) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.CutsceneTime); w.Put(name ?? ""); w.Put(idx); w.Put(elapsed); w.Put(rate);
            Either(w, false);
        }

        // seq: the sender's per-connection counter of LevelLoadBegins (clients number theirs; the host acks the
        // latest one it processed in PlayerScene, see SceneSync). from: the scene the sender was in.
        public static void SendLevelLoadBegin(string sceneName, string from, int seq, int exceptPeerId = -1)
        {
            if (!_running || string.IsNullOrEmpty(sceneName)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.LevelLoadBegin); w.Put(sceneName); w.Put(from ?? ""); w.Put(seq);
            Deliver(w, true, exceptPeerId);
        }

        // ack: host to client = the last LevelLoadBegin seq of THAT client the host has processed (0 from a client).
        public static void SendScene(string sceneName, int ack = 0)
        {
            if (!_running || string.IsNullOrEmpty(sceneName)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerScene); w.Put(sceneName); w.Put(ack);
            Either(w, true);
        }

        /// <summary>Host: reliable PlayerScene to ONE peer (peerId = the router's transport peer id) with its own ack.</summary>
        public static void SendSceneTo(int peerId, string sceneName, int ack)
        {
            if (!_running || !IsHost || string.IsNullOrEmpty(sceneName)) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerScene); w.Put(sceneName); w.Put(ack);
            MessagesSent++;
            if (_steam) SteamTransport.SendToAll(w.CopyData(), true);   // Steam is single-client today: the one client is every peer
            else _host?.SendTo(peerId, w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>The transport still links us to that peer key (host: a client's peer id; client: 0 = the host).</summary>
        public static bool IsPeerConnected(int peerKey)
        {
            if (!_running) return false;
            if (!IsHost) return peerKey == 0 && HasPeer;
            if (_steam) return peerKey == 0 && SteamTransport.ClientCount > 0;
            var ids = new System.Collections.Generic.List<int>();
            _host?.GetPeerIds(ids);
            return ids.Contains(peerKey);
        }

        /// <summary>Host: transport peer ids of the connected clients (same ids the PacketRouter passes as peerId).</summary>
        public static void GetClientPeerIds(System.Collections.Generic.List<int> into)
        {
            into.Clear();
            if (!_running || !IsHost) return;
            if (_steam) { if (SteamTransport.ClientCount > 0) into.Add(0); }
            else _host?.GetPeerIds(into);
        }

        // sourceKey/exceptPeerId: same relay semantics as SendCasingEjection.
        public static void SendKeyItemPickup(string guid, byte kind, int value, string name, int sourceKey = 0, int exceptPeerId = -1)
        {
            if (!_running || string.IsNullOrEmpty(guid)) return;
            if (IsHost && !Sync.KeyItemSync.IsPunchCard(kind, value))
                Sync.ChangeLog.RecordHide(guid, Sync.ChangeLog.HideItem);
            var w = new NetDataWriter();
            w.Put((byte)PacketType.KeyItemPickup);
            w.Put(guid); w.Put(kind); w.Put(value); w.Put(name ?? ""); w.Put(sourceKey);
            Deliver(w, true, exceptPeerId);
        }

        // sourceKey/exceptPeerId: same relay semantics as SendKeyItemPickup (guid may be empty).
        /// <summary>Either side: our campaign id to the other ("?" = no campaign world).</summary>
        public static void SendCampaignInfo(string id)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.CampaignInfo);
            w.Put(id ?? "?");
            Either(w, true);
        }

        public static void SendJournalPickup(string guid, string name, int sourceKey = 0, int exceptPeerId = -1)
        {
            if (!_running) return;
            if (IsHost && !string.IsNullOrEmpty(guid)) Sync.ChangeLog.RecordHide(guid, Sync.ChangeLog.HideItem);
            var w = new NetDataWriter();
            w.Put((byte)PacketType.JournalPickup);
            w.Put(guid ?? ""); w.Put(name ?? ""); w.Put(sourceKey);
            Deliver(w, true, exceptPeerId);
        }

        /// <summary>Client: our owned journal pages to the host. Host: to one peer (toPeerId >= 0) or all clients.</summary>
        public static void SendJournalSet(System.Collections.Generic.List<string> names, int toPeerId = -1, int exceptPeerId = -1)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.JournalSet);
            w.Put(names.Count);
            foreach (var n in names) w.Put(n ?? "");
            if (IsHost && toPeerId >= 0)
            {
                if (_steam) SteamTransport.SendToAll(w.CopyData(), true);   // Steam is single-client today
                else _host?.SendTo(toPeerId, w, DeliveryMethod.ReliableOrdered);
                return;
            }
            Deliver(w, true, exceptPeerId);
        }

        public static void SendKeyPoolDelta(int token, int seq, byte kind, int value, int delta)
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.KeyPoolDelta);
            w.Put(token); w.Put(seq); w.Put(kind); w.Put(value); w.Put(delta);
            Either(w, true);
        }

        internal static void SendUnlockPickup(string guid, byte kind, int value, string name, int sourceKey = 0, int exceptPeerId = -1)
        {
            if (!_running || Sync.SaveSync.Loading) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.UnlockPickup);
            w.Put(Sync.SaveSync.WorldRound);
            w.Put(guid ?? "");
            w.Put(kind);
            w.Put(value);
            w.Put(name ?? "");
            w.Put(sourceKey);
            Deliver(w, true, exceptPeerId);
        }

        internal static void SendUnlockSet(System.Collections.Generic.HashSet<int> attachments,
            System.Collections.Generic.HashSet<int> cures, int toPeerId = -1)
        {
            if (!_running || Sync.SaveSync.Loading) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.UnlockSet);
            w.Put(Sync.SaveSync.WorldRound);
            w.Put(attachments.Count);
            foreach (int value in attachments) w.Put(value);
            w.Put(cures.Count);
            foreach (int value in cures) w.Put(value);
            if (IsHost && toPeerId >= 0) SendToPeer(toPeerId, w);
            else Deliver(w, true, -1);
        }

        public static void SendKeyPoolReq()
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.KeyPoolReq);
            Either(w, true);
        }

        /// <summary>Client: report our key items (pre-built KeyHoldings packet) to the host.</summary>
        public static void SendKeyHoldings(NetDataWriter w)
        {
            if (!_running || IsHost) return;
            Either(w, true);
        }

        /// <summary>Host: broadcast a pre-built KeyHolders packet to all clients.</summary>
        public static void SendKeyHolders(NetDataWriter w)
        {
            if (!_running || !IsHost) return;
            Either(w, true);
        }

        /// <summary>Host: reliable KeyDrop to ONE peer (peerId = the router's transport peer id).</summary>
        public static void SendKeyDrop(int peerId, NetDataWriter w)
        {
            if (!_running || !IsHost) return;
            if (_steam) SteamTransport.SendToAll(w.CopyData(), true);   // Steam is single-client today
            else _host?.SendTo(peerId, w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Host: reliable WorldReplay (the change log since the last save) to ONE peer.</summary>
        internal static void SendWorldReplay(int peerId, System.Collections.Generic.List<Sync.ChangeLog.Entry> entries)
        {
            if (!_running || !IsHost || entries == null || entries.Count == 0) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.WorldReplay);
            w.Put(entries.Count);
            foreach (var e in entries) { w.Put(e.Type); w.Put(e.Key ?? ""); w.Put(e.Kind); w.Put(e.State); }
            if (_steam) SteamTransport.SendToAll(w.CopyData(), true);   // Steam is single-client today
            else _host?.SendTo(peerId, w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Client: reliable ElevatorRequest to the host.</summary>
        internal static void SendElevatorRequest(NetDataWriter w) { if (ClientConnected) ToServer(w, true); }

        /// <summary>Host: reliable ElevatorState to one peer (peerId >= 0) or every client (-1).</summary>
        internal static void SendElevatorState(NetDataWriter w, int peerId)
        {
            if (!_running || !IsHost) return;
            if (peerId >= 0) SendToPeer(peerId, w); else ToAll(w, true);
        }

        internal static void SendLootZoneRoll(NetDataWriter w) { if (ClientConnected) ToServer(w, true); }
        internal static void SendItemDrop(NetDataWriter w, int peerId)
        {
            if (!_running) return;
            if (peerId >= 0) SendToPeer(peerId, w); else Either(w, true);
        }

        internal static void SendKillZone(NetDataWriter w) { if (ClientConnected) ToServer(w, true); }
        internal static void SendSavePoint(NetDataWriter w) { if (ClientConnected) ToServer(w, true); }

        internal static void SendBikeRequest(NetDataWriter w) { if (ClientConnected) ToServer(w, true); }

        internal static void SendBikeState(NetDataWriter w)
        {
            if (!_running || !IsHost) return;
            ToAll(w, true);
        }

        internal static void SendLootZoneState(NetDataWriter w, int peerId)
        {
            if (!_running || !IsHost) return;
            if (peerId >= 0) SendToPeer(peerId, w); else ToAll(w, true);
        }

        /// <summary>Host: reliable pre-built packet to ONE peer (Steam is single-client today).</summary>
        internal static void SendToPeer(int peerId, NetDataWriter w)
        {
            if (!_running || !IsHost) return;
            if (_steam) SteamTransport.SendToAll(w.CopyData(), true);
            else _host?.SendTo(peerId, w, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Explored map: to one client (peerId >= 0, host only), else to the other side, skipping exceptPeerId on a relay.</summary>
        internal static void SendMap(NetDataWriter w, int peerId, int exceptPeerId = -1)
        {
            if (!_running) return;
            if (peerId >= 0) SendToPeer(peerId, w); else Deliver(w, true, exceptPeerId);
        }

        /// <summary>Host: broadcast a pre-built KeyPoolState packet to all clients.</summary>
        public static void SendKeyPoolState(NetDataWriter w)
        {
            if (!_running || !IsHost) return;
            Either(w, true);
        }

        // sourceKey/exceptPeerId: same relay semantics as SendKeyItemPickup.
        public static void SendItemPickup(string guid, int sourceKey = 0, int exceptPeerId = -1, int round = -1)
        {
            if (!_running || string.IsNullOrEmpty(guid)) return;
            if (IsHost) Sync.ChangeLog.RecordHide(guid, Sync.ChangeLog.HideLoot);
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ItemPickup); w.Put(guid); w.Put(sourceKey);
            w.Put(round == -1 ? Sync.SaveSync.WorldRound : round);
            Deliver(w, true, exceptPeerId);
        }

        public static void SendRevive()
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerRevive);
            Either(w, true);
        }

        public static void SendCallOut()
        {
            if (!_running) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerCallOut);
            Either(w, true);
        }
    }
}
