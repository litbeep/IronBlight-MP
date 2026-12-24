using System;
using System.Collections.Generic;
using Il2Cpp;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Bursts, blood effects and blood decals. The shooter's game spawns its own exactly as in single player; the hooks in
    /// Hooks/GibDetours.cs record what it actually placed and the others reproduce that with their own random spawning
    /// switched off (maxSpawns = 0). The host accepts each (enemy, part) burst once, owns where the chunks come to rest
    /// (it outlives a disconnecting shooter and serves late joiners) and relays everything.
    /// </summary>
    internal static class GibSync
    {
        private const byte SubBurst = 1, SubFx = 2, SubDecal = 3, SubRest = 4;
        private static readonly string[] PartNames = { "head", "larm", "rarm" };

        private struct Chunk { public Vector3 Pos, Vel, Ang; public Quaternion Rot; }

        private sealed class Burst { public string Guid; public byte Part; public Vector3 Pos; public Quaternion Rot; public Chunk[] Chunks; public Chunk[] Rest; public uint Seen; public byte By; }

        /// <summary>The chunks of one burst on this machine.</summary>
        private sealed class Set
        {
            public Burst B; public GameObject Root; public List<Rigidbody> Bodies = new List<Rigidbody>();
            public float Born, StillSince = -1f, BlendFrom = -1f; public bool Rested;
            public Vector3[] FromPos; public Quaternion[] FromRot;
        }

        private static readonly Dictionary<string, byte> _missing = new Dictionary<string, byte>();   // bit per part
        private static readonly Dictionary<string, Set> _sets = new Dictionary<string, Set>();        // "guid/part"
        private static readonly List<(GameObject root, int part, float fixedAt, string guid, uint seen)> _capture = new List<(GameObject, int, float, string, uint)>();
        // enemies this machine burst: a gun switches the neck spray on a moment later (arms too), a melee hit never does
        private static readonly List<(NPC npc, string guid, float until)> _necks = new List<(NPC, string, float)>();
        private static readonly List<(double ms, Action apply)> _queued = new List<(double, Action)>();
        private static readonly HashSet<int> _fxSeen = new HashSet<int>();

        private static GameObject _head, _larm, _rarm, _spray, _meaty;
        private static readonly Dictionary<string, GameObject> _decals = new Dictionary<string, GameObject>();

        public static byte HostDifficulty;   // client: 1 easy, 2 hardcore, as the host plays

        private static bool Active => CoopNet.IsRunning && !SceneSync.Apart && (CoopNet.IsHost || CoopNet.HasPeer);
        private static byte Me => (byte)(CoopNet.IsHost ? 0 : Math.Max(1, CoopNet.MyPlayerId));
        private static long Wall => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public static byte LocalDifficulty()
        {
            var p = Player.instance;
            return p == null ? (byte)0 : (byte)((p.isEasyMode ? 1 : 0) | (p.isHardcoreMode ? 2 : 0));
        }

        public static byte MissingMask(string guid) => guid != null && _missing.TryGetValue(guid, out var m) ? m : (byte)0;

        /// <summary>A spawner made a new enemy under the same guid: it starts whole (the old chunks stay where they lie).</summary>
        public static void Forget(string guid)
        {
            if (guid == null || !_missing.Remove(guid)) return;
            for (int part = 0; part < 8; part++) _sets.Remove(guid + "/" + part);
        }

        public static void Clear()
        {
            _missing.Clear(); _sets.Clear(); _capture.Clear(); _queued.Clear(); _fxSeen.Clear(); _necks.Clear();
            _head = _larm = _rarm = _spray = _meaty = null; _decals.Clear();
        }

        // ---- prefabs (also before the local player ever drew a gun) ------------------------------------------------

        private static bool Prefabs()
        {
            if (_head != null && _spray != null) return true;
            try
            {
                var all = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<GunHandler>());
                for (int i = 0; all != null && i < all.Length; i++)
                {
                    var g = all[i].TryCast<GunHandler>(); if (g == null) continue;
                    if (_head == null) _head = g.headGib;
                    if (_larm == null) _larm = g.leftArmGib;
                    if (_rarm == null) _rarm = g.rightArmGib;
                    if (_spray == null) _spray = g.bloodSpray;
                    if (_meaty == null) _meaty = g.fleshDecalMeaty;
                    var wall = g.wallBlooddDecals;
                    for (int k = 0; wall != null && k < wall.Count; k++) AddDecal(wall[k]);
                }
                foreach (var fx in new[] { _head, _larm, _rarm, _spray, _meaty })
                {
                    if (fx == null) continue;
                    foreach (var c in fx.GetComponentsInChildren<ParticleCollisionCallback>(true))
                        for (int k = 0; c.prefabsToSpawn != null && k < c.prefabsToSpawn.Count; k++) AddDecal(c.prefabsToSpawn[k]);
                    foreach (var c in fx.GetComponentsInChildren<MeshCollisionSpawner>(true))
                        for (int k = 0; c.prefabsToSpawn != null && k < c.prefabsToSpawn.Count; k++) AddDecal(c.prefabsToSpawn[k]);
                }
            }
            catch (Exception e) { MelonLogger.Warning("[gib] prefab scan failed: " + e.Message); }
            return _head != null && _spray != null;
        }

        private static void AddDecal(GameObject g) { if (g != null) _decals[g.name] = g; }

        private static int PartOfRoot(string name)
        {
            if (!Prefabs()) return -1;
            if (name == _head.name + "(Clone)") return 0;
            if (_larm != null && name == _larm.name + "(Clone)") return 1;
            if (_rarm != null && name == _rarm.name + "(Clone)") return 2;
            return -1;
        }

        public static Transform PartBone(NPC npc, int part)
        {
            if (npc == null) return null;
            if (part == 0) return npc.headGibBone;
            return Find(npc.transform, part == 1 ? "mixamorig:LeftForeArm" : "mixamorig:RightForeArm");
        }

        private static Transform Find(Transform root, string name)
        {
            // an enemy carries switched-off models with the same bone names: the one on screen comes first
            Transform hidden = null;
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t.name != name) continue;
                if (t.gameObject.activeInHierarchy) return t;
                if (hidden == null) hidden = t;
            }
            return hidden;
        }

        /// <summary>Switch off the random decal spawning of an effect object that repeats another machine's.</summary>
        private static void Mute(GameObject go)
        {
            foreach (var c in go.GetComponentsInChildren<ParticleCollisionCallback>(true)) c.maxSpawns = 0;
            foreach (var c in go.GetComponentsInChildren<MeshCollisionSpawner>(true)) c.maxSpawns = 0;
        }

        private static List<Rigidbody> Bodies(GameObject root)
        {
            var list = new List<Rigidbody>();
            foreach (var rb in root.GetComponentsInChildren<Rigidbody>(true)) list.Add(rb);
            list.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
            return list;
        }

        // ---- what this machine's own game spawned ------------------------------------------------------------------

        /// <summary>A gib's push force is about to start: this machine's game just burst something.</summary>
        public static void OnLocalGib(GameObject any)
        {
            if (!Active || any == null) return;
            var root = any.transform.root.gameObject;
            int part = PartOfRoot(root.name);
            if (part < 0) return;
            NPC best = null; float bestD = 2.5f;
            foreach (var n in UnityEngine.Object.FindObjectsOfType<NPC>())
            {
                var b = PartBone(n, part); if (b == null) continue;
                float d = (b.position - root.transform.position).magnitude;
                if (d < bestD) { bestD = d; best = n; }
            }
            string guid = best == null ? null : EnemySync.GetNpcGuid(best, out _);
            if (string.IsNullOrEmpty(guid)) { MelonLogger.Warning($"[gib] local {root.name}: no enemy found for it"); return; }
            if (_sets.ContainsKey(guid + "/" + part)) { UnityEngine.Object.Destroy(root); return; }   // already here
            _missing[guid] = (byte)(MissingMask(guid) | (1 << part));
            MelonLogger.Msg($"[gib] local burst {guid} {PartNames[part]} t={Wall}");
            // a spray without a collision script never reaches OnLocalFx: the burst's effects exist by now, so look
            if (Prefabs())
                foreach (var t in best.GetComponentsInChildren<Transform>(true)) if (FxKind(t) >= 0) ReportFx(t);
            _necks.Add((best, guid, Time.time + 3f));
            _capture.Add((root, part, Time.fixedTime, guid, HostClock.Now));   // velocities exist after the next physics step
        }

        /// <summary>A blood effect's script is starting; report the effect object once, if the game (not we) made it.</summary>
        public static void OnLocalFx(ParticleCollisionCallback cb)
        {
            if (!Active || cb == null || cb.maxSpawns == 0 || !Prefabs()) return;
            for (var t = cb.transform; t != null; t = t.parent)
                if (FxKind(t) >= 0) { ReportFx(t); return; }
        }

        private static int FxKind(Transform t) =>
            t.name == _spray.name + "(Clone)" ? 0 : _meaty != null && t.name == _meaty.name + "(Clone)" ? 1 : -1;

        private static void ReportFx(Transform fx)
        {
            if (fx.parent == null || !_fxSeen.Add(fx.gameObject.GetInstanceID())) return;
            var npc = fx.GetComponentInParent<NPC>();
            string guid = npc == null ? null : EnemySync.GetNpcGuid(npc, out _);
            if (string.IsNullOrEmpty(guid)) return;
            var w = Begin(SubFx);
            w.Put(guid); w.Put(HostClock.Now); w.Put((byte)FxKind(fx)); w.Put(fx.parent.name);
            Put(w, fx.localPosition); Put(w, fx.localRotation); Put(w, fx.localScale); Put(w, fx.position); Put(w, fx.rotation);
            MelonLogger.Msg($"[gib] fx {guid} {fx.name} on {fx.parent.name}");
            Send(w);
        }

        /// <summary>This machine's game placed a blood decal.</summary>
        public static void OnLocalDecal(Transform decal)
        {
            if (!Active || decal == null) return;
            var root = decal.root;
            var w = Begin(SubDecal);
            w.Put(root.name.Replace("(Clone)", "")); Put(w, root.position); Put(w, root.rotation); Put(w, root.localScale);
            Send(w);
        }

        // ---- wire ----------------------------------------------------------------------------------------------------

        private static NetDataWriter Begin(byte sub)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.Gib); w.Put(sub); w.Put(Me);
            return w;
        }

        private static void Send(NetDataWriter w) => CoopNet.SendReliable(w);   // client: to the host; host: to everyone

        private static void Put(NetDataWriter w, Vector3 v) { w.Put(v.x); w.Put(v.y); w.Put(v.z); }
        private static void Put(NetDataWriter w, Quaternion q) { w.Put(q.x); w.Put(q.y); w.Put(q.z); w.Put(q.w); }
        private static Vector3 V3(NetDataReader r) => new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
        private static Quaternion Q(NetDataReader r) => new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());

        private static NetDataWriter BurstPacket(Burst b, byte origin)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.Gib); w.Put(SubBurst); w.Put(origin);
            w.Put(b.Guid); w.Put(b.Seen == 0 ? HostClock.Now : b.Seen); w.Put(b.Part); Put(w, b.Pos); Put(w, b.Rot); w.Put((byte)b.Chunks.Length);
            foreach (var c in b.Chunks) { Put(w, c.Pos); Put(w, c.Rot); Put(w, c.Vel); Put(w, c.Ang); }
            return w;
        }

        private static NetDataWriter RestPacket(Burst b)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.Gib); w.Put(SubRest); w.Put((byte)0);
            w.Put(b.Guid); w.Put(b.Part); w.Put((byte)b.Rest.Length);
            foreach (var c in b.Rest) { Put(w, c.Pos); Put(w, c.Rot); }
            return w;
        }

        public static void OnPacket(NetDataReader r, int peerId, bool isHost)
        {
            if (SceneSync.Apart) return;
            byte[] relay = null;
            if (isHost)   // the host passes a client's event on unchanged to any further clients
            {
                int from = r.Position - 1;   // include the packet type the router already read
                relay = new byte[r.RawDataSize - from];
                Buffer.BlockCopy(r.RawData, from, relay, 0, relay.Length);
            }
            byte sub = r.GetByte(), origin = r.GetByte();
            if (!isHost && origin == Me && sub != SubRest && !VisualHistory.Replaying) return;   // a replay brings our own old decals back too
            switch (sub)
            {
                case SubBurst:
                {
                    var b = new Burst { Guid = r.GetString() };
                    uint ms = r.GetUInt(); b.Part = r.GetByte(); b.Pos = V3(r); b.Rot = Q(r);
                    int n = r.GetByte(); if (n > 8 || b.Part > 2) return;
                    b.Chunks = new Chunk[n];
                    for (int i = 0; i < n; i++) b.Chunks[i] = new Chunk { Pos = V3(r), Rot = Q(r), Vel = V3(r), Ang = V3(r) };
                    if (isHost)
                    {
                        var npc = EnemySync.FindForHit(b.Guid);
                        if (npc == null) { MelonLogger.Msg($"[gib] burst for unknown enemy {b.Guid}: dropped"); return; }
                        if ((MissingMask(b.Guid) & (1 << b.Part)) != 0) { MelonLogger.Msg($"[gib] {b.Guid} {PartNames[b.Part]} already gone: second burst dropped"); return; }
                        b.By = (byte)CoopNet.AssignedPlayerId(peerId);
                        Apply(b, npc);
                        CoopNet.RelayReliable(peerId, relay);
                    }
                    else Queue(ms, () => { var npc = EnemySync.FindForHit(b.Guid); if (npc != null) Apply(b, npc); });
                    break;
                }
                case SubFx:
                {
                    string guid = r.GetString(); uint ms = r.GetUInt(); byte kind = r.GetByte(); string bone = r.GetString();
                    Vector3 pos = V3(r); Quaternion rot = Q(r); Vector3 scale = V3(r);
                    Vector3 at = V3(r); Quaternion facing = Q(r);
                    Action apply = () => ApplyFx(guid, kind, bone, pos, rot, scale, at, facing);
                    if (isHost) { apply(); CoopNet.RelayReliable(peerId, relay); } else Queue(ms, apply);
                    break;
                }
                case SubDecal:
                {
                    string name = r.GetString(); Vector3 pos = V3(r); Quaternion rot = Q(r); Vector3 scale = V3(r);
                    ApplyDecal(name, pos, rot, scale);
                    if (isHost) CoopNet.RelayReliable(peerId, relay);
                    break;
                }
                case SubRest:
                {
                    if (isHost) return;
                    string guid = r.GetString(); byte part = r.GetByte(); int n = r.GetByte(); if (n > 8) return;
                    var rest = new Chunk[n];
                    for (int i = 0; i < n; i++) rest[i] = new Chunk { Pos = V3(r), Rot = Q(r) };
                    // behind the burst it belongs to, if that one still waits for the playback time
                    Queue(_queued.Count > 0 ? _queued[_queued.Count - 1].ms : 0.0, () => ApplyRest(guid, part, rest));
                    break;
                }
            }
        }

        // ---- applying another machine's events -----------------------------------------------------------------------

        private static void Queue(uint hostMs, Action apply) => Queue(EnemyTimeline.Unwrap(hostMs), apply);
        private static void Queue(double ms, Action apply) => _queued.Add((ms, apply));

        private static void Apply(Burst b, NPC npc)
        {
            if (!Prefabs()) { MelonLogger.Warning("[gib] no gib prefabs loaded"); return; }
            _missing[b.Guid] = (byte)(MissingMask(b.Guid) | (1 << b.Part));
            var bone = PartBone(npc, b.Part);
            if (bone != null) bone.localScale = Vector3.zero;
            string key = b.Guid + "/" + b.Part;
            if (!_sets.ContainsKey(key))
            {
                var prefab = b.Part == 0 ? _head : b.Part == 1 ? _larm : _rarm;
                var go = UnityEngine.Object.Instantiate(prefab, b.Pos, b.Rot);
                Mute(go);
                foreach (var f in go.GetComponentsInChildren<ExplosionPushForce>(true)) f.enabled = false;   // the launch is the shooter's
                var set = new Set { B = b, Root = go, Bodies = Bodies(go), Born = Time.time };
                for (int i = 0; i < set.Bodies.Count && i < b.Chunks.Length; i++)
                {
                    var rb = set.Bodies[i]; var c = b.Chunks[i];
                    rb.transform.SetPositionAndRotation(c.Pos, c.Rot); rb.position = c.Pos; rb.rotation = c.Rot;
                    rb.linearVelocity = c.Vel; rb.angularVelocity = c.Ang;
                }
                _sets[key] = set;
                MelonLogger.Msg($"[gib] burst applied {b.Guid} {PartNames[b.Part]} t={Wall}");
            }
            // a head burst always kills, whatever the difficulty scaling did to the hit
            if (b.Part == 0 && CoopNet.IsHost && !npc.GetIsDead())
            {
                try { KillQuips.Hit(npc, EnemyHost.Find(npc), b.By, 100000f); } catch (Exception e) { MelonLogger.Warning("[gib] head burst kill threw: " + e.Message); }
            }
        }

        private static void ApplyFx(string guid, byte kind, string boneName, Vector3 pos, Quaternion rot, Vector3 scale, Vector3 at, Quaternion facing)
        {
            if (!Prefabs()) return;
            var npc = EnemySync.FindForHit(guid);
            if (kind == 2) { if (npc != null && npc.gibBlood != null) { Mute(npc.gibBlood); npc.gibBlood.SetActive(true); } return; }
            var bone = npc == null ? null : npc.headGibBone != null && npc.headGibBone.name == boneName ? npc.headGibBone : Find(npc.transform, boneName);
            var prefab = kind == 0 ? _spray : _meaty;
            if (bone == null || prefab == null) { MelonLogger.Warning($"[gib] fx dropped: {guid} kind {kind} on {boneName}"); return; }
            MelonLogger.Msg($"[gib] fx applied {guid} {prefab.name} on {boneName}");
            // spawned where the shooter's was, so what the effect lets go of starts in the same place; then it follows the bone
            var go = UnityEngine.Object.Instantiate(prefab, at, facing);
            Mute(go);
            go.SetActive(true);
            var bits = kind == 1 ? go.transform.Find("ChunkParticleSystem") : null;
            if (bits != null) bits.SetParent(null, true);
            go.transform.SetParent(bone, false);
            go.transform.localPosition = pos; go.transform.localRotation = rot; go.transform.localScale = scale;
            MelonLogger.Msg($"[gib] fx placed active={go.activeInHierarchy} cb={go.GetComponentsInChildren<ParticleCollisionCallback>(true).Count} root={go.transform.root.name}");
        }

        private static void ApplyDecal(string name, Vector3 pos, Quaternion rot, Vector3 scale)
        {
            Prefabs();
            if (!_decals.TryGetValue(name, out var prefab) || prefab == null) { MelonLogger.Warning("[gib] unknown decal " + name); return; }
            var go = UnityEngine.Object.Instantiate(prefab, pos, rot);
            go.transform.localScale = scale;
            go.SetActive(true);
            if (PrefabHandler.instance != null) PrefabHandler.instance.SetBloodDecals(go);
        }

        private static void ApplyRest(string guid, byte part, Chunk[] rest)
        {
            if (!_sets.TryGetValue(guid + "/" + part, out var set) || set.Root == null) return;
            set.B.Rest = rest;
            set.FromPos = new Vector3[set.Bodies.Count]; set.FromRot = new Quaternion[set.Bodies.Count];
            for (int i = 0; i < set.Bodies.Count; i++)
            {
                var rb = set.Bodies[i]; if (rb == null) continue;
                rb.isKinematic = true;
                set.FromPos[i] = rb.transform.position; set.FromRot[i] = rb.transform.rotation;
            }
            set.BlendFrom = Time.time;
        }

        // ---- per frame -------------------------------------------------------------------------------------------------

        /// <summary>After the animators, with the enemy stream.</summary>
        public static void Tick()
        {
            if (!CoopNet.IsRunning) return;
            try
            {
                SendCaptured();
                if (_queued.Count > 0)
                {
                    double now = CoopNet.IsClient && EnemyTimeline.Valid ? EnemyTimeline.RenderHostMs(HostClock.NowD) : double.MaxValue;
                    while (_queued.Count > 0 && _queued[0].ms <= now)
                    {
                        var apply = _queued[0].apply; _queued.RemoveAt(0);
                        try { apply(); } catch (Exception e) { MelonLogger.Warning("[gib] apply threw: " + e.Message); }
                    }
                }
                TickSets();
                ReapplyMissing();
            }
            catch (Exception e) { MelonLogger.Warning("[gib] tick: " + e.Message); }
        }

        // A client that rejoined (level reload) or loaded late learns the missing parts from the roster before the enemy exists.
        private static float _nextReapply;
        private static readonly List<string> _tmpKeys = new List<string>();
        private static void ReapplyMissing()
        {
            if (!CoopNet.IsClient || _missing.Count == 0 || Time.time < _nextReapply) return;
            _nextReapply = Time.time + 1f;
            _tmpKeys.Clear(); _tmpKeys.AddRange(_missing.Keys);
            foreach (var g in _tmpKeys)
            {
                NPC npc = null;
                try { npc = EnemySync.ResolveNpc(g, false); } catch { }
                if (npc == null) continue;
                byte mask = _missing[g];
                for (int part = 0; part < 3; part++)
                {
                    if ((mask & (1 << part)) == 0) continue;
                    var bone = PartBone(npc, part);
                    if (bone != null && bone.localScale.sqrMagnitude > 0.0001f && !_sets.ContainsKey(g + "/" + part)) bone.localScale = Vector3.zero;
                }
            }
        }

        private static void SendCaptured()
        {
            for (int k = _necks.Count - 1; k >= 0; k--)
            {
                var (npc, id, until) = _necks[k];
                bool gone = npc == null || npc.gibBlood == null || Time.time > until;
                if (!gone && !npc.gibBlood.activeSelf) continue;
                _necks.RemoveAt(k);
                if (gone) continue;
                var w = Begin(SubFx);
                w.Put(id); w.Put(HostClock.Now); w.Put((byte)2); w.Put("");
                Put(w, Vector3.zero); Put(w, Quaternion.identity); Put(w, Vector3.one); Put(w, Vector3.zero); Put(w, Quaternion.identity);
                Send(w);
            }
            for (int k = _capture.Count - 1; k >= 0; k--)
            {
                var (root, part, fixedAt, guid, seen) = _capture[k];
                if (Time.fixedTime <= fixedAt) continue;
                _capture.RemoveAt(k);
                if (root == null) continue;
                var bodies = Bodies(root);
                var b = new Burst { Guid = guid, Part = (byte)part, Pos = root.transform.position, Rot = root.transform.rotation, Chunks = new Chunk[bodies.Count], Seen = seen };
                for (int i = 0; i < bodies.Count; i++)
                {
                    var rb = bodies[i];
                    b.Chunks[i] = new Chunk { Pos = rb.transform.position, Rot = rb.transform.rotation, Vel = rb.linearVelocity, Ang = rb.angularVelocity };
                }
                _sets[guid + "/" + part] = new Set { B = b, Root = root, Bodies = bodies, Born = Time.time };
                Send(BurstPacket(b, Me));
            }
        }

        private static void TickSets()
        {
            foreach (var set in _sets.Values)
            {
                if (set.Root == null || set.Rested) continue;
                if (set.BlendFrom >= 0f)   // client: ease onto the host's resting poses
                {
                    float t = Mathf.Clamp01((Time.time - set.BlendFrom) / 0.2f);
                    for (int i = 0; i < set.Bodies.Count && i < set.B.Rest.Length; i++)
                    {
                        var tr = set.Bodies[i].transform; var c = set.B.Rest[i];
                        tr.SetPositionAndRotation(Vector3.Lerp(set.FromPos[i], c.Pos, t), Quaternion.Slerp(set.FromRot[i], c.Rot, t));
                    }
                    set.Rested = t >= 1f;
                    continue;
                }
                if (!CoopNet.IsHost) continue;
                bool still = true;
                foreach (var rb in set.Bodies)
                    if (rb != null && !rb.IsSleeping() && (rb.linearVelocity.sqrMagnitude > 0.0025f || rb.angularVelocity.sqrMagnitude > 0.25f)) still = false;
                if (!still) set.StillSince = -1f; else if (set.StillSince < 0f) set.StillSince = Time.time;
                if (!(set.StillSince >= 0f && Time.time - set.StillSince > 0.4f) && Time.time - set.Born < 4f) continue;
                set.Rested = true;
                set.B.Rest = new Chunk[set.Bodies.Count];
                for (int i = 0; i < set.Bodies.Count; i++)
                {
                    var rb = set.Bodies[i];
                    rb.isKinematic = true;
                    set.B.Rest[i] = new Chunk { Pos = rb.transform.position, Rot = rb.transform.rotation };
                }
                CoopNet.SendReliable(RestPacket(set.B));
            }
        }

        /// <summary>Host: a peer asked for the roster (join, level change): the chunks that already lie around.</summary>
        public static void ResendRested()
        {
            foreach (var set in _sets.Values)
            {
                if (!set.Rested || set.B.Rest == null) continue;
                var at = new Burst { Guid = set.B.Guid, Part = set.B.Part, Pos = set.B.Pos, Rot = set.B.Rot, Chunks = set.B.Rest };
                CoopNet.SendReliable(BurstPacket(at, 0));
                CoopNet.SendReliable(RestPacket(set.B));
            }
        }

        /// <summary>Host: the rested chunks as raw packets (burst-at-rest + rest per set), for a catch-up replay to one peer.</summary>
        internal static List<byte[]> RestedPackets()
        {
            var list = new List<byte[]>();
            foreach (var set in _sets.Values)
            {
                if (!set.Rested || set.B.Rest == null) continue;
                var at = new Burst { Guid = set.B.Guid, Part = set.B.Part, Pos = set.B.Pos, Rot = set.B.Rot, Chunks = set.B.Rest };
                list.Add(BurstPacket(at, 0).CopyData());
                list.Add(RestPacket(set.B).CopyData());
            }
            return list;
        }

        /// <summary>Client roster: parts the host's enemy lacks.</summary>
        public static void ApplyMissing(string guid, NPC npc, byte mask)
        {
            if (mask == 0) return;
            _missing[guid] = (byte)(MissingMask(guid) | mask);   // kept even when the enemy is not loaded yet: Tick re-applies it
            if (npc == null) return;
            for (int part = 0; part < 3; part++)
            {
                var bone = (mask & (1 << part)) == 0 ? null : PartBone(npc, part);
                if (bone != null) bone.localScale = Vector3.zero;
            }
        }
    }
}
