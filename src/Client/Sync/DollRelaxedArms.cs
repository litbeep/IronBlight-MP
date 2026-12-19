using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using MelonLoader;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Empty-handed arms for the clips that were authored holding a rifle ("Walking Backwards" and every crouch clip; first
    /// person hides the arms, so the game never shows it). Arm poses are sampled once from the game's own "Idle" and
    /// "Standard Walk" clips and swung against the legs. Runs in LateUpdate BEFORE the weapon rig, which overrides it.
    /// Kill-switch IBMP_NO_RELAXED_ARMS=1.
    /// </summary>
    internal sealed class DollRelaxedArms
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_RELAXED_ARMS") == "1";
        // IBMP_RELAXED_ARMS="elbow deg,outward deg,forward deg,swing 0-1" (crouched; scaled in with the crouch weight)
        private static readonly float[] Tune = ReadTune();

        private sealed class ArmPose
        {
            public Quaternion Upper;      // relative to the model: the arm hangs down however the torso leans
            public Quaternion[] Local;    // clavicle, forearm, hand, fingers
        }
        private sealed class Arm
        {
            public Transform Upper, Fore;
            public Transform[] Local;
        }

        private const int Idle = 0, LeftFwd = 1, RightFwd = 2;
        private static ArmPose[,] _poses;    // [pose, side]; identical for every clone of the body, so sampled once
        private static Quaternion _headPose = Quaternion.identity;   // level and forward, relative to the model
        private static float _stride = 1f;   // foot distance at the arm extremes

        private readonly Transform _model, _footL, _footR, _spine, _neck, _head;
        private readonly Arm[] _arms = new Arm[2];
        private readonly bool _ok;
        private float _swing;

        public DollRelaxedArms(Animator anim, Transform[] bones)
        {
            if (Disabled || anim == null || bones == null) return;
            _model = anim.transform;
            var byName = new Dictionary<string, Transform>();
            foreach (var b in bones) if (b != null) byName[b.name] = b;
            Transform B(string n) => byName.TryGetValue("mixamorig:" + n, out var t) ? t : null;

            _spine = B("Spine"); _neck = B("Neck"); _head = B("Head");
            _footL = B("LeftFoot"); _footR = B("RightFoot");
            for (int s = 0; s < 2; s++)
            {
                string side = s == 0 ? "Left" : "Right";
                var up = B(side + "Arm"); var fore = B(side + "ForeArm"); var clav = B(side + "Shoulder");
                if (up == null || fore == null || clav == null || _footL == null || _footR == null) return;
                var local = new List<Transform> { clav };
                foreach (var t in fore.GetComponentsInChildren<Transform>(true))
                    if (t != null && t.name.StartsWith("mixamorig:", StringComparison.Ordinal)) local.Add(t);
                _arms[s] = new Arm { Upper = up, Fore = fore, Local = local.ToArray() };
            }
            if (_poses == null)
            {
                try { Sample(anim); }
                catch (Exception e) { MelonLogger.Warning("[doll] relaxed arms unavailable: " + e.Message); }   // tried again on the next spawn
            }
            _ok = _poses != null;
        }

        private void Sample(Animator anim)
        {
            AnimationClip idle = null, walk = null;
            foreach (var c in anim.runtimeAnimatorController.animationClips)
            {
                if (c == null) continue;
                if (c.name == "Idle") idle = c; else if (c.name == "Standard Walk") walk = c;
            }
            if (idle == null || walk == null) { MelonLogger.Warning("[doll] relaxed arms: Idle / Standard Walk clip not found"); return; }

            // Sampling writes the clip into the live bones: put everything back afterwards.
            var all = _model.GetComponentsInChildren<Transform>(true);
            var saved = new (Vector3 P, Quaternion R, Vector3 S)[all.Length];
            for (int i = 0; i < all.Length; i++) saved[i] = (all[i].localPosition, all[i].localRotation, all[i].localScale);
            try
            {
                var poses = new ArmPose[3, 2];
                idle.SampleAnimation(anim.gameObject, 0f);
                Unscale(all);
                for (int s = 0; s < 2; s++) poses[Idle, s] = Capture(s);
                if (_head != null) _headPose = Quaternion.Inverse(_model.rotation) * _head.rotation;

                // Arm extremes of the walk = the moments the feet are furthest apart (right foot ahead = left arm ahead).
                float max = 0f, min = 0f;
                for (int i = 0; i < 24; i++)
                {
                    walk.SampleAnimation(anim.gameObject, walk.length * i / 24f);
                    Unscale(all);
                    float f = FootLead();
                    if (f > max) { max = f; for (int s = 0; s < 2; s++) poses[LeftFwd, s] = Capture(s); }
                    if (f < min) { min = f; for (int s = 0; s < 2; s++) poses[RightFwd, s] = Capture(s); }
                }
                if (poses[LeftFwd, 0] == null || poses[RightFwd, 0] == null || max - min < 0.2f)
                { MelonLogger.Warning("[doll] relaxed arms: no stride in the walk clip"); return; }
                _stride = (max - min) * 0.5f;
                _poses = poses;
                MelonLogger.Msg($"[doll] relaxed arms sampled (stride {_stride:F2} m)");
            }
            finally
            {
                for (int i = 0; i < all.Length; i++)
                { all[i].localPosition = saved[i].P; all[i].localRotation = saved[i].R; all[i].localScale = saved[i].S; }
            }
        }

        private void Unscale(Transform[] all)
        {
            foreach (var t in all) if (t != _model && t.localScale == Vector3.zero) t.localScale = Vector3.one;
        }

        private ArmPose Capture(int side)
        {
            var a = _arms[side];
            var p = new ArmPose { Upper = Quaternion.Inverse(_model.rotation) * a.Upper.rotation, Local = new Quaternion[a.Local.Length] };
            for (int i = 0; i < a.Local.Length; i++) p.Local[i] = a.Local[i].localRotation;
            return p;
        }

        /// <summary>How far the right foot is ahead of the left one, in the model's frame.</summary>
        private float FootLead() => (Quaternion.Inverse(_model.rotation) * (_footR.position - _footL.position)).z;

        /// <param name="weight">share of a rifle clip in the current pose</param>
        /// <param name="crouch">crouch layer weight</param>
        /// <param name="swing">0-1, how much the arms swing with the legs</param>
        public void Apply(float dt, float weight, float crouch, float swing)
        {
            if (!_ok) return;
            float target = swing * Mathf.Clamp(FootLead() / _stride, -1f, 1f) * Mathf.Lerp(1f, Tune[3], crouch);
            _swing = Mathf.Lerp(_swing, target, 1f - Mathf.Exp(-15f * dt));   // idle crouch stands with one foot ahead: no swing
            if (weight <= 0.001f) return;
            weight = 1f - Mathf.Pow(1f - weight, 4f);   // take over early in a cross-fade, or the rifle pose flashes up halfway

            StraightenTorso(weight);
            int key = _swing >= 0f ? LeftFwd : RightFwd;
            float k = Mathf.Abs(_swing);
            Quaternion rot = _model.rotation;
            Vector3 right = rot * Vector3.right, fwd = rot * Vector3.forward;
            for (int s = 0; s < 2; s++)
            {
                var a = _arms[s];
                var p0 = _poses[Idle, s]; var p1 = _poses[key, s];
                for (int i = 0; i < a.Local.Length; i++)
                {
                    if (i == 0) // clavicle first: the upper arm hangs from it
                    {
                        a.Local[0].localRotation = Quaternion.Slerp(a.Local[0].localRotation, Quaternion.Slerp(p0.Local[0], p1.Local[0], k), weight);
                        Quaternion up = rot * Quaternion.Slerp(p0.Upper, p1.Upper, k);
                        up = Quaternion.AngleAxis((s == 0 ? -1f : 1f) * Tune[1] * crouch, fwd) * Quaternion.AngleAxis(-Tune[2] * crouch, right) * up;
                        a.Upper.rotation = Quaternion.Slerp(a.Upper.rotation, up, weight);
                        continue;
                    }
                    a.Local[i].localRotation = Quaternion.Slerp(a.Local[i].localRotation, Quaternion.Slerp(p0.Local[i], p1.Local[i], k), weight);
                }
                a.Fore.rotation = Quaternion.AngleAxis(-Tune[0] * crouch * weight, right) * a.Fore.rotation;
            }
        }

        /// <summary>The rifle clips also turn a shoulder forward, list to one side and tilt the head onto the stock. Take that
        /// out (turn first: it swings the forward hunch sideways, which the levelling then removes) and keep the hunch.</summary>
        private void StraightenTorso(float weight)
        {
            if (_spine == null || _neck == null || _head == null) return;
            Quaternion rot = _model.rotation, inv = Quaternion.Inverse(rot), head = _head.rotation;
            Vector3 sh = inv * (_arms[1].Upper.position - _arms[0].Upper.position);
            float yaw = Mathf.Clamp(Mathf.Atan2(sh.z, sh.x) * Mathf.Rad2Deg, -45f, 45f);
            _spine.rotation = Quaternion.AngleAxis(yaw * weight, rot * Vector3.up) * _spine.rotation;
            Vector3 lean = inv * (_neck.position - _spine.position);
            float roll = Mathf.Clamp(Mathf.Atan2(lean.x, lean.y) * Mathf.Rad2Deg, -40f, 40f);
            _spine.rotation = Quaternion.AngleAxis(roll * weight, rot * Vector3.forward) * _spine.rotation;
            _head.rotation = Quaternion.Slerp(head, rot * _headPose, weight);
        }

        private static float[] ReadTune()
        {
            var v = new[] { 35f, 8f, 5f, 0.6f };
            var parts = (Environment.GetEnvironmentVariable("IBMP_RELAXED_ARMS") ?? "").Split(',');
            for (int i = 0; i < v.Length && i < parts.Length; i++)
                if (float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) v[i] = f;
            return v;
        }
    }
}
