using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Hooks;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using UnityEngine.AI;
using Object = UnityEngine.Object;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Who rides which bicycle (one bike per colour). The host owns the table; a bike the teammate rides stays in the
    /// world as a disabled object, so its guid survives and the host's save keeps it.
    /// Kill switch (set it on both sides): IBMP_NO_BIKE_SYNC=1.
    /// </summary>
    internal static class BikeSync
    {
        internal static bool IsDisabled { get; } = Environment.GetEnvironmentVariable("IBMP_NO_BIKE_SYNC") == "1";

        private const int Colors = 4, None = -1;
        private const byte Mount = 0, Claim = 1, Release = 2, Disown = 3, Board = 4, Leave = 5;
        private const int InteractableLayer = 24;
        private const float GlideTime = 0.25f, PendingTimeout = 2.5f, StateInterval = 2f;
        private const float BoardReach = 3.5f, BoardSpeed = 2f;

        private sealed class Entry
        {
            public int Rider = None;
            public int PeerKey = None;
            public int Passenger = None, PassengerKey = None;
            public bool Known;
            public Vector3 Pos;
            public Quaternion Rot = Quaternion.identity;
        }

        private struct Glide
        {
            public bool Active;
            public Vector3 From;
            public Quaternion FromRot;
            public float Start;
        }

        /// <summary>A bike held by the teammate is free again.</summary>
        internal static Action<int> Freed = null;

        private static readonly Entry[] _table = { new Entry(), new Entry(), new Entry(), new Entry() };
        private static readonly InteractionObject[] _world = new InteractionObject[Colors];
        private static readonly InteractionObject[] _lockedIo = new InteractionObject[Colors];
        private static readonly bool[] _locked = new bool[Colors];
        private static readonly Glide[] _glides = new Glide[Colors];
        private static readonly float[] _releasedAt = { -100f, -100f, -100f, -100f };
        private static readonly float[] _disownedAt = { -100f, -100f, -100f, -100f };
        private static readonly HashSet<int> _reenable = new HashSet<int>();

        private static int _mine = None, _pending = None, _boarding = None;
        private static bool _mounted, _hasBikes, _dirty, _wasDowned, _downedOnBike;
        private static float _mineAt, _pendingAt, _claimAt, _hopOffAt, _boardingAt, _seatLeftAt = -100f, _sentAt, _warnAt, _scanAt = -100f;
        private static int _nRequests, _nGrants, _nRefusals, _nStates, _nClaims;

        private static int Me => CoopNet.IsHost ? CoopNet.HostPlayerId : CoopNet.MyPlayerId;
        internal static int PlayerIdOf(int peerKey) => CoopNet.IsHost ? CoopNet.AssignedPlayerId(peerKey) : CoopNet.HostPlayerId;

        private static bool Linked => CoopNet.IsRunning && CoopNet.HasPeer && SceneSync.SameScene
            && !SceneSync.LoadingLocally && !SaveSync.LoadInFlight && !SaveSync.Loading;

        private static bool Valid(int color) => color >= 0 && color < Colors;

        private static string Name(int color) => ((BicycleMovement.BikeColor)color).ToString().ToLowerInvariant();

        // ---- world objects ----

        private static void Scan()
        {
            Array.Clear(_world, 0, Colors);
            _hasBikes = false;
            _scanAt = Time.realtimeSinceStartup;
            foreach (var io in Object.FindObjectsOfType<InteractionObject>(true))
            {
                if (io == null || io.objectType != InteractionObject.ObjectType.bicycle) continue;
                int color = (int)io.bikeColor;
                if (!Valid(color) || _world[color] != null) continue;
                _world[color] = io;
                _hasBikes = true;
            }
        }

        private static InteractionObject World(int color, bool force = false)
        {
            if (force || (_world[color] == null && Time.realtimeSinceStartup - _scanAt >= (_hasBikes ? 0.5f : 5f))) Scan();
            var io = _world[color];
            return io != null ? io : null;
        }

        private static void SetSolid(InteractionObject io, bool on)
        {
            var box = io.GetComponent<BoxCollider>();
            if (box != null) box.enabled = on;
            var obstacle = io.GetComponent<NavMeshObstacle>();
            if (obstacle != null) obstacle.enabled = on;
            io.enabled = on;
        }

        private static void Lock(int color)
        {
            var io = World(color);
            if (io == null || (_locked[color] && _lockedIo[color] == io)) return;
            SetSolid(io, false);
            _locked[color] = true;
            _lockedIo[color] = io;
            _glides[color].Active = false;
        }

        private static void Unlock(int color)
        {
            var io = _lockedIo[color];
            WholeBox(color, io);
            _locked[color] = false;
            _lockedIo[color] = null;
            if (io != null)
            {
                SetSolid(io, true);
                io.gameObject.layer = InteractableLayer;
            }
            Freed?.Invoke(color);
        }

        // The offered seat: rack and rear wheel only. The whole box reaches the rider's chest and would stop bullets.
        private static readonly Vector3 SeatBoxCenter = new Vector3(0f, -0.6f, -0.8f), SeatBoxSize = new Vector3(0.5f, 0.95f, 0.9f);
        private static readonly (Vector3 Center, Vector3 Size)?[] _wholeBox = new (Vector3, Vector3)?[Colors];

        // Not a trigger: the game's interaction scan does not see those.
        private static void IgnorePlayer(BoxCollider box, bool on)
        {
            var pm = PlayerMovement.instance;
            var cc = pm != null ? pm.playerController : null;
            if (cc != null) Physics.IgnoreCollision(cc, box, on);
        }

        internal static bool SeatOffered(int color) => Valid(color) && _locked[color] && _lockedIo[color] != null && _lockedIo[color].enabled;

        private static void ShowSeatBox(int color, BoxCollider box)
        {
            IgnorePlayer(box, true);
            if (_wholeBox[color].HasValue) return;
            _wholeBox[color] = (box.center, box.size);
            Vector3 scale = box.transform.lossyScale;
            box.center = new Vector3(SeatBoxCenter.x / scale.x, SeatBoxCenter.y / scale.y, SeatBoxCenter.z / scale.z);
            box.size = new Vector3(SeatBoxSize.x / scale.x, SeatBoxSize.y / scale.y, SeatBoxSize.z / scale.z);
        }

        private static void WholeBox(int color, InteractionObject io)
        {
            var whole = _wholeBox[color];
            _wholeBox[color] = null;
            var box = io != null ? io.GetComponent<BoxCollider>() : null;
            if (box == null) return;
            if (!whole.HasValue) return;
            (box.center, box.size) = whole.Value;
            IgnorePlayer(box, false);
        }

        /// <summary>The free seat of a ridden bike can be aimed at like the parked bike, but nothing bumps into it.</summary>
        private static void OfferSeat(int color)
        {
            var io = _lockedIo[color];
            if (io == null) return;
            bool offer = CanBoard(color);
            var box = io.GetComponent<BoxCollider>();
            // the game switches only the interaction off after a press, so look at both
            if (box == null || (io.enabled == offer && box.enabled == offer)) return;
            if (offer) io.gameObject.layer = InteractableLayer;
            box.enabled = offer;
            if (offer) ShowSeatBox(color, box);   // after enabling: a collider that was off forgets what it ignores
            io.enabled = offer;
        }

        private static bool CanBoard(int color)
        {
            var entry = _table[color];
            var player = Player.instance;
            var pm = PlayerMovement.instance;
            var bm = BicycleMovement.instance;
            if (BikePassenger.IsDisabled || !Linked || player == null || pm == null || bm == null) return false;
            if (entry.Rider == None || entry.Rider == Me || entry.Passenger != None || !_locked[color]) return false;
            if (BikePassenger.Riding || _boarding != None || _mine != None || _pending != None) return false;
            if (pm.isBikeMode || bm.isHopping || pm.isBitten || pm.isOnLadder || player.IsDead || DownedState.IsDowned) return false;
            if (Mathf.Abs(DollBike.SpeedOf(color)) >= BoardSpeed) return false;
            var io = _lockedIo[color];
            return io != null && (io.transform.position - player.transform.position).sqrMagnitude <= BoardReach * BoardReach;
        }

        private static void Enable(int color)
        {
            if (_locked[color]) return;
            var io = World(color, true);
            if (io != null) io.enabled = true;
        }

        private static void StartGlide(int color, InteractionObject io)
        {
            var t = io.transform;
            _glides[color] = new Glide { Active = true, From = t.position, FromRot = t.rotation, Start = Time.realtimeSinceStartup };
        }

        private static void RunGlides()
        {
            for (int color = 0; color < Colors; color++)
            {
                if (!_glides[color].Active) continue;
                var io = World(color);
                if (io == null || _locked[color]) { _glides[color].Active = false; continue; }
                var glide = _glides[color];
                var entry = _table[color];
                float t = Mathf.Clamp01((Time.realtimeSinceStartup - glide.Start) / GlideTime);
                float k = Mathf.SmoothStep(0f, 1f, t);
                io.transform.SetPositionAndRotation(Vector3.Lerp(glide.From, entry.Pos, k), Quaternion.Slerp(glide.FromRot, entry.Rot, k));
                if (t >= 1f) _glides[color].Active = false;
            }
        }

        // ---- the local rider ----

        /// <summary>HopOnBike is about to run. True = handled here, the original must not run.</summary>
        internal static bool OnHopOn(IntPtr self, IntPtr bike, int color)
        {
            if (IsDisabled || !CoopNet.IsRunning || !Valid(color)) return false;
            var pm = PlayerMovement.instance;
            var bm = BicycleMovement.instance;
            if (pm == null || bm == null || pm.isBikeMode || bm.isHopping) return false;
            // the caller disables the bike right after we return, so it is enabled again in the next Tick
            var entry = _table[color];
            if (BikePassenger.Riding) return true;
            if (CanBoard(color))
            {
                BoardSeat(color);
                return true;
            }
            if (DownedState.IsDowned || (Linked && entry.Rider != None && entry.Rider != Me))
            {
                _reenable.Add(color);
                return true;
            }
            if (!CoopNet.IsHost && Linked)
            {
                if (_pending != None)
                {
                    if (_pending != color) _reenable.Add(color);
                    return true;
                }
                _pending = color;
                _pendingAt = Time.realtimeSinceStartup;
                var t = new Transform(bike);
                _nRequests++;
                SendRequest(Mount, color, t.position, t.rotation);
                return true;
            }
            BikeDetours.CallOriginal(self, bike, color);
            // a throw from here on must not make the shim hop a second time
            try { if (bm.isHopping) BeginMine(color); }
            catch (Exception e) { MelonLogger.Warning("[bike] hop on threw: " + e.Message); }
            return true;
        }

        private static void BoardSeat(int color)
        {
            if (CoopNet.IsHost)
            {
                _table[color].Passenger = Me;
                _table[color].PassengerKey = None;
                BroadCast();
                BikePassenger.Begin(color);
                return;
            }
            _boarding = color;
            _boardingAt = Time.realtimeSinceStartup;
            _nRequests++;
            SendRequest(Board, color, Vector3.zero, Quaternion.identity);
        }

        /// <summary>The local player got off the back of this bike.</summary>
        internal static void LeaveSeat(int color)
        {
            if (!Valid(color)) return;
            _seatLeftAt = Time.realtimeSinceStartup;
            var entry = _table[color];
            if (entry.Passenger == Me) entry.Passenger = entry.PassengerKey = None;
            if (CoopNet.IsHost) BroadCast();
            else if (Linked) SendRequest(Leave, color, Vector3.zero, Quaternion.identity);
        }

        /// <summary>The table decides who sits on the back; take the local player on or off accordingly.</summary>
        private static void TickSeat(float now)
        {
            if (_boarding != None && now - _boardingAt > PendingTimeout) _boarding = None;
            if (BikePassenger.Riding && Linked && _table[BikePassenger.Color].Passenger != Me)
                BikePassenger.End(true, "the ride is over");
            BikePassenger.Tick(Linked);
        }

        private static void ClearRider(Entry entry)
        {
            entry.Rider = entry.PeerKey = None;
            entry.Passenger = entry.PassengerKey = None;
        }

        private static void BeginMine(int color)
        {
            _mine = color;
            _mounted = false;
            _mineAt = Time.realtimeSinceStartup;
            if (CoopNet.IsHost) HostRides(color);
        }

        private static void HostRides(int color)
        {
            var entry = _table[color];
            entry.Rider = Me;
            entry.PeerKey = None;
            entry.Known = true;
            BroadCast();
        }

        private static void ReleaseMine(Vector3 pos, Quaternion rot)
        {
            int color = _mine;
            _mine = None;
            _mounted = false;
            var entry = _table[color];
            if (CoopNet.IsHost)
            {
                ClearRider(entry);
                entry.Known = true;
                entry.Pos = pos;
                entry.Rot = rot;
                _glides[color].Active = false;
                BroadCast();
                return;
            }
            if (Linked) SendRequest(Release, color, pos, rot);
            if (entry.Rider == None || entry.Rider == Me)
            {
                ClearRider(entry);
                entry.Pos = pos;
                entry.Rot = rot;
            }
            _releasedAt[color] = Time.realtimeSinceStartup;
        }

        private static void PoseOf(InteractionObject io, BicycleMovement bm, out Vector3 pos, out Quaternion rot)
        {
            var t = io != null ? io.transform : null;
            pos = t != null ? t.position : bm.transform.position;
            rot = t != null ? t.rotation : bm.bikeParent.rotation;
        }

        private static void TickRider(float now)
        {
            var pm = PlayerMovement.instance;
            var bm = BicycleMovement.instance;
            if (pm == null || bm == null) return;

            if (pm.isBikeMode)
            {
                int color = (int)bm.currentBikeColor;
                if (Valid(color) && _mine != color)
                {
                    _mine = color;
                    _mounted = true;
                    if (CoopNet.IsHost) HostRides(color);
                }
                if (_mine != None) _mounted = true;
            }

            if (_mine != None && _mounted && !pm.isBikeMode)
            {
                // the game has just created the parked bike
                PoseOf(World(_mine, true), bm, out var pos, out var rot);
                ReleaseMine(pos, rot);
            }
            else if (_mine != None && !_mounted && !bm.isHopping && now - _mineAt > 0.3f)
            {
                int color = _mine;
                PoseOf(World(color, true), bm, out var pos, out var rot);
                ReleaseMine(pos, rot);
                Enable(color);
            }

            if (_mine != None && _mounted && !CoopNet.IsHost && Linked && _table[_mine].Rider != Me && now - _claimAt >= 2f)
            {
                _claimAt = now;
                _nClaims++;
                SendRequest(Claim, _mine, bm.transform.position, bm.bikeParent.rotation);
            }

            TickDowned(pm, bm, now);
        }

        private static void TickDowned(PlayerMovement pm, BicycleMovement bm, float now)
        {
            bool downed = DownedState.IsDowned;
            if (!downed) _downedOnBike = false;
            else if (!_wasDowned) _downedOnBike = pm.isBikeMode || bm.isHopping;
            _wasDowned = downed;
            if (!downed) return;

            if (pm.isBikeMode)
            {
                if (!bm.isHopping && now - _hopOffAt >= 1f)
                {
                    _hopOffAt = now;
                    bm.currentSpeed = 0f;
                    bm.moveInput = Vector2.zero;
                    bm.HopOffBike();
                }
                if (pm.isBikeMode)
                {
                    bm.moveInput = Vector2.zero;
                    bm.currentSpeed = 0f;
                }
            }
            else if (_downedOnBike && !bm.isHopping && pm.canMove) pm.canMove = false;   // the get-off hop gives movement back
        }

        /// <summary>The host named us for the bike we asked for.</summary>
        private static void Grant(int color)
        {
            var io = World(color, true);
            var pm = PlayerMovement.instance;
            var bm = BicycleMovement.instance;
            var player = Player.instance;
            if (io != null && pm != null && bm != null && player != null && !player.IsDead && !DownedState.IsDowned
                && !pm.isBikeMode && !bm.isHopping)
            {
                BikeDetours.CallOriginal(bm.Pointer, io.transform.Pointer, color);
                if (bm.isHopping)
                {
                    io.enabled = false;   // as after a direct press
                    BeginMine(color);
                    return;
                }
            }
            var entry = _table[color];
            var pos = io != null ? io.transform.position : entry.Pos;
            var rot = io != null ? io.transform.rotation : entry.Rot;
            SendRequest(Release, color, pos, rot);
            entry.Rider = None;
            _releasedAt[color] = Time.realtimeSinceStartup;
            if (io != null) io.enabled = true;
        }

        // ---- tick ----

        internal static void Tick()
        {
            if (IsDisabled) return;
            if (!CoopNet.IsRunning && !Holding()) return;
            try
            {
                float now = Time.realtimeSinceStartup;

                if (_reenable.Count > 0)
                {
                    foreach (int color in _reenable) Enable(color);
                    _reenable.Clear();
                }

                TickRider(now);

                if (_pending != None && now - _pendingAt > PendingTimeout)
                {
                    int color = _pending;
                    _pending = None;
                    Enable(color);
                }

                TickRemote();
                TickSeat(now);
                RunGlides();

                if (CoopNet.IsHost && Linked && (_dirty || (now - _sentAt >= StateInterval && HasBikes()))) BroadCast();
            }
            catch (Exception e)
            {
                if (Time.realtimeSinceStartup - _warnAt < 5f) return;
                _warnAt = Time.realtimeSinceStartup;
                MelonLogger.Warning("[bike] tick threw: " + e.Message);
            }
        }

        private static bool Holding()
        {
            if (_mine != None || _pending != None || _reenable.Count > 0 || BikePassenger.Riding) return true;
            foreach (bool locked in _locked)
                if (locked) return true;
            return false;
        }

        private static bool HasBikes()
        {
            for (int color = 0; color < Colors; color++)
                if (World(color) != null) return true;
            return false;
        }

        private static void TickRemote()
        {
            bool apart = SceneSync.Apart, same = SceneSync.SameScene && CoopNet.HasPeer;
            bool loading = SceneSync.LoadingLocally || SaveSync.LoadInFlight;
            for (int color = 0; color < Colors; color++)
            {
                var entry = _table[color];
                if (apart && CoopNet.IsHost && entry.Rider != None && entry.Rider != Me)
                {
                    ClearRider(entry);
                    var io = World(color);
                    if (io != null)
                    {
                        entry.Pos = io.transform.position;
                        entry.Rot = io.transform.rotation;
                    }
                    _dirty = true;
                }
                if (apart && CoopNet.IsHost && entry.Passenger != None && entry.Passenger != Me)
                {
                    entry.Passenger = entry.PassengerKey = None;
                    _dirty = true;
                }
                if (same && entry.Known && entry.Rider != None && entry.Rider != Me && color != _mine)
                {
                    // the new level's bike can be there before the table is cleared: it must not be locked for the old rider
                    if (!loading)
                    {
                        Lock(color);
                        OfferSeat(color);
                    }
                }
                else if (_locked[color]) Unlock(color);
            }
        }

        // ---- network ----

        private static void SendRequest(byte action, int color, Vector3 pos, Quaternion rot)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.BikeRequest);
            w.Put(SaveSync.WorldRound);
            w.Put(action);
            w.Put(color);
            WritePose(w, pos, rot);
            CoopNet.SendBikeRequest(w);
        }

        private static void WritePose(NetDataWriter w, Vector3 pos, Quaternion rot)
        {
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            w.Put(rot.x); w.Put(rot.y); w.Put(rot.z); w.Put(rot.w);
        }

        private static bool ReadPose(NetDataReader r, out Vector3 pos, out Quaternion rot)
        {
            pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
            rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
            return float.IsFinite(pos.x) && float.IsFinite(pos.y) && float.IsFinite(pos.z)
                && float.IsFinite(rot.x) && float.IsFinite(rot.y) && float.IsFinite(rot.z) && float.IsFinite(rot.w);
        }

        private static void BroadCast()
        {
            if (!CoopNet.IsHost) return;
            if (!Linked) { _dirty = true; return; }
            var colors = new List<int>(Colors);
            for (int color = 0; color < Colors; color++)
            {
                var entry = _table[color];
                var io = World(color);
                if (entry.Rider == None)
                {
                    if (io == null) continue;
                    if (!_glides[color].Active)
                    {
                        entry.Pos = io.transform.position;
                        entry.Rot = io.transform.rotation;
                    }
                }
                entry.Known = true;
                colors.Add(color);
            }
            var w = new NetDataWriter();
            w.Put((byte)PacketType.BikeState);
            w.Put(colors.Count);
            foreach (int color in colors)
            {
                var entry = _table[color];
                w.Put(color);
                w.Put(entry.Rider);
                w.Put(entry.Passenger);
                WritePose(w, entry.Pos, entry.Rot);
            }
            CoopNet.SendBikeState(w);
            _dirty = false;
            _sentAt = Time.realtimeSinceStartup;
        }

        internal static void OnRequest(NetDataReader r, int peerId)
        {
            try
            {
                int round = r.GetInt();
                byte action = r.GetByte();
                int color = r.GetInt();
                bool finite = ReadPose(r, out var pos, out var rot);
                if (IsDisabled || !CoopNet.IsHost || !finite || !Valid(color)
                    || SaveSync.IsStaleClientWorld(round) || !SceneSync.SameScene) return;
                int id = CoopNet.AssignedPlayerId(peerId);
                if (id < 0) return;
                _nRequests++;
                var entry = _table[color];
                bool free = entry.Rider == None || entry.Rider == id;
                if (action == Mount)
                {
                    if (free && _mine != color && World(color, true) != null)
                    {
                        Take(entry, id, peerId);
                        _glides[color].Active = false;
                        _nGrants++;
                    }
                    else _nRefusals++;
                }
                else if (action == Claim)
                {
                    if (free)
                    {
                        Take(entry, id, peerId);
                        _nClaims++;
                    }
                    else _nRefusals++;
                }
                else if (action == Board)
                {
                    if (!BikePassenger.IsDisabled && entry.Rider != None && entry.Rider != id && entry.Passenger == None && !IsRiding(id))
                    {
                        entry.Passenger = id;
                        entry.PassengerKey = peerId;
                        _nGrants++;
                        if (entry.Rider == Me) DollBike.SeatSound(true);
                    }
                    else _nRefusals++;
                }
                else if (action == Leave)
                {
                    if (entry.Passenger == id)
                    {
                        entry.Passenger = entry.PassengerKey = None;
                        if (entry.Rider == Me) DollBike.SeatSound(false);
                    }
                }
                else if ((action == Release || action == Disown) && entry.Rider == id)
                {
                    ClearRider(entry);
                    if (_locked[color]) Unlock(color);
                    var io = action == Release ? World(color, true) : null;
                    if (io != null)
                    {
                        entry.Pos = pos;
                        entry.Rot = rot;
                        StartGlide(color, io);
                    }
                }
                BroadCast();   // the answer to a refused request is the current table
            }
            catch (Exception e) { MelonLogger.Warning($"[bike] request from {peerId} threw: " + e.Message); }
        }

        private static void Take(Entry entry, int id, int peerId)
        {
            if (entry.Rider != id) ClearRider(entry);
            entry.Rider = id;
            entry.PeerKey = peerId;
            entry.Known = true;
        }

        internal static void OnState(NetDataReader r)
        {
            try
            {
                int count = r.GetInt();
                if (IsDisabled || count < 0 || count > Colors) return;
                var states = new (int Color, int Rider, int Passenger, Vector3 Pos, Quaternion Rot)[count];
                for (int i = 0; i < count; i++)
                {
                    int color = r.GetInt();
                    int rider = r.GetInt();
                    int passenger = r.GetInt();
                    if (!ReadPose(r, out var pos, out var rot) || !Valid(color)) return;
                    states[i] = (color, rider, passenger, pos, rot);
                }
                if (!Linked) return;
                _nStates++;
                foreach (var state in states)
                {
                    ApplySeat(state.Color, state.Rider, state.Passenger);
                    Apply(state.Color, state.Rider, state.Pos, state.Rot);
                }
            }
            catch (Exception e) { MelonLogger.Warning("[bike] state threw: " + e.Message); }
        }

        private static void ApplySeat(int color, int rider, int passenger)
        {
            var entry = _table[color];
            if (entry.Passenger != passenger && rider == Me && _mine == color) DollBike.SeatSound(passenger != None);
            entry.Passenger = passenger;
            float now = Time.realtimeSinceStartup;
            // an empty seat is no answer yet: the regular update may have been under way before the host got the request
            if (_boarding == color && (passenger != None || rider == None))
            {
                _boarding = None;
                if (passenger == Me && !DownedState.IsDowned) BikePassenger.Begin(color);
            }
            if (passenger != Me || (BikePassenger.Riding && BikePassenger.Color == color) || now - _seatLeftAt <= 2f) return;
            _seatLeftAt = now;
            SendRequest(Leave, color, Vector3.zero, Quaternion.identity);
        }

        private static void Apply(int color, int rider, Vector3 pos, Quaternion rot)
        {
            var entry = _table[color];
            entry.Rider = rider;
            entry.Known = true;
            if (_pending == color && rider != None)
            {
                _pending = None;
                if (rider == Me) Grant(color);
                else _reenable.Add(color);
                return;
            }
            if (color == _mine) return;
            if (rider == Me)
            {
                float now = Time.realtimeSinceStartup;
                if (_pending == None && now - _releasedAt[color] > 2f && now - _disownedAt[color] >= 2f)
                {
                    _disownedAt[color] = now;
                    SendRequest(Disown, color, entry.Pos, entry.Rot);
                }
                return;
            }
            if (rider != None) return;

            entry.Pos = pos;
            entry.Rot = rot;
            var io = World(color) ?? World(color, true);
            if (io == null) { Spawn(color, pos, rot); return; }
            var t = io.transform;
            if (!_locked[color] && (t.position - pos).sqrMagnitude <= 0.02f * 0.02f && Quaternion.Angle(t.rotation, rot) <= 1f) return;
            if (_locked[color]) Unlock(color);
            StartGlide(color, io);
        }

        private static void Spawn(int color, Vector3 pos, Quaternion rot)
        {
            var bm = BicycleMovement.instance;
            var prefabs = bm != null ? bm.bikePrefabs : null;
            if (prefabs == null || color >= prefabs.Count || prefabs[color] == null) return;
            var go = Object.Instantiate(prefabs[color], pos, rot);
            go.layer = InteractableLayer;
            _world[color] = go.GetComponent<InteractionObject>();
            _hasBikes = true;
        }

        internal static void HostOnPeerLeft(int peerKey)
        {
            if (IsDisabled || !CoopNet.IsHost) return;
            foreach (var entry in _table)
            {
                if (entry.Passenger != None && entry.PassengerKey == peerKey)
                {
                    entry.Passenger = entry.PassengerKey = None;
                    _dirty = true;
                }
                if (entry.Rider == None || entry.PeerKey != peerKey) continue;
                ClearRider(entry);
                _dirty = true;
            }
        }

        // ---- lifecycle ----

        private static void Forget()
        {
            for (int color = 0; color < Colors; color++)
            {
                _table[color] = new Entry();
                _world[color] = _lockedIo[color] = null;
                _locked[color] = false;
                _glides[color] = default;
                _releasedAt[color] = _disownedAt[color] = -100f;
            }
            _reenable.Clear();
            _mine = _pending = _boarding = None;
            _seatLeftAt = -100f;
            _mounted = _hasBikes = _dirty = _wasDowned = _downedOnBike = false;
            _scanAt = -100f;
        }

        internal static void OnSceneInitialized()
        {
            if (IsDisabled) return;
            BikePassenger.End(false, "new level");
            for (int color = 0; color < Colors; color++)
                if (_locked[color]) Unlock(color);
            Forget();
        }

        internal static void OnSessionEnded()
        {
            if (IsDisabled) return;
            try
            {
                BikePassenger.End(true, "session over");
                for (int color = 0; color < Colors; color++)
                    if (_locked[color]) Unlock(color);
                if (_pending != None) Enable(_pending);
                foreach (int color in _reenable) Enable(color);
            }
            catch (Exception e) { MelonLogger.Warning("[bike] session end threw: " + e.Message); }
            Forget();
            _nRequests = _nGrants = _nRefusals = _nStates = _nClaims = 0;
        }

        internal static int RiderOf(int color) => Valid(color) ? _table[color].Rider : None;

        /// <summary>The bike this player sits on the back of, or -1.</summary>
        internal static int PassengerColor(int playerId)
        {
            if (playerId == None) return None;
            for (int color = 0; color < Colors; color++)
                if (_table[color].Passenger == playerId && _table[color].Rider != None) return color;
            return None;
        }

        /// <summary>True while somebody sits on the back of the local player's bike.</summary>
        internal static bool Carrying => _mine != None && _mounted && _table[_mine].Passenger != None;

        /// <summary>True if this teammate and the local player are on the same bike.</summary>
        internal static bool SharesBike(int playerId)
        {
            if (playerId == None) return false;
            foreach (var entry in _table)
            {
                if (entry.Rider == None || entry.Passenger == None) continue;
                if ((entry.Rider == Me && entry.Passenger == playerId) || (entry.Passenger == Me && entry.Rider == playerId)) return true;
            }
            return false;
        }

        /// <summary>Where a bike with a rider is in this frame, on this machine.</summary>
        internal static bool PoseOfRidden(int color, out Vector3 pos, out Quaternion rot)
        {
            pos = default;
            rot = Quaternion.identity;
            if (!Valid(color)) return false;
            int rider = _table[color].Rider;
            if (rider == None) return false;
            if (rider == Me)
            {
                var bm = BicycleMovement.instance;
                if (bm == null || _mine != color || !_mounted) return false;
                pos = bm.transform.position;
                rot = bm.bikeParent.rotation;
                return true;
            }
            var bike = RiddenBy(rider, color);
            if (bike == null || !DollBike.Shown(color)) return false;
            pos = bike.position;
            rot = bike.rotation;
            return true;
        }

        /// <summary>True while the table has this player on any bike, in front or on the back.</summary>
        internal static bool IsRiding(int playerId)
        {
            foreach (var entry in _table)
                if (playerId != None && (entry.Rider == playerId || (entry.Passenger == playerId && entry.Rider != None))) return true;
            return false;
        }

        /// <summary>The bike object a teammate is riding, or null.</summary>
        internal static Transform RiddenBy(int playerId, int color)
        {
            if (!Valid(color) || _table[color].Rider != playerId || !_locked[color] || color == _mine) return null;
            var io = World(color);
            return io != null ? io.transform : null;
        }

        private static string BoxOf(int color)
        {
            var box = _world[color] != null ? _world[color].GetComponent<BoxCollider>() : null;
            return box != null ? $"on={box.enabled} trigger={box.isTrigger} c={box.center} s={box.size} scale={box.transform.lossyScale}" : null;
        }

        internal static Dictionary<string, object> Bench()
        {
            var table = new Dictionary<string, object>();
            for (int color = 0; color < Colors; color++)
            {
                var entry = _table[color];
                table[Name(color)] = new Dictionary<string, object>
                {
                    ["rider"] = entry.Rider, ["passenger"] = entry.Passenger, ["offered"] = SeatOffered(color), ["box"] = BoxOf(color), ["pos"] = new[] { entry.Pos.x, entry.Pos.y, entry.Pos.z }, ["locked"] = _locked[color],
                };
            }
            return new Dictionary<string, object>
            {
                ["disabled"] = IsDisabled, ["linked"] = Linked, ["me"] = Me,
                ["mine"] = _mine != None ? Name(_mine) : null, ["pending"] = _pending != None ? Name(_pending) : null,
                ["table"] = table, ["doll"] = DollBike.Bench(), ["passenger"] = BikePassenger.Bench(), ["seated"] = PlayerSync.SeatBench(),
                ["requests"] = _nRequests, ["grants"] = _nGrants, ["refusals"] = _nRefusals,
                ["states"] = _nStates, ["claims"] = _nClaims,
            };
        }
    }
}
