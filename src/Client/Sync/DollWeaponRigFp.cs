using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using Il2Cpp;
using MelonLoader;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// "FP merge" prototype: instead of the procedural gun + hand-authored poses, clone the game's own first-person
    /// weapon rig (Animator root with Arms_Rig + gun rig) onto the doll, place its Camera frame at the doll's eye
    /// and drive the doll's body arms with two-bone IK onto the FP Hand bones. Animation comes from the FP
    /// Animator itself (mirrored state hashes from the sender, see WeaponSync / FpAnim packet).
    /// Gate: IBMP_DOLL_FPRIG (unset/1 = TT-33 + MP5, 0 = off, all = every firearm that has a rig).
    /// Any failure falls back to the procedural path.
    /// </summary>
    internal sealed partial class DollWeaponRig
    {
        private sealed class FpRig
        {
            public GameObject Go;
            public Animator[] Anims;
            public string[] AnimPaths;
            public Transform HandL, HandR, ForeL, ForeR, UpperL, UpperR, MidL, MidR, ThumbL, ThumbR, Muzzle;
            public Transform Eject, MagEject;
            public Vector3 RelPos; public Quaternion RelRot; public float RelScale = 1f;
            public Vector3 AimDelta;   // HandShake-space offset from hip to aimed (WeaponModelRecoil.aimingPosition - normalPosition)
            public Dictionary<string, int> StateByName = new Dictionary<string, int>();
            public bool Logged, Fit;
            public int LastL0;
            public int[][] PHash; public AnimatorControllerParameterType[][] PType;   // non-trigger params per animator (controller order)
            public int[] AnimHashes; public int AppliedSeq; public int StateChanges, DriftFixes, Samples;
            public Transform[] Bones;
            public List<KeyValuePair<Transform, byte>> AttParts = new List<KeyValuePair<Transform, byte>>();
            public int AppliedAtt = -1;
            public List<KeyValuePair<Renderer, bool>> ReloadOnly = new List<KeyValuePair<Renderer, bool>>();   // renderer, enabled state when cloned
            public int ReloadShown = -1;
            public List<Transform[]> FingL = new List<Transform[]>(), FingR = new List<Transform[]>();   // FP chains
            public List<Transform[]> DollFingL = new List<Transform[]>(), DollFingR = new List<Transform[]>();
            public Vector3 Off;   // per-weapon eye-frame placement offset (see FpOffsetFor)
        }

        private readonly Dictionary<byte, FpRig> _fps = new Dictionary<byte, FpRig>();
        private readonly HashSet<byte> _fpFailed = new HashSet<byte>();
        private FpRig _fpCur;
        private bool _fpActive;
        private float _fpLogT;

        private static readonly string FpMode = (Environment.GetEnvironmentVariable("IBMP_DOLL_FPRIG") ?? "").Trim().ToLowerInvariant();
        private static float EnvF(string k, float d)
        {
            string s = Environment.GetEnvironmentVariable(k);
            return float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : d;
        }
        private static readonly float FpScale = EnvF("IBMP_FPRIG_SCALE", 1f);
        private static readonly float FpEyeUp = EnvF("IBMP_FPRIG_EYE_UP", 0.08f);
        private static readonly float FpEyeFwd = EnvF("IBMP_FPRIG_EYE_FWD", 0.09f);
        private static readonly float FpFade = EnvF("IBMP_FPRIG_FADE", 0.1f);
        private static readonly bool FpNoFade = FpFade <= 0f;
        private static readonly bool FpNoFingers = Environment.GetEnvironmentVariable("IBMP_FPRIG_NOFINGERS") == "1";
        private static readonly float FpDown = EnvF("IBMP_FPRIG_DOWN", 0f);

        internal static bool FpWanted(WeaponDef d)
        {
            if (d == null || d.Cls == WeaponClass.Melee) return false;
            if (FpMode == "" || FpMode == "all" || FpMode == "1,2,3,4,5,6,7,8") return true;
            if (FpMode == "0" || FpMode == "off" || FpMode == "none") return false;
            return FpIds.Contains(d.Id);
        }

        private static readonly HashSet<int> FpIds = ParseFpIds();
        private static HashSet<int> ParseFpIds()
        {
            var h = new HashSet<int>();
            foreach (var part in FpMode.Split(',')) if (int.TryParse(part.Trim(), out int v)) h.Add(v);
            return h;
        }

        /// <summary>Per-weapon nudge in the eye frame (x right, y up, z forward) for guns whose FP rig sits low/forward of the doll's
        /// shoulder. IBMP_FPRIG_OFF_&lt;id&gt;="x,y,z" overrides.</summary>
        private static Vector3 FpOffsetFor(WeaponDef def)
        {
            string e = Environment.GetEnvironmentVariable("IBMP_FPRIG_OFF_" + def.Id);
            if (!string.IsNullOrEmpty(e))
            {
                var p = e.Split(',');
                if (p.Length == 3 && float.TryParse(p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x)
                    && float.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float y)
                    && float.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z)) return new Vector3(x, y, z);
            }
            switch (def.Id)
            {
                case 2: return new Vector3(0f, 0.07f, 0f);
                case 8: return new Vector3(0f, 0.05f, 0f);   // SMGs / SR-3M ride low and forward of the shoulder
                default: return Vector3.zero;
            }
        }

        private void FpApplyReloadOnly(FpRig fp)
        {
            int want = _reload > 0.5f ? 1 : 0;
            if (fp.ReloadShown == want) return;
            fp.ReloadShown = want;
            foreach (var kv in fp.ReloadOnly) if (kv.Key != null) kv.Key.enabled = want == 1 && kv.Value;
        }

        public Transform FpMuzzle => (_fpActive && _fpCur != null) ? _fpCur.Muzzle : null;
        public Transform FpEject => (_fpActive && _fpCur != null) ? _fpCur.Eject : null;
        public Transform FpMagEject => (_fpActive && _fpCur != null) ? _fpCur.MagEject : null;

        private static Transform FindBone(FpRig fp, string n)
        {
            foreach (var t in fp.Bones) if (t != null && t.name == n) return t;
            return null;
        }

        private static string PathOf(Transform t, Transform stop)
        {
            var sb = new StringBuilder(t.name);
            for (var q = t.parent; q != null && q != stop; q = q.parent) sb.Insert(0, q.name + "/");
            return sb.ToString();
        }

        private FpRig BuildFp(WeaponDef def)
        {
            GameObject holder = null, clone = null;
            try
            {
                string forceFail = Environment.GetEnvironmentVariable("IBMP_FPRIG_FAIL");   // dev: test the procedural fallback, e.g. "3,5"
                if (!string.IsNullOrEmpty(forceFail) && Array.IndexOf(forceFail.Split(','), def.Id.ToString()) >= 0) throw new InvalidOperationException("forced failure (IBMP_FPRIG_FAIL)");
                var p = Player.instance;
                if (p == null) return null;
                GunHandler gh = null;
                foreach (var h in p.GetComponentsInChildren<GunHandler>(true))
                    if (h != null && h.gameObject.name == def.Name) { gh = h; break; }
                if (gh == null) { MelonLogger.Msg($"[fprig] no GunHandler '{def.Name}'"); return null; }
                FpAnimSync.LogCandidates(gh, "RECEIVER");
                Transform src = FpAnimSync.FindRigRoot(gh);
                if (src == null) { MelonLogger.Msg($"[fprig] {def.Name}: no animator root with Arms_Rig"); return null; }
                var cam = src.GetComponentInParent<Camera>();
                if (cam == null) { MelonLogger.Msg($"[fprig] {def.Name}: no Camera ancestor"); return null; }

                var fp = new FpRig();
                // Pose of the rig relative to the player's camera (how the game shows it in first person).
                var rel = cam.transform.worldToLocalMatrix * src.localToWorldMatrix;
                fp.RelPos = new Vector3(rel.m03, rel.m13, rel.m23);
                fp.RelRot = rel.rotation;
                fp.RelScale = rel.lossyScale.x;
                try
                {
                    var wm = gh.GetComponent<WeaponModelRecoil>();
                    if (wm != null)
                    {
                        Vector3 np = wm.normalPosition, ap = wm.aimingPosition, io = wm.aimingPositionIronSightOffset;
                        fp.AimDelta = (ap + io) - np;
                        MelonLogger.Msg($"[fprig] {def.Name}: WeaponModelRecoil normal={np} aim={ap} ironOffset={io} -> aimDelta={fp.AimDelta} handler.localPos={gh.transform.localPosition}");
                    }
                }
                catch (Exception e) { MelonLogger.Warning("[fprig] aim read: " + e.Message); }
                Transform muzzleSrc = gh.transform.Find("Muzzle");
                Matrix4x4 muzzleRel = muzzleSrc != null ? src.worldToLocalMatrix * muzzleSrc.localToWorldMatrix : Matrix4x4.identity;

                holder = new GameObject("IBMP_FpRigHolder");
                holder.SetActive(false);
                clone = UnityEngine.Object.Instantiate(src.gameObject, holder.transform);
                clone.name = "IBMP_FpRig_" + def.Name;

                // Drop particle / light / decal children wholesale.
                var doomed = new List<GameObject>();
                foreach (var t in clone.GetComponentsInChildren<Transform>(true))
                {
                    if (t == null || t.gameObject == clone) continue;
                    if (t.GetComponent<ParticleSystem>() != null || t.GetComponent<Light>() != null) doomed.Add(t.gameObject);
                }
                foreach (var g in doomed) if (g != null) UnityEngine.Object.DestroyImmediate(g);

                var comps = clone.GetComponentsInChildren<Component>(true);
                int removed = 0;
                for (int pass = 0; pass < 3; pass++)
                    foreach (var comp in comps)
                    {
                        if (comp == null) continue;
                        string n = comp.GetIl2CppType().Name;
                        if (n == "Transform" || n == "Animator" || n == "SkinnedMeshRenderer" || n == "MeshRenderer" || n == "MeshFilter") continue;
                        bool isCol = n.EndsWith("Collider", StringComparison.Ordinal);
                        bool isRb = n == "Rigidbody";
                        int myPass = isRb ? 2 : (isCol ? 1 : 0);
                        if (myPass != pass) continue;
                        UnityEngine.Object.DestroyImmediate(comp); removed++;
                    }

                var bones = new Dictionary<string, Transform>();
                fp.Bones = clone.GetComponentsInChildren<Transform>(true);
                foreach (var t in fp.Bones) if (t != null && !bones.ContainsKey(t.name)) bones[t.name] = t;
                Transform B(string n) => bones.TryGetValue(n, out var t) ? t : null;
                foreach (var t in fp.Bones)
                {
                    if (t == null) continue;
                    byte bit = 0;
                    switch (t.name.ToLowerInvariant())
                    {
                        case "lasersight": bit = WeaponSync.AttLaser; break;
                        case "sniperscope": bit = WeaponSync.AttScope; break;
                        case "reddot": bit = WeaponSync.AttRedDot; break;
                        case "silencer": case "suppressor": bit = WeaponSync.AttSilencer; break;
                        case "muzzlebrake": bit = WeaponSync.AttMuzzleBrake; break;
                        case "extendedbarrel": bit = WeaponSync.AttExtBarrel; break;
                        case "extendedmag": bit = WeaponSync.AttExtMag; break;
                    }
                    if (bit != 0) fp.AttParts.Add(new KeyValuePair<Transform, byte>(t, bit));
                }
                fp.HandL = B("Hand_L"); fp.HandR = B("Hand_R"); fp.ForeL = B("Lower_Arm_L"); fp.ForeR = B("Lower_Arm_R");
                fp.UpperL = B("Upper_Arm_L"); fp.UpperR = B("Upper_Arm_R");
                fp.MidL = B("Middle_L.001"); fp.MidR = B("Middle_R.001"); fp.ThumbL = B("Thumb_L.001"); fp.ThumbR = B("Thumb_R.001");
                if (fp.HandL == null || fp.HandR == null || fp.ForeL == null || fp.ForeR == null || fp.UpperL == null || fp.UpperR == null)
                { MelonLogger.Msg($"[fprig] {def.Name}: arm bones missing (HL={fp.HandL != null} HR={fp.HandR != null})"); UnityEngine.Object.Destroy(holder); return null; }

                if (!FpNoFingers)
                    try
                    {
                        foreach (var side in new[] { "L", "R" })
                            foreach (var fname in new[] { "Thumb", "Index", "Middle", "Ring", "Pinky" })
                            {
                                Transform start = null;
                                var handT = side == "L" ? fp.HandL : fp.HandR;
                                for (int ci = 0; ci < handT.childCount; ci++)
                                    if (handT.GetChild(ci).name == fname + "_" + side + ".001") { start = handT.GetChild(ci); break; }
                                var chainL = new List<Transform>();
                                for (var q = start; q != null && chainL.Count < 5; q = q.childCount > 0 ? q.GetChild(0) : null) chainL.Add(q);
                                var fc = chainL.ToArray();
                                string dside = side == "L" ? "Left" : "Right";
                                var dc = new List<Transform>();
                                for (int i = 1; i <= 4; i++) { var db = this.B($"mixamorig:{dside}Hand{(fname == "Pinkie" ? "Pinky" : fname)}{i}"); if (db != null) dc.Add(db); }
                                if (fc.Length >= 2 && dc.Count >= 2) { (side == "L" ? fp.FingL : fp.FingR).Add(fc); (side == "L" ? fp.DollFingL : fp.DollFingR).Add(dc.ToArray()); }
                            }
                        if (fp.FingR.Count == 0)
                        {
                            var nsb = new StringBuilder();
                            foreach (var t in fp.HandR.GetComponentsInChildren<Transform>(true)) nsb.Append(PathOf(t, fp.HandR)).Append(" | ");
                            MelonLogger.Msg($"[fprig] {def.Name} Hand_R descendants: {nsb}");
                        }
                        var fsb = new StringBuilder();
                        foreach (var c in fp.FingR) { fsb.Append('['); foreach (var t in c) fsb.Append(t.name).Append(' '); fsb.Append("] "); }
                        MelonLogger.Msg($"[fprig] {def.Name} finger chains L={fp.FingL.Count} R={fp.FingR.Count}: {fsb}");
                    }
                    catch (Exception e) { MelonLogger.Warning("[fprig] fingers: " + e.Message); fp.FingL.Clear(); fp.FingR.Clear(); fp.DollFingL.Clear(); fp.DollFingR.Clear(); }

                // Hide the first-person arms mesh (the body's own arms are driven onto the hand bones).
                int hidden = 0;
                foreach (var smr in clone.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    smr.updateWhenOffscreen = true;
                    smr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                    if (smr.name.StartsWith("Arms_Mesh", StringComparison.Ordinal)) { smr.enabled = false; hidden++; }
                }
                foreach (var mr in clone.GetComponentsInChildren<MeshRenderer>(true))
                {
                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                    if (mr.name == "Watch" || mr.name == "Chamber Bullet") mr.enabled = false;
                }
                // Loose ammo (spare shells / rounds) sits at its rest spot visible from the side; the reload clips move it
                // into the gun. Show it only while the peer reloads.
                foreach (var rr in clone.GetComponentsInChildren<Renderer>(true))
                {
                    if (rr == null || rr.name.StartsWith("Arms_Mesh", StringComparison.Ordinal)) continue;
                    string ln = rr.name.ToLowerInvariant();
                    bool loose = ln.StartsWith("shell", StringComparison.Ordinal) || ln.Contains("bullet") || ln.StartsWith("9x18mm_", StringComparison.Ordinal)
                                 || ln.StartsWith("12.5x40mm", StringComparison.Ordinal) || ln.StartsWith("7.62x", StringComparison.Ordinal);
                    if (loose) fp.ReloadOnly.Add(new KeyValuePair<Renderer, bool>(rr, rr.enabled));
                }
                fp.Off = FpOffsetFor(def);

                var anims = new List<Animator>(); var paths = new List<string>();
                foreach (var a in clone.GetComponentsInChildren<Animator>(true))
                {
                    if (a == null) continue;
                    a.applyRootMotion = false;
                    a.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                    try { a.fireEvents = false; } catch (Exception) { }
                    anims.Add(a); paths.Add(PathOf(a.transform, clone.transform));
                }
                fp.Anims = anims.ToArray(); fp.AnimPaths = paths.ToArray();
                fp.PHash = new int[fp.Anims.Length][]; fp.PType = new AnimatorControllerParameterType[fp.Anims.Length][];
                for (int i = 0; i < fp.Anims.Length; i++) FpBuildParams(fp, i);
                fp.AnimHashes = new int[fp.Anims.Length];
                for (int i = 0; i < fp.Anims.Length; i++) fp.AnimHashes[i] = Animator.StringToHash(FpAnimSync.RelPath(fp.Anims[i].transform, clone.transform));

                // Muzzle anchor.
                var mz = new GameObject("IBMP_FpMuzzle");
                mz.transform.SetParent(clone.transform, false);
                mz.transform.localPosition = new Vector3(muzzleRel.m03, muzzleRel.m13, muzzleRel.m23);
                mz.transform.localRotation = muzzleRel.rotation;
                fp.Muzzle = mz.transform;

                // Eject / mag eject anchors (map by relative path if inside the cloned rig, else create at relative pose).
                Transform MapOrCreateEject(Transform ghEject, string fallbackName)
                {
                    if (ghEject == null) return null;
                    if (ghEject == src || ghEject.IsChildOf(src))
                    {
                        string relPath = PathOf(ghEject, src);
                        var mapped = ghEject == src ? clone.transform : clone.transform.Find(relPath);
                        if (mapped != null) return mapped;
                    }
                    Matrix4x4 eRel = src.worldToLocalMatrix * ghEject.localToWorldMatrix;
                    var goE = new GameObject(fallbackName);
                    goE.transform.SetParent(clone.transform, false);
                    goE.transform.localPosition = new Vector3(eRel.m03, eRel.m13, eRel.m23);
                    goE.transform.localRotation = eRel.rotation;
                    return goE.transform;
                }
                fp.Eject = MapOrCreateEject(gh.ejectTransform, "IBMP_Eject");
                fp.MagEject = MapOrCreateEject(gh.magEjectTransform, "IBMP_MagEject");

                // Park under the doll root, pose it, then activate.
                clone.SetActive(false);
                clone.transform.SetParent(_root, false);
                SetLayer(clone, _root.gameObject.layer);
                UnityEngine.Object.Destroy(holder); holder = null;
                clone.transform.position = _root.position + Vector3.up * 1.5f;
                clone.transform.localScale = Vector3.one;
                fp.Go = clone;
                clone.SetActive(true);
                foreach (var a in fp.Anims)
                {
                    for (var t = a.transform; t != null && t != _root; t = t.parent) t.gameObject.SetActive(true);
                    a.enabled = true; a.speed = 1f;
                    a.Rebind(); a.Update(0f);
                }
                clone.SetActive(false);   // shown by the pose code

                var sb = new StringBuilder();
                sb.Append($"[fprig] built {def.Name}: stripped={removed} hiddenArms={hidden} rel.pos={fp.RelPos} rel.euler={fp.RelRot.eulerAngles} rel.scale={fp.RelScale:F3} anims=");
                foreach (var a in fp.Anims)
                {
                    sb.Append("\n   anim '").Append(PathOf(a.transform, clone.transform)).Append("' ctrl=").Append(a.runtimeAnimatorController != null ? a.runtimeAnimatorController.name : "<none>")
                      .Append(" layers=").Append(a.layerCount).Append(" params=[");
                    try { for (int i = 0; i < a.parameterCount; i++) { var pr = a.GetParameter(i); sb.Append(pr.name).Append(':').Append(pr.type.ToString()).Append(' '); } } catch (Exception e) { sb.Append("err " + e.Message); }
                    sb.Append("] clips=[");
                    try { foreach (var cl in a.runtimeAnimatorController.animationClips) sb.Append(cl.name).Append(':').Append(cl.length.ToString("F2")).Append(' '); } catch (Exception e) { sb.Append("err " + e.Message); }
                    sb.Append(']');
                    try { for (int l = 0; l < a.layerCount; l++) { var si = a.GetCurrentAnimatorStateInfo(l); sb.Append($"\n     L{l} '{a.GetLayerName(l)}' w={a.GetLayerWeight(l):F2} short={si.shortNameHash} full={si.fullPathHash} t={si.normalizedTime:F2}"); } } catch (Exception e) { sb.Append(" stateerr " + e.Message); }
                }
                MelonLogger.Msg(sb.ToString());
                return fp;
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[fprig] build {def.Name}: {e}");
                try { if (clone != null) UnityEngine.Object.Destroy(clone); if (holder != null) UnityEngine.Object.Destroy(holder); } catch (Exception) { }
                return null;
            }
        }

        /// <summary>Non-trigger parameter table of animator i (empty until the animator is active: parameterCount is 0 while inactive).</summary>
        private static void FpBuildParams(FpRig fp, int i)
        {
            var ph = new List<int>(); var pt = new List<AnimatorControllerParameterType>();
            try
            {
                for (int k = 0; k < fp.Anims[i].parameterCount; k++)
                {
                    var pr = fp.Anims[i].GetParameter(k);
                    if (pr.type == AnimatorControllerParameterType.Trigger) continue;
                    ph.Add(pr.nameHash); pt.Add(pr.type);
                }
            }
            catch (Exception) { }
            fp.PHash[i] = ph.ToArray(); fp.PType[i] = pt.ToArray();
        }

        /// <summary>Returns true when the FP path handled this frame (procedural pose skipped).</summary>
        private bool FpTick(WeaponDef def, bool drawn, float dt, float pitch)
        {
            bool want = FpWanted(def) && !_fpFailed.Contains(def.Id);
            if (!want)
            {
                if (_fpActive && _fpCur != null && _fpCur.Go != null) _fpCur.Go.SetActive(false);
                _fpActive = false; _fpCur = null;
                return false;
            }
            if (!_fps.TryGetValue(def.Id, out var fp))
            {
                fp = BuildFp(def);
                if (fp == null) { _fpFailed.Add(def.Id); MelonLogger.Msg($"[fprig] {def.Name}: falling back to the procedural rig"); return false; }
                _fps[def.Id] = fp;
            }
            if (fp.Go == null) { _fps.Remove(def.Id); return false; }
            if (_fpCur != fp)
            {
                if (_fpCur != null && _fpCur.Go != null) _fpCur.Go.SetActive(false);
                _fpCur = fp;
                // The new clone starts inactive: without this the "already shown" flag from the previous weapon survives the
                // switch, FpPose never activates the new clone and the doll stands there with empty hands (direct switch bug).
                _fpActive = false;
            }
            if (_w <= 0.001f)
            {
                if (_fpActive) { fp.Go.SetActive(false); _fpActive = false; }
                return true;
            }
            // procedural pivot off while the FP rig is shown
            if (_pivot != null && !_wasHidden) { _pivot.SetActive(false); _wasHidden = true; }
            try { FpPose(fp, dt, pitch); }
            catch (Exception e)
            {
                MelonLogger.Warning("[fprig] pose failed, falling back: " + e);
                _fpFailed.Add(def.Id); fp.Go.SetActive(false); _fpActive = false; _fpCur = null;
                return false;
            }
            return true;
        }

        private void FpPose(FpRig fp, float dt, float pitch)
        {
            if (float.IsNaN(pitch) || float.IsInfinity(pitch)) pitch = 0f;
            pitch = Mathf.DeltaAngle(0f, pitch);
            Vector3 up = Vector3.up;
            Vector3 fwdH = _root.forward; fwdH.y = 0f;
            if (fwdH.sqrMagnitude < 1e-4f) fwdH = Vector3.forward;
            fwdH.Normalize();
            Vector3 rightH = Vector3.Cross(up, fwdH).normalized;

            // Capture animated right hand world position before any spine/IK edits this frame.
            bool haveAnimHandR = _rHand != null;
            Vector3 animHandR = haveAnimHandR ? _rHand.position : Vector3.zero;
            float wR = Mathf.SmoothStep(0f, 1f, _w);
            float wL = Mathf.InverseLerp(0.6f, 1f, _w);

            float pc = Mathf.Clamp(pitch, -60f, 60f);
            float pEff = Mathf.Clamp(pc, -40f, 40f) * 0.8f * _w;
            foreach (var sb in _spineBones)
                if (sb != null) Rot(sb, Quaternion.AngleAxis(pEff / 3f, rightH) * sb.rotation);

            Vector3 head = _head != null ? _head.position : (_neck != null ? _neck.position + up * 0.1f : _root.position + up * 1.65f);
            Quaternion yawQ = Quaternion.LookRotation(fwdH, up);
            Quaternion eyeRot = yawQ * Quaternion.Euler(pc, 0f, 0f);
            Vector3 eyePos = head + up * FpEyeUp + fwdH * FpEyeFwd - up * (FpDown * (1f - _aim));

            float s = FpScale;
            Quaternion rot = eyeRot * fp.RelRot * Quaternion.Euler(-4f * _kick, 0f, 0f);
            float ak = Mathf.SmoothStep(0f, 1f, _aim);
            Vector3 relP = fp.RelPos + fp.AimDelta * ak + fp.Off;
            relP += new Vector3(0f, 0.004f * _kick, -0.035f * _kick);   // recoil kick (HandShake space)
            Vector3 pos = eyePos + eyeRot * (relP * s);
            if (!_fpActive) { _supportPull = Vector3.zero; fp.Go.transform.SetPositionAndRotation(pos, rot); fp.Go.SetActive(true); _fpActive = true; }
            fp.Go.transform.SetPositionAndRotation(pos, rot);
            Vector3 pl = _root.lossyScale;
            float inv = SafeInv((Mathf.Abs(pl.x) + Mathf.Abs(pl.y) + Mathf.Abs(pl.z)) / 3f);
            fp.Go.transform.localScale = Vector3.one * (fp.RelScale * s * inv);

            // Holster/draw transition: slerp from muzzle-down-forward to ready rotation and anchor HandR at the hanging hand.
            if (wR < 0.999f)
            {
                Quaternion stowRot = yawQ * Quaternion.Euler(65f, 0f, 0f) * fp.RelRot;
                fp.Go.transform.rotation = Quaternion.Slerp(stowRot, rot, wR);
                if (haveAnimHandR && fp.HandR != null)
                    fp.Go.transform.position += (1f - wR) * (animHandR - fp.HandR.position);
            }

            if (!fp.Logged) { fp.Logged = true; LogAnimators(fp); }
            if (!fp.Fit)
            {
                fp.Fit = true;
                try
                {
                    var camB = FindBone(fp, "Camera");
                    float fpR = Vector3.Distance(fp.UpperR.position, fp.ForeR.position) + Vector3.Distance(fp.ForeR.position, fp.HandR.position);
                    float doR = (_rArm != null && _rFore != null && _rHand != null) ? Vector3.Distance(_rArm.position, _rFore.position) + Vector3.Distance(_rFore.position, _rHand.position) : -1f;
                    float doL = (_lArm != null && _lFore != null && _lHand != null) ? Vector3.Distance(_lArm.position, _lFore.position) + Vector3.Distance(_lFore.position, _lHand.position) : -1f;
                    Vector3 camLocal = camB != null ? Quaternion.Inverse(eyeRot) * (camB.position - eyePos) : Vector3.zero;
                    Vector3 sh = Quaternion.Inverse(eyeRot) * (fp.UpperR.position - eyePos), dsh = _rArm != null ? Quaternion.Inverse(eyeRot) * (_rArm.position - eyePos) : Vector3.zero;
                    Vector3 hnd = Quaternion.Inverse(eyeRot) * (fp.HandR.position - eyePos);
                    MelonLogger.Msg($"[fprig] FIT {_def.Name}: FP arm length {fpR:F3} m vs doll R {doR:F3} / L {doL:F3} m | FP Camera bone in eye frame {camLocal} | FP shoulderR in eye frame {sh} vs doll shoulderR {dsh} | FP handR in eye frame {hnd} | rig lossyScale {fp.Go.transform.lossyScale} | doll lossyScale {_root.lossyScale} model {(_head != null ? _head.lossyScale.ToString() : "?")}");
                }
                catch (Exception e) { MelonLogger.Warning("[fprig] fit log: " + e.Message); }
            }
            FpApplyAttach(fp);
            FpApplyReloadOnly(fp);
            FpApplyAnim(fp);
            if (FpAnimSync.Diag && fp.Anims.Length > 0 && fp.Anims[0].layerCount > 0)
            {
                var a0 = fp.Anims[0]; var si0 = a0.GetCurrentAnimatorStateInfo(0);
                if (si0.fullPathHash != fp.LastL0)
                {
                    fp.LastL0 = si0.fullPathHash;
                    string cn = "-"; try { var ci = a0.GetCurrentAnimatorClipInfo(0); if (ci.Length > 0) cn = ci[0].clip.name; } catch (Exception) { }
                    MelonLogger.Msg($"[fpanim-diag] receiver L0 now {si0.fullPathHash} clip={cn} t={si0.normalizedTime:F2} | handL={fp.HandL.position} | {FpAnimSync.ParamString(a0)}");
                }
            }

            PullIntoReach(fp, dt, wL);

            // Left/right arms onto the FP hand bones.
            float reachErr = 0f;
            reachErr = Mathf.Max(reachErr, FpArm(fp, false, wR));
            // Mid draw/holster the right arm is only partly on the rig: hang the rig from where the hand really is (as the
            // procedural path does), faded out near full weight so normal reach misses don't move the gun.
            if (wR < 0.999f && _rHand != null && fp.HandR != null)
                fp.Go.transform.position += (_rHand.position - fp.HandR.position) * Mathf.Clamp01((1f - wR) * 10f);
            reachErr = Mathf.Max(reachErr, FpArm(fp, true, wL));

            _fpLogT += dt;
            if (_fpLogT > 3f)
            {
                _fpLogT = 0f;
                var sbl = new StringBuilder();
                sbl.Append($"[fprig] {_def.Name} samples={fp.Samples} stateChg={fp.StateChanges} driftFix={fp.DriftFixes} eye={eyePos} headBone={(_head != null)} reachErr={reachErr:F3} handR={fp.HandR.position} handL={fp.HandL.position} ");
                foreach (var a in fp.Anims)
                    for (int l = 0; l < a.layerCount; l++)
                    {
                        var si = a.GetCurrentAnimatorStateInfo(l);
                        sbl.Append($"| {a.name} L{l} w={a.GetLayerWeight(l):F2} s={si.shortNameHash} t={si.normalizedTime:F2} ");
                    }
                MelonLogger.Msg(sbl.ToString());
            }
        }

        /// <summary>Show/hide the clone's attachment parts (found by name at build time) per the peer's WeaponState bits.</summary>
        private void FpApplyAttach(FpRig fp)
        {
            if (fp.AppliedAtt == _stAttach) return;
            fp.AppliedAtt = _stAttach;
            var sb = new StringBuilder();
            foreach (var kv in fp.AttParts)
            {
                if (kv.Key == null) continue;
                bool on = (_stAttach & kv.Value) != 0;
                kv.Key.gameObject.SetActive(on);
                sb.Append(kv.Key.name).Append('=').Append(on ? '1' : '0').Append(' ');
            }
            MelonLogger.Msg($"[fprig] {_def.Name} attach bits={_stAttach} parts: {(sb.Length > 0 ? sb.ToString() : "<none>")}");
        }

        /// <summary>Apply the peer's mirrored FP animator samples: Play() on a state change or when time drifted.</summary>
        private void FpApplyAnim(FpRig fp)
        {
            if (!FpAnimSync.TryGet(_key, out var r) || r.Wid != _def.Id || r.Seq == fp.AppliedSeq) return;
            fp.AppliedSeq = r.Seq; fp.Samples++;
            float age = Mathf.Clamp(Time.time - r.Recv, 0f, 0.5f);
            foreach (var smp in r.A)
            {
                int idx = Array.IndexOf(fp.AnimHashes, smp.PathHash);
                if (idx < 0) continue;
                var a = fp.Anims[idx];
                // Mirror the controller parameters first: the state machine is parameter-driven (IsCocked picks the idle variant,
                // CheckAmmo/Reload1 hold the check/reload states ...), so forcing a state hash alone is undone within a frame.
                if (fp.PHash[idx].Length == 0 && a.parameterCount > 0) FpBuildParams(fp, idx);
                if (smp.P != null && smp.P.Length == fp.PHash[idx].Length)
                    for (int k = 0; k < smp.P.Length; k++)
                    {
                        switch (fp.PType[idx][k])
                        {
                            case AnimatorControllerParameterType.Float: a.SetFloat(fp.PHash[idx][k], smp.P[k]); break;
                            case AnimatorControllerParameterType.Int: a.SetInteger(fp.PHash[idx][k], Mathf.RoundToInt(smp.P[k])); break;
                            default: a.SetBool(fp.PHash[idx][k], smp.P[k] > 0.5f); break;
                        }
                    }
                int lc = Mathf.Min(a.layerCount, smp.L.Length);
                for (int l = 0; l < lc; l++)
                {
                    var rem = smp.L[l];
                    float w = rem.W / 255f;
                    if (Mathf.Abs(a.GetLayerWeight(l) - w) > 0.01f) a.SetLayerWeight(l, w);
                    var si = a.GetCurrentAnimatorStateInfo(l);
                    float len = Mathf.Max(0.05f, si.length);
                    if (si.fullPathHash != rem.Full && a.IsInTransition(l) && a.GetNextAnimatorStateInfo(l).fullPathHash == rem.Full)
                    {
                        // already fading into the sampled state: don't restart the crossfade every sample
                    }
                    else if (si.fullPathHash != rem.Full)
                    {
                        // Short crossfade into a freshly entered state; a late join (state already well in) snaps instead.
                        float tin = rem.T + age / len;
                        bool fade = !FpNoFade && si.fullPathHash != 0 && tin < 0.3f && !(si.length < 0.01f);
                        if (fade) a.CrossFadeInFixedTime(rem.Full, FpFade, l, Mathf.Max(0f, age + rem.T * len));
                        else a.Play(rem.Full, l, si.loop ? rem.T - Mathf.Floor(rem.T) : rem.T);
                        if (fp.StateChanges < 12) MelonLogger.Msg($"[fprig] {(fade ? "CrossFade" : "Play")} L{l}: want full={rem.Full} (cur {si.fullPathHash}) inTransition={a.IsInTransition(l)} next={a.GetNextAnimatorStateInfo(l).fullPathHash}");
                        fp.StateChanges++;
                        if (FpAnimSync.Diag && l == 0 && fp.StateChanges < 40) MelonLogger.Msg($"[fpanim-diag] receiver params: {FpAnimSync.ParamString(a)} hasState={a.HasState(l, rem.Full)}");
                        if (fp.StateChanges <= 12) MelonLogger.Msg($"[fprig] {_def.Name} L{l} state {si.fullPathHash} -> {rem.Full} @t={rem.T:F2}");
                    }
                    else
                    {
                        if (a.IsInTransition(l)) continue;   // mid-fade: times are not comparable
                        if (!si.loop && rem.T >= 1f && si.normalizedTime >= 1f) continue;   // both finished a one-shot state
                        float want = rem.T + age / len;
                        float diff = want - si.normalizedTime;
                        if (si.loop) diff -= Mathf.Round(diff);
                        if (Mathf.Abs(diff) * len > 0.12f)
                        {
                            a.Play(rem.Full, l, si.loop ? want - Mathf.Floor(want) : Mathf.Min(want, 0.999f));
                            fp.DriftFixes++;
                        }
                    }
                }
            }
        }

        private void LogAnimators(FpRig fp)
        {
            var sb = new StringBuilder($"[fprig] {_def.Name} live animators:");
            foreach (var a in fp.Anims)
            {
                sb.Append($"\n  '{a.name}' ctrl={(a.runtimeAnimatorController != null ? a.runtimeAnimatorController.name : "?")} layers={a.layerCount} params=[");
                try { for (int i = 0; i < a.parameterCount; i++) { var pr = a.GetParameter(i); sb.Append(pr.name).Append(':').Append(pr.type.ToString()).Append(' '); } } catch (Exception e) { sb.Append("err " + e.Message); }
                sb.Append("]");
                var seen = new HashSet<string>();
                try
                {
                    foreach (var cl in a.runtimeAnimatorController.animationClips)
                    {
                        if (cl == null || !seen.Add(cl.name)) continue;
                        for (int l = 0; l < a.layerCount; l++)
                        {
                            int h1 = Animator.StringToHash(cl.name), h2 = Animator.StringToHash(a.GetLayerName(l) + "." + cl.name);
                            bool s1 = a.HasState(l, h1), s2 = a.HasState(l, h2);
                            if (s1 || s2) { sb.Append($"\n    L{l} state '{cl.name}' short={h1} full={h2}"); if (a == fp.Anims[0]) fp.StateByName[cl.name] = h1; }
                        }
                    }
                }
                catch (Exception e) { sb.Append(" statescan err " + e.Message); }
                try { for (int l = 0; l < a.layerCount; l++) { var si = a.GetCurrentAnimatorStateInfo(l); sb.Append($"\n    cur L{l} '{a.GetLayerName(l)}' w={a.GetLayerWeight(l):F2} short={si.shortNameHash} full={si.fullPathHash} t={si.normalizedTime:F2} len={si.length:F2} loop={si.loop}"); } } catch (Exception) { }
            }
            MelonLogger.Msg(sb.ToString());
        }

        private const float MaxReachPull = 0.45f;
        private Vector3 _supportPull;   // doll yaw frame

        /// <summary>The rig hangs off the doll's eye, which a hunched (crouch-walking) body pushes further forward than its
        /// arms reach: the gun then floats ahead of the hands. Move the rig towards the shoulders until the wrists get there.</summary>
        private void PullIntoReach(FpRig fp, float dt, float supportWeight = 1f)
        {
            if (_rArm == null || _rFore == null || _rHand == null || fp.HandR == null) return;
            Vector3 shift = OutOfReach(_rArm, _rFore, _rHand, fp.HandR.position);   // the gun hand comes first, every frame
            Vector3 extra = Vector3.zero;
            if (_lArm != null && _lFore != null && _lHand != null && fp.HandL != null && supportWeight > 0.001f)
            {
                // The support hand may ask for a little more. Not when it is far out (reload, one-handed clip, the SR-3M's
                // foregrip): closing that gap would push the stock through the head.
                float miss = OutOfReach(_lArm, _lFore, _lHand, fp.HandL.position + shift).magnitude;
                float k = (1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.2f, 0.35f, miss))) * supportWeight;
                for (int i = 0; i < 3 && k > 0f; i++)
                    extra += OutOfReach(_lArm, _lFore, _lHand, fp.HandL.position + shift + extra) * k;
            }
            // Eased, so a support hand that leaves or returns cannot make the gun jump.
            Quaternion yaw = Quaternion.Euler(0f, _root.eulerAngles.y, 0f);
            _supportPull = Vector3.Lerp(_supportPull, Quaternion.Inverse(yaw) * extra, 1f - Mathf.Exp(-12f * dt));
            shift += yaw * _supportPull;
            shift += OutOfReach(_rArm, _rFore, _rHand, fp.HandR.position + shift);
            shift = Vector3.ClampMagnitude(shift, MaxReachPull);
            if (shift.sqrMagnitude > 1e-8f) fp.Go.transform.position += shift;
        }

        /// <summary>Vector that brings <paramref name="target"/> back to just inside the arm's length (zero if already there).</summary>
        private static Vector3 OutOfReach(Transform upper, Transform fore, Transform hand, Vector3 target)
        {
            float len = Vector3.Distance(upper.position, fore.position) + Vector3.Distance(fore.position, hand.position);
            Vector3 d = upper.position - target;
            float m = d.magnitude;
            return m > len * 0.98f ? d * ((m - len * 0.98f) / m) : Vector3.zero;
        }

        /// <summary>Doll arm IK onto the FP weapon hand; returns the remaining wrist error (m).</summary>
        private float FpArm(FpRig fp, bool left, float weight = 1f) => FpArm(
            left,
            left ? fp.UpperL : fp.UpperR,
            left ? fp.ForeL : fp.ForeR,
            left ? fp.HandL : fp.HandR,
            left ? fp.MidL : fp.MidR,
            left ? fp.ThumbL : fp.ThumbR,
            left ? fp.FingL : fp.FingR,
            left ? fp.DollFingL : fp.DollFingR,
            weight);

        /// <summary>Doll arm IK onto a first-person hand rig (weapon or journal), blended by <paramref name="weight"/>;
        /// returns the remaining wrist error (m).</summary>
        private float FpArm(
            bool left,
            Transform fUp, Transform fFore, Transform fHand, Transform fMid, Transform fThumb,
            IList<Transform[]> fpChains, IList<Transform[]> dollChains,
            float weight = 1f)
        {
            Transform dUp = left ? _lArm : _rArm, dFore = left ? _lFore : _rFore, dHand = left ? _lHand : _rHand;
            Transform dMid = left ? _lMid : _rMid, dThumb = left ? _lThumb : _rThumb;
            if (dUp == null || dFore == null || dHand == null || fUp == null || fFore == null || fHand == null) return 0f;
            float w = Mathf.Clamp01(weight);
            if (w <= 0f) return 0f;

            Vector3 target = fHand.position;
            Vector3 pole = fFore.position - Vector3.Lerp(fUp.position, fHand.position, 0.5f);
            if (pole.sqrMagnitude < 1e-8f) pole = Vector3.down;

            Quaternion animUp = dUp.rotation;
            Quaternion animForeLocal = dFore.localRotation;
            if (!SolveArm(dUp, dFore, dHand, target, pole)) return 0f;
            if (w < 0.999f)
            {
                Quaternion ikUp = dUp.rotation;
                Quaternion ikForeLocal = dFore.localRotation;
                Rot(dUp, Quaternion.Slerp(animUp, ikUp, w));
                Quaternion foreLocal = Quaternion.Slerp(animForeLocal, ikForeLocal, w);
                Rot(dFore, dFore.parent != null ? dFore.parent.rotation * foreLocal : foreLocal);
            }

            if (fMid != null && fThumb != null && dMid != null && dThumb != null)
            {
                Vector3 f = fMid.position - fHand.position;
                Vector3 sd = fThumb.position - fMid.position;
                if (f.sqrMagnitude > 1e-10f)
                {
                    f.Normalize();
                    Vector3 n = Vector3.Cross(f, sd);
                    if (n.sqrMagnitude > 1e-12f)
                    {
                        n.Normalize();
                        if (left) n = -n;
                        OrientHand(dHand, dMid, dThumb, left, f, n, w);
                    }
                }
            }
            if (fpChains != null && dollChains != null)
                FpFingers(fpChains, dollChains, w);
            return Vector3.Distance(dHand.position, target);
        }

        /// <summary>Curl the doll's fingers like the FP hand: aim each doll finger segment along the matching FP segment
        /// (world space; the hands are already aligned by OrientHand), root to tip.</summary>
        private void FpFingers(IList<Transform[]> fpChains, IList<Transform[]> dollChains, float weight = 1f)
        {
            float w = Mathf.Clamp01(weight);
            if (w <= 0f) return;
            int count = Mathf.Min(fpChains.Count, dollChains.Count);
            for (int c = 0; c < count; c++)
            {
                var fc = fpChains[c]; var dc = dollChains[c];
                if (fc == null || dc == null || fc.Length < 2 || dc.Length < 2) continue;
                int segs = dc.Length - 1;
                for (int i = 0; i < segs; i++)
                {
                    int fi = Mathf.Min(i, fc.Length - 2);   // FP chains are shorter: the tip reuses the last FP segment
                    if (fc[fi] == null || fc[fi + 1] == null || dc[i] == null || dc[i + 1] == null) break;
                    Vector3 want = fc[fi + 1].position - fc[fi].position;
                    Vector3 have = dc[i + 1].position - dc[i].position;
                    if (want.sqrMagnitude < 1e-10f || have.sqrMagnitude < 1e-10f) break;
                    Quaternion targetRot = Quaternion.FromToRotation(have, want) * dc[i].rotation;
                    Rot(dc[i], w < 0.999f ? Quaternion.Slerp(dc[i].rotation, targetRot, w) : targetRot);
                }
            }
        }
    }
}
