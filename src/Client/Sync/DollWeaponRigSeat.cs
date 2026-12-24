using System;
using System.Globalization;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>The bike a passenger sits on: its origin (the rider's player transform) and rotation.</summary>
    internal struct SeatFrame
    {
        public Vector3 Pos;
        public Quaternion Rot;
    }

    /// <summary>
    /// Passenger pose: hips on the rear rack, a leg on each side, chest turned to the look. Somebody who looks back turns
    /// round and sits the other way. The legs come before the weapon pose, the hands after it and only while they are free.
    /// </summary>
    internal sealed partial class DollWeaponRig
    {
        private const float SeatBlendSeconds = 0.25f, TurnRoundAt = 105f, TurnBackAt = 75f, TurnSpeed = 480f;

        // IBMP_SEAT_POSE="rackY,rackZ,hipUp,lean,footSide,footDown,footForward" overrides while tuning.
        private static readonly Vector3 Rack = new Vector3(0f, SeatTune(0, -0.09f), SeatTune(1, -0.92f));
        private static readonly float SeatHipUp = SeatTune(2, 0.15f), SeatLean = SeatTune(3, 6f), SeatFootSide = SeatTune(4, 0.25f),
            SeatFootDown = SeatTune(5, 0.62f), SeatFootForward = SeatTune(6, 0.22f);

        internal static float RackBack => Rack.z;

        private static float SeatTune(int i, float def)
        {
            var p = (Environment.GetEnvironmentVariable("IBMP_SEAT_POSE") ?? "").Split(',');
            return i < p.Length && float.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : def;
        }

        internal SeatFrame? Seat;
        private SeatFrame _seat;
        private float _seatW, _seatYaw;
        private bool _seatBack;

        internal bool SeatBackwards => _seatBack;
        internal float SeatHandError { get; private set; }
        internal float SeatHipError { get; private set; }

        /// <summary>Call after the bone edits of the last frame were taken back.</summary>
        internal void SeatTick(float dt)
        {
            if (Seat.HasValue) _seat = Seat.Value;
            _seatW = Mathf.MoveTowards(_seatW, Seat.HasValue ? 1f : 0f, dt / SeatBlendSeconds);
            if (_seatW <= 0f)
            {
                _seatBack = false;
                _seatYaw = 0f;
                return;
            }
            InitBikeBones();
            if (_hips == null) return;

            float w = Mathf.SmoothStep(0f, 1f, _seatW);
            float bikeYaw = _seat.Rot.eulerAngles.y, look = _root.eulerAngles.y;
            float off = Mathf.Abs(Mathf.DeltaAngle(bikeYaw, look));
            if (_seatBack ? off < TurnBackAt : off > TurnRoundAt) _seatBack = !_seatBack;
            _seatYaw = Mathf.MoveTowardsAngle(_seatYaw, _seatBack ? 180f : 0f, TurnSpeed * dt);
            Quaternion face = _seat.Rot * Quaternion.AngleAxis(_seatYaw, Vector3.up);
            Vector3 rack = _seat.Pos + _seat.Rot * Rack;

            _hipsOrig = _hips.localPosition;
            Vector3 hips = rack + _seat.Rot * new Vector3(0f, SeatHipUp, 0f);
            _hips.position = Vector3.Lerp(_hips.position, hips, w);
            SeatHipError = Vector3.Distance(_hips.position, hips);
            _hipsSet = _hips.localPosition;
            _hipsTouched = true;
            Quaternion turn = Quaternion.AngleAxis(SeatLean, face * Vector3.right) * face * Quaternion.Inverse(Quaternion.Euler(0f, look, 0f));
            Rot(_hips, Quaternion.Slerp(Quaternion.identity, turn, w) * _hips.rotation);

            // the weapon pose aims along the root, so with a weapon the chest has to face there fully
            float left = Mathf.DeltaAngle(bikeYaw + _seatYaw, look) * w;
            float chest = left * Mathf.Lerp(0.55f, 1f, ArmsBusy);
            foreach (var sb in _spineBones)
                if (sb != null) Rot(sb, Quaternion.AngleAxis(chest / 3f, Vector3.up) * sb.rotation);
            var rest = Quaternion.AngleAxis((left - chest) * 0.5f, Vector3.up);
            if (_neck != null) Rot(_neck, rest * _neck.rotation);
            if (_head != null) Rot(_head, rest * _head.rotation);

            SeatLeg(_lUpLeg, _lLeg, _lFoot, _lToe, -1f, rack, face, w);
            SeatLeg(_rUpLeg, _rLeg, _rFoot, _rToe, 1f, rack, face, w);
        }

        private void SeatLeg(Transform upper, Transform lower, Transform foot, Transform toe, float side, Vector3 rack, Quaternion face, float w)
        {
            if (foot == null) return;
            Vector3 ankle = rack + face * new Vector3(side * SeatFootSide, -SeatFootDown, SeatFootForward);
            if (!SolveArm(upper, lower, foot, Vector3.Lerp(foot.position, ankle, w), face * new Vector3(side * 0.6f, 0.3f, 1f)) || toe == null) return;
            var point = Quaternion.FromToRotation(toe.position - foot.position, face * (Quaternion.AngleAxis(25f, Vector3.right) * Vector3.forward));
            Rot(foot, Quaternion.Slerp(Quaternion.identity, point, w) * foot.rotation);
        }

        /// <summary>Call after the weapon pose: free hands hold on, to the rider or, sitting backwards, to the rack.</summary>
        internal void SeatArms()
        {
            SeatHandError = 0f;
            float w = Mathf.SmoothStep(0f, 1f, _seatW) * (1f - ArmsBusy);
            if (w <= 0f || _hips == null) return;
            float k = Mathf.SmoothStep(0f, 1f, Mathf.Abs(Mathf.DeltaAngle(0f, _seatYaw)) / 180f);
            Quaternion face = _seat.Rot * Quaternion.AngleAxis(_seatYaw, Vector3.up);
            for (int side = -1; side <= 1; side += 2)
            {
                bool left = side < 0;
                var hand = left ? _lHand : _rHand;
                if (hand == null) continue;
                Vector3 waist = _seat.Pos + _seat.Rot * (Saddle + new Vector3(side * 0.19f, HipUp + 0.04f, -0.05f));
                Vector3 rack = _seat.Pos + _seat.Rot * Rack + face * new Vector3(side * 0.17f, 0.05f, 0.12f);
                Vector3 target = Vector3.Lerp(waist, rack, k);
                if (!SolveArm(left ? _lArm : _rArm, left ? _lFore : _rFore, hand, Vector3.Lerp(hand.position, target, w),
                    face * new Vector3(side * 0.7f, -1f, -0.3f))) continue;
                SeatHandError = Mathf.Max(SeatHandError, Vector3.Distance(hand.position, target));
                OrientHand(hand, left ? _lMid : _rMid, left ? _lThumb : _rThumb, left,
                    face * new Vector3(-side * 0.3f, -0.6f * k, 1f).normalized, face * new Vector3(-side, 0f, 0f), w);
            }
        }
    }
}
