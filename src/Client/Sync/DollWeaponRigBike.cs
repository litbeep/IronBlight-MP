using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>Arm bones of a first-person bike hands rig: where a rider's hands go on the grips.</summary>
    internal sealed class BikeHands
    {
        public sealed class Side
        {
            public Transform Upper, Fore, Hand, Mid, Thumb;
            public Transform[][] Fingers;   // same order as the doll chains
        }

        private static readonly string[] FingerNames = { "Thumb", "Index", "Middle", "Ring", "Pinkie" };

        public Transform Root;
        public Side Left, Right;

        public static BikeHands From(Transform root)
        {
            var bones = new Dictionary<string, Transform>();
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                if (t != null && !bones.ContainsKey(t.name)) bones[t.name] = t;
            Transform B(string n) => bones.TryGetValue(n, out var t) ? t : null;
            Side Make(string s)
            {
                var side = new Side
                {
                    Upper = B("Upper_Arm_" + s), Fore = B("Lower_Arm_" + s), Hand = B("Hand_" + s),
                    Mid = B($"Middle_{s}.001"), Thumb = B($"Thumb_{s}.001"),
                    Fingers = new Transform[FingerNames.Length][],
                };
                for (int f = 0; f < FingerNames.Length; f++)
                {
                    var chain = new List<Transform>(4);
                    for (var q = B($"{FingerNames[f]}_{s}.001"); q != null && chain.Count < 4; q = q.childCount > 0 ? q.GetChild(0) : null) chain.Add(q);
                    if (chain.Count >= 2) side.Fingers[f] = chain.ToArray();
                }
                return side.Upper != null && side.Fore != null && side.Hand != null ? side : null;
            }
            var left = Make("L");
            var right = Make("R");
            return left != null && right != null ? new BikeHands { Root = root, Left = left, Right = right } : null;
        }
    }

    internal struct BikeFrame
    {
        public Vector3 Pos;
        public Quaternion Rot;
        public BikeHands Hands;
        public float Phase, HeadYaw, HeadPitch;
    }

    /// <summary>
    /// Rider pose: hips on the saddle, back bent, head level and turned by the look, feet on the pedals, hands on the
    /// grips. Geometry is in the bike's own frame (origin = the rider's player transform).
    /// </summary>
    internal sealed partial class DollWeaponRig
    {
        private const float BikeBlendSeconds = 0.25f, MaxExtraBend = 25f, BendStep = 2.5f;
        private static readonly Vector3 Saddle = new Vector3(0f, 0.03f, -0.59f);
        private static readonly Vector3 CrankAxle = new Vector3(0f, -0.87f, -0.12f);

        // IBMP_BIKE_POSE="hipY,hipZ,lean,bend,ankleUp,ankleBack,pedalSide,crankRadius" overrides while tuning.
        private static readonly float HipUp = BikeTune(0, 0.17f), HipForward = BikeTune(1, 0f), HipLean = BikeTune(2, 12f), SpineBend = BikeTune(3, 24f),
            AnkleUp = BikeTune(4, 0.11f), AnkleBack = BikeTune(5, 0.10f), PedalSide = BikeTune(6, 0.13f), CrankRadius = BikeTune(7, 0.17f);
        private static float BikeTune(int i, float def)
        {
            var p = (Environment.GetEnvironmentVariable("IBMP_BIKE_POSE") ?? "").Split(',');
            return i < p.Length && float.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : def;
        }

        private Transform _hips, _lUpLeg, _lLeg, _lFoot, _lToe, _rUpLeg, _rLeg, _rFoot, _rToe;
        private Transform[][] _bikeFingL, _bikeFingR;
        private Vector3 _hipsOrig, _hipsSet, _hipsShown;
        private bool _hipsTouched, _bikeInit;
        private float _bikeW, _bikeBend;
        private readonly List<Quaternion> _bikeBefore = new List<Quaternion>();
        private readonly List<KeyValuePair<Transform, Quaternion>> _bikeSnap = new List<KeyValuePair<Transform, Quaternion>>();

        internal float BikeHandError { get; private set; }
        internal float BikeFootError { get; private set; }

        private void InitBikeBones()
        {
            if (_bikeInit) return;
            _bikeInit = true;
            _hips = B("mixamorig:Hips");
            _lUpLeg = B("mixamorig:LeftUpLeg"); _lLeg = B("mixamorig:LeftLeg"); _lFoot = B("mixamorig:LeftFoot"); _lToe = B("mixamorig:LeftToeBase");
            _rUpLeg = B("mixamorig:RightUpLeg"); _rLeg = B("mixamorig:RightLeg"); _rFoot = B("mixamorig:RightFoot"); _rToe = B("mixamorig:RightToeBase");
            _bikeFingL = BuildDollFingerChains("Left");
            _bikeFingR = BuildDollFingerChains("Right");
        }

        /// <summary>Call after LateTick (or UndoBones), which took last frame's bone edits back.</summary>
        internal void BikeTick(float dt, in BikeFrame f)
        {
            if (f.Hands == null || f.Hands.Root == null) return;
            InitBikeBones();
            if (dt <= 0f) dt = 0.016f;
            _bikeBefore.Clear();
            foreach (var tc in _touched) _bikeBefore.Add(tc.Set);

            Vector3 up = f.Rot * Vector3.up, right = f.Rot * Vector3.right, fwd = f.Rot * Vector3.forward;
            Quaternion tilt = f.Rot * Quaternion.Inverse(Quaternion.Euler(0f, f.Rot.eulerAngles.y, 0f));

            if (_hips != null)
            {
                _hipsOrig = _hips.localPosition;
                _hips.position = f.Pos + f.Rot * (Saddle + new Vector3(0f, HipUp, HipForward));
                _hipsSet = _hips.localPosition;
                _hipsTouched = true;
                Rot(_hips, Quaternion.AngleAxis(HipLean, right) * tilt * _hips.rotation);
            }

            BendSpine(SpineBend, right);
            // Grips out of reach: bend further until both arms get there.
            float extra = 0f;
            while (extra < MaxExtraBend && !GripsReached(f.Hands))
            {
                BendSpine(BendStep, right);
                extra += BendStep;
            }
            _bikeBend = Mathf.Lerp(_bikeBend, extra, 1f - Mathf.Exp(-8f * dt));
            BendSpine(_bikeBend - extra, right);

            float level = HipLean + SpineBend + _bikeBend;
            float yaw = Mathf.Clamp(f.HeadYaw, -65f, 65f), pitch = Mathf.Clamp(f.HeadPitch, -30f, 30f);
            // neck and head share both: first the bend is taken back, then the look is added
            Quaternion raise = Quaternion.AngleAxis(-level * 0.5f, right);
            if (_neck != null) Rot(_neck, raise * _neck.rotation);
            if (_head != null) Rot(_head, raise * _head.rotation);
            Quaternion look = Quaternion.Slerp(Quaternion.identity, Quaternion.AngleAxis(yaw, up) * Quaternion.AngleAxis(pitch, right), 0.5f);
            if (_neck != null) Rot(_neck, look * _neck.rotation);
            if (_head != null) Rot(_head, look * _head.rotation);

            var l = f.Hands.Left;
            var r = f.Hands.Right;
            float errL = FpArm(true, l.Upper, l.Fore, l.Hand, l.Mid, l.Thumb, l.Fingers, _bikeFingL);
            float errR = FpArm(false, r.Upper, r.Fore, r.Hand, r.Mid, r.Thumb, r.Fingers, _bikeFingR);
            BikeHandError = Mathf.Max(errL, errR);

            float footL = Leg(_lUpLeg, _lLeg, _lFoot, _lToe, -1f, f.Phase + Mathf.PI, f);
            float footR = Leg(_rUpLeg, _rLeg, _rFoot, _rToe, 1f, f.Phase, f);
            BikeFootError = Mathf.Max(footL, footR);

            BlendIn(dt);
        }

        private void BendSpine(float degrees, Vector3 right)
        {
            foreach (var sb in _spineBones)
                if (sb != null) Rot(sb, Quaternion.AngleAxis(degrees / 3f, right) * sb.rotation);
        }

        private bool GripsReached(BikeHands hands)
        {
            if (_lArm != null && _lFore != null && _lHand != null && OutOfReach(_lArm, _lFore, _lHand, hands.Left.Hand.position) != Vector3.zero) return false;
            return _rArm == null || _rFore == null || _rHand == null || OutOfReach(_rArm, _rFore, _rHand, hands.Right.Hand.position) == Vector3.zero;
        }

        /// <summary>Foot onto its pedal; returns the remaining ankle error (m).</summary>
        private float Leg(Transform upper, Transform lower, Transform foot, Transform toe, float side, float phase, in BikeFrame f)
        {
            Vector3 pedal = CrankAxle + new Vector3(side * PedalSide, Mathf.Cos(phase) * CrankRadius, Mathf.Sin(phase) * CrankRadius);
            Vector3 ankle = f.Pos + f.Rot * (pedal + new Vector3(0f, AnkleUp, -AnkleBack));
            if (!SolveArm(upper, lower, foot, ankle, f.Rot * new Vector3(side * 0.25f, 0f, 1f))) return 0f;
            if (toe != null)
                Rot(foot, Quaternion.FromToRotation(toe.position - foot.position, f.Rot * (Quaternion.AngleAxis(10f, Vector3.right) * Vector3.forward)) * foot.rotation);
            return Vector3.Distance(foot.position, ankle);
        }

        private void BlendIn(float dt)
        {
            _bikeW = Mathf.MoveTowards(_bikeW, 1f, dt / BikeBlendSeconds);
            _bikeSnap.Clear();
            for (int i = 0; i < _touched.Count; i++)
            {
                var tc = _touched[i];
                if (tc.T == null || (i < _bikeBefore.Count && tc.Set == _bikeBefore[i])) continue;   // not ours
                if (_bikeW < 1f)
                {
                    tc.T.localRotation = Quaternion.Slerp(tc.Orig, tc.Set, _bikeW);
                    tc.Set = tc.T.localRotation;
                    _touched[i] = tc;
                }
                _bikeSnap.Add(new KeyValuePair<Transform, Quaternion>(tc.T, tc.Set));
            }
            if (!_hipsTouched) return;
            if (_bikeW < 1f)
            {
                _hips.localPosition = Vector3.Lerp(_hipsOrig, _hipsSet, _bikeW);
                _hipsSet = _hips.localPosition;
            }
            _hipsShown = _hipsSet;
        }

        /// <summary>Not riding (call after LateTick or UndoBones): ease from the last riding pose into the animated one.</summary>
        internal void BikeOff(float dt)
        {
            if (_bikeW <= 0f) return;
            _bikeW = Mathf.MoveTowards(_bikeW, 0f, dt / BikeBlendSeconds);
            if (_bikeW <= 0f)
            {
                _bikeSnap.Clear();
                _bikeBend = 0f;
                return;
            }
            foreach (var kv in _bikeSnap)
            {
                var b = kv.Key;
                if (b == null || b.parent == null) continue;
                Rot(b, b.parent.rotation * Quaternion.Slerp(b.localRotation, kv.Value, _bikeW));
            }
            if (_hips == null) return;
            _hipsOrig = _hips.localPosition;
            _hips.localPosition = Vector3.Lerp(_hipsOrig, _hipsShown, _bikeW);
            _hipsSet = _hips.localPosition;
            _hipsTouched = true;
        }
    }
}
