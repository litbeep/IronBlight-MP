using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Il2Cpp;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

// Elevator sync (docs/sync-gotchas.md "World state"). The elevator car is moved by a LeanTween started in the
// private InteractionObject.StartElevator and carries the LOCAL player by parenting; nothing else about it is
// saved or synced by the game. Design:
//   * host-authoritative, a dedicated channel: ElevatorRequest (client -> host), ElevatorState (host -> client);
//   * a native detour on StartElevator (Hooks/ElevatorDetours.cs) detects a vanilla departure; the peer replays it
//     as an EXPLICIT move driven from our tick (same easing as vanilla), never by calling StartElevator;
//   * rider = a local player parented to the car AND standing in its footprint (the game never unparents);
//   * exit rule: a player is never left inside a car across a disconnect, a reload or a rejoin.
// Kill-switch: IBMP_NO_ELEVATOR_SYNC=1.
namespace IronBlightMP.Sync
{
    internal static class ElevatorSync
    {
        private static int _dis = -1;
        internal static bool Disabled
        {
            get { if (_dis < 0) _dis = ModEntry.NoElevatorSync ? 1 : 0; return _dis == 1; }
        }

        private static void Log(string m) => MelonLogger.Msg("[elevator] " + m);
        private static void Warn(string m) => MelonLogger.Warning("[elevator] " + m);

        // ---- model ----
        internal sealed class Btn { public InteractionObject Io; public int[] LocalToCanon; public int[] CanonToLocal; }

        internal sealed class Move
        {
            public Vector3 From, To; public int FromIdx, ToIdx; public float T0, Dur; public int Rev;
            public bool OwnInUse, OwnShake, OwnNoScan, HostBroadcast;
        }

        internal sealed class VMove
        {
            public int FromIdx, ToIdx, Rev; public Vector3 To, Last; public float Started, Max;
            public int Still; public bool HostOwned, Requested, Adopted;
        }

        internal struct Msg
        {
            public int Epoch, Rev; public byte Phase, Flags; public string CarKey, FloorKey, FromKey; public float Elapsed, At;
        }

        internal sealed class Car
        {
            public string Key; public GameObject Go; public Transform T;
            public List<Transform> Floors = new List<Transform>(); public List<string> FloorKeys = new List<string>();
            public List<Btn> Buttons = new List<Btn>(); public List<InteractionObject> Doors = new List<InteractionObject>(); public List<int> DoorFloor = new List<int>();
            public QueueReq Queue;
            public bool HasBounds; public Vector3 BMin, BMax;
            public int Epoch = -1, Rev, FloorIdx = -1; public byte Phase = 1;
            public Move M; public VMove V; public Msg? Deferred; public string ExitWhy;
            public int ProbeTo = -1; public float ProbeUntil; public Vector3 ProbePos;
            public readonly Dictionary<int, Vector3> Exit = new Dictionary<int, Vector3>();
        }

        internal sealed class QueueReq { public int From, To, PeerId; public string Why; public float Deadline; }

        internal struct StartCtx { public bool Valid, Skip, PreInUse; public Car Car; public int FromIdx; }

        private static readonly List<Car> _cars = new List<Car>();
        private static readonly Dictionary<string, Car> _byKey = new Dictionary<string, Car>();
        private static readonly Dictionary<int, Car> _carById = new Dictionary<int, Car>();
        private static readonly List<InteractionObject> _allDoors = new List<InteractionObject>();
        private static bool _indexed; private static string _indexScene; private static float _indexNotBefore;
        private static int _epoch;
        private static readonly Dictionary<string, Msg> _pending = new Dictionary<string, Msg>();

        private static bool _snapPending, _hadPeer, _wasSame;
        private static float _peerLostAt = -1f, _exitArm;
        private static Transform _home; private static bool _homeKnown;

        // ---- gates ----
        private static bool CanSync => CoopNet.IsRunning && CoopNet.HasPeer && SceneSync.SameScene && !SaveSync.Loading && !SceneSync.LoadingLocally;
        private static bool CanSyncRx => CoopNet.IsClient && SceneSync.SameScene && !SaveSync.Loading && !SceneSync.LoadingLocally;

        // ================= lifecycle =================

        /// <summary>ModEntry.OnSceneWasInitialized (after SceneSync.NotifyLocalScene).</summary>
        public static void OnSceneInit()
        {
            if (Disabled) return;
            try
            {
                foreach (var c in _cars) if (c.M != null) UndoOwned(c.M);
                _cars.Clear(); _byKey.Clear(); _carById.Clear(); _allDoors.Clear();
                _indexed = false; _indexNotBefore = Time.time + 1.5f;
                _epoch++;
                _exitArm = CoopNet.IsRunning ? Time.time : 0f;
                _snapPending = CoopNet.IsHost;
                _home = null; _homeKnown = false;
            }
            catch (Exception e) { Warn("OnSceneInit threw: " + e.Message); }
        }

        /// <summary>A coordinated load was released (client: LoadRelease received; host: LoadRelease sent / local release).</summary>
        public static void OnLoadReleased()
        {
            if (Disabled) return;
            _exitArm = CoopNet.IsRunning ? Time.time : 0f;
            if (CoopNet.IsHost) _snapPending = true;
        }

        /// <summary>CoopNet.Stop: the session ends now; a rider must end up outside.</summary>
        public static void OnSessionEnding()
        {
            if (Disabled) return;
            try
            {
                _hadPeer = false; _peerLostAt = -1f; _snapPending = false; _pending.Clear();
                MarkRidersForExit("session ended");
                foreach (var c in _cars) { c.Epoch = -1; c.Deferred = null; c.Queue = null; }
            }
            catch (Exception e) { Warn("OnSessionEnding threw: " + e.Message); }
        }

        private static void MarkRidersForExit(string why)
        {
            foreach (var c in _cars)
                if (c.ExitWhy == null && IsInside(c)) { c.ExitWhy = why; Log($"local player is riding '{c.T.name}': will be placed outside ({why})"); }
        }

        // ================= tick =================
        public static void Tick()
        {
            if (Disabled) return;
            try
            {
                TickIndex();
                if (!_indexed) return;
                DropDestroyedCars();   // scene unloading (or a car destroyed by the game): forget just those cars
                TrackHome();
                TickPeers();
                foreach (var c in _cars)
                {
                    if (c.T == null) continue;   // scene unloading: the car is already destroyed
                    TickProbe(c);
                    if (c.M != null || c.V != null) DetachNonRider(c);   // e.g. a cutscene moved a rider out mid-ride
                    TickMove(c);
                    TickVanilla(c);
                    TickQueue(c);
                    TickExit(c);
                }
                TickPending();
                TickSnapshot();
                TickExitCheck();
            }
            catch (Exception e) { Warn("tick threw: " + e); }
        }

        private static void DropDestroyedCars()
        {
            for (int i = _cars.Count - 1; i >= 0; i--)
            {
                var c = _cars[i];
                if (c.T != null) continue;
                _cars.RemoveAt(i);
                if (c.Key != null) _byKey.Remove(c.Key);
                foreach (var kv in new List<KeyValuePair<int, Car>>(_carById)) if (kv.Value == c) _carById.Remove(kv.Key);
            }
        }

        private static void TickIndex()
        {
            if (_indexed || Time.time < _indexNotBefore) return;
            string s = SceneSync.LocalScene;
            if (string.IsNullOrEmpty(s) || s == "MainMenu") { _indexed = true; _indexScene = s; return; }
            if (Player.instance == null) return;
            BuildIndex();
        }

        private static void TickPeers()
        {
            bool hp = CoopNet.IsRunning && CoopNet.HasPeer;
            if (hp && !_hadPeer) { _hadPeer = true; _peerLostAt = -1f; if (CoopNet.IsHost) _snapPending = true; }
            else if (!hp && _hadPeer)
            {
                if (_peerLostAt < 0f) _peerLostAt = Time.time;
                else if (Time.time - _peerLostAt > 1f)
                {
                    _hadPeer = false; _peerLostAt = -1f;
                    MarkRidersForExit("peer lost");
                    foreach (var c in _cars) { c.Epoch = -1; c.Deferred = null; c.Queue = null; }
                }
            }
            else if (hp) _peerLostAt = -1f;
            bool ss = SceneSync.SameScene;
            if (_wasSame && !ss && CoopNet.IsClient) foreach (var c in _cars) { c.Epoch = -1; c.Deferred = null; c.Queue = null; }
            if (ss && !_wasSame && CoopNet.IsHost) _snapPending = true;
            _wasSame = ss;
        }

        private static void TickSnapshot()
        {
            if (!_snapPending || !CoopNet.IsHost) return;
            if (!CanSync) return;
            _snapPending = false;
            SendSnapshots(-1);
        }

        private static void TickPending()
        {
            if (_pending.Count == 0) return;
            var keys = new List<string>(_pending.Keys);
            foreach (var k in keys)
            {
                var m = _pending[k];
                if (Time.time - m.At > 20f) { _pending.Remove(k); Log($"dropped stale queued state for '{ShortKey(k)}'"); continue; }
                if (TryApply(m)) _pending.Remove(k);
            }
        }

        // ================= index =================
        private static void TryBuildNow()
        {
            if (_indexed) return;
            string s = SceneSync.LocalScene;
            if (string.IsNullOrEmpty(s) || s == "MainMenu" || Player.instance == null) return;
            BuildIndex();
        }

        private static void BuildIndex()
        {
            _indexed = true; _indexScene = SceneSync.LocalScene;
            _cars.Clear(); _byKey.Clear(); _carById.Clear(); _allDoors.Clear();
            try
            {
                foreach (var io in UnityEngine.Object.FindObjectsOfType<InteractionObject>(true))
                {
                    if (io == null) continue;
                    if (io.isElevatorDoor) _allDoors.Add(io);
                    if (io.objectType != InteractionObject.ObjectType.elevatorButton) continue;
                    var go = io.elevator;
                    if (go == null) continue;
                    var fl = io.floors;
                    if (fl == null || fl.Count == 0) continue;
                    int id = go.GetInstanceID();
                    if (!_carById.TryGetValue(id, out var car))
                    {
                        car = NewCar(go, fl);
                        if (car == null) continue;
                        if (_byKey.ContainsKey(car.Key)) { Warn($"duplicate car key {ShortKey(car.Key)}: skipped"); continue; }
                        _carById[id] = car; _byKey[car.Key] = car; _cars.Add(car);
                    }
                    AddButton(car, io);
                }
                foreach (var c in _cars)
                {
                    ComputeBounds(c);
                    c.FloorIdx = Nearest(c);
                    c.Epoch = CoopNet.IsClient ? -1 : _epoch;
                    Log($"car '{ShortKey(c.Key)}': {c.Floors.Count} floor(s), {c.Buttons.Count} button(s), {c.Doors.Count} door(s), at floor {c.FloorIdx}, " +
                        (c.HasBounds ? $"footprint {Fmt(c.BMin)}..{Fmt(c.BMax)}" : "footprint fallback"));
                }
            }
            catch (Exception e) { Warn("index build threw: " + e); }
        }

        private static Car NewCar(GameObject go, Il2CppSystem.Collections.Generic.List<Transform> fl)
        {
            var c = new Car { Go = go, T = go.transform, Key = WorldSync.PathKeyOf(go.transform) };
            for (int i = 0; i < fl.Count; i++)
            {
                var f = fl[i];
                if (f == null) { Warn($"car '{go.name}' has a null floor entry: skipped"); return null; }
                c.Floors.Add(f); c.FloorKeys.Add(WorldSync.PathKeyOf(f));
            }
            return c;
        }

        private static void AddButton(Car c, InteractionObject io)
        {
            var fl = io.floors;
            int n = c.Floors.Count;
            var b = new Btn { Io = io, LocalToCanon = new int[fl.Count], CanonToLocal = new int[n] };
            for (int i = 0; i < n; i++) b.CanonToLocal[i] = -1;
            bool ok = fl.Count == n;
            for (int i = 0; i < fl.Count; i++)
            {
                b.LocalToCanon[i] = -1;
                var f = fl[i];
                if (f == null) { ok = false; continue; }
                int fid = f.GetInstanceID();
                for (int k = 0; k < n; k++)
                    if (c.Floors[k].GetInstanceID() == fid) { b.LocalToCanon[i] = k; b.CanonToLocal[k] = i; break; }
                if (b.LocalToCanon[i] != i) ok = false;
            }
            if (!ok) Warn($"button '{io.name}' floor list differs from car '{c.T.name}': translated by transform identity");
            c.Buttons.Add(b);
            var doors = io.elevatorDoors;
            if (doors != null)
                for (int i = 0; i < doors.Count; i++)
                {
                    var d = doors[i];
                    if (d == null) continue;
                    int did = d.GetInstanceID();
                    bool have = false;
                    foreach (var x in c.Doors) if (x != null && x.GetInstanceID() == did) { have = true; break; }
                    if (!have) { c.Doors.Add(d); int best = -1; float dy = float.MaxValue; for (int k = 0; k < n; k++) { float x = Mathf.Abs(c.Floors[k].position.y - d.transform.position.y); if (x < dy) { dy = x; best = k; } } c.DoorFloor.Add(best); }
                }
        }

        private static void ComputeBounds(Car c)
        {
            try
            {
                bool any = false; Vector3 mn = default, mx = default;
                foreach (var col in c.Go.GetComponentsInChildren<Collider>(true))
                {
                    if (col == null || col.isTrigger || !col.enabled || !col.gameObject.activeInHierarchy) continue;
                    var b = col.bounds;
                    var lo = b.min; var hi = b.max;
                    for (int i = 0; i < 8; i++)
                    {
                        var w = new Vector3((i & 1) == 0 ? lo.x : hi.x, (i & 2) == 0 ? lo.y : hi.y, (i & 4) == 0 ? lo.z : hi.z);
                        var l = CarSpace(c.T, w);
                        if (!any) { mn = l; mx = l; any = true; }
                        else { mn = Vector3.Min(mn, l); mx = Vector3.Max(mx, l); }
                    }
                }
                if (any)
                {
                    var sz = mx - mn;
                    if (sz.x > 12f || sz.z > 12f || sz.y > 15f || sz.x < 0.5f || sz.z < 0.5f) { Log($"car '{c.T.name}': collider union {Fmt(sz)} implausible, using the fallback footprint"); any = false; }
                }
                c.HasBounds = any; c.BMin = mn; c.BMax = mx;
            }
            catch (Exception e) { c.HasBounds = false; Warn("footprint failed: " + e.Message); }
        }

        private static Car FindCar(string key) => key != null && _byKey.TryGetValue(key, out var c) ? c : null;

        private static Car CarOfIo(InteractionObject io)
        {
            if (io == null) return null;
            var go = io.elevator;
            return go != null && _carById.TryGetValue(go.GetInstanceID(), out var c) ? c : null;
        }

        // ================= geometry =================
        private static int Nearest(Car c)
        {
            int best = -1; float bd = float.MaxValue;
            for (int i = 0; i < c.Floors.Count; i++)
            {
                var f = c.Floors[i]; if (f == null) continue;
                float d = (f.position - c.T.position).sqrMagnitude;
                if (d < bd) { bd = d; best = i; }
            }
            return best;
        }

        private static bool AtFloor(Car c, int idx) =>
            idx >= 0 && idx < c.Floors.Count && c.Floors[idx] != null && Vector3.Distance(c.T.position, c.Floors[idx].position) < 0.05f;

        private static bool UnderCar(Car c)
        {
            var p = Player.instance;
            return p != null && c.T != null && p.transform.IsChildOf(c.T);
        }

        // Car-relative offset in METRES (rotation only): the Prasnova car transform is scaled (~100x, FBX), so
        // InverseTransformPoint would shrink every distance and make the fallback radius cover the whole level.
        private static Vector3 CarSpace(Transform t, Vector3 world) => Quaternion.Inverse(t.rotation) * (world - t.position);
        /// <summary>Riding dolls: world -> car-relative metres (rotation only, never the car's scale).</summary>
        internal static Vector3 ToCar(Transform car, Vector3 world) => CarSpace(car, world);
        internal static Vector3 FromCar(Transform car, Vector3 local) => car.position + car.rotation * local;

        private static bool InFootprint(Car c, Vector3 world)
        {
            var l = CarSpace(c.T, world);
            if (c.HasBounds)
                return l.x >= c.BMin.x - 0.25f && l.x <= c.BMax.x + 0.25f && l.z >= c.BMin.z - 0.25f && l.z <= c.BMax.z + 0.25f
                    && l.y >= c.BMin.y - 0.5f && l.y <= c.BMax.y + 1f;
            return l.x * l.x + l.z * l.z <= 1.44f && l.y >= -0.25f && l.y <= 3.5f;
        }

        /// <summary>Exit rule / profile capture: rider, or standing inside the car even if not (yet) parented to it.</summary>
        private static bool IsInside(Car c)
        {
            var p = Player.instance;
            if (p == null || c.T == null) return false;
            return IsRider(c) || InFootprint(c, p.transform.position);
        }

        private static bool IsRider(Car c)
        {
            var p = Player.instance;
            if (p == null || c.T == null) return false;
            return p.transform.IsChildOf(c.T) && InFootprint(c, p.transform.position);
        }

        internal static bool LocalRideCar(out Transform car)
        {
            car = null;
            if (Disabled || !_indexed) return false;
            foreach (var c in _cars)
            {
                if (!IsRider(c)) continue;
                car = c.T;
                return true;
            }
            return false;
        }

        internal static Transform CarForDoll(Vector3 nearWorld, bool haveNear)
        {
            if (Disabled || !_indexed) return null;
            if (_cars.Count == 1) return _cars[0].T;
            if (!haveNear) return null;

            Transform nearest = null;
            float bestDistance = float.PositiveInfinity;
            foreach (var c in _cars)
            {
                if (c.T == null) continue;
                float distance = (c.T.position - nearWorld).sqrMagnitude;
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                nearest = c.T;
            }
            return nearest;
        }

        internal static bool InCarFootprint(Transform car, Vector3 world)
        {
            if (car == null || Disabled || !_indexed) return false;
            return _carById.TryGetValue(car.gameObject.GetInstanceID(), out var c) && InFootprint(c, world);
        }

        private static void TrackHome()
        {
            var p = Player.instance;
            if (p == null || _cars.Count == 0) return;
            var par = p.transform.parent;
            if (par == null) { _home = null; _homeKnown = true; return; }
            foreach (var c in _cars) if (c.T != null && par.IsChildOf(c.T)) return;
            _home = par; _homeKnown = true;
        }

        private static Transform GetHome()
        {
            if (_homeKnown) return _home != null ? _home : null;
            try { var g = GameObject.Find("EveryLevelStuff/Player Pivot"); if (g != null) return g.transform; } catch { }
            return null;
        }

        private static void DetachNonRider(Car c)
        {
            var p = Player.instance;
            if (p == null || !UnderCar(c) || InFootprint(c, p.transform.position)) return;
            p.transform.SetParent(GetHome());
            Log($"local player stood outside '{c.T.name}' but was still parented to it: re-parented to '{(p.transform.parent != null ? p.transform.parent.name : "root")}'");
        }

        private static void SetButtonsFloor(Car c, int canonIdx)
        {
            foreach (var b in c.Buttons)
            {
                try { if (b.Io != null && canonIdx >= 0 && canonIdx < b.CanonToLocal.Length && b.CanonToLocal[canonIdx] >= 0) b.Io.currentFloor = b.CanonToLocal[canonIdx]; }
                catch { }
            }
        }

        // ================= explicit move =================
        private static void StartMove(Car c, int toIdx, int rev, bool hostBroadcast, string why, int fromIdx = -1, float elapsed = 0f)
        {
            if (toIdx < 0 || toIdx >= c.Floors.Count || c.Floors[toIdx] == null) return;
            if (c.M != null) { UndoOwned(c.M); c.M = null; }
            var p = Player.instance;
            if (p != null && InFootprint(c, p.transform.position) && !UnderCar(c)) { TrackHome(); p.transform.SetParent(c.T, true); Log("boarded"); }
            DetachNonRider(c);
            var from = fromIdx >= 0 && fromIdx < c.Floors.Count ? c.Floors[fromIdx].position : c.T.position; var to = c.Floors[toIdx].position;
            float dist = Vector3.Distance(from, to);
            float dur = Mathf.Max(dist / 2.5f, 0.75f);
            var m = new Move { From = from, To = to, FromIdx = fromIdx >= 0 ? fromIdx : Nearest(c), ToIdx = toIdx, T0 = Time.time - Mathf.Clamp(elapsed, 0f, dur), Dur = dur, Rev = rev, HostBroadcast = hostBroadcast };
            bool rider = IsRider(c);
            if (rider) TakeRiderFlags(m);
            c.M = m; c.FloorIdx = toIdx;
            SetButtonsFloor(c, toIdx);
            Log($"move '{c.T.name}' -> floor {toIdx} ({why}), {dist:F1} m in {m.Dur:F1} s, rev {rev}, rider={rider}");
        }

        private static void TickMove(Car c)
        {
            var m = c.M;
            if (m == null) return;
            if (c.T == null) { c.M = null; return; }
            float t = Mathf.Clamp01((Time.time - m.T0) / m.Dur);
            float e = 0.5f * (1f - Mathf.Cos(Mathf.PI * t));
            c.T.position = m.From + (m.To - m.From) * e;
            if (t >= 1f) EndMove(c, "arrived");
        }

        private static void EndMove(Car c, string why)
        {
            var m = c.M;
            if (m == null) return;
            c.M = null;
            c.T.position = m.To;
            UndoOwned(m);
            c.FloorIdx = m.ToIdx;
            Log($"move '{c.T.name}' done at floor {m.ToIdx} ({why})");
            if (m.HostBroadcast)
            {
                c.Phase = 1;
                if (CanSync) SendState(c, c.Rev, 1, m.ToIdx, 0, -1);
            }
            if (c.Deferred.HasValue) { var d = c.Deferred.Value; c.Deferred = null; Apply(c, d); }
        }

        private static void TakeRiderFlags(Move m)
        {
            var p = Player.instance;
            if (p == null) return;
            if (!p.isElevatorInUse) { p.isElevatorInUse = true; m.OwnInUse = true; }
            var it = Interaction.instance;
            if (it != null && !it.isNoScan) { it.isNoScan = true; m.OwnNoScan = true; }
            if (!p.isElevatorShake && Shake(p, true)) m.OwnShake = true;
        }

        private static void UndoOwned(Move m)
        {
            var p = Player.instance;
            if (p == null || m == null) return;
            try
            {
                if (m.OwnShake) Shake(p, false);
                if (m.OwnInUse) p.isElevatorInUse = false;
                if (m.OwnNoScan && Interaction.instance != null) Interaction.instance.isNoScan = false;
            }
            catch (Exception e) { Warn("undo rider flags threw: " + e.Message); }
            m.OwnShake = m.OwnInUse = m.OwnNoScan = false;
        }

        private static void SnapTo(Car c, int idx, string why)
        {
            if (idx < 0 || idx >= c.Floors.Count || c.Floors[idx] == null) return;
            if (c.M != null) { UndoOwned(c.M); c.M = null; }
            DetachNonRider(c);
            c.T.position = c.Floors[idx].position;
            SetButtonsFloor(c, idx);
            c.FloorIdx = idx;
            Log($"snap '{c.T.name}' to floor {idx} ({why})");
        }

        // ---- native Player.ElevatorShake(bool) ----
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ShakeDel(IntPtr self, byte isStart, IntPtr mi);
        private static ShakeDel _shakeFn; private static bool _shakeTried;
        private static bool Shake(Player p, bool start)
        {
            if (!_shakeTried)
            {
                _shakeTried = true;
                try
                {
                    var ptr = NativeHooks.ResolveNative(typeof(Player), nameof(Player.ElevatorShake), new[] { typeof(bool) }, "Player.ElevatorShake");
                    if (ptr != IntPtr.Zero) _shakeFn = Marshal.GetDelegateForFunctionPointer<ShakeDel>(ptr);
                }
                catch (Exception e) { Warn("ElevatorShake native resolve failed: " + e.Message); }
            }
            if (_shakeFn == null) return false;
            try { _shakeFn(p.Pointer, (byte)(start ? 1 : 0), IntPtr.Zero); return true; }
            catch (Exception e) { Warn("ElevatorShake threw: " + e.Message); return false; }
        }

        // ================= vanilla move tracking =================
        private static void TickProbe(Car c)
        {
            if (c.ProbeTo < 0) return;
            if (c.V != null || c.M != null || Time.time > c.ProbeUntil) { c.ProbeTo = -1; return; }
            if ((c.T.position - c.ProbePos).sqrMagnitude > 1e-6f) { int to = c.ProbeTo; c.ProbeTo = -1; BeginVanilla(c, to, Nearest(c)); }
        }

        private static void TickVanilla(Car c)
        {
            var v = c.V;
            if (v == null) return;
            if (c.T == null) { c.V = null; return; }
            var pos = c.T.position;
            v.Still = (pos - v.Last).sqrMagnitude < 1e-8f ? v.Still + 1 : 0;
            v.Last = pos;
            string end = null;
            if (Vector3.Distance(pos, v.To) < 0.01f && v.Still >= 2) end = "arrived";
            else if (v.Still >= 30 && !Tweening(c)) end = "stopped";
            else if (Time.time - v.Started > v.Max) end = "timeout";
            if (end == null) return;
            c.V = null;
            c.FloorIdx = v.ToIdx;
            Log($"vanilla move '{c.T.name}' ended at floor {v.ToIdx} ({end})");
            if (v.HostOwned && CoopNet.IsHost)
            {
                c.Phase = 1;
                if (CanSync) SendState(c, v.Rev, 1, v.ToIdx, 0, -1);
            }
            if (c.Deferred.HasValue) { var d = c.Deferred.Value; c.Deferred = null; Apply(c, d); }
        }

        private static bool Tweening(Car c) { try { return LeanTween.isTweening(c.Go); } catch { return true; } }

        private static void BeginVanilla(Car c, int toIdx, int fromIdx)
        {
            var to = c.Floors[toIdx].position;
            var v = new VMove { FromIdx = fromIdx, ToIdx = toIdx, To = to, Started = Time.time, Last = c.T.position, Max = Vector3.Distance(c.T.position, to) / 2.5f + 10f, HostOwned = CoopNet.IsHost };
            c.V = v;
            string role = CoopNet.IsHost ? "host" : CoopNet.IsClient ? "client" : "offline";
            if (CoopNet.IsHost)
            {
                c.Rev++; c.Epoch = _epoch; c.Phase = 0; c.FloorIdx = toIdx; v.Rev = c.Rev;
                if (CanSync) SendState(c, c.Rev, 0, toIdx, 0, -1);
            }
            else if (CoopNet.IsClient)
            {
                v.Requested = true;
                if (CanSync && fromIdx >= 0) SendRequest(c, fromIdx, toIdx);
            }
            Log($"vanilla departure '{c.T.name}' {fromIdx} -> {toIdx} ({role}){(CoopNet.IsHost ? $", rev {c.Rev}" : "")}");
        }

        // ================= detour entry points (Hooks/ElevatorDetours.cs) =================
        internal static StartCtx StartPre(InteractionObject io)
        {
            var ctx = default(StartCtx);
            if (Disabled) return ctx;
            var p = Player.instance;
            if (p == null) return ctx;
            TryBuildNow();
            var c = CarOfIo(io);
            if (c == null) return ctx;
            if (ClientDefers && !p.isElevatorInUse && Powered(c)) { ctx.Skip=true; int f=Nearest(c); if (Shared(c) && c.Floors.Count>1) { SendRequest(c,f,(f+1)%c.Floors.Count); Log("press sent to host"); } else Log("press dropped: waiting for host state"); return ctx; }
            if (c.M != null || c.V != null)
            {
                Log($"press on '{c.T.name}' ignored: the car is already moving ({(c.M != null ? "sync move" : "vanilla move")})");
                ctx.Skip = true; return ctx;
            }
            if (CoopNet.IsHost && CoopNet.IsRunning && !p.isElevatorInUse && Powered(c))
                foreach (var d in c.Doors)
                    if (d != null && (d.isAnimating || d.isDoorOpen)) { Log($"press on '{c.T.name}' ignored: landing door busy"); ctx.Skip = true; return ctx; }
            ctx.Valid = true; ctx.Car = c; ctx.PreInUse = p.isElevatorInUse; ctx.FromIdx = Nearest(c);
            return ctx;
        }

        internal static void StartPost(StartCtx ctx, InteractionObject io)
        {
            if (!ctx.Valid) return;
            var p = Player.instance; var c = ctx.Car;
            if (p == null || c == null || c.T == null) return;
            if (ctx.PreInUse || !p.isElevatorInUse) return;
            int canon = -1;
            foreach (var b in c.Buttons)
                if (b.Io != null && b.Io.GetInstanceID() == io.GetInstanceID())
                { int l = io.currentFloor; canon = l >= 0 && l < b.LocalToCanon.Length ? b.LocalToCanon[l] : -1; break; }
            if (canon < 0) { Warn($"departure on '{c.T.name}': target floor not resolvable"); return; }
            if (Tweening(c)) BeginVanilla(c, canon, ctx.FromIdx);
            else { c.ProbeTo = canon; c.ProbeUntil = Time.time + 0.5f; c.ProbePos = c.T.position; }
        }

        // ================= acceptance rule =================
        private static bool CanDepart(Car c, int from, int to, out string why)
        {
            why = null;
            int n = c.Floors.Count;
            if (c.M != null || c.V != null || c.ProbeTo >= 0 || Tweening(c)) { why = "car is moving"; return false; }
            if (n < 2) { why = "single floor"; return false; }
            if (from < 0 || to < 0 || from >= n || to >= n) { why = "unknown floor"; return false; }
            if (!AtFloor(c, from)) { why = "car is not at the requested origin floor"; return false; }
            if (to == from) { why = "already there"; return false; }
            foreach (var b in c.Buttons)
            {
                var l = b.Io != null ? b.Io.elevatorLight : null;
                if (l != null && !(l.gameObject.activeInHierarchy && l.enabled)) { why = "no power"; return false; }
            }
            foreach (var d in c.Doors) if (d != null && (d.isDoorOpen || d.isAnimating)) { why = "doors busy"; return false; }
            return true;
        }

        // A connected client never moves a car on its own unless the peers are CONFIRMED apart (SameScene can still be
        // false before the host's scene report arrives; that window must not allow an independent ride).
        private static bool ClientDefers => CoopNet.IsClient && CoopNet.IsRunning && CoopNet.HasPeer && !SceneSync.Apart;

        private static bool Shared(Car c) => CoopNet.IsHost ? CanSync : CanSyncRx && CoopNet.HasPeer && c.Epoch != -1;
        private static bool Powered(Car c) { foreach (var b in c.Buttons) { var l = b.Io != null ? b.Io.elevatorLight : null; if (l != null && !(l.gameObject.activeInHierarchy && l.enabled)) return false; } return true; }

        internal static bool InterceptLandingDoor(InteractionObject io, bool isNPC, bool forceClose)
        {
            try {
                if (Disabled || !CoopNet.IsRunning || io == null || !io.isElevatorDoor || io.isDoorOpen || io.isLocked || io.isSealed || forceClose) return false;
                TryBuildNow();
                // Landing doors carry no `elevator` reference (only buttons do): find the car by door membership.
                Car c = null; int di = -1; int ioId = io.GetInstanceID();
                foreach (var cc in _cars) { for (int i = 0; i < cc.Doors.Count; i++) if (cc.Doors[i] != null && cc.Doors[i].GetInstanceID() == ioId) { c = cc; di = i; break; } if (c != null) break; }
                if (c == null || c.T == null) return false;
                if (di < 0 || di >= c.DoorFloor.Count) return false; int floor = c.DoorFloor[di]; if (floor < 0) return false;
                bool moving = c.M != null || c.V != null || c.ProbeTo >= 0 || Tweening(c);
                if (!moving && AtFloor(c, floor)) return false;
                if (!isNPC && !WorldSync.Suppress) {
                    int from = Nearest(c);
                    if (moving) Log("call ignored: car moving");
                    else if (!Powered(c)) Log("call ignored: no power");
                    else if (CoopNet.IsHost && CanSync) HostDepart(c, from, floor, -1, "landing call");
                    else if (CoopNet.IsClient && Shared(c)) { SendRequest(c, from, floor); Log($"call {from} -> {floor} sent to host"); }
                    else if (ClientDefers) Log("call dropped: waiting for host state");
                    else StartMove(c, floor, c.Rev, false, "local landing call");
                }
                return true;
            } catch (Exception e) { Warn("landing door intercept threw: " + e.Message); return false; }
        }

        private static void HostDepart(Car c, int from, int to, int peerId, string why)
        {
            if (!CanDepart(c, from, to, out string reject)) {
                if (reject == "doors busy") { c.Queue = new QueueReq { From=from, To=to, PeerId=peerId, Why=why, Deadline=Time.time+5f }; Log("request queued: doors busy"); return; }
                Log($"'{c.T.name}' {why} {from} -> {to} REJECTED ({reject})"); Reject(c, peerId); return;
            }
            c.Rev++; c.Epoch=_epoch; c.Phase=0;
            Log($"'{c.T.name}' {why} {from} -> {to} ACCEPTED (rev {c.Rev})");
            StartMove(c,to,c.Rev,true,why); SendState(c,c.Rev,0,to,0,-1);
        }

        private static void Reject(Car c, int peerId)
        {
            if (peerId < 0) return;
            bool mv = c.M != null || c.V != null;
            SendState(c, c.Rev, (byte)(mv ? 0 : 1), c.M != null ? c.M.ToIdx : c.V != null ? c.V.ToIdx : Nearest(c), 3, peerId);
        }

        private static void TickQueue(Car c)
        {
            var q = c.Queue; if (q == null || !CoopNet.IsHost || !CanSync) return;
            if (Time.time >= q.Deadline) { c.Queue = null; Log($"queued {q.Why} on '{c.T.name}' expired (doors busy)"); Reject(c, q.PeerId); return; }
            if (!CanDepart(c,q.From,q.To,out string why)) { if (why != "doors busy") { c.Queue=null; Log($"queued {q.Why} on '{c.T.name}' rejected ({why})"); Reject(c, q.PeerId); } return; }
            c.Queue=null; HostDepart(c,q.From,q.To,q.PeerId,q.Why);
        }

        // ================= packets =================
        private static void SendState(Car c, int rev, byte phase, int idx, byte flags, int peerId)
        {
            if (idx < 0 || idx >= c.FloorKeys.Count) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ElevatorState);
            int from = c.M != null ? c.M.FromIdx : c.V != null ? c.V.FromIdx : -1;
            float elapsed = phase == 0 ? (c.M != null ? Time.time-c.M.T0 : c.V != null ? Time.time-c.V.Started : 0f) : 0f;
            w.Put(_epoch); w.Put(rev); w.Put(phase); w.Put(flags); w.Put(c.Key); w.Put(c.FloorKeys[idx]); w.Put(from >= 0 ? c.FloorKeys[from] : ""); w.Put(elapsed);
            CoopNet.SendElevatorState(w, peerId);
        }

        private static void SendRequest(Car c, int from, int to)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ElevatorRequest);
            w.Put(c.Key); w.Put(c.FloorKeys[from]); w.Put(c.FloorKeys[to]);
            CoopNet.SendElevatorRequest(w);
        }

        private static void SendSnapshots(int peerId)
        {
            foreach (var c in _cars)
            {
                if (c.M != null) SendState(c, c.Rev, 0, c.M.ToIdx, 1, peerId);
                else if (c.V != null) SendState(c, c.Rev, 0, c.V.ToIdx, 1, peerId);
                else SendState(c, c.Rev, 1, Nearest(c), 1, peerId);
            }
            if (_cars.Count > 0) Log($"snapshot of {_cars.Count} car(s) sent");
        }

        /// <summary>Host: a client asked to depart.</summary>
        public static void OnRequest(NetDataReader r, int peerId)
        {
            try
            {
                string carKey = r.GetString(), fromKey = r.GetString(), toKey = r.GetString();
                if (Disabled || !CoopNet.IsHost) return;
                TryBuildNow();
                var c = FindCar(carKey);
                if (c == null) { Warn($"request for unknown car {ShortKey(carKey)}"); return; }
                if (!CanSync) { Log($"request for '{c.T.name}' ignored: not together / loading"); return; }
                int from = c.FloorKeys.IndexOf(fromKey), to = c.FloorKeys.IndexOf(toKey);
                HostDepart(c, from, to, peerId, "client request");
            }
            catch (Exception e) { Warn("OnRequest threw: " + e); }
        }

        /// <summary>Client: the host's car state.</summary>
        public static void OnState(NetDataReader r)
        {
            try
            {
                var m = new Msg { Epoch = r.GetInt(), Rev = r.GetInt(), Phase = r.GetByte(), Flags = r.GetByte(), CarKey = r.GetString(), FloorKey = r.GetString(), FromKey = r.GetString(), Elapsed = r.GetFloat(), At = Time.time };
                if (Disabled || !CoopNet.IsClient) return;
                if (!TryApply(m)) _pending[m.CarKey] = m;
            }
            catch (Exception e) { Warn("OnState threw: " + e); }
        }

        // true = consumed (applied or dropped), false = retry later (not ready)
        private static bool TryApply(Msg m)
        {
            if (!_indexed) return false;
            var c = FindCar(m.CarKey);
            if (c == null)
            {
                if (!m.CarKey.StartsWith("p:" + _indexScene + "|")) { Log($"state for a car in another scene dropped ({ShortKey(m.CarKey)})"); return true; }
                if (!CanSyncRx) return false;
                Warn($"state for unknown car {ShortKey(m.CarKey)}");
                return true;
            }
            if (!CanSyncRx) return false;
            Apply(c, m);
            return true;
        }

        private static void Apply(Car c, Msg m)
        {
            try
            {
                int idx = c.FloorKeys.IndexOf(m.FloorKey);
                if (idx < 0) { Warn($"state for '{c.T.name}': unknown floor {ShortKey(m.FloorKey)}"); return; }
                bool snapshot = (m.Flags & 1) != 0, correction = (m.Flags & 2) != 0;
                bool newer = m.Epoch != c.Epoch || m.Rev > c.Rev || (m.Rev == c.Rev && m.Phase > c.Phase);
                int actual = c.M != null ? c.M.ToIdx : c.V != null ? c.V.ToIdx : (AtFloor(c, Nearest(c)) ? Nearest(c) : -1);
                bool differs = c.Epoch != m.Epoch || c.Rev != m.Rev || c.Phase != m.Phase || c.FloorIdx != idx || actual != idx;
                if (!newer && !((snapshot || correction) && differs)) return;

                if (c.V != null)
                {
                    if (c.V.ToIdx == idx)
                    {
                        c.Epoch = m.Epoch; c.Rev = m.Rev; c.Phase = m.Phase; c.FloorIdx = idx;
                        c.Deferred = null;   // superseded: replaying it later would send the car back
                        if (!c.V.Adopted) { c.V.Adopted = true; Log($"host state for '{c.T.name}' matches our vanilla move toward floor {idx}: adopted"); }
                        return;
                    }
                    c.Deferred = m;
                    Log($"host state for '{c.T.name}' (floor {idx}, phase {m.Phase}) differs from our vanilla move toward {c.V.ToIdx}: deferred until it ends");
                    return;
                }
                c.Epoch = m.Epoch; c.Rev = m.Rev; c.Phase = m.Phase; c.FloorIdx = idx;
                if (c.M != null)
                {
                    if (c.M.ToIdx == idx)
                    {
                        if (m.Phase == 1 && !IsRider(c)) { EndMove(c, "host says settled"); return; }
                        if (m.Phase == 0)
                        {
                            // Same destination, but keep the HOST's timeline (a local move may have started at another time).
                            int fi0 = c.FloorKeys.IndexOf(m.FromKey);
                            float el0 = m.Elapsed + Mathf.Max(0f, Time.time - m.At);
                            if (fi0 >= 0 && fi0 != idx && Mathf.Abs((Time.time - c.M.T0) - el0) > 0.5f)
                                StartMove(c, idx, m.Rev, false, "host timeline", fi0, el0);
                        }
                        return;
                    }
                }
                if (m.Phase == 0)
                {
                    int fi = c.FloorKeys.IndexOf(m.FromKey);
                    float el = m.Elapsed + Mathf.Max(0f, Time.time - m.At);
                    // Already at the destination only counts when the host's ride is over too: a freshly loaded car
                    // standing at the target floor must still replay the remainder of an in-flight ride.
                    bool inFlight = fi >= 0 && fi != idx && c.Floors[fi] != null && c.Floors[idx] != null
                                    && el < Mathf.Max(Vector3.Distance(c.Floors[fi].position, c.Floors[idx].position) / 2.5f, 0.75f);
                    if (c.M == null && AtFloor(c, idx) && !inFlight) return;
                    StartMove(c, idx, m.Rev, false, snapshot ? "host snapshot (in flight)" : "host departure", fi, el);
                    RecheckAfterLoadExit(c, idx);
                    return;
                }
                if (c.M == null && AtFloor(c, idx)) { SetButtonsFloor(c, idx); return; }
                if (IsRider(c)) StartMove(c, idx, m.Rev, false, "host settled (rider rides)");
                else { SnapTo(c, idx, "host settled"); RecheckAfterLoadExit(c, idx); }
            }
            catch (Exception e) { Warn("apply state threw: " + e); }
        }

        // ================= exit rule =================
        private static void TickExit(Car c)
        {
            if (c.ExitWhy == null) return;
            var p = Player.instance;
            if (p == null) { c.ExitWhy = null; return; }
            if (!IsInside(c))
            {
                DetachNonRider(c); c.ExitWhy = null; return;
            }
            if (c.M != null && c.ExitWhy == "after load")
            {
                // after a load the car may be mid-trip with the host: leave the move running, step out at its target
                UndoOwned(c.M);
                string w = c.ExitWhy; c.ExitWhy = null;
                PlaceOutside(c, c.M.ToIdx, w);
                NoteAfterLoadExit(c, c.M.ToIdx, w);
                return;
            }
            if (c.M != null) EndMove(c, "settling for exit");   // disconnect: our move snaps to its target
            if (c.V != null) return;                            // vanilla move: wait until it ends
            int idx = Nearest(c);
            if (!AtFloor(c, idx)) SnapTo(c, idx, "settling for exit");
            string why = c.ExitWhy; c.ExitWhy = null;
            PlaceOutside(c, idx, why);
            NoteAfterLoadExit(c, idx, why);
        }

        private static void TickExitCheck()
        {
            if (_exitArm <= 0f || !_indexed) return;
            if (SaveSync.Loading || SceneSync.LoadingLocally) return;
            bool waitSnap = CoopNet.IsClient && CoopNet.HasPeer && SceneSync.SameScene;
            if (waitSnap && Time.time - _exitArm < 8f)
            {
                foreach (var c in _cars) if (c.Epoch < 0) return;   // car snapshot still on its way
            }
            _exitArm = 0f;
            foreach (var c in _cars)
            {
                if (c.M == null && c.V == null)
                {
                    int n = Nearest(c);
                    if (n >= 0 && !AtFloor(c, n)) SnapTo(c, n, "was between floors after load");
                }
                if (c.ExitWhy == null && IsInside(c)) { c.ExitWhy = "after load"; Log($"local player is inside '{c.T.name}' after a load: placing outside"); }
            }
        }

        // The last after-load exit: if the host's state then moves the car (late snapshot), step the player to the new floor.
        private static Car _lastExitCar; private static int _lastExitIdx = -1; private static Vector3 _lastExitPos; private static float _lastExitAt = -1f;

        private static void NoteAfterLoadExit(Car c, int idx, string why)
        {
            if (why != "after load" || CoopNet.IsHost || Player.instance == null) return;
            _lastExitCar = c; _lastExitIdx = idx; _lastExitPos = Player.instance.transform.position; _lastExitAt = Time.time;
        }

        private static void RecheckAfterLoadExit(Car c, int idx)
        {
            if (_lastExitCar != c || idx == _lastExitIdx || _lastExitAt < 0f || Time.time - _lastExitAt > 30f) return;
            var p = Player.instance;
            if (p == null || Vector3.Distance(p.transform.position, _lastExitPos) > 1.5f) { _lastExitAt = -1f; return; }
            _lastExitAt = -1f;
            PlaceOutside(c, idx, "host state moved the car after our after-load exit");
        }

        private static void PlaceOutside(Car c, int idx, string why)
        {
            var p = Player.instance;
            if (p == null) return;
            try
            {
                Vector3 pos = ExitPoint(c, idx);
                if (UnderCar(c)) p.transform.SetParent(GetHome());
                p.isInElevator = false;
                if (p.isElevatorInUse && c.M == null && c.V == null) p.isElevatorInUse = false;
                var cc = p.GetComponent<CharacterController>();
                bool was = cc != null && cc.enabled;
                if (was) cc.enabled = false;
                p.transform.position = pos;
                if (was) cc.enabled = true;
                Log($"placed the local player outside '{c.T.name}' at floor {idx} ({Fmt(pos)}), reason: {why}");
            }
            catch (Exception e) { Warn("PlaceOutside threw: " + e); }
        }

        private static Vector3 ExitPoint(Car c, int idx)
        {
            if (c.Exit.TryGetValue(idx, out var cached)) return cached;
            Vector3 pt; string src;
            var p = Player.instance;
            var floorPos = c.Floors[idx].position;
            if (p != null && p.elevator != null && p.elevator.GetInstanceID() == c.T.GetInstanceID()
                && p.elevatorTopPositionForPlayer != null && p.elevatorBottomPositionForPlayer != null)
            {
                var a = p.elevatorTopPositionForPlayer.position; var b = p.elevatorBottomPositionForPlayer.position;
                pt = (a - floorPos).sqrMagnitude <= (b - floorPos).sqrMagnitude ? a : b;
                src = "game's player points";
            }
            else
            {
                InteractionObject best = null; float bd = float.MaxValue;
                foreach (var d in _allDoors)
                {
                    if (d == null) continue;
                    float dd = (d.transform.position - floorPos).sqrMagnitude;
                    if (dd < bd) { bd = dd; best = d; }
                }
                if (best != null)
                {
                    var dir = best.transform.position - floorPos; dir.y = 0f;
                    dir = dir.sqrMagnitude > 1e-4f ? dir.normalized : c.T.forward;
                    var spot = best.transform.position + dir * 1.2f;
                    float gy = floorPos.y;
                    try { if (Physics.Raycast(spot + Vector3.up * 2f, Vector3.down, out RaycastHit hit, 5f)) gy = hit.point.y; } catch { }
                    float yOff = 0.1f;
                    if (p != null)
                    {
                        var cc = p.GetComponent<CharacterController>();
                        if (cc != null) yOff += -(cc.center.y - cc.height * 0.5f) * p.transform.lossyScale.y;
                    }
                    pt = new Vector3(spot.x, gy + yOff, spot.z);
                    src = $"1.2 m past door '{best.name}'";
                }
                else { pt = floorPos + c.T.forward * 1.5f + Vector3.up * 0.1f; src = "no landing door found (car forward)"; Warn($"no elevator door near floor {idx} of '{c.T.name}'"); }
            }
            c.Exit[idx] = pt;
            Log($"exit point '{c.T.name}' floor {idx}: {Fmt(pt)} ({src})");
            return pt;
        }

        // ================= save profile capture hook =================
        internal struct ProfileFix { public bool Active, Rider; public Vector3 Pos; }

        /// <summary>SaveSync.BeginCapture: is the local player riding a car right now, and where do they belong?</summary>
        internal static ProfileFix BeginProfileCapture()
        {
            var f = default(ProfileFix);
            if (Disabled) return f;
            try
            {
                var p = Player.instance;
                if (p == null) return f;
                foreach (var c in _cars)
                {
                    if (!IsInside(c)) continue;
                    int idx = c.M != null ? c.M.ToIdx : c.V != null ? c.V.ToIdx : Nearest(c);
                    if (idx < 0) continue;
                    f.Active = true; f.Rider = true; f.Pos = ExitPoint(c, idx);
                    Log($"profile capture while riding '{c.T.name}': position -> floor {idx} exit point, isInElevator -> false");
                    return f;
                }
                if (p.isInElevator) { f.Active = true; Log("profile capture: isInElevator is set but the player is not in a car: clearing it"); }
            }
            catch (Exception e) { Warn("BeginProfileCapture threw: " + e.Message); }
            return f;
        }

        internal static void ApplyProfileFix(JsonObject prof, ProfileFix f)
        {
            if (!f.Active || prof == null) return;
            try
            {
                prof["isInElevator"] = JsonValue.Create(false);
                if (f.Rider) prof["position"] = new JsonObject { ["x"] = f.Pos.x, ["y"] = f.Pos.y, ["z"] = f.Pos.z };
            }
            catch (Exception e) { Warn("ApplyProfileFix threw: " + e.Message); }
        }

        // ================= bench API =================
        public static Dictionary<string, object> Bench()
        {
            var d = new Dictionary<string, object>();
            d["disabled"] = Disabled; d["indexed"] = _indexed; d["scene"] = _indexScene; d["epoch"] = _epoch;
            d["peer"] = CoopNet.IsRunning && CoopNet.HasPeer; d["canSync"] = CanSync;
            d["exitArm"] = _exitArm > 0f; d["snapPending"] = _snapPending; d["pending"] = _pending.Count;
            var p = Player.instance;
            if (p != null)
            {
                d["playerPos"] = Fmt(p.transform.position);
                d["playerParent"] = p.transform.parent != null ? PathOf(p.transform.parent) : null;
                d["isInElevator"] = p.isInElevator; d["isElevatorInUse"] = p.isElevatorInUse; d["isElevatorShake"] = p.isElevatorShake;
                d["noScan"] = Interaction.instance != null && Interaction.instance.isNoScan;
            }
            d["home"] = _homeKnown ? (_home != null ? PathOf(_home) : "(root)") : "(unknown)";
            var cars = new List<object>();
            foreach (var c in _cars)
            {
                var e = new Dictionary<string, object>
                {
                    ["key"] = c.Key, ["pos"] = Fmt(c.T.position), ["floors"] = c.Floors.Count, ["buttons"] = c.Buttons.Count, ["doors"] = c.Doors.Count,
                    ["epoch"] = c.Epoch, ["rev"] = c.Rev, ["phase"] = c.Phase, ["floorIdx"] = c.FloorIdx, ["nearest"] = Nearest(c),
                    ["rider"] = IsRider(c), ["underCar"] = UnderCar(c), ["exitWhy"] = c.ExitWhy, ["footprint"] = c.HasBounds ? Fmt(c.BMin) + ".." + Fmt(c.BMax) : "fallback",
                    ["move"] = c.M == null ? null : $"to {c.M.ToIdx} t={(Time.time - c.M.T0):F1}/{c.M.Dur:F1} inUse={c.M.OwnInUse} shake={c.M.OwnShake} noScan={c.M.OwnNoScan}",
                    ["vanilla"] = c.V == null ? null : $"to {c.V.ToIdx} adopted={c.V.Adopted} requested={c.V.Requested} hostOwned={c.V.HostOwned}",
                    ["deferred"] = c.Deferred.HasValue, ["doorFloors"] = string.Join(",", c.DoorFloor), ["queued"] = c.Queue == null ? null : $"{c.Queue.Why} {c.Queue.From}->{c.Queue.To} peer {c.Queue.PeerId}",
                    ["moveFrom"] = c.M == null ? -1 : c.M.FromIdx, ["dollOffsets"] = DollOffsets(c), ["myFeetOffset"] = MyFeet(c), ["doorsOpen"] = string.Join(",", c.Doors.ConvertAll(d => d == null ? "?" : (d.isDoorOpen ? "open" : "shut") + (d.isAnimating ? "*" : ""))),
                };
                var lights = new List<object>();
                foreach (var b in c.Buttons) { var l = b.Io != null ? b.Io.elevatorLight : null; lights.Add(l == null ? "none" : $"active={l.gameObject.activeInHierarchy} enabled={l.enabled}"); }
                e["lights"] = lights;
                cars.Add(e);
            }
            d["cars"] = cars;
            return d;
        }

        /// <summary>Bench: force every car's power light on/off on THIS instance (no elevator is powered at level start).</summary>
        private static string MyFeet(Car c) { if (Player.instance == null || c.T == null) return null; PlayerSync.LocalFeetAndYaw(out var f, out _); return Fmt(f - c.T.position) + " lossyY=" + Player.instance.transform.lossyScale.y.ToString("F3"); }

        private static List<object> DollOffsets(Car c)
        {
            var l = new List<object>();
            foreach (var (key, go, _) in PlayerSync.DebugAvatars())
                if (go != null && c.T != null) l.Add($"{key}:{Fmt(go.transform.position - c.T.position)} inside={InFootprint(c, go.transform.position)}");
            return l;
        }

        public static void BenchPower(bool on)
        {
            TryBuildNow();
            foreach (var c in _cars)
                foreach (var b in c.Buttons)
                {
                    var l = b.Io != null ? b.Io.elevatorLight : null;
                    if (l == null) continue;
                    l.gameObject.SetActive(on); l.enabled = on;
                }
            Log($"bench: elevator lights {(on ? "ON" : "OFF")}");
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void InteractObjectDel(IntPtr self, byte isKicked, byte forceClose, IntPtr mi);
        private static InteractObjectDel _interactFn;

        /// <summary>Bench: press the first elevator button through the game's own InteractObject (native, like AiTest `take`).</summary>
        public static void BenchPress()
        {
            TryBuildNow();
            if (_cars.Count == 0 || _cars[0].Buttons.Count == 0) throw new InvalidOperationException("no elevator button in this scene");
            var io = _cars[0].Buttons[0].Io;
            if (_interactFn == null)
            {
                var ptr = NativeHooks.ResolveNative(typeof(InteractionObject), nameof(InteractionObject.InteractObject), new[] { typeof(bool), typeof(bool) }, "InteractionObject.InteractObject");
                if (ptr == IntPtr.Zero) throw new InvalidOperationException("InteractObject native pointer unresolved");
                _interactFn = Marshal.GetDelegateForFunctionPointer<InteractObjectDel>(ptr);
            }
            var it = Interaction.instance;
            if (it != null) it.interactGO = io.gameObject;
            _interactFn(io.Pointer, 0, 0, IntPtr.Zero);
            Log("bench: pressed the elevator button");
        }

        /// <summary>Bench: press the landing door of floor <paramref name="floor"/> through the game's own InteractObject.</summary>
        public static void BenchCall(int floor)
        {
            TryBuildNow();
            if (_cars.Count == 0) throw new InvalidOperationException("no elevator in this scene");
            var c = _cars[0];
            InteractionObject door = null;
            for (int i = 0; i < c.Doors.Count && i < c.DoorFloor.Count; i++) if (c.DoorFloor[i] == floor && c.Doors[i] != null) { door = c.Doors[i]; break; }
            if (door == null) throw new InvalidOperationException($"no landing door on floor {floor}");
            if (_interactFn == null)
            {
                var ptr = NativeHooks.ResolveNative(typeof(InteractionObject), nameof(InteractionObject.InteractObject), new[] { typeof(bool), typeof(bool) }, "InteractionObject.InteractObject");
                if (ptr == IntPtr.Zero) throw new InvalidOperationException("InteractObject native pointer unresolved");
                _interactFn = Marshal.GetDelegateForFunctionPointer<InteractObjectDel>(ptr);
            }
            var it = Interaction.instance;
            if (it != null) it.interactGO = door.gameObject;
            _interactFn(door.Pointer, 0, 0, IntPtr.Zero);
            Log($"bench: pressed the landing door on floor {floor}");
        }

        // ================= helpers =================
        private static string Fmt(Vector3 v) => $"({v.x:F2},{v.y:F2},{v.z:F2})";
        private static string ShortKey(string k) { if (k == null) return "?"; int i = k.LastIndexOf('/'); return i >= 0 && i + 1 < k.Length ? k.Substring(i + 1) : k; }
        private static string PathOf(Transform t) { var s = t.name; for (var q = t.parent; q != null; q = q.parent) s = q.name + "/" + s; return s; }
    }
}
