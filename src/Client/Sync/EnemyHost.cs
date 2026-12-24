using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Host side of enemy sync (protocol /11): the roster (u16 id &lt;-&gt; GUID), batched unreliable snapshots on a
    /// shared host clock, and the reliable death / settled events. Wire formats live next to the code that writes
    /// them; the client half is in <see cref="EnemySync"/>.
    ///
    /// Snapshot batch (unreliable):  u8 type, u8 epoch, u32 seq, u32 hostMs, u8 part, u8 count, entries
    /// Entry:  u16 id, f32 x, f32 y, f32 z, u16 yaw (360/65536), u16 moveSpeed*1000, u8 flags, i8 target, f32 health,
    ///         [f32 qx qy qz qw  if FlagRot]  [u8 len + len bytes  if FlagExt]   (ext is reserved for animator state,
    ///         gib mask etc.: readers skip it, so later steps add data without touching this layout)
    /// flags: 1 attacking, 2 attacking door, 4 alert, 8 dying (dead, not settled yet), 16 rot present, 128 ext present.
    /// </summary>
    internal static class EnemyHost
    {
        public const int MaxPacket = 1000;   // LiteNetLib refuses unreliable packets over ~1020 B on this MTU; Steam unreliable allows ~1200
        public const byte FlagAttack = 1, FlagDoor = 2, FlagAlert = 4, FlagDying = 8, FlagRot = 16, FlagExt = 128;

        internal sealed class Rec
        {
            public ushort Id; public string Guid; public byte Kind; public NPC Npc; public int InstId;
            public bool Dead, Settled, LootDone;
            public byte Killer;                   // player id of who made the kill; 0 = the host, also for everything that is nobody's
            public bool SeenAlive;                // it was in a snapshot alive, so its death must be announced
            public double DeadAt;                 // HostClock ms
            public uint DeathMs; public byte Clip;
            public Vector3 LastPos; public Quaternion LastRot; public double StillSince;
            public Vector3 FinalPos; public Quaternion FinalRot; public int FinalHash; public float FinalNorm; public byte FinalLayer; public float FinalHealth;
            public byte IdleAnim;
            public AnimTrack Anim = new AnimTrack();
        }

        private static readonly Dictionary<int, Rec> _byInst = new Dictionary<int, Rec>();
        private static readonly Dictionary<string, Rec> _byGuid = new Dictionary<string, Rec>();
        private static readonly List<Rec> _newRecs = new List<Rec>();
        private static readonly List<Rec> _all = new List<Rec>();
        private static byte _epoch;
        private static ushort _next = 1;
        private static uint _seq;
        private static bool _fullRosterWanted;
        private static double _lastFullRoster;

        // stats (bench: `enemystats`)
        public static long Packets, Bytes, Entries, RosterPackets, EventPackets, MaxPacketSeen;
        public static string StatsLine => $"epoch={_epoch} enemies={_all.Count} snapPkts={Packets} snapBytes={Bytes} entries={Entries} maxPkt={MaxPacketSeen} rosterPkts={RosterPackets} eventPkts={EventPackets}";
        public static void ResetStats() { Packets = Bytes = Entries = RosterPackets = EventPackets = MaxPacketSeen = 0; }

        /// <summary>Bench only: keep settled corpses in the stream, sized like living entries (measures a full level).</summary>
        public static bool StreamSettled;

        private static readonly System.Random _rng = new System.Random();

        public static void Clear()
        {
            EnemyLoot.HostClear();
            _byInst.Clear(); _byGuid.Clear(); _newRecs.Clear(); _all.Clear();
            _next = 1; _fullRosterWanted = false;
            byte e; do { e = (byte)_rng.Next(1, 256); } while (e == _epoch);
            _epoch = e;
        }

        public static void WantFullRoster() { _fullRosterWanted = true; }

        public static Rec Find(NPC npc)
        {
            if (npc == null) return null;
            _byInst.TryGetValue(npc.GetInstanceID(), out var r);
            return r;
        }

        public static Rec FindByGuid(string guid)
        {
            if (guid == null) return null;
            _byGuid.TryGetValue(guid, out var r);
            return r;
        }

        private static Rec Register(NPC npc, string guid, byte kind)
        {
            int inst = npc.GetInstanceID();
            if (_byInst.TryGetValue(inst, out var r)) return r;
            if (_epoch == 0) Clear();
            if (_byGuid.TryGetValue(guid, out r))
            {
                // the same spawner produced a new NPC instance (respawn): same id, state starts over
                _byInst.Remove(r.InstId);
                GibSync.Forget(guid);
                EnemyLoot.HostForget(guid);
                r.LootDone = false;
                r.Killer = 0;
                r.Npc = npc; r.InstId = inst; r.Anim = new AnimTrack(); r.SeenAlive = false; r.Dead = false; r.Settled = false; r.DeadAt = 0; r.StillSince = 0;
                _byInst[inst] = r; _newRecs.Add(r);
                return r;
            }
            r = new Rec { Id = _next++, Guid = guid, Kind = kind, Npc = npc, InstId = inst };
            _byInst[inst] = r; _byGuid[guid] = r; _all.Add(r); _newRecs.Add(r);
            return r;
        }

        // ---- per tick ----

        private static NetDataWriter _w;
        private static int _count, _part;
        private static uint _batchMs;
        private static int _countPos;

        public static void BeginTick()
        {
            _batchMs = HostClock.Now;
            _w = null; _count = 0; _part = 0;
        }

        private static void StartBatch()
        {
            _w = new NetDataWriter();
            _w.Put((byte)PacketType.NpcSnapshot); _w.Put(_epoch); _w.Put(++_seq); _w.Put(_batchMs); _w.Put((byte)_part++);
            _countPos = _w.Length; _w.Put((byte)0); _count = 0;
        }

        private static void SendBatch()
        {
            if (_w == null || _count == 0) { _w = null; return; }
            FlushRosterIfNeeded();   // ids registered while this batch was filled
            // patch the count byte
            var data = _w.Data; data[_countPos] = (byte)_count;
            Packets++; Bytes += _w.Length; Entries += _count; if (_w.Length > MaxPacketSeen) MaxPacketSeen = _w.Length;
            CoopNet.SendNpcSnapshot(_w);
            _w = null; _count = 0;
        }

        public static void EndTick()
        {
            SendBatch();
            FlushRosterIfNeeded();
            EnemyLoot.HostFlush(_epoch, false);
        }

        /// <summary>Every frame, not just send frames: an animator state change is timed to the frame it happened.</summary>
        public static void SampleAnims()
        {
            double now = HostClock.NowD;
            for (int i = 0; i < _all.Count; i++)
            {
                var r = _all[i];
                if (r.Dead || r.Npc == null) continue;
                try { if (!r.Npc.GetIsDead()) r.Anim.Sample(r.Npc, now); }
                catch (Exception e) { MelonLogger.Warning("[enemy] animator sample threw: " + e.Message); }
            }
        }

        private static readonly NetDataWriter _ext = new NetDataWriter();

        public static void Add(NPC npc, string guid, byte kind, int targetPlayer)
        {
            var r = Register(npc, guid, kind);
            r.Npc = npc;
            bool dead = npc.GetIsDead();
            double now = HostClock.NowD;
            var t = npc.transform;
            if (!dead) r.SeenAlive = true;
            if (StreamSettled && r.Settled) dead = false;
            if (dead)
            {
                if (!r.LootDone) { r.LootDone = true; EnemyLoot.HostCapture(guid, npc); }
                // A kill that never reached the AnimateDeath hook as a real death (an enemy killed while faking death):
                // announce it here, one send tick late at most.
                if (!r.Dead && r.SeenAlive) Announce(r, npc, true, false, false);
                if (!r.Dead) { r.Dead = true; r.DeadAt = now - 6000; r.DeathMs = HostClock.Now; r.Clip = ReadClip(npc); r.StillSince = now; r.LastPos = t.position; r.LastRot = t.rotation; }
                if (r.Settled)
                {
                    // The game can still move a corpse long after it looked at rest (ground align / safe-move tweens that
                    // start late, e.g. on level load): when it has moved and stopped again, send the new pose.
                    if ((byte)npc.gameObject.layer != r.FinalLayer) { r.FinalLayer = (byte)npc.gameObject.layer; SendSettled(r); return; }
                    if ((t.position - r.FinalPos).sqrMagnitude < 0.008f * 0.008f && Quaternion.Angle(t.rotation, r.FinalRot) < 1f) return;
                    if ((t.position - r.LastPos).sqrMagnitude > 0.002f * 0.002f || Quaternion.Angle(t.rotation, r.LastRot) > 0.2f)
                    { r.StillSince = now; r.LastPos = t.position; r.LastRot = t.rotation; return; }
                    if (now - r.StillSince < 500) return;
                    r.FinalPos = t.position; r.FinalRot = t.rotation;
                    MelonLogger.Msg($"[enemy] corpse {r.Guid.Substring(0, Math.Min(8, r.Guid.Length))} moved after settling; sending the new pose");
                    SendSettled(r);
                    return;
                }
                // moving still? (AlignToGround / safe-move tweens run for a while after Die)
                if ((t.position - r.LastPos).sqrMagnitude > 0.002f * 0.002f || Quaternion.Angle(t.rotation, r.LastRot) > 0.2f)
                { r.StillSince = now; r.LastPos = t.position; r.LastRot = t.rotation; }
                float norm = 0f; int hash = 0;
                var an = GetAnim(npc);
                if (an != null) { var st = an.GetCurrentAnimatorStateInfo(0); norm = st.normalizedTime; hash = st.fullPathHash; }
                double deadFor = now - r.DeadAt;
                if (deadFor >= 1000 && now - r.StillSince >= 700 && (norm >= 1f || deadFor >= 5000))
                {
                    r.Settled = true;
                    r.FinalPos = t.position; r.FinalRot = t.rotation; r.FinalLayer = (byte)npc.gameObject.layer; r.FinalHealth = npc.health; r.FinalHash = hash; r.FinalNorm = Mathf.Min(norm, 1f);
                    r.Clip = ReadClip(npc);
                    if (an != null) r.IdleAnim = (byte)Mathf.Clamp(Mathf.RoundToInt(an.GetFloat(AnimWire.HashIdleAnim)), 0, 254);
                    SendSettled(r);
                    return;
                }
            }
            byte flags = 0;
            if (npc.isAttackingPlayer) flags |= FlagAttack;
            if (npc.isAttackingDoor) flags |= FlagDoor;
            if (!dead && npc.IsAlert) flags |= FlagAlert;
            if (dead) flags |= FlagDying | FlagRot;
            _ext.Reset();
            bool ext = !dead && r.Anim.Write(_ext, npc, _batchMs);
            if (ext) flags |= FlagExt;
            int need = 24 + (dead ? 16 : 0) + (ext ? 1 + _ext.Length : 0);
            if (_w == null) StartBatch();
            else if (_w.Length + need > MaxPacket || _count >= 250) { SendBatch(); StartBatch(); }
            Vector3 p = t.position;
            _w.Put(r.Id); _w.Put(p.x); _w.Put(p.y); _w.Put(p.z);
            _w.Put((ushort)(Mathf.Repeat(t.eulerAngles.y, 360f) * (65536f / 360f) % 65536f));
            _w.Put((ushort)Mathf.Clamp(Mathf.RoundToInt((ext ? r.Anim.MoveSpeed : npc.animationMoveSpeed) * 1000f), 0, 65535));
            _w.Put(flags);
            _w.Put((sbyte)(dead ? -1 : targetPlayer));
            _w.Put(npc.health);
            if (dead) { var q = t.rotation; _w.Put(q.x); _w.Put(q.y); _w.Put(q.z); _w.Put(q.w); }
            if (ext) { _w.Put((byte)_ext.Length); _w.Put(_ext.Data, 0, _ext.Length); }
            _count++;
        }

        private static Animator GetAnim(NPC npc)
        {
            try { return npc.animator != null ? npc.animator : npc.GetComponentInChildren<Animator>(true); } catch { return null; }
        }

        private static readonly int HashDeathAnim = Animator.StringToHash("DeathAnim");
        public static byte ReadClip(NPC npc)
        {
            var an = GetAnim(npc);
            if (an == null) return 255;
            try { return (byte)Mathf.Clamp(Mathf.RoundToInt(an.GetFloat(HashDeathAnim)), 0, 254); } catch { return 255; }
        }

        // ---- game hook (NPC.AnimateDeath, after the original ran) ----

        public static void OnAnimateDeath(NPC npc, bool playSfx, bool startDead, bool killAll, string guid, byte kind)
        {
            if (npc == null || string.IsNullOrEmpty(guid)) return;
            if (npc.isFakingDeath) return;                       // fake death: animation step, not a kill
            var r = Register(npc, guid, kind);
            if (r.Dead) return; // already announced (or dead since it was first seen)
            Announce(r, npc, playSfx, startDead, killAll);
        }

        /// <summary>A kill that skipped AnimateDeath (the enemy was faking death): announce it before Add does, with a sound.</summary>
        internal static void OnSilentKill(NPC npc)
        {
            var r = Find(npc);
            if (r != null && !r.Dead && r.SeenAlive) Announce(r, npc, false, false, true);
        }

        private static void Announce(Rec r, NPC npc, bool playSfx, bool startDead, bool killAll)
        {
            var t = npc.transform;
            double now = HostClock.NowD;
            r.Dead = true; r.Settled = false; r.DeadAt = now; r.DeathMs = HostClock.Now; r.StillSince = now;
            r.LastPos = t.position; r.LastRot = t.rotation; r.Clip = ReadClip(npc);
            FlushRosterIfNeeded();   // the id must be known before the event that names it
            var w = new NetDataWriter();
            w.Put((byte)PacketType.NpcDeath); w.Put(_epoch); w.Put(r.Id); w.Put(r.Guid); w.Put(r.DeathMs); w.Put(r.Clip);
            Vector3 p = t.position; Quaternion q = t.rotation;
            w.Put(p.x); w.Put(p.y); w.Put(p.z); w.Put(q.x); w.Put(q.y); w.Put(q.z); w.Put(q.w);
            w.Put((byte)((startDead ? 1 : 0) | (playSfx ? 2 : 0) | (killAll ? 4 : 0) | (npc.isFakingDeath ? 8 : 0)));   // 8: killed while faking (the game skips its corpse cleanup)
            w.Put(npc.health);       // the game counts the kill and clears encounters from it
            w.Put(r.Killer);
            EventPackets++;
            CoopNet.SendReliable(w);
            MelonLogger.Msg($"[enemy] death {r.Guid.Substring(0, Math.Min(8, r.Guid.Length))} id={r.Id} clip={r.Clip} startDead={startDead} killAll={killAll}");
        }

        private static void SendSettled(Rec r)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.NpcSettled); w.Put(_epoch); w.Put(r.Id); w.Put(r.Guid);
            WriteCorpse(w, r);
            EventPackets++;
            CoopNet.SendReliable(w);
        }

        private static void WriteCorpse(NetDataWriter w, Rec r)
        {
            w.Put(r.Clip);
            w.Put(r.FinalPos.x); w.Put(r.FinalPos.y); w.Put(r.FinalPos.z);
            w.Put(r.FinalRot.x); w.Put(r.FinalRot.y); w.Put(r.FinalRot.z); w.Put(r.FinalRot.w);
            w.Put(r.FinalHash); w.Put(r.FinalNorm); w.Put(r.FinalLayer); w.Put(r.IdleAnim); w.Put(r.FinalHealth);
        }

        // ---- roster ----

        private static void FlushRosterIfNeeded()
        {
            double now = HostClock.NowD;
            if (!_fullRosterWanted && now - _lastFullRoster > 10000.0 && _all.Count > 0) _fullRosterWanted = true;
            List<Rec> list;
            bool full = _fullRosterWanted;
            if (full) { list = _all; _fullRosterWanted = false; _lastFullRoster = now; _newRecs.Clear(); }
            else if (_newRecs.Count > 0) { list = new List<Rec>(_newRecs); _newRecs.Clear(); }
            else return;
            for (int i = 0; i < list.Count; )
            {
                var w = new NetDataWriter();
                w.Put((byte)PacketType.NpcRoster); w.Put(_epoch); w.Put(GibSync.LocalDifficulty());
                int cpos = w.Length; w.Put((byte)0);
                int n = 0;
                while (i < list.Count && n < 14 && w.Length < MaxPacket - 100)
                {
                    var r = list[i++];
                    w.Put(r.Id); w.Put(r.Guid); w.Put(r.Kind); w.Put(GibSync.MissingMask(r.Guid));
                    bool settled = r.Dead && r.Settled;
                    w.Put((byte)(settled ? 1 : r.Dead ? 2 : 0));
                    if (settled) WriteCorpse(w, r);
                    n++;
                }
                w.Data[cpos] = (byte)n;
                RosterPackets++;
                CoopNet.SendReliable(w);
            }
            if (full && list.Count > 0) EnemyLoot.HostFlush(_epoch, true);
        }
    }
}
