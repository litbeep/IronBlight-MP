using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Mirrors the local first-person weapon Animator(s) (per animator, per layer: state hash, normalized time,
    /// layer weight) to peers so the doll's cloned FP rig plays the same animation. Sender: samples the active
    /// GunHandler's animators (~15 Hz + immediately on a state change). Receiver: stores the latest sample per peer;
    /// DollWeaponRig applies it with Animator.Play when the state differs or time drifts.
    /// Demo (IBMP_DEMO_WEAPON=1): the sender has no real input, so a hidden "ghost" clone of the weapon rig is
    /// driven by the demo script and sampled instead.
    /// </summary>
    internal static class FpAnimSync
    {
        public struct LayerSample { public int Full; public float T; public byte W; }
        public sealed class AnimSample { public int PathHash; public LayerSample[] L; public float[] P = new float[0]; }   // P = non-trigger controller params, in controller order
        public sealed class Remote { public byte Wid; public AnimSample[] A; public float Recv; public int Seq; }

        private static readonly Dictionary<int, Remote> _remote = new Dictionary<int, Remote>();
        public static bool TryGet(int key, out Remote r) => _remote.TryGetValue(key, out r);
        public static void Forget(int key) => _remote.Remove(key);
        public static void Reset() { _remote.Clear(); _sampleId = 0; DestroyGhost(); }

        public static void ApplyRemote(int key, byte wid, AnimSample[] a)
        {
            _remote.TryGetValue(key, out var old);
            _remote[key] = new Remote { Wid = wid, A = a, Recv = Time.time, Seq = (old != null ? old.Seq : 0) + 1 };
        }

        public static void Write(LiteNetLib.Utils.NetDataWriter w, byte wid, int sourceKey, AnimSample[] a)
        {
            CoopNet.BeginFpAnim(w, wid, sourceKey, (byte)a.Length);
            foreach (var s in a)
            {
                w.Put(s.PathHash); w.Put((byte)s.L.Length);
                foreach (var l in s.L) { w.Put(l.Full); w.Put(l.T); w.Put(l.W); }
                w.Put((byte)s.P.Length);
                foreach (var f in s.P) w.Put(f);
            }
        }

        /// <summary>Parses the body after (type, wid, sourceKey): n, then per animator (path hash, layers...).</summary>
        public static AnimSample[] Read(LiteNetLib.Utils.NetDataReader r)
        {
            int n = r.GetByte();
            var res = new AnimSample[n];
            for (int i = 0; i < n; i++)
            {
                if (r.AvailableBytes < 5) return null;
                var s = new AnimSample { PathHash = r.GetInt() };
                int lc = r.GetByte();
                if (r.AvailableBytes < lc * 9) return null;
                s.L = new LayerSample[lc];
                for (int l = 0; l < lc; l++) s.L[l] = new LayerSample { Full = r.GetInt(), T = r.GetFloat(), W = r.GetByte() };
                if (r.AvailableBytes < 1) return null;
                int pc = r.GetByte();
                if (r.AvailableBytes < pc * 4) return null;
                s.P = new float[pc];
                for (int k = 0; k < pc; k++) s.P[k] = r.GetFloat();
                res[i] = s;
            }
            return res;
        }

        /// <summary>The animator root of a GunHandler's first-person weapon rig (the node that owns Arms_Rig + the gun rig).
        /// Handlers also carry a stale disabled "TT33_With_Anims" sibling; prefer the active animator child, then any
        /// non-stale one, then the parent of whatever Arms_Rig lives under the handler.</summary>
        public static Transform FindRigRoot(GunHandler gh)
        {
            if (gh == null) return null;
            var rp = gh.transform.Find("Recoil Position");
            Transform fallback = null;
            if (rp != null)
                for (int i = 0; i < rp.childCount; i++)
                {
                    var c = rp.GetChild(i);
                    if (c == null || c.GetComponent<Animator>() == null) continue;
                    if (c.gameObject.activeSelf) return c;
                    if (fallback == null && (c.name != "TT33_With_Anims" || gh.gameObject.name == "TT-33")) fallback = c;
                }
            if (fallback != null) return fallback;
            foreach (var t in gh.GetComponentsInChildren<Transform>(true))
                if (t != null && t.name == "Arms_Rig" && t.parent != null)
                {
                    for (var q = t.parent; q != null && q != gh.transform; q = q.parent)
                        if (q.GetComponent<Animator>() != null && q.name != "TT33_With_Anims") return q;
                }
            return null;
        }

        /// <summary>Diagnostics (IBMP_FPANIM_LOG=1): lists every animator under a handler with active flags and controller, and which one FindRigRoot picked.</summary>
        public static readonly bool Diag = Environment.GetEnvironmentVariable("IBMP_FPANIM_LOG") == "1";
        /// <summary>The non-trigger controller parameters of an animator as floats (bool 0/1), in controller order. Triggers
        /// (FireGun, Reload 2, IsEndReload, CockGun) cannot be read back; the mirrored state hashes cover those.</summary>
        public static float[] ReadParams(Animator a)
        {
            var l = new List<float>();
            try
            {
                for (int i = 0; i < a.parameterCount; i++)
                {
                    var pr = a.GetParameter(i);
                    switch (pr.type)
                    {
                        case AnimatorControllerParameterType.Float: l.Add(a.GetFloat(pr.nameHash)); break;
                        case AnimatorControllerParameterType.Int: l.Add(a.GetInteger(pr.nameHash)); break;
                        case AnimatorControllerParameterType.Bool: l.Add(a.GetBool(pr.nameHash) ? 1f : 0f); break;
                    }
                }
            }
            catch (Exception) { }
            return l.ToArray();
        }

        public static string ParamString(Animator a)
        {
            var sb = new StringBuilder();
            try
            {
                for (int i = 0; i < a.parameterCount; i++)
                {
                    var pr = a.GetParameter(i);
                    string v;
                    switch (pr.type)
                    {
                        case AnimatorControllerParameterType.Float: v = a.GetFloat(pr.nameHash).ToString("F2"); break;
                        case AnimatorControllerParameterType.Int: v = a.GetInteger(pr.nameHash).ToString(); break;
                        default: v = a.GetBool(pr.nameHash) ? "1" : "0"; break;
                    }
                    sb.Append(pr.name).Append('=').Append(v).Append(' ');
                }
            }
            catch (Exception e) { sb.Append("err " + e.Message); }
            return sb.ToString();
        }

        public static void LogCandidates(GunHandler gh, string who)
        {
            if (!Diag || gh == null) return;
            try
            {
                var pick = FindRigRoot(gh);
                var sb = new StringBuilder($"[fpanim-diag] {who} {gh.gameObject.name} handlerActive={gh.gameObject.activeInHierarchy} picked='{(pick != null ? pick.name : "<null>")}' animators(list)={(gh.animators != null ? gh.animators.Count : -1)}:");
                foreach (var a in gh.GetComponentsInChildren<Animator>(true))
                {
                    if (a == null) continue;
                    sb.Append($"\n    '{a.name}' selfActive={a.gameObject.activeSelf} hier={a.gameObject.activeInHierarchy} enabled={a.enabled} ctrl={(a.runtimeAnimatorController != null ? a.runtimeAnimatorController.name : "<none>")} layers={a.layerCount} path={RelPath(a.transform, gh.transform)}{(pick != null && a.transform == pick ? " <== PICK" : "")}");
                }
                if (gh.animators != null)
                    for (int i = 0; i < gh.animators.Count; i++) { var a = gh.animators[i]; sb.Append($"\n    handler.animators[{i}] = {(a != null ? RelPath(a.transform, gh.transform) + " ctrl=" + (a.runtimeAnimatorController != null ? a.runtimeAnimatorController.name : "?") : "<null>")}"); }
                MelonLogger.Msg(sb.ToString());
            }
            catch (Exception e) { MelonLogger.Warning("[fpanim-diag] " + e.Message); }
        }

        /// <summary>Path of an animator relative to the weapon rig root ("~" for the root's own animator).</summary>
        public static string RelPath(Transform t, Transform root)
        {
            if (t == root) return "~";
            var sb = new StringBuilder(t.name);
            for (var q = t.parent; q != null && q != root; q = q.parent) sb.Insert(0, q.name + "/");
            return sb.ToString();
        }

        // ---------------------------------------------------------------- sender

        private static byte _sampleId;
        private static Animator[] _anims;
        private static int[] _pathHashes;
        private static Transform _animsRoot;
        private static int[] _lastFull = new int[0];
        private static float[][] _lastParams = new float[0][];
        private static float _nextSend;
        private static float _lastSendT;
        private static int _sent, _stateLogs;

        public static void SenderTick(WeaponSync.State st)
        {
            try
            {
                if (!CoopNet.IsRunning) return;
                var def = WeaponSync.DefById(st.Id);
                if (def == null || !st.Has(WeaponSync.FlagDrawn) || !DollWeaponRig.FpWanted(def))
                { _sampleId = 0; if (WeaponSync.DemoActive && _ghost != null) { DestroyGhost(); _demoSeq = null; } return; }
                if (WeaponSync.DemoActive) DemoDrive(def, st);
                if (_sampleId != def.Id || _anims == null || !AnimsAlive()) { if (!Acquire(def)) return; }

                float now = Time.time;
                bool changed = false;
                int idx = 0;
                for (int i = 0; i < _anims.Length; i++)
                {
                    var a = _anims[i];
                    int lc = a.layerCount;
                    for (int l = 0; l < lc; l++)
                    {
                        int full = a.GetCurrentAnimatorStateInfo(l).fullPathHash;
                        if (idx >= _lastFull.Length) { changed = true; }
                        else if (_lastFull[idx] != full) { changed = true; if (_stateLogs++ < 600) MelonLogger.Msg($"[fpanim] sender anim{i} L{l} state {_lastFull[idx]} -> {full} t={a.GetCurrentAnimatorStateInfo(l).normalizedTime:F2} clip={ClipName(a, l)}{(Diag && l == 0 ? " params: " + ParamString(a) : "")}"); }
                        idx++;
                    }
                }
                for (int i = 0; i < _anims.Length; i++)
                {
                    var pv = ReadParams(_anims[i]);
                    if (i >= _lastParams.Length || _lastParams[i] == null || _lastParams[i].Length != pv.Length) { changed = true; continue; }
                    for (int k = 0; k < pv.Length; k++) if (Mathf.Abs(pv[k] - _lastParams[i][k]) > 0.01f) { changed = true; break; }
                }
                if (!changed && now < _nextSend) return;
                _nextSend = now + 0.066f;

                var w = new LiteNetLib.Utils.NetDataWriter();
                var lf = new List<int>();
                var lp = new List<float[]>();
                int n = 0;
                foreach (var a in _anims) if (a.layerCount > 0) n++;
                CoopNet.BeginFpAnim(w, def.Id, -1, (byte)n);
                for (int i = 0; i < _anims.Length; i++)
                {
                    var a = _anims[i];
                    int lc = a.layerCount; if (lc <= 0) continue;
                    if (lc > 8) lc = 8;
                    w.Put(_pathHashes[i]); w.Put((byte)lc);
                    for (int l = 0; l < lc; l++)
                    {
                        var si = a.GetCurrentAnimatorStateInfo(l);
                        w.Put(si.fullPathHash); w.Put(si.normalizedTime);
                        w.Put((byte)Mathf.Clamp(Mathf.RoundToInt(a.GetLayerWeight(l) * 255f), 0, 255));
                        lf.Add(si.fullPathHash);
                    }
                    var pv = ReadParams(a);
                    w.Put((byte)pv.Length);
                    foreach (var f in pv) w.Put(f);
                    lp.Add(pv);
                }
                _lastParams = lp.ToArray();
                _lastFull = lf.ToArray();
                CoopNet.SendFpAnimPacket(w);
                if (++_sent == 1 || _sent % 300 == 0) MelonLogger.Msg($"[fpanim] sent #{_sent} ({w.Length} B) weapon={def.Name} anims={n} ghost={_ghost != null}");
            }
            catch (Exception e) { MelonLogger.Warning("[fpanim] sender: " + e.Message); _sampleId = 0; _anims = null; }
        }

        private static string ClipName(Animator a, int l)
        {
            try { var ci = a.GetCurrentAnimatorClipInfo(l); return ci.Length > 0 ? ci[0].clip.name : "-"; } catch (Exception e) { return "err:" + e.Message; }
        }

        private static bool AnimsAlive()
        {
            foreach (var a in _anims) if (a == null) return false;
            return true;
        }

        private static bool Acquire(WeaponDef def)
        {
            Transform root = null;
            if (WeaponSync.DemoActive)
            {
                if (_ghost == null || _ghostFor != def.Id) BuildGhost(def);
                root = _ghost != null ? _ghost.transform : null;
            }
            else
            {
                var gh = WeaponSync.HandlerFor(def.Id);
                if (gh != null)
                {
                    root = FindRigRoot(gh);
                    if (root != null && !root.gameObject.activeInHierarchy) return false;   // not drawn yet
                }
            }
            if (root == null) return false;
            var list = new List<Animator>(); var hs = new List<int>();
            foreach (var a in root.GetComponentsInChildren<Animator>(true))
                if (a != null && a.isActiveAndEnabled && a.layerCount > 0) { list.Add(a); hs.Add(Animator.StringToHash(RelPath(a.transform, root))); }
            if (list.Count == 0) return false;
            _anims = list.ToArray(); _pathHashes = hs.ToArray(); _animsRoot = root; _sampleId = def.Id; _lastFull = new int[0]; _lastParams = new float[0][];
            MelonLogger.Msg($"[fpanim] sampling {list.Count} animator(s) for {def.Name} (ghost={_ghost != null}) root='{root.name}'");
            if (!WeaponSync.DemoActive) LogCandidates(WeaponSync.HandlerFor(def.Id), "SENDER");
            return true;
        }

        // ---------------------------------------------------------------- demo ghost

        private static GameObject _ghost;
        private static byte _ghostFor;
        private static string _demoPhaseKey;
        private static float _demoNextStep;
        private static int _demoSeqIdx = -1;
        private static List<string> _demoSeq;

        private static void DestroyGhost()
        {
            try { if (_ghost != null) UnityEngine.Object.Destroy(_ghost); } catch (Exception) { }
            _ghost = null; _anims = null;
        }

        private static void BuildGhost(WeaponDef def)
        {
            DestroyGhost();
            GameObject holder = null;
            try
            {
                var gh = WeaponSync.HandlerFor(def.Id);
                if (gh == null) return;
                Transform src = FindRigRoot(gh);
                if (src == null) return;
                holder = new GameObject("IBMP_FpGhostHolder"); holder.SetActive(false);
                var clone = UnityEngine.Object.Instantiate(src.gameObject, holder.transform);
                clone.name = "IBMP_FpGhost_" + def.Name;
                var doomed = new List<GameObject>();
                foreach (var t in clone.GetComponentsInChildren<Transform>(true))
                    if (t != null && t.gameObject != clone && (t.GetComponent<ParticleSystem>() != null || t.GetComponent<Light>() != null)) doomed.Add(t.gameObject);
                foreach (var g in doomed) if (g != null) UnityEngine.Object.DestroyImmediate(g);
                var comps = clone.GetComponentsInChildren<Component>(true);
                for (int pass = 0; pass < 3; pass++)
                    foreach (var comp in comps)
                    {
                        if (comp == null) continue;
                        string n = comp.GetIl2CppType().Name;
                        if (n == "Transform" || n == "Animator") continue;
                        bool isRend = n.EndsWith("Renderer", StringComparison.Ordinal) || n == "MeshFilter";
                        bool isCol = n.EndsWith("Collider", StringComparison.Ordinal);
                        int myPass = n == "Rigidbody" ? 2 : (isCol ? 1 : 0);
                        if (myPass != pass) continue;
                        UnityEngine.Object.DestroyImmediate(comp);
                    }
                clone.transform.SetParent(null, false);
                clone.transform.position = new Vector3(0f, -800f, 0f);
                UnityEngine.Object.DontDestroyOnLoad(clone);
                foreach (var a in clone.GetComponentsInChildren<Animator>(true))
                {
                    a.applyRootMotion = false; a.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                    try { a.fireEvents = false; } catch (Exception) { }
                }
                clone.SetActive(true);
                foreach (var a in clone.GetComponentsInChildren<Animator>(true))
                {
                    for (var t = a.transform; t != null; t = t.parent) t.gameObject.SetActive(true);
                    a.enabled = true; a.Rebind(); a.Update(0f);
                }
                UnityEngine.Object.Destroy(holder); holder = null;
                _ghost = clone; _ghostFor = def.Id; _demoPhaseKey = null;
                MelonLogger.Msg($"[fpanim] demo ghost built for {def.Name}");
            }
            catch (Exception e) { MelonLogger.Warning("[fpanim] ghost: " + e.Message); try { if (holder != null) UnityEngine.Object.Destroy(holder); } catch (Exception) { } }
        }

        /// <summary>Scripted animation for the ghost, keyed off the demo flags, driven through the controller's own
        /// parameters (Reload1 / "Reload 2" / Reload3 / IsEndReload / IsHolster) like the game's GunHandler does.</summary>
        private static readonly int PReload1 = Animator.StringToHash("Reload1"), PReload2 = Animator.StringToHash("Reload 2"),
            PReload3 = Animator.StringToHash("Reload3"), PEnd = Animator.StringToHash("IsEndReload"), PHolster = Animator.StringToHash("IsHolster"),
            PEmpty = Animator.StringToHash("IsEmpty"), PFire = Animator.StringToHash("FireGun"), PFiring = Animator.StringToHash("FiringGun"), PLast = Animator.StringToHash("IsLastReload");
        private static int _demoStep;

        // Scripted reload (delay after the previous step, action). Magazine guns: Reload1 (mag out) -> trigger Reload 2
        // (mag in) -> Reload3 (cock / finish) -> IsEndReload. Shell guns (TOZ-34 / RMB-93): Reload1 (open) -> Reload 2 per shell
        // (the last with IsLastReload) -> Reload3 (close / pump) -> IsEndReload.
        private static List<(float Delay, string Act)> ReloadScript(WeaponDef def)
        {
            if (def.Cls == WeaponClass.Shotgun)
                return new List<(float, string)>
                {
                    (0f, "R1on"), (1.6f, "R1off+R2"), (1.5f, "R2"), (1.5f, "Last+R2"), (1.6f, "R3on"), (1.7f, "R3off+End"),
                };
            return new List<(float, string)> { (0f, "R1on"), (1.9f, "R1off+Last+R2"), (2.1f, "R3on"), (2.1f, "R3off+End") };
        }

        private static List<(float Delay, string Act)> _script;

        private static void DemoDrive(WeaponDef def, WeaponSync.State st)
        {
            if (_ghost == null || _ghostFor != def.Id) return;
            var anims = _ghost.GetComponentsInChildren<Animator>(true);
            if (anims.Length == 0 || anims[0].layerCount <= 0) return;
            var a = anims[0];
            bool reload = st.Has(WeaponSync.FlagReloading);
            float now = Time.time;
            if (reload && _demoSeq == null)
            {
                _demoSeq = new List<string>(); _demoStep = 0; _demoNextStep = now; _script = ReloadScript(def);
            }
            if (!reload && _demoSeq != null)
            {
                _demoSeq = null;
                a.SetBool(PReload1, false); a.SetBool(PReload3, false); a.SetBool(PLast, false); a.SetFloat(PEmpty, 0f);
            }
            if (_demoSeq != null && _demoStep < _script.Count && now >= _demoNextStep)
            {
                string act = _script[_demoStep].Act;
                if (act.Contains("R1on")) { a.SetBool(PReload1, true); a.SetFloat(PEmpty, 1f); }   // empty gun = full reload incl. chambering
                if (act.Contains("R1off")) a.SetBool(PReload1, false);
                if (act.Contains("Last")) a.SetBool(PLast, true);
                if (act.Contains("R2")) a.SetTrigger(PReload2);
                if (act.Contains("R3on")) a.SetBool(PReload3, true);
                if (act.Contains("R3off")) { a.SetBool(PReload3, false); a.SetBool(PLast, false); }
                if (act.Contains("End")) { a.SetTrigger(PEnd); a.SetFloat(PEmpty, 0f); }
                MelonLogger.Msg($"[fpanim] demo reload step {_demoStep} '{act}' now in clip {ClipName(a, 0)} t={a.GetCurrentAnimatorStateInfo(0).normalizedTime:F2}");
                _demoStep++;
                if (_demoStep < _script.Count) _demoNextStep = now + _script[_demoStep].Delay;
            }
        }
    }
}
