using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using Il2Cpp;

namespace IronBlightMP.Sync
{
    // Enemy animation sync (protocol /9). The host watches each living enemy's animator every frame and describes it
    // as three "records": the state each layer is in or heading to, and the non-trigger parameters. A record carries
    // how long ago it started, so the client applies it on the same playback timeline as the movement. Records travel
    // in the snapshot entry's extension block and are repeated while fresh, so a lost packet costs one send interval
    // (a reliable resend would arrive after its playback time). Triggers are not sent: what they do is a state change.
    //
    // Extension block:
    //   u8 head (1 faking, 2 L0 record, 4 L1 record, 8 param record, 16 L0 in transition, 32 L1 in transition)
    //   u8 seq0, u16 time0, u8 seq1, u16 time1, u8 layer1Weight, u8 rootLayer, u8 seqP
    //   [i32 stateHash, u16 ageMs, u16 fadeMs, u16 offsetMs]   per layer record
    //   [u16 bools, u16 ageMs, u8 n, n x u8]                   param record (floats/ints other than MoveSpeed)
    // time = normalizedTime mod 64, in 1/1024 (clamped to 2 for a non-looping state).
    internal static class AnimWire
    {
        public const byte Faking = 1, Rec0 = 2, Rec1 = 4, RecP = 8, Trans0 = 16, Trans1 = 32;
        public const int MaxBytes = 40;
        private const double FreshMs = 700.0;

        public static readonly int HashMoveSpeed = Animator.StringToHash("MoveSpeed");
        public static readonly int HashIdleAnim = Animator.StringToHash("IdleAnim");

        public static ushort PackTime(float t) => (ushort)(Mathf.Repeat(Mathf.Max(0f, t), 64f) * 1024f);
        public static bool Fresh(double ageMs) => ageMs < FreshMs;

        public sealed class Params
        {
            public int[] Bools, Numbers;   // name hashes, in the controller's own order (same on both peers)
            public bool[] IsInt;
        }
        private static readonly Dictionary<int, Params> _params = new Dictionary<int, Params>();

        public static Params Of(Animator a)
        {
            var c = a.runtimeAnimatorController;
            int key = c != null ? c.GetInstanceID() : 0;
            if (_params.TryGetValue(key, out var p)) return p;
            var bools = new List<int>(); var nums = new List<int>(); var ints = new List<bool>();
            for (int i = 0; i < a.parameterCount; i++)
            {
                var par = a.GetParameter(i);
                if (par.type == AnimatorControllerParameterType.Bool) { if (bools.Count < 16) bools.Add(par.nameHash); }
                else if (par.type != AnimatorControllerParameterType.Trigger && par.nameHash != HashMoveSpeed && nums.Count < 6)
                { nums.Add(par.nameHash); ints.Add(par.type == AnimatorControllerParameterType.Int); }
            }
            p = new Params { Bools = bools.ToArray(), Numbers = nums.ToArray(), IsInt = ints.ToArray() };
            if (bools.Count + nums.Count > 0) _params[key] = p;   // an uninitialised animator reports none: ask again
            return p;
        }

        public static void Clear() { _params.Clear(); }

        public static Animator AnimatorOf(NPC npc)
        {
            try { return npc.animator != null ? npc.animator : npc.GetComponentInChildren<Animator>(true); } catch { return null; }
        }
    }

    /// <summary>Host: what one enemy's animator has been doing.</summary>
    internal sealed class AnimTrack
    {
        private struct Layer
        {
            public byte Seq; public int Hash; public float Time, Length; public bool Trans, Loop;
            public double StartMs; public ushort FadeMs, OffsetMs;
        }
        private Layer _l0, _l1;
        private float _weight1;
        private byte _seqP; private ushort _bools; private readonly byte[] _nums = new byte[6]; private int _nNums; private double _paramMs;
        public float MoveSpeed;
        private bool _have;
        private Animator _anim;
        private int _sends;

        public void Sample(NPC npc, double now)
        {
            if (_anim == null) _anim = AnimWire.AnimatorOf(npc);
            var a = _anim;
            if (a == null || !a.isActiveAndEnabled) return;
            var p = AnimWire.Of(a);
            MoveSpeed = a.GetFloat(AnimWire.HashMoveSpeed);
            SampleLayer(a, 0, ref _l0, now);
            if (a.layerCount > 1) { SampleLayer(a, 1, ref _l1, now); _weight1 = a.GetLayerWeight(1); }

            ushort bools = 0;
            for (int i = 0; i < p.Bools.Length; i++) if (a.GetBool(p.Bools[i])) bools |= (ushort)(1 << i);
            bool changed = !_have || bools != _bools || _nNums != p.Numbers.Length;
            _nNums = p.Numbers.Length;
            for (int i = 0; i < p.Numbers.Length; i++)
            {
                byte v = (byte)Mathf.Clamp(p.IsInt[i] ? a.GetInteger(p.Numbers[i]) : Mathf.RoundToInt(a.GetFloat(p.Numbers[i])), 0, 255);
                if (v != _nums[i]) { _nums[i] = v; changed = true; }
            }
            if (changed) { _seqP++; _bools = bools; _paramMs = now; }
            _have = true;
        }

        private void SampleLayer(Animator a, int l, ref Layer s, double now)
        {
            bool trans = a.IsInTransition(l);
            var st = trans ? a.GetNextAnimatorStateInfo(l) : a.GetCurrentAnimatorStateInfo(l);
            int hash = st.fullPathHash;
            float time = st.normalizedTime, length = st.length;
            if (hash == 0) return;
            bool changed = !_have || hash != s.Hash
                           || (trans && !s.Trans && time < s.Time - 0.01f)      // a transition into the same state again
                           || (!st.loop && time < s.Time - 0.3f);                // restarted without a transition
            if (changed)
            {
                s.Seq++; s.Hash = hash; s.StartMs = now;
                float fade = 0f;
                if (trans)
                {
                    var ti = a.GetAnimatorTransitionInfo(l);
                    fade = ti.durationUnit == DurationUnit.Fixed ? ti.duration : ti.duration * a.GetCurrentAnimatorStateInfo(l).length;
                }
                s.FadeMs = (ushort)Mathf.Clamp(fade * 1000f, 0f, 60000f);
                s.OffsetMs = (ushort)Mathf.Clamp((st.loop ? Mathf.Repeat(time, 1f) : Mathf.Clamp01(time)) * length * 1000f, 0f, 60000f);
            }
            s.Time = time; s.Length = length; s.Trans = trans; s.Loop = st.loop;
        }

        /// <summary>Append the extension block for one snapshot entry.</summary>
        public bool Write(NetDataWriter w, NPC npc, double batchMs)
        {
            if (!_have) return false;
            _sends++;
            bool periodic = _sends % 10 == 1;
            bool r0 = periodic || AnimWire.Fresh(batchMs - _l0.StartMs);
            bool r1 = _l1.Hash != 0 && (periodic || AnimWire.Fresh(batchMs - _l1.StartMs));
            bool rp = periodic || AnimWire.Fresh(batchMs - _paramMs);
            byte head = (byte)((npc.isFakingDeath ? AnimWire.Faking : 0) | (r0 ? AnimWire.Rec0 : 0) | (r1 ? AnimWire.Rec1 : 0) | (rp ? AnimWire.RecP : 0)
                               | (_l0.Trans ? AnimWire.Trans0 : 0) | (_l1.Trans ? AnimWire.Trans1 : 0));
            w.Put(head);
            w.Put(_l0.Seq); w.Put(Time(_l0));
            w.Put(_l1.Seq); w.Put(Time(_l1));
            w.Put((byte)Mathf.Clamp(Mathf.RoundToInt(_weight1 * 255f), 0, 255));
            w.Put((byte)npc.gameObject.layer);
            w.Put(_seqP);
            if (r0) WriteLayer(w, _l0, batchMs);
            if (r1) WriteLayer(w, _l1, batchMs);
            if (rp)
            {
                w.Put(_bools); w.Put(Age(batchMs - _paramMs)); w.Put((byte)_nNums);
                for (int i = 0; i < _nNums; i++) w.Put(_nums[i]);
            }
            return true;
        }

        // the wire time wraps at 64 cycles: fine for a loop, but a finished one-shot (lying dead for minutes) must not
        private static ushort Time(in Layer s) => AnimWire.PackTime(s.Loop ? s.Time : Mathf.Min(s.Time, 2f));

        private static ushort Age(double ms) => (ushort)Math.Max(0, Math.Min(60000, ms));
        private static void WriteLayer(NetDataWriter w, in Layer s, double batchMs)
        {
            w.Put(s.Hash); w.Put(Age(batchMs - s.StartMs)); w.Put(s.FadeMs); w.Put(s.OffsetMs);
        }
    }

    /// <summary>The per-snapshot part of the block: what the client interpolates between.</summary>
    internal struct AnimSample
    {
        public bool Has;
        public byte Head, Seq0, Seq1, SeqP, Weight1, RootLayer;
        public float Time0, Time1;
    }

    /// <summary>Client: records received for one enemy and what of them has been applied to its animator.</summary>
    internal sealed class AnimMirror
    {
        private struct LayerRec { public byte Seq; public int Hash; public double StartMs; public float Fade, Offset; }
        private struct ParamRec { public byte Seq; public ushort Bools; public double StartMs; public byte[] Nums; }

        private readonly List<LayerRec> _q0 = new List<LayerRec>(), _q1 = new List<LayerRec>();
        private readonly List<ParamRec> _qp = new List<ParamRec>();
        private int _done0 = -1, _done1 = -1;
        private double _wrongSince0 = -1, _wrongSince1 = -1;
        private Animator _anim;

        public void Clear() { _q0.Clear(); _q1.Clear(); _qp.Clear(); _done0 = _done1 = -1; _wrongSince0 = _wrongSince1 = -1; }

        public AnimSample Read(NetDataReader r, int len, double batchMs)
        {
            var s = new AnimSample();
            int end = r.Position + len;
            if (len >= 10)
            {
                s.Has = true;
                s.Head = r.GetByte();
                s.Seq0 = r.GetByte(); s.Time0 = r.GetUShort() / 1024f;
                s.Seq1 = r.GetByte(); s.Time1 = r.GetUShort() / 1024f;
                s.Weight1 = r.GetByte(); s.RootLayer = r.GetByte(); s.SeqP = r.GetByte();
                if ((s.Head & AnimWire.Rec0) != 0 && r.Position + 10 <= end) ReadLayer(r, _q0, s.Seq0, batchMs);
                if ((s.Head & AnimWire.Rec1) != 0 && r.Position + 10 <= end) ReadLayer(r, _q1, s.Seq1, batchMs);
                if ((s.Head & AnimWire.RecP) != 0 && r.Position + 5 <= end)
                {
                    var p = new ParamRec { Seq = s.SeqP, Bools = r.GetUShort(), StartMs = batchMs - r.GetUShort() };
                    p.Nums = new byte[Math.Min(r.GetByte(), Math.Max(0, end - r.Position))];
                    for (int i = 0; i < p.Nums.Length; i++) p.Nums[i] = r.GetByte();
                    int at = _qp.Count;
                    while (at > 0 && _qp[at - 1].StartMs > p.StartMs + 2.0) at--;
                    if (!(at > 0 && _qp[at - 1].Seq == p.Seq)) _qp.Insert(at, p);
                    if (_qp.Count > 16) _qp.RemoveAt(0);
                }
            }
            if (r.Position < end) r.SkipBytes(end - r.Position);
            return s;
        }

        private static void ReadLayer(NetDataReader r, List<LayerRec> q, byte seq, double batchMs)
        {
            var x = new LayerRec { Seq = seq, Hash = r.GetInt() };
            x.StartMs = batchMs - r.GetUShort(); x.Fade = r.GetUShort() / 1000f; x.Offset = r.GetUShort() / 1000f;
            int at = q.Count;
            while (at > 0 && q[at - 1].StartMs > x.StartMs + 2.0) at--;
            if (at > 0 && q[at - 1].Seq == seq) return;
            q.Insert(at, x);
            if (q.Count > 16) q.RemoveAt(0);
        }

        private static float TimeAt(byte seqA, float a, byte seqB, float b, float f)
        {
            if (seqA != seqB) return a;
            float d = b - a;
            if (d < -32f) d += 64f;
            return a + d * f;
        }

        /// <summary>Bring the local animator to where the host's was at render time R. a/b are the samples around R.</summary>
        public void Apply(NPC npc, double R, double now, in AnimSample a, in AnimSample b, float f)
        {
            if (!a.Has) return;
            if (_anim == null) _anim = AnimWire.AnimatorOf(npc);
            var an = _anim;
            if (an == null) return;
            var n = b.Has ? b : a;

            ApplyBody(npc, a);
            if (!an.isActiveAndEnabled) return;

            // parameters first: the newest record that is due
            int ip = -1;
            for (int i = 0; i < _qp.Count && _qp[i].StartMs <= R; i++) ip = i;
            if (ip >= 0)
            {
                var rec = _qp[ip];
                var p = AnimWire.Of(an);
                for (int i = 0; i < p.Bools.Length; i++)
                {
                    bool want = (rec.Bools & (1 << i)) != 0;
                    if (an.GetBool(p.Bools[i]) != want) an.SetBool(p.Bools[i], want);
                }
                for (int i = 0; i < p.Numbers.Length && i < rec.Nums.Length; i++)
                {
                    if (p.IsInt[i]) { if (an.GetInteger(p.Numbers[i]) != rec.Nums[i]) an.SetInteger(p.Numbers[i], rec.Nums[i]); }
                    else if (Mathf.Abs(an.GetFloat(p.Numbers[i]) - rec.Nums[i]) > 0.01f) an.SetFloat(p.Numbers[i], rec.Nums[i]);
                }
                if (ip > 0) _qp.RemoveRange(0, ip);
            }

            float speed = ApplyLayer(an, 0, _q0, ref _done0, ref _wrongSince0, R, now, a.Seq0, TimeAt(a.Seq0, a.Time0, n.Seq0, n.Time0, f), (a.Head & AnimWire.Trans0) != 0);
            if (an.layerCount > 1)
            {
                an.SetLayerWeight(1, Mathf.Lerp(a.Weight1, n.Weight1, f) / 255f);
                ApplyLayer(an, 1, _q1, ref _done1, ref _wrongSince1, R, now, a.Seq1, TimeAt(a.Seq1, a.Time1, n.Seq1, n.Time1, f), (a.Head & AnimWire.Trans1) != 0);
            }
            an.speed = speed;
        }

        // Returns the playback speed that walks layer 0 back into phase (1 when it is in phase).
        private float ApplyLayer(Animator an, int layer, List<LayerRec> q, ref int done, ref double wrongSince, double R, double now,
                                 byte hostSeq, float hostTime, bool hostTrans)
        {
            int i = -1;
            for (int k = 0; k < q.Count && q[k].StartMs <= R; k++) i = k;
            if (i < 0) return 1f;
            var rec = q[i];
            if (i > 0) { q.RemoveRange(0, i); }

            bool trans = an.IsInTransition(layer);
            var cur = an.GetCurrentAnimatorStateInfo(layer);
            var tgt = trans ? an.GetNextAnimatorStateInfo(layer) : cur;

            if (done != rec.Seq)
            {
                bool first = done < 0;
                done = rec.Seq; wrongSince = -1;
                float elapsed = (float)Math.Max(0, (R - rec.StartMs) / 1000.0);
                // already heading there at about the right time (the parameters took it): leave it alone
                if (tgt.fullPathHash == rec.Hash && Mathf.Abs(tgt.normalizedTime * tgt.length - (rec.Offset + elapsed)) < 0.06f) return 1f;
                if (first || elapsed > 0.5f) Snap(an, layer, rec.Hash, hostSeq == rec.Seq ? hostTime : 0f);   // (evaluated later this frame)
                else an.CrossFadeInFixedTime(rec.Hash, Mathf.Max(0f, rec.Fade - elapsed), layer, rec.Offset + elapsed);
                return 1f;
            }

            // backstop: something else moved this layer (or a crossfade was lost)
            if (tgt.fullPathHash != rec.Hash)
            {
                if (wrongSince < 0) wrongSince = now;
                else if (now - wrongSince > 150.0 && !hostTrans && hostSeq == rec.Seq)
                {
                    Snap(an, layer, rec.Hash, hostTime);   // tgt is the wrong state: its length says nothing about ours
                    wrongSince = -1;
                }
                return 1f;
            }
            wrongSince = -1;

            // phase
            if (trans || hostTrans || hostSeq != rec.Seq) return 1f;
            // the animator still shows last frame: compare with where it will be once this frame is evaluated
            float upcoming = cur.normalizedTime + Time.deltaTime * an.speed / Mathf.Max(0.05f, cur.length);
            float d = hostTime - Mathf.Repeat(upcoming, 64f);
            if (cur.loop) d -= Mathf.Round(d);
            else if (hostTime >= 1f && cur.normalizedTime >= 1f) return 1f;   // both finished: nothing to see
            if (Mathf.Abs(d) > 0.15f) { Snap(an, layer, rec.Hash, cur.normalizedTime + d); return 1f; }
            float seconds = d * cur.length;
            return Mathf.Abs(seconds) < 0.015f ? 1f : 1f + Mathf.Clamp(seconds * 3f, -0.3f, 0.3f);
        }

        private static void Snap(Animator an, int layer, int hash, float normalized) => an.Play(hash, layer, Mathf.Max(0f, normalized));

        // Fake death is the host's decision: the flag the game's code reads, and the layer its colliders move to.
        private void ApplyBody(NPC npc, in AnimSample a)
        {
            bool faking = (a.Head & AnimWire.Faking) != 0;
            if (npc.isFakingDeath != faking)
            {
                npc.isFakingDeath = faking;
            }
            var root = npc.gameObject;
            int was = root.layer;
            if (was != a.RootLayer)
                foreach (var t in npc.GetComponentsInChildren<Transform>(true))
                    if (t.gameObject.layer == was) t.gameObject.layer = a.RootLayer;
        }

        /// <summary>The copy goes back to the game (client alone in the scene).</summary>
        public void Release(NPC npc)
        {
            try
            {
                if (_anim != null) _anim.speed = 1f;
                // no game routine is waiting to get it up again (we stopped or never started one)
                if (npc != null && npc.isFakingDeath && !npc.GetIsDead()) npc.StartCoroutine(npc.WaitFakingDeath());
            }
            catch (Exception e) { MelonLogger.Warning("[enemy] releasing animation threw: " + e.Message); }
            Clear();
        }

        /// <summary>The death path owns the animator from here.</summary>
        public void Stop()
        {
            try { if (_anim != null) _anim.speed = 1f; } catch { }
            Clear();
        }
    }
}
