using System;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using Object = UnityEngine.Object;

namespace IronBlightMP.Sync
{
    /// <summary>A rider's pose as sent with the player transform.</summary>
    internal struct BikePose
    {
        public byte Color;
        public Vector3 Euler;
        public float Steer, Speed, Light;
        public bool Pedalling, Braking;
        public byte Crash;
        public float Time;   // the sender's clock
    }

    /// <summary>
    /// A teammate on a bicycle: the world bike follows the doll, with the handlebar turned, the front wheel rolling and
    /// the lamp lit, and the doll takes the rider pose. The bike parts are kept per colour and put back as they were
    /// when the bike is free again.
    /// </summary>
    internal sealed class DollBike
    {
        /// <summary>Height of the bike's origin (the rider's player transform) above the feet.</summary>
        private const float OriginUp = 1.15f;
        private const int Colors = 4;

        private sealed class Parts
        {
            public Transform Bike, Handlebar, Wheel, WheelParent;
            public Vector3 WheelPos, WheelScale;
            public Quaternion WheelRot, WheelOnBar, BarRest;
            public float Angle, Roll, LightLevel, HandErr, FootErr;
            public Light Light;
            public GameObject Hands;
            public BikeHands Grips;
            public BikePose Pose;
            public int Frame;
            public readonly BikeSound Sound = new BikeSound();
        }

        private static readonly Parts[] _parts = new Parts[Colors];

        private readonly int _key;
        private BikePose _pose;
        private bool _has, _active;
        private Quaternion _rot;
        private Transform _bike;
        private float _phase, _headYaw;

        static DollBike()
        {
            BikeSync.Freed += OnFreed;
        }

        public DollBike(int key) { _key = key; }

        public float Yaw => _exact.HasValue ? _exact.Value.eulerAngles.y : _pose.Euler.y;

        /// <summary>The rotation of this frame when the local player sits on this bike, else null.</summary>
        public Quaternion? Exact { set => _exact = value; }
        private Quaternion? _exact;

        /// <summary>True while the teammate's bike is drawn with its rider.</summary>
        public static bool Shown(int color)
        {
            var parts = _parts[color];
            return parts != null && parts.Bike != null && Time.frameCount - parts.Frame <= 1;
        }

        public static float SpeedOf(int color) => Shown(color) ? _parts[color].Pose.Speed : 0f;

        /// <summary>Somebody got on the back of the local player's bike.</summary>
        public static void SeatSound(bool on)
        {
            var bm = BicycleMovement.instance;
            if (bm != null) Hop(on ? "Hop On Bike" : "Hop Off Bike", bm.transform.position);
        }

        public void Set(BikePose? pose)
        {
            _has = pose.HasValue;
            if (_has) _pose = pose.Value;
        }

        /// <summary>True while this peer is riding a bike the table gives to them.</summary>
        public bool Refresh()
        {
            _bike = _has && _pose.Color < Colors ? BikeSync.RiddenBy(BikeSync.PlayerIdOf(_key), _pose.Color) : null;
            if (_bike == null) _active = false;
            return _bike != null;
        }

        public static bool Pedalling(BicycleMovement bm) => Mathf.Abs(bm.moveInput.y) > 0.1f && bm.currentSpeed > 0.2f;

        /// <summary>Crank angle: the game's pedal bob runs twice per turn. It stops where it is.</summary>
        public static float Advance(float phase, float dt, bool pedalling, float speed, BicycleMovement bm)
        {
            if (!pedalling || bm == null) return phase;
            float rate = Mathf.Lerp(0.6f, 1.3f, Mathf.Clamp01(Mathf.Abs(speed) / Mathf.Max(0.1f, bm.maxSpeed)));
            return Mathf.Repeat(phase + 2f * Mathf.PI * dt * rate * bm.pedalBobFrequency * 0.5f, 2f * Mathf.PI);
        }

        /// <summary>LateUpdate, only while Refresh returned true.</summary>
        public void LateTick(float dt, Transform root, DollWeaponRig rig, float cameraYaw, float cameraPitch)
        {
            if (_bike == null) return;
            var target = Quaternion.Euler(_pose.Euler);
            _rot = _exact ?? (_active ? Quaternion.Slerp(_rot, target, dt * 12f) : target);
            _headYaw = _active ? Mathf.LerpAngle(_headYaw, cameraYaw, dt * 12f) : cameraYaw;
            _active = true;
            Vector3 pos = root.position + Vector3.up * OriginUp;
            _bike.SetPositionAndRotation(pos, _rot);

            var bm = BicycleMovement.instance;
            if (bm == null) return;
            _phase = Advance(_phase, dt, _pose.Pedalling, _pose.Speed, bm);

            var parts = Get(_pose.Color, _bike, bm);
            if (parts == null) return;
            parts.Frame = Time.frameCount;
            parts.Pose = _pose;
            Animate(parts, dt, bm);
            parts.Sound.Update(dt, pos, _rot, _pose, bm);

            if (rig == null || parts.Grips == null) return;
            var frame = new BikeFrame
            {
                Pos = pos,
                Rot = _rot,
                Hands = parts.Grips,
                Phase = _phase,
                HeadYaw = Mathf.DeltaAngle(_rot.eulerAngles.y, _headYaw),
                HeadPitch = Mathf.DeltaAngle(0f, cameraPitch),
            };
            rig.BikeTick(dt, frame);
            parts.HandErr = rig.BikeHandError;
            parts.FootErr = rig.BikeFootError;
        }

        private void Animate(Parts parts, float dt, BicycleMovement bm)
        {
            float speed = _pose.Speed;
            if (parts.Handlebar != null)
            {
                float steer = Mathf.Sign(speed) * _pose.Steer / Mathf.Max(0.0001f, bm.maxSteerAngle);
                float wanted = Mathf.Clamp(steer, -1f, 1f) * bm.maxHandlebarAngle
                    * (1f - Mathf.Clamp01(Mathf.Abs(speed) / Mathf.Max(0.0001f, bm.handlebarSteerSpeedThreshold)));
                parts.Angle = Mathf.Lerp(parts.Angle, wanted, dt * bm.handlebarReturnSpeed);
                parts.Handlebar.localRotation = Quaternion.AngleAxis(parts.Angle, Vector3.up) * parts.BarRest;

                if (parts.Wheel != null)
                {
                    float spin = speed / Mathf.Max(0.01f, bm.wheelRadius) * Mathf.Rad2Deg;
                    spin = Mathf.Clamp(spin, -bm.maxWheelSpinSpeed, bm.maxWheelSpinSpeed);
                    parts.Roll = Mathf.Repeat(parts.Roll + spin * dt, 360f);
                    Vector3 axle = Quaternion.AngleAxis(parts.Angle, _rot * Vector3.up) * (_rot * Vector3.right);
                    parts.Wheel.rotation = Quaternion.AngleAxis(parts.Roll, axle) * (parts.Handlebar.rotation * parts.WheelOnBar);
                }
            }
            if (parts.Light != null)
            {
                parts.LightLevel = Mathf.Lerp(parts.LightLevel, _pose.Light, 1f - Mathf.Exp(-10f * dt));
                parts.Light.intensity = parts.LightLevel;
            }
        }

        // ---- bike parts ----

        private static Parts Get(int color, Transform bike, BicycleMovement bm)
        {
            var parts = _parts[color];
            if (parts != null && parts.Bike == bike) return parts;
            if (parts != null) Teardown(color);
            try
            {
                parts = new Parts { Bike = bike };
                _parts[color] = parts;
                Build(parts, color, bm);
                Hop("Hop On Bike", bike.position);
            }
            catch (Exception e) { MelonLogger.Warning("[bike] parts for the teammate's bike failed: " + e.Message); }
            return parts;
        }

        private static void Build(Parts parts, int color, BicycleMovement bm)
        {
            foreach (var t in parts.Bike.GetComponentsInChildren<Transform>(false))
            {
                if (t == null) continue;
                if (parts.Handlebar == null && t.name.EndsWith("_Handlebar", StringComparison.Ordinal)) parts.Handlebar = t;
                else if (parts.Wheel == null && t.name.EndsWith("_Wheel", StringComparison.Ordinal)) parts.Wheel = t;
            }
            var bar = parts.Handlebar;
            if (bar == null)
            {
                MelonLogger.Warning($"[bike] no handlebar under '{parts.Bike.name}'");
                return;
            }
            parts.BarRest = bar.localRotation;
            var wheel = parts.Wheel;
            if (wheel != null)
            {
                parts.WheelParent = wheel.parent;
                parts.WheelPos = wheel.localPosition;
                parts.WheelRot = wheel.localRotation;
                parts.WheelScale = wheel.localScale;
                wheel.SetParent(bar, true);
                parts.WheelOnBar = wheel.localRotation;
            }

            var visuals = bm.bikeVisuals;
            var visual = visuals != null && color < visuals.Count ? visuals[color] : null;
            if (visual == null) return;
            if (visual.bikeLight != null)
            {
                var src = visual.bikeLight.transform;
                var go = Object.Instantiate(visual.bikeLight.gameObject, bar);
                go.name = "IBMP_BikeLight";
                CopyLocal(src, go.transform);
                go.SetActive(true);
                parts.Light = go.GetComponent<Light>();
                if (parts.Light != null)
                {
                    parts.Light.enabled = true;
                    parts.Light.intensity = 0f;
                }
            }
            if (visual.hands != null)
            {
                parts.Hands = CloneHands(visual.hands, bar);
                parts.Grips = BikeHands.From(parts.Hands.transform);
                if (parts.Grips == null) MelonLogger.Warning("[bike] grip bones not found on the hands");
            }
        }

        /// <summary>A copy of the first-person hands for their bones only; nothing on it renders or runs.</summary>
        private static GameObject CloneHands(GameObject source, Transform bar)
        {
            var holder = new GameObject("IBMP_BikeHandsHolder");
            holder.SetActive(false);
            try
            {
                var clone = Object.Instantiate(source, holder.transform);
                clone.name = "IBMP_BikeHands";
                clone.SetActive(false);
                var comps = clone.GetComponentsInChildren<Component>(true);
                for (int pass = 0; pass < 3; pass++)
                    foreach (var comp in comps)
                    {
                        if (comp == null) continue;
                        string n = comp.GetIl2CppType().Name;
                        if (n == "Transform" || n == "Animator") continue;
                        int myPass = n == "MeshFilter" ? 2 : (n.EndsWith("Renderer", StringComparison.Ordinal) && n != "ArmsRenderer" ? 1 : 0);
                        if (myPass == pass) Object.DestroyImmediate(comp);
                    }
                foreach (var animator in clone.GetComponentsInChildren<Animator>(true))
                    animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                clone.transform.SetParent(bar, false);
                CopyLocal(source.transform, clone.transform);
                clone.SetActive(true);
                return clone;
            }
            finally { Object.Destroy(holder); }
        }

        private static void CopyLocal(Transform from, Transform to)
        {
            to.localPosition = from.localPosition;
            to.localRotation = from.localRotation;
            to.localScale = from.localScale;
        }

        private static void Teardown(int color)
        {
            var parts = _parts[color];
            if (parts == null) return;
            _parts[color] = null;
            parts.Sound.StopAll();
            try
            {
                if (parts.Wheel != null && parts.WheelParent != null)
                {
                    parts.Wheel.SetParent(parts.WheelParent, false);
                    parts.Wheel.localPosition = parts.WheelPos;
                    parts.Wheel.localRotation = parts.WheelRot;
                    parts.Wheel.localScale = parts.WheelScale;
                }
                if (parts.Handlebar != null) parts.Handlebar.localRotation = parts.BarRest;
                if (parts.Light != null) Object.Destroy(parts.Light.gameObject);
                if (parts.Hands != null) Object.Destroy(parts.Hands);
            }
            catch (Exception e) { MelonLogger.Warning("[bike] putting the bike back failed: " + e.Message); }
        }

        private static void OnFreed(int color)
        {
            var parts = _parts[color];
            if (parts == null) return;
            if (parts.Bike != null) Hop("Hop Off Bike", parts.Bike.position);
            Teardown(color);
        }

        private static void Hop(string name, Vector3 at)
        {
            if (!PeerAudio.PlayAt(name, at, 1.5f, 18f)) BikeSound.OneShot(name, at);
        }

        /// <summary>Once a frame after the dolls: drop what went with the scene and hush bikes no doll is feeding.</summary>
        public static void EndFrame()
        {
            for (int color = 0; color < Colors; color++)
            {
                var parts = _parts[color];
                if (parts == null) continue;
                if (parts.Bike == null) Teardown(color);
                else if (parts.Frame != Time.frameCount) parts.Sound.StopAll();
            }
        }

        /// <summary>The dolls are about to go (scene change, apart, session end).</summary>
        public static void Silence()
        {
            foreach (var parts in _parts) parts?.Sound.StopAll();
        }

        public static Dictionary<string, object> Bench()
        {
            for (int color = 0; color < Colors; color++)
            {
                var parts = _parts[color];
                if (parts == null || parts.Bike == null || Time.frameCount - parts.Frame > 1) continue;
                return new Dictionary<string, object>
                {
                    ["color"] = ((BicycleMovement.BikeColor)color).ToString().ToLowerInvariant(),
                    ["bike"] = V(parts.Bike.position), ["rot"] = V(parts.Bike.eulerAngles),
                    ["speed"] = parts.Pose.Speed, ["steer"] = parts.Pose.Steer,
                    ["handErr"] = parts.HandErr, ["footErr"] = parts.FootErr,
                    ["light"] = parts.Light != null ? parts.Light.intensity : 0f,
                    ["sounds"] = parts.Sound.Running(), ["bar"] = Relative(parts.Bike.rotation, parts.Handlebar), ["wheel"] = Relative(parts.Bike.rotation, parts.Wheel),
                };
            }
            return new Dictionary<string, object> { ["color"] = null };
        }

        /// <summary>Where the mesh's axes point in the bike's frame; the same numbers for the first-person bike and the world bike.</summary>
        internal static string Relative(Quaternion bike, Transform part)
        {
            if (part == null) return null;
            var q = Quaternion.Inverse(bike) * part.rotation;
            return V(q * Vector3.right) + " " + V(q * Vector3.up);
        }

        private static string V(Vector3 v) => $"({v.x:F2},{v.y:F2},{v.z:F2})";
    }
}
