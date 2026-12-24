using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using Il2Cpp;
using MelonLoader;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Weapon on a player-body doll: a static gun model (the inventory screen's Guns/&lt;name&gt; copy, stripped to
    /// renderers) held by procedural two-bone IK arms with a spine pitch, low-ready vs aimed poses, reload dip,
    /// recoil kick and a melee swing arc. Runs in LateUpdate after the Animator + RestoreBoneScale/GroundFeet.
    /// Holstered / no weapon = no override (the walk animation's arms show). Everything degrades gracefully
    /// when a bone is missing.
    /// </summary>
    internal sealed partial class DollWeaponRig
    {
        private readonly Transform _root;      // doll root (feet, yaw)
        private readonly int _key;
        private readonly Dictionary<string, Transform> _bones = new Dictionary<string, Transform>();
        private Transform _spine, _spine1, _spine2, _neck, _head;
        private Transform[] _spineBones = new Transform[0];
        private Transform _rArm, _rFore, _rHand, _rMid, _rThumb;
        private Transform _lArm, _lFore, _lHand, _lMid, _lThumb;

        private GameObject _pivot;              // origin = grip point, +Z = barrel, +Y = up
        private Transform _muzzle;              // child of pivot at the barrel tip
        private Transform _procEject;           // procedural fallback casing eject point
        private Transform _procMagEject;        // procedural fallback mag eject point
        private GameObject _gunInst;
        private WeaponDef _def;
        private byte _builtId;
        private byte _builtAttach = 255;
        private byte _stAttach;

        private Vector3 _lastRootPos;
        private Vector3 _vel;
        private bool _hasLastRootPos;
        private static readonly Dictionary<int, DollWeaponRig> _rigs = new Dictionary<int, DollWeaponRig>();

        private float _w, _aim, _reload, _kick, _swingT = -1f;
        private bool _prevSwingFlag;
        private bool _wasHidden = true;

        // Bones we rotated this frame; undone at the start of the next frame if the Animator did not rewrite them.
        private struct Touched { public Transform T; public Quaternion Orig, Set; }
        private readonly List<Touched> _touched = new List<Touched>();

        public Transform Muzzle => FpMuzzle ?? _muzzle;
        public Transform EjectPoint => FpEject ?? _procEject;
        public Transform MagEjectPoint => FpMagEject ?? _procMagEject;

        internal static bool TryGetEjectPoint(int peerKey, GameObject avatar, bool mag, out Transform point, out Vector3 dollVel)
        {
            point = null;
            dollVel = Vector3.zero;
            DollWeaponRig rig = null;
            if (_rigs.TryGetValue(peerKey, out var r) && r != null && r._root != null && (avatar == null || r._root == avatar.transform))
            {
                rig = r;
            }
            else if (avatar != null)
            {
                foreach (var kv in _rigs)
                {
                    if (kv.Value != null && kv.Value._root == avatar.transform)
                    {
                        rig = kv.Value;
                        break;
                    }
                }
            }
            if (rig == null) return false;
            point = mag ? rig.MagEjectPoint : rig.EjectPoint;
            if (point == null) return false;
            dollVel = rig._vel;
            return true;
        }
        /// <summary>0-1: how far a held weapon or the journal has taken over the arms.</summary>
        public float ArmsBusy => Mathf.Max(_w, _journalW);
        public bool GunVisible => (_fpActive && _fpCur != null && _w > 0.05f) || (_pivot != null && _w > 0.05f && _gunInst != null);

        // Tunables (doll-root yaw frame, metres).
        private const float PalmBack = 0.045f;   // wrist is this far behind the grip point along the fingers
        private const float PalmOut = 0.03f;     // ...and this far away from the gun (palm thickness)

        /// <summary>The local shadow body's rig: no peer, so it is never looked up by key.</summary>
        internal const int LocalShadowKey = -1000;

        public DollWeaponRig(Transform modelRoot, Transform root, int key)
        {
            _root = root;
            _key = key;
            foreach (var t in modelRoot.GetComponentsInChildren<Transform>(true))
                if (t != null && !_bones.ContainsKey(t.name)) _bones[t.name] = t;
            _spine = B("mixamorig:Spine"); _spine1 = B("mixamorig:Spine1"); _spine2 = B("mixamorig:Spine2");
            _spineBones = new[] { _spine, _spine1, _spine2 };
            _neck = B("mixamorig:Neck"); _head = B("mixamorig:Head");
            _rArm = B("mixamorig:RightArm"); _rFore = B("mixamorig:RightForeArm"); _rHand = B("mixamorig:RightHand");
            _rMid = B("mixamorig:RightHandMiddle1"); _rThumb = B("mixamorig:RightHandThumb1");
            _lArm = B("mixamorig:LeftArm"); _lFore = B("mixamorig:LeftForeArm"); _lHand = B("mixamorig:LeftHand");
            _lMid = B("mixamorig:LeftHandMiddle1"); _lThumb = B("mixamorig:LeftHandThumb1");
            if (key != LocalShadowKey) _rigs[key] = this;
            MelonLogger.Msg($"[weapon] rig for peer {key}: bones R={(_rArm != null && _rFore != null && _rHand != null)} L={(_lArm != null && _lFore != null && _lHand != null)} spine={(_spine != null)}/{(_spine1 != null)}/{(_spine2 != null)} head={(_head != null)}");
        }

        private Transform B(string n) => _bones.TryGetValue(n, out var t) ? t : null;

        // ---------------------------------------------------------------- per-frame

        public void OnShot() { _kick = 1f; }

        private bool _healMouth, _healing;
        private float _healTime;
        internal float HealWeight { get; private set; }

        internal void Heal(bool mouth)
        {
            _healing = true;
            _healMouth = mouth;
            _healTime = 0f;
        }

        internal void HealTick(float dt, bool free)
        {
            HealWeight = 0f;
            if (!_healing) return;
            _healTime += dt;
            if (!free || _journalW > 0f || _healTime >= 1.4f || _head == null || _rArm == null
                || _lArm == null || _lFore == null || _lHand == null)
            {
                _healing = false;
                return;
            }

            float weight = Mathf.Clamp01(Mathf.Min(_healTime, 1.4f - _healTime) / 0.35f);
            Vector3 target = _healMouth
                ? _head.position - _root.up * 0.09f + _root.forward * 0.12f
                : Vector3.Lerp(_rArm.position, _rFore != null ? _rFore.position : _rArm.position, 0.45f)
                    + _root.forward * 0.10f - _root.right * 0.12f;   // a hand's length short of the arm
            // The elbow is blended as well, or it would jump at both ends of the gesture.
            Vector3 elbow = (_lFore.position - (_lArm.position + _lHand.position) * 0.5f).normalized;
            Vector3 pole = Vector3.Slerp(elbow, (-_root.up - _root.right * 0.6f).normalized, weight);
            if (SolveArm(_lArm, _lFore, _lHand, Vector3.Lerp(_lHand.position, target, weight), pole)) HealWeight = weight;
        }

        /// <summary>LateUpdate entry: <paramref name="pitch"/> is the peer's look pitch in degrees (+ = down).</summary>
        public void LateTick(float dt, float pitch, bool downed = false)
        {
            UndoBones();
            if (dt <= 0f) dt = 0.016f;
            if (_root != null)
            {
                if (_hasLastRootPos && dt > 1e-4f)
                    _vel = Vector3.Lerp(_vel, (_root.position - _lastRootPos) / dt, 0.35f);
                _lastRootPos = _root.position;
                _hasLastRootPos = true;
            }

            SeatTick(dt);

            // While the journal weight is above 0, the journal owns the doll's arms and hides held weapons.
            if (JournalTick(dt, downed)) return;

            WeaponSync.State st;
            if (!WeaponSync.TryGetRemote(_key, out st)) st = default(WeaponSync.State);

            var def = WeaponSync.DefById(st.Id);
            bool drawn = def != null && st.Has(WeaponSync.FlagDrawn) && !st.Has(WeaponSync.FlagHolstering);
            if (def != null) _stAttach = st.Attach;   // keep the parts on while a holstered weapon ramps out
            // When holstering to Id 0, keep the previous def alive and posed until _w finishes ramping down.
            var activeDef = def ?? (_w > 0.001f ? _def : null);
            // Weapons on the FP-rig path skip the procedural gun entirely; it is built lazily only if that path fails.
            bool fpOk = activeDef != null && FpWanted(activeDef) && !_fpFailed.Contains(activeDef.Id);
            if (def != null && fpOk) _def = def;
            else if (def != null && (def != _def || st.Attach != _builtAttach)) BuildGun(def, st.Attach);
            else if (def == null && _def != null && _w <= 0.001f) { /* keep the cached instance; hidden below */ }

            _w = Mathf.MoveTowards(_w, drawn ? 1f : 0f, dt / 0.3f);
            _aim = Mathf.MoveTowards(_aim, (drawn && st.Has(WeaponSync.FlagAiming)) ? 1f : 0f, dt / 0.15f);
            _reload = Mathf.MoveTowards(_reload, (drawn && st.Has(WeaponSync.FlagReloading)) ? 1f : 0f, dt / 0.2f);
            _kick *= Mathf.Exp(-dt * 20f);
            bool swingFlag = drawn && st.Has(WeaponSync.FlagMeleeAttacking);
            if (swingFlag && !_prevSwingFlag) _swingT = 0f;
            _prevSwingFlag = swingFlag;
            if (_swingT >= 0f) { _swingT += dt / 0.5f; if (_swingT >= 1f) _swingT = -1f; }

            if (FpTick(activeDef, drawn, dt, pitch)) return;
            if (def != null && (_builtId != def.Id || _builtAttach != st.Attach)) BuildGun(def, st.Attach);   // FP path failed: procedural fallback
            if (_w <= 0.001f || _def == null || _pivot == null)
            {
                if (_pivot != null && !_wasHidden) { _pivot.SetActive(false); _wasHidden = true; }
                return;
            }
            if (_wasHidden) { _pivot.SetActive(true); _wasHidden = false; }
            bool showModel = _gunInst != null;
            if (_gunInst != null) _gunInst.SetActive(showModel);

            try { Pose(dt, pitch); }
            catch (Exception e) { MelonLogger.Warning("[weapon] pose: " + e.Message); }
        }

        /// <summary>Undo last frame's bone edits that the Animator did not already overwrite.</summary>
        internal void UndoBones()
        {
            for (int i = 0; i < _touched.Count; i++)
            {
                var tc = _touched[i];
                if (tc.T != null && Quaternion.Angle(tc.T.localRotation, tc.Set) < 0.01f) tc.T.localRotation = tc.Orig;
            }
            _touched.Clear();
            if (_hipsTouched && _hips != null && (_hips.localPosition - _hipsSet).sqrMagnitude < 1e-10f) _hips.localPosition = _hipsOrig;
            _hipsTouched = false;
        }

        private void Pose(float dt, float pitch)
        {
            if (float.IsNaN(pitch) || float.IsInfinity(pitch)) pitch = 0f;
            pitch = Mathf.DeltaAngle(0f, pitch);   // 0..360 euler -> -180..180
            Vector3 up = Vector3.up;
            Vector3 fwdH = _root.forward; fwdH.y = 0f;
            if (fwdH.sqrMagnitude < 1e-4f) fwdH = Vector3.forward;
            fwdH.Normalize();
            Vector3 rightH = Vector3.Cross(up, fwdH).normalized;

            // Spine pitch toward the aim, split over three spine bones.
            float pEff = Mathf.Clamp(pitch, -40f, 40f) * Mathf.Lerp(0.35f, 1f, _aim) * _w;
            foreach (var sb in _spineBones)
                if (sb != null) Rot(sb, Quaternion.AngleAxis(pEff / 3f, rightH) * sb.rotation);

            Vector3 chest = _spine2 != null ? _spine2.position : _root.position + up * 1.25f;
            Vector3 head = _head != null ? _head.position : (_neck != null ? _neck.position + up * 0.1f : _root.position + up * 1.65f);
            Vector3 aimDir = Quaternion.AngleAxis(Mathf.Clamp(pitch, -60f, 60f), rightH) * fwdH;

            var cls = _def.Cls;
            Vector3 pLow, pHigh; Vector3 dLow, dHigh;
            switch (cls)
            {
                case WeaponClass.Pistol:
                case WeaponClass.Revolver:
                    pLow = chest + rightH * 0.15f - up * 0.24f + fwdH * 0.30f;
                    dLow = Quaternion.AngleAxis(32f + 0.3f * pitch, rightH) * fwdH;
                    pHigh = head + rightH * 0.05f - up * 0.08f + aimDir * 0.42f;
                    dHigh = aimDir;
                    break;
                case WeaponClass.Melee:
                    pLow = chest + rightH * 0.22f - up * 0.18f + fwdH * 0.28f;
                    dLow = Quaternion.AngleAxis(-35f, rightH) * fwdH;   // pointing forward-up
                    pHigh = pLow; dHigh = dLow;
                    break;
                default: // smg, rifle, shotgun
                    pLow = chest + rightH * 0.14f - up * 0.34f + fwdH * 0.24f;
                    dLow = Quaternion.AngleAxis(38f + 0.3f * pitch, rightH) * fwdH;
                    pHigh = head + rightH * 0.12f - up * 0.17f + aimDir * 0.28f;
                    dHigh = aimDir;
                    break;
            }
            float a = Mathf.SmoothStep(0f, 1f, _aim);
            Vector3 P = Vector3.Lerp(pLow, pHigh, a);
            Vector3 D = Vector3.Slerp(dLow, dHigh, a).normalized;

            // Reload: dip down and in, tilt the muzzle down.
            float r = Mathf.SmoothStep(0f, 1f, _reload);
            if (r > 0f)
            {
                P += (-up * 0.20f - D * 0.06f - rightH * 0.06f) * r;
                D = Quaternion.AngleAxis(28f * r, rightH) * D;
            }
            // Melee swing arc.
            if (cls == WeaponClass.Melee && _swingT >= 0f)
            {
                float t = _swingT;
                float ang;   // pitch of the weapon axis, + = down
                if (t < 0.3f) ang = Mathf.Lerp(-35f, -110f, t / 0.3f);
                else if (t < 0.55f) ang = Mathf.Lerp(-110f, 70f, (t - 0.3f) / 0.25f);
                else ang = Mathf.Lerp(70f, -35f, (t - 0.55f) / 0.45f);
                D = Quaternion.AngleAxis(ang, rightH) * fwdH;
                float lift = t < 0.3f ? Mathf.Lerp(0f, 0.22f, t / 0.3f) : (t < 0.55f ? Mathf.Lerp(0.22f, -0.05f, (t - 0.3f) / 0.25f) : Mathf.Lerp(-0.05f, 0f, (t - 0.55f) / 0.45f));
                P += up * lift + fwdH * (t > 0.3f && t < 0.6f ? 0.12f : 0f);
            }
            // Recoil: back along the barrel + muzzle flip.
            if (_kick > 0.01f)
            {
                P -= D * 0.045f * _kick;
                D = Quaternion.AngleAxis(-5f * _kick, rightH) * D;
            }

            // D always lies in the plane normal to rightH, so the up-vector from the cross product is continuous
            // through vertical (projecting world-up flips it 180 degrees mid melee swing).
            Vector3 U = Vector3.Cross(D, rightH);
            if (U.sqrMagnitude < 1e-4f) U = up - D * Vector3.Dot(up, D);
            if (U.sqrMagnitude < 1e-4f) U = fwdH;
            U.Normalize();
            Quaternion grot = Quaternion.LookRotation(D, U);
            Vector3 gR = grot * Vector3.right, gU = grot * Vector3.up, gF = grot * Vector3.forward;

            float wR = Mathf.SmoothStep(0f, 1f, _w);
            float wL = Mathf.InverseLerp(0.6f, 1f, _w);

            // Right hand: fingers forward-down along the grip, palm facing the gun's left side.
            Vector3 rFw = (gF - gU * 0.45f).normalized;
            Vector3 rNw = -gR;
            Vector3 rWrist = P - rFw * PalmBack - rNw * PalmOut;
            Vector3 poleR = (-up + rightH * 0.7f - fwdH * 0.2f);
            Vector3 handNow = _rHand != null ? _rHand.position : rWrist;
            Vector3 rTarget = Vector3.Lerp(handNow, rWrist, wR);
            bool rOk = SolveArm(_rArm, _rFore, _rHand, rTarget, poleR);
            if (rOk)
            {
                // Gun follows where the hand really ended up (short reach must not detach the gun).
                P = _rHand.position + rFw * PalmBack + rNw * PalmOut;
                OrientHand(_rHand, _rMid, _rThumb, false, rFw, rNw, wR);
            }

            _pivot.transform.position = P;
            _pivot.transform.rotation = grot;

            // Left hand.
            if (wL > 0.001f && _def.TwoHanded)
            {
                float fore = Mathf.Max(0.18f, _def.Length * 0.42f);
                Vector3 F = P + gF * fore - gU * 0.04f;
                Vector3 lFw = (gF + gR * 0.15f - gU * 0.1f).normalized;
                Vector3 lNw = (gR * 0.7f + gU * 0.7f).normalized;   // cupping from below/left
                Vector3 lWrist = F - lFw * PalmBack - lNw * PalmOut;
                Vector3 lNow = _lHand != null ? _lHand.position : lWrist;
                bool lOk = SolveArm(_lArm, _lFore, _lHand, Vector3.Lerp(lNow, lWrist, wL), (-up - rightH * 0.7f - fwdH * 0.2f));
                if (lOk) OrientHand(_lHand, _lMid, _lThumb, true, lFw, lNw, wL);
            }
            else if (wL > 0.001f && (cls == WeaponClass.Pistol || cls == WeaponClass.Revolver))
            {
                // Left hand cups the right.
                Vector3 F = P - gR * 0.045f - gU * 0.045f + gF * 0.01f;
                Vector3 lFw = (gF - gU * 0.45f).normalized;
                Vector3 lNw = gR;
                Vector3 lWrist = F - lFw * PalmBack - lNw * PalmOut;
                Vector3 lNow = _lHand != null ? _lHand.position : lWrist;
                bool lOk = SolveArm(_lArm, _lFore, _lHand, Vector3.Lerp(lNow, lWrist, wL), (-up - rightH * 0.7f - fwdH * 0.2f));
                if (lOk) OrientHand(_lHand, _lMid, _lThumb, true, lFw, lNw, wL);
            }
        }

        // ---------------------------------------------------------------- IK / bone helpers

        private void Rot(Transform b, Quaternion worldRot)
        {
            if (b == null) return;
            Quaternion orig = b.localRotation;
            int idx = -1;
            for (int i = 0; i < _touched.Count; i++) if (_touched[i].T == b) { idx = i; break; }
            b.rotation = worldRot;
            if (idx >= 0) _touched[idx] = new Touched { T = b, Orig = _touched[idx].Orig, Set = b.localRotation };
            else _touched.Add(new Touched { T = b, Orig = orig, Set = b.localRotation });
        }

        /// <summary>Analytic two-bone IK: put the end bone (wrist) at <paramref name="target"/>, elbow toward <paramref name="pole"/>.</summary>
        private bool SolveArm(Transform upper, Transform fore, Transform hand, Vector3 target, Vector3 pole)
        {
            if (upper == null || fore == null || hand == null) return false;
            Vector3 root = upper.position, mid = fore.position, end = hand.position;
            float l1 = (mid - root).magnitude, l2 = (end - mid).magnitude;
            if (l1 < 1e-4f || l2 < 1e-4f) return false;
            Vector3 toT = target - root;
            float d = toT.magnitude;
            if (d < 1e-4f) return false;
            float dMax = (l1 + l2) * 0.999f, dMin = Mathf.Abs(l1 - l2) * 1.001f + 0.001f;
            if (dMin > dMax) dMin = dMax;
            float dc = Mathf.Clamp(d, dMin, dMax);
            Vector3 dir = toT / d;
            float aLen = (l1 * l1 - l2 * l2 + dc * dc) / (2f * dc);
            float h = Mathf.Sqrt(Mathf.Max(0f, l1 * l1 - aLen * aLen));
            Vector3 perp = pole - dir * Vector3.Dot(pole, dir);
            if (perp.sqrMagnitude < 1e-6f) perp = Vector3.ProjectOnPlane(Vector3.down, dir);
            if (perp.sqrMagnitude < 1e-6f) perp = Vector3.Cross(dir, Vector3.right);
            perp.Normalize();
            Vector3 newMid = root + dir * aLen + perp * h;

            Rot(upper, Quaternion.FromToRotation(mid - root, newMid - root) * upper.rotation);
            // Forearm moved with the upper arm; now aim it at the (clamped) target.
            Vector3 clampedT = root + dir * dc;
            Rot(fore, Quaternion.FromToRotation(hand.position - fore.position, clampedT - fore.position) * fore.rotation);
            return true;
        }

        /// <summary>Rotate the hand so its finger axis points along <paramref name="fingers"/> and its palm normal along
        /// <paramref name="palm"/>, blended by <paramref name="w"/> from the animated pose.</summary>
        private void OrientHand(Transform hand, Transform mid, Transform thumb, bool left, Vector3 fingers, Vector3 palm, float w)
        {
            if (hand == null || mid == null || thumb == null) return;
            Vector3 f0 = mid.position - hand.position;
            Vector3 s0 = thumb.position - mid.position;
            if (f0.sqrMagnitude < 1e-8f) return;
            f0.Normalize();
            Vector3 n0 = Vector3.Cross(f0, s0);
            if (n0.sqrMagnitude < 1e-10f) return;
            n0.Normalize();
            if (left) n0 = -n0;
            Quaternion q1 = Quaternion.FromToRotation(f0, fingers);
            Vector3 n1 = q1 * n0;
            Vector3 n1p = Vector3.ProjectOnPlane(n1, fingers), npp = Vector3.ProjectOnPlane(palm, fingers);
            Quaternion q2 = Quaternion.identity;
            if (n1p.sqrMagnitude > 1e-6f && npp.sqrMagnitude > 1e-6f)
                q2 = Quaternion.AngleAxis(Vector3.SignedAngle(n1p, npp, fingers), fingers);
            Quaternion target = q2 * q1 * hand.rotation;
            Rot(hand, Quaternion.Slerp(hand.rotation, target, Mathf.Clamp01(w)));
        }

        // ---------------------------------------------------------------- gun model

        private static readonly Dictionary<int, GameObject> _templates = new Dictionary<int, GameObject>();
        private static readonly HashSet<int> _loggedTemplateMiss = new HashSet<int>();
        private static bool _loggedMeleeSrcErr;
        private static GameObject _templateHolder;
        private static Transform _gunsRoot;
        private static IntPtr _gunsRootFor;

        private static readonly string[] JunkNames =
        {
            "PositionHelper", "Inventory Slot", "Gun Button Pulse Light", "Select Attachment Button", "Pill_Anim",
        };

        private static bool IsJunkName(string n)
        {
            foreach (var j in JunkNames) if (n == j) return true;
            return n.StartsWith("ToggleAttachment", StringComparison.Ordinal) || n.StartsWith("Binding", StringComparison.Ordinal);
        }

        private static bool IsKeptType(string n) =>
            n == "Transform" || n == "SkinnedMeshRenderer" || n == "MeshRenderer" || n == "MeshFilter";

        private static Transform FindGunsRoot()
        {
            var p = Player.instance;
            if (p == null) return null;
            if (_gunsRoot != null && _gunsRootFor == p.Pointer) return _gunsRoot;
            _gunsRoot = null;
            foreach (var t in p.GetComponentsInChildren<Transform>(true))
                if (t != null && t.name == "Guns" && t.parent != null && t.parent.name == "Attachment Grid Object")
                { _gunsRoot = t; _gunsRootFor = p.Pointer; break; }
            return _gunsRoot;
        }

        private static GameObject FindMeleeSource(WeaponDef def, byte wear)
        {
            try
            {
                var p = Player.instance;
                if (p == null) return null;
                GunHandler gh = null;
                foreach (var h in p.GetComponentsInChildren<GunHandler>(true))
                {
                    if (h != null && h.isMeleeWeapon && string.Equals(h.gameObject.name, def.Name, StringComparison.OrdinalIgnoreCase))
                    { gh = h; break; }
                }
                if (gh == null) return null;
                GameObject model = wear == 2 ? gh.brokenMeleeModel : (wear == 1 ? gh.damagedMeleeModel : gh.normalMeleeModel);
                if (model == null) model = gh.normalMeleeModel;
                return model;
            }
            catch (Exception e)
            {
                if (!_loggedMeleeSrcErr) { _loggedMeleeSrcErr = true; MelonLogger.Warning("[weapon] melee template lookup: " + e.Message); }
                return null;
            }
        }

        private static GameObject GetTemplate(WeaponDef def, byte wear = 0)
        {
            bool isMelee = def.Cls == WeaponClass.Melee;
            int w = isMelee ? wear : 0;
            int cacheKey = def.Id | (w << 8);
            if (_templates.TryGetValue(cacheKey, out var cached) && cached != null) return cached;

            GameObject srcGo = null;
            if (isMelee) srcGo = FindMeleeSource(def, (byte)w);

            if (srcGo == null)
            {
                var guns = FindGunsRoot();
                if (guns != null)
                {
                    Transform src = guns.Find(def.Name);
                    if (src == null)
                    {
                        foreach (Transform c in guns)
                            if (c != null && string.Equals(c.name, def.Name, StringComparison.OrdinalIgnoreCase)) { src = c; break; }
                    }
                    if (src != null) srcGo = src.gameObject;
                }
            }

            if (srcGo == null)
            {
                if (_loggedTemplateMiss.Add(cacheKey))
                    MelonLogger.Msg(isMelee
                        ? $"[weapon] no melee model (wear={w}) or Guns/{def.Name} under the Player"
                        : $"[weapon] no Guns/{def.Name} model under the Player");
                return null;
            }

            if (_templateHolder == null)
            {
                _templateHolder = new GameObject("IBMP_WeaponTemplates");
                _templateHolder.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(_templateHolder);
            }
            var clone = UnityEngine.Object.Instantiate(srcGo, _templateHolder.transform);
            clone.name = isMelee ? $"IBMP_Gun_{def.Name}_w{w}" : "IBMP_Gun_" + def.Name;

            // Junk subtrees (UI sprites, helper boxes, TMP bindings, lights).
            var doomed = new List<GameObject>();
            foreach (var t in clone.GetComponentsInChildren<Transform>(true))
                if (t != null && t.gameObject != clone && IsJunkName(t.name)) doomed.Add(t.gameObject);
            foreach (var g in doomed) if (g != null) UnityEngine.Object.DestroyImmediate(g);

            // Strip everything but transforms and renderers (colliders/rigidbodies last, scripts first).
            var comps = clone.GetComponentsInChildren<Component>(true);
            for (int pass = 0; pass < 3; pass++)
                foreach (var comp in comps)
                {
                    if (comp == null) continue;
                    string n = comp.GetIl2CppType().Name;
                    if (IsKeptType(n)) continue;
                    bool isCol = n.EndsWith("Collider", StringComparison.Ordinal);
                    bool isRb = n == "Rigidbody";
                    int myPass = isRb ? 2 : (isCol ? 1 : 0);
                    if (myPass != pass) continue;
                    UnityEngine.Object.DestroyImmediate(comp);
                }
            foreach (var r in clone.GetComponentsInChildren<Renderer>(true))
            {
                r.enabled = true;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                r.receiveShadows = true;
            }
            foreach (var smr in clone.GetComponentsInChildren<SkinnedMeshRenderer>(true)) smr.updateWhenOffscreen = true;

            _templates[cacheKey] = clone;
            var sb = new StringBuilder();
            foreach (var t in clone.GetComponentsInChildren<Transform>(true))
                if (t != null && t.GetComponent<Renderer>() != null) sb.Append(t.name).Append(t.gameObject.activeSelf ? "" : "(off)").Append(", ");
            MelonLogger.Msg($"[weapon] template {def.Name}{(isMelee ? $" (wear={w})" : "")}: localScale={clone.transform.localScale} parts: {sb}");
            return clone;
        }

        private void BuildGun(WeaponDef def, byte attach)
        {
            _def = def;
            _builtAttach = attach;
            _builtId = def.Id;
            if (_gunInst != null) { UnityEngine.Object.Destroy(_gunInst); _gunInst = null; }
            if (_pivot == null)
            {
                _pivot = new GameObject("IBMP_WeaponPivot");
                _pivot.transform.SetParent(_root, false);
                _pivot.layer = _root.gameObject.layer;
                var m = new GameObject("IBMP_WeaponMuzzle");
                m.transform.SetParent(_pivot.transform, false);
                _muzzle = m.transform;
                var ej = new GameObject("IBMP_ProcEject");
                ej.transform.SetParent(_pivot.transform, false);
                ej.transform.localPosition = new Vector3(0.03f, 0.05f, 0.05f);
                _procEject = ej.transform;
                var mej = new GameObject("IBMP_ProcMagEject");
                mej.transform.SetParent(_pivot.transform, false);
                mej.transform.localPosition = new Vector3(0f, -0.05f, 0.02f);
                _procMagEject = mej.transform;
                _pivot.SetActive(false);
                _wasHidden = true;
            }
            // Pivot under the doll root; cancel any root scale so model sizes stay in metres.
            Vector3 ls = _root.lossyScale;
            _pivot.transform.localScale = new Vector3(SafeInv(ls.x), SafeInv(ls.y), SafeInv(ls.z));

            bool isMelee = def.Cls == WeaponClass.Melee;
            var tpl = GetTemplate(def, attach);
            if (tpl == null)
            {
                _muzzle.localPosition = isMelee ? new Vector3(0f, 0f, def.Length * 0.9f) : new Vector3(0f, 0.03f, 0.2f);
                return;
            }

            _pivot.SetActive(true);   // measuring skips inactive-in-hierarchy renderers
            var inst = UnityEngine.Object.Instantiate(tpl, _pivot.transform);
            inst.name = "Gun_" + def.Name;
            inst.transform.localPosition = Vector3.zero;
            inst.transform.localRotation = Quaternion.identity;
            inst.transform.localScale = Vector3.one;   // the inventory copies are scaled to 0 while the screen is closed
            SetLayer(inst, _root.gameObject.layer);
            inst.SetActive(true);
            BakeSkinned(inst);

            // Base model (no attachment parts): find the main mesh, take its OWN local axes (authored aligned with
            // the gun; the inventory copy may be rotated arbitrarily), longest = barrel, 2nd = height.
            if (!isMelee) ApplyAttachments(inst, 0, def, false);
            var tr = inst.transform;
            Transform mainPart = null; Bounds mainB = default(Bounds); float bestVol = 0f;
            foreach (var mf in inst.GetComponentsInChildren<MeshFilter>(false))
            {
                if (mf == null || mf.sharedMesh == null) continue;
                var mr0 = mf.GetComponent<MeshRenderer>(); if (mr0 == null || !mr0.enabled) continue;
                float v = Vol(mf.sharedMesh.bounds, mf.transform);
                if (v > bestVol) { bestVol = v; mainPart = mf.transform; mainB = mf.sharedMesh.bounds; }
            }
            foreach (var sm in inst.GetComponentsInChildren<SkinnedMeshRenderer>(false))
            {
                if (sm == null || sm.sharedMesh == null || !sm.enabled) continue;
                float v = Vol(sm.sharedMesh.bounds, sm.transform);
                if (v > bestVol) { bestVol = v; mainPart = sm.transform; mainB = sm.sharedMesh.bounds; }
            }
            if (mainPart == null)
            {
                MelonLogger.Warning($"[weapon] {def.Name}: no measurable renderers");
                _muzzle.localPosition = isMelee ? new Vector3(0f, 0f, def.Length * 0.9f) : new Vector3(0f, 0.03f, 0.2f);
                _gunInst = inst; _pivot.SetActive(false); _wasHidden = true; return;
            }
            Vector3 pls = mainPart.lossyScale;
            float[] ext = { mainB.size.x * Mathf.Abs(pls.x), mainB.size.y * Mathf.Abs(pls.y), mainB.size.z * Mathf.Abs(pls.z) };
            Vector3[] ax =
            {
                tr.InverseTransformDirection(mainPart.TransformDirection(Vector3.right)).normalized,
                tr.InverseTransformDirection(mainPart.TransformDirection(Vector3.up)).normalized,
                tr.InverseTransformDirection(mainPart.TransformDirection(Vector3.forward)).normalized,
            };
            int[] order = { 0, 1, 2 };
            Array.Sort(order, (i, j) => ext[j].CompareTo(ext[i]));
            Vector3 fwdL = ax[order[Mathf.Clamp(def.FwdRank, 0, 2)]] * def.FwdSign;
            Vector3 upL = ax[order[Mathf.Clamp(def.UpRank, 0, 2)]] * def.UpSign;
            upL = (upL - fwdL * Vector3.Dot(upL, fwdL)).normalized;
            Vector3 rightL = Vector3.Cross(upL, fwdL).normalized;

            if (!Measure(inst, fwdL, upL, rightL, out Vector3 mn, out Vector3 mx, out int counted))
            {
                MelonLogger.Warning($"[weapon] {def.Name}: measure failed");
                _muzzle.localPosition = isMelee ? new Vector3(0f, 0f, def.Length * 0.9f) : new Vector3(0f, 0.03f, 0.2f);
                _gunInst = inst; _pivot.SetActive(false); _wasHidden = true; return;
            }
            Vector3 e = mx - mn;        // (along barrel, height, width) in clone-local units
            float lenAxis = e.x, upAxisExt = e.y;
            float s = def.Length / Mathf.Max(0.0001f, lenAxis);
            float gf = mn.x + def.GripFwd * e.x, gu = mn.y + def.GripUp * e.y, gr = (mn.z + mx.z) * 0.5f;
            Vector3 gripL = fwdL * gf + upL * gu + rightL * gr;

            // Now show the attachments the peer has and re-measure the front for the muzzle point.
            float front = (1f - def.GripFwd) * lenAxis;
            if (!isMelee)
            {
                ApplyAttachments(inst, attach, def, true);
                if (Measure(inst, fwdL, upL, rightL, out Vector3 mn2, out Vector3 mx2, out int _)) front = mx2.x - gf;
            }

            Quaternion toPivot = Quaternion.Inverse(Quaternion.LookRotation(fwdL, upL));
            inst.transform.localScale = Vector3.one * s;
            inst.transform.localRotation = toPivot;
            inst.transform.localPosition = -(toPivot * (gripL * s));
            _muzzle.localPosition = isMelee
                ? new Vector3(0f, 0f, Mathf.Max(0.05f, front * s))
                : new Vector3(0f, (0.75f - def.GripUp) * upAxisExt * s, Mathf.Max(0.05f, front * s));
            _gunInst = inst;
            _pivot.SetActive(false); _wasHidden = true;
            MelonLogger.Msg($"[weapon] built {def.Name}: main='{mainPart.name}' meshExt=({ext[0]:F3},{ext[1]:F3},{ext[2]:F3}) basisExt=({e.x:F3},{e.y:F3},{e.z:F3}) fwd={fwdL} up={upL} scale={s:F4} muzzleZ={front * s:F3} attach={attach} parts={counted}");
        }

        private static Material _fallbackMat;

        private static Material FallbackMaterial()
        {
            if (_fallbackMat != null) return _fallbackMat;
            foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
                if (m != null && !m.name.StartsWith("IBMP_", StringComparison.Ordinal) && m.name == "Material_021_Real") { _fallbackMat = m; break; }
            return _fallbackMat;
        }

        /// <summary>The skinned gun (RMB-93) has no animator on the doll, so it would render in a broken bind pose.
        /// Bake each SkinnedMeshRenderer into a static MeshFilter/MeshRenderer child (posed with the clone scaled to 1)
        /// and disable the original. Materials whose shader the render pipeline can't draw (magenta) are swapped.</summary>
        private static void BakeSkinned(GameObject inst)
        {
            foreach (var smr in inst.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr == null || smr.sharedMesh == null) continue;
                try
                {
                    // Raw bind-pose mesh (FBX mesh space == the SMR transform's space); BakeMesh of this rig was
                    // unstable (bone scales), and the gun has no animation on the doll anyway.
                    var mesh = smr.sharedMesh;
                    var go = new GameObject("baked_" + smr.name);
                    go.layer = smr.gameObject.layer;
                    go.transform.SetParent(smr.transform, false);
                    var mf = go.AddComponent<MeshFilter>(); mf.sharedMesh = mesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    var mats = smr.sharedMaterials;
                    bool bad = mats == null || mats.Length == 0;
                    if (!bad) foreach (var m0 in mats) if (m0 == null) { bad = true; break; }
                    if (bad)
                    {
                        // e.g. RMB-93_Pump: the SMR has no materials, its sibling MeshRenderer does.
                        var sib = smr.GetComponent<MeshRenderer>();
                        if (sib != null && sib.sharedMaterials != null && sib.sharedMaterials.Length > 0) { mats = sib.sharedMaterials; sib.enabled = false; }
                        else { var fb0 = FallbackMaterial(); mats = new[] { fb0 }; }
                    }
                    var sb = new StringBuilder();
                    for (int i = 0; i < mats.Length; i++)
                    {
                        var m = mats[i];
                        if (m == null) continue;
                        string sh = m.shader != null ? m.shader.name : "null";
                        bool ok = m.shader != null && m.shader.isSupported;
                        sb.Append($"{m.name}[{sh} ok={ok}] ");
                        if (!ok) { var fb = FallbackMaterial(); if (fb != null) mats[i] = fb; }
                    }
                    mr.sharedMaterials = mats;
                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                    mr.receiveShadows = true;
                    smr.enabled = false;
                    MelonLogger.Msg($"[weapon] static copy of skinned '{smr.name}' verts={mesh.vertexCount} bounds={mesh.bounds.size} localScale={smr.transform.localScale} mats: {sb}");
                }
                catch (Exception e) { MelonLogger.Warning($"[weapon] bake '{smr.name}': {e.Message}"); }
            }
        }

        private static float Vol(Bounds b, Transform t)
        {
            Vector3 l = t.lossyScale;
            return Mathf.Abs(b.size.x * l.x * b.size.y * l.y * b.size.z * l.z);
        }

        /// <summary>Extents of every active renderer's mesh bounds, in the basis (fwd, up, right) expressed in clone-local space.
        /// Result vectors are (along fwd, along up, along right).</summary>
        private static bool Measure(GameObject inst, Vector3 fwd, Vector3 up, Vector3 right, out Vector3 mn, out Vector3 mx, out int counted)
        {
            mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue); mx = -mn; counted = 0;
            var tr = inst.transform;
            foreach (var mf in inst.GetComponentsInChildren<MeshFilter>(false))
            {
                if (mf == null || mf.sharedMesh == null) continue;
                var mr = mf.GetComponent<MeshRenderer>();
                if (mr == null || !mr.enabled) continue;
                Grow(tr, mf.transform, mf.sharedMesh.bounds, fwd, up, right, ref mn, ref mx); counted++;
            }
            foreach (var sm in inst.GetComponentsInChildren<SkinnedMeshRenderer>(false))
            {
                if (sm == null || sm.sharedMesh == null || !sm.enabled) continue;
                Grow(tr, sm.transform, sm.sharedMesh.bounds, fwd, up, right, ref mn, ref mx); counted++;
            }
            return counted > 0;
        }

        private static float SafeInv(float v) => Mathf.Abs(v) > 1e-4f ? 1f / v : 1f;
        private static Vector3 Axis(int i, float sign) => i == 0 ? new Vector3(sign, 0, 0) : (i == 1 ? new Vector3(0, sign, 0) : new Vector3(0, 0, sign));
        private static int AxisIndex(Vector3 v) => Mathf.Abs(v.x) > 0.5f ? 0 : (Mathf.Abs(v.y) > 0.5f ? 1 : 2);
        private static float Comp(Vector3 v, int i) => i == 0 ? v.x : (i == 1 ? v.y : v.z);

        private static void Grow(Transform space, Transform part, Bounds b, Vector3 f, Vector3 u, Vector3 r, ref Vector3 mn, ref Vector3 mx)
        {
            Vector3 c = b.center, ex = b.extents;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = c + new Vector3((i & 1) == 0 ? -ex.x : ex.x, (i & 2) == 0 ? -ex.y : ex.y, (i & 4) == 0 ? -ex.z : ex.z);
                Vector3 p = space.InverseTransformPoint(part.TransformPoint(corner));
                var q = new Vector3(Vector3.Dot(p, f), Vector3.Dot(p, u), Vector3.Dot(p, r));
                mn = Vector3.Min(mn, q); mx = Vector3.Max(mx, q);
            }
        }

        private static void SetLayer(GameObject go, int layer)
        {
            go.layer = layer;
            for (int i = 0; i < go.transform.childCount; i++)
            {
                var c = go.transform.GetChild(i);
                if (c != null) SetLayer(c.gameObject, layer);
            }
        }

        private static void ApplyAttachments(GameObject inst, byte attach, WeaponDef def, bool log)
        {
            var sbLog = new StringBuilder(); bool doLog = log;
            foreach (var t in inst.GetComponentsInChildren<Transform>(true))
            {
                if (t == null || t.gameObject == inst) continue;
                string n = t.name.ToLowerInvariant();
                bool? on = null;
                if (n.Contains("laser")) on = (attach & WeaponSync.AttLaser) != 0;
                else if (n.Contains("scope")) on = (attach & WeaponSync.AttScope) != 0;
                else if (n.Contains("reddot")) on = (attach & WeaponSync.AttRedDot) != 0;
                else if (n.Contains("suppressor") || n.Contains("silencer")) on = (attach & WeaponSync.AttSilencer) != 0;
                else if (n.Contains("muzzlebrake")) on = (attach & WeaponSync.AttMuzzleBrake) != 0;
                else if (n.Contains("extendedbarrel") || n.Contains("extended_barrel")) on = (attach & WeaponSync.AttExtBarrel) != 0;
                else if (n.EndsWith("magazine_30", StringComparison.Ordinal)) on = (attach & WeaponSync.AttExtMag) != 0;
                else if (n.EndsWith("magazine_20", StringComparison.Ordinal)) on = (attach & WeaponSync.AttExtMag) == 0;
                else if (def.Id == 5 && n == "rmb-93_pump") on = (attach & WeaponSync.AttExtBarrel) == 0;
                if (on.HasValue)
                {
                    // A part that has child renderers only (group) toggles as a whole.
                    t.gameObject.SetActive(on.Value);
                    sbLog.Append(t.name).Append('=').Append(on.Value ? '1' : '0').Append(' ');
                }
            }
            if (doLog && sbLog.Length > 0) MelonLogger.Msg($"[weapon] {def.Name} attachment parts: {sbLog}");
        }
    }
}
