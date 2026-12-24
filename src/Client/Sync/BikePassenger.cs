using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.UI;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// The local player on the rear rack of a teammate's bike. Who sits where is in BikeSync's table; this class holds the
    /// player on the seat, keeps their hands free and puts them down again.
    /// Kill switch (set it on both sides): IBMP_NO_BIKE_PASSENGER=1.
    /// </summary>
    internal static class BikePassenger
    {
        internal static bool IsDisabled { get; } = BikeSync.IsDisabled || Environment.GetEnvironmentVariable("IBMP_NO_BIKE_PASSENGER") == "1";

        /// <summary>Height of the bike's origin and of a standing player's transform above the feet.</summary>
        private const float OriginUp = 1.15f;
        private const float EyeUp = 0.1f;   // a little higher than the rider, to see and shoot past them
        private const float HopTime = 0.35f, UseDelay = 0.5f, LostAfter = 1.5f, MovedAway = 3f, SettleTime = 0.8f;

        private static int _color = -1;
        private static bool _placed, _scanBlocked;
        private static float _since, _lostAt, _warnAt;
        private static Vector3 _from, _last, _bikePos;
        private static Quaternion _bikeRot;
        private static float _yaw;
        private static readonly List<GunHandler> _guns = new List<GunHandler>();   // their bullets pass teammates for the ride
        private static string _endedBy;
        private static int _scans, _uses;
        private static readonly List<(float Dt, Vector3 Pos)> _path = new List<(float, Vector3)>();   // bench
        private static bool _record;

        internal static bool Riding => _color >= 0;
        internal static int Color => _color;

        /// <summary>On the seat for a moment. Until then the game's Update still runs: it takes the sprint view and the step
        /// bob back, and wherever it moves the player, LateTick has the last word.</summary>
        internal static bool Settled => Riding && Time.time - _since > SettleTime;

        // ---- seat ----

        /// <summary>Where the passenger's feet would stand, straight below the rack.</summary>
        internal static Vector3 Root(in SeatFrame f) => f.Pos + f.Rot * new Vector3(0f, -OriginUp, DollWeaponRig.RackBack);

        /// <summary>The bike a teammate sits on as a passenger, as it stands on this machine.</summary>
        internal static bool SeatOf(int playerId, out SeatFrame frame)
        {
            frame = default;
            if (IsDisabled) return false;
            int color = BikeSync.PassengerColor(playerId);
            return color >= 0 && BikeSync.PoseOfRidden(color, out frame.Pos, out frame.Rot);
        }

        internal static bool LocalSeat(out SeatFrame frame)
        {
            frame = default;
            return Riding && _placed && BikeSync.PoseOfRidden(_color, out frame.Pos, out frame.Rot);
        }

        /// <summary>True for the teammate whose bike the local player sits on.</summary>
        internal static bool IsMyRider(int playerId) => Riding && BikeSync.RiderOf(_color) == playerId;

        // ---- on and off ----

        internal static void Begin(int color)
        {
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            if (p == null || pm == null) return;
            _color = color;
            _placed = false;
            _since = Time.time;
            _lostAt = 0f;
            _from = _last = p.transform.position;
            DollBike.SeatSound(true);
            MelonLogger.Msg("[bike] on the back of the teammate's bike");
        }

        /// <summary>The ride is over. <paramref name="putDown"/>: stand next to the bike, else stay where the player is.</summary>
        internal static void End(bool putDown, string why)
        {
            if (!Riding) return;
            bool placed = _placed;
            _color = -1;
            _placed = false;
            _endedBy = why;
            MelonLogger.Msg("[bike] off the teammate's bike: " + why);
            foreach (var gun in _guns)
                if (gun != null) SetTeammateHits(gun, true);
            _guns.Clear();
            Unblock();
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            if (p == null || pm == null) return;
            pm.vertSpeed = 0f;
            pm.fallTimer = 0f;
            if (!putDown || !placed) return;
            DollBike.SeatSound(false);
            MoveTo(p, pm, GetOffSpot(pm, _bikePos, _bikeRot));
        }

        private static void MoveTo(Player p, PlayerMovement pm, Vector3 pos)
        {
            var cc = pm.playerController;
            bool was = cc != null && cc.enabled;
            if (was) cc.enabled = false;
            p.transform.position = pos;
            if (was) cc.enabled = true;
        }

        /// <summary>Beside the rack, else behind it, else where the rider is: the bike has just been there.</summary>
        private static Vector3 GetOffSpot(PlayerMovement pm, Vector3 bike, Quaternion rot)
        {
            var cc = pm.playerController;
            var bm = BicycleMovement.instance;
            if (cc == null || bm == null) return bike;
            int mask = bm.hopCheckLayer.value & ~(1 << PlayerSync.HitLayer);
            Vector3 fwd = rot * Vector3.forward;
            fwd.y = 0f;
            fwd = fwd.sqrMagnitude > 0.001f ? fwd.normalized : Vector3.forward;
            Vector3 right = Vector3.Cross(Vector3.up, fwd), rack = bike + fwd * DollWeaponRig.RackBack;
            float radius = cc.radius, half = Mathf.Max(0f, cc.height * 0.5f - radius);
            // knee height too: a parapet is lower than the seat, and the river is behind it
            bool Blocked(Vector3 a, Vector3 b) => Physics.Linecast(a, b, mask, QueryTriggerInteraction.Ignore)
                || Physics.Linecast(a + Vector3.down * 0.7f, b + Vector3.down * 0.7f, mask, QueryTriggerInteraction.Ignore);
            if (Blocked(bike, rack)) rack = bike;
            Vector3[] spots = { rack - right * 0.85f, rack + right * 0.85f, rack - fwd * 0.85f, bike - right * 0.85f, bike + right * 0.85f, bike + fwd * 1.3f };
            foreach (var spot in spots)
            {
                if (Blocked(rack, spot)) continue;
                if (!Physics.Raycast(spot, Vector3.down, out var ground, OriginUp + 0.6f, mask, QueryTriggerInteraction.Ignore)) continue;
                if (Mathf.Abs(ground.point.y - (bike.y - OriginUp)) > 0.6f) continue;   // on top of something
                Vector3 pos = new Vector3(spot.x, ground.point.y + OriginUp + 0.03f, spot.z);
                Vector3 centre = pos + cc.center + Vector3.up * 0.12f;   // clear of the ground it stands on
                if (Physics.CheckCapsule(centre + Vector3.up * half, centre - Vector3.up * half, radius, mask, QueryTriggerInteraction.Ignore)) continue;
                return pos;
            }
            return bike;
        }

        // ---- every frame ----

        /// <summary>From BikeSync.Tick, after the table is up to date.</summary>
        internal static void Tick(bool linked)
        {
            if (!Riding) return;
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            if (p == null || pm == null) { Leave(false, "no player"); return; }
            if (!linked) { Leave(true, "no session or a load"); return; }
            if (DownedState.IsDowned) { Leave(true, "downed"); return; }
            if (pm.isBitten) { Leave(true, "bitten"); return; }
            if (UsePressed()) { Leave(true, "got off"); return; }
            if (_placed && (p.transform.position - _last).sqrMagnitude > MovedAway * MovedAway) { Leave(false, "moved away by the game"); return; }

            pm.isSprinting = false;
            pm.isMoving = false;
            pm.isCrouch = false;
            pm.vertSpeed = 0f;
            pm.Crouch();   // stand up if the player was crouching

            var gun = GunHandler.instance;
            if (gun != null && SetTeammateHits(gun, false)) _guns.Add(gun);
        }

        private static void Leave(bool putDown, string why)
        {
            int color = _color;
            End(putDown, why);
            BikeSync.LeaveSeat(color);
        }

        /// <summary>LateUpdate, after the teammate's bike has its place for this frame.</summary>
        internal static void LateTick()
        {
            Unblock();
            if (!Riding) return;
            try
            {
                var p = Player.instance;
                var pm = PlayerMovement.instance;
                if (p == null || pm == null) return;
                if (!BikeSync.PoseOfRidden(_color, out var bike, out var rot))
                {
                    // the teammate's doll is missing for a moment
                    if (_lostAt <= 0f) _lostAt = Time.time;
                    else if (Time.time - _lostAt > LostAfter) Leave(true, "the bike is gone");
                    return;
                }
                _lostAt = 0f;
                _bikePos = bike;
                _bikeRot = rot;
                float yaw = rot.eulerAngles.y;
                if (_placed) Turn(Mathf.DeltaAngle(_yaw, yaw));
                _yaw = yaw;

                Vector3 seat = Root(new SeatFrame { Pos = bike, Rot = rot }) + Vector3.up * (OriginUp + EyeUp);
                // the rack swings wider than the rider: not through a wall
                var bm = BicycleMovement.instance;
                Vector3 back = seat - bike;
                float length = back.magnitude;
                if (bm != null && length > 0.01f && Physics.Raycast(bike, back / length, out var wall, length + 0.25f,
                    bm.hopCheckLayer.value & ~(1 << PlayerSync.HitLayer), QueryTriggerInteraction.Ignore))
                    seat = bike + back / length * Mathf.Max(0f, wall.distance - 0.25f);

                float t = Mathf.Clamp01((Time.time - _since) / HopTime);
                p.transform.position = t < 1f ? Vector3.Lerp(_from, seat, Mathf.SmoothStep(0f, 1f, t)) : seat;
                _last = p.transform.position;
                _placed = true;
                if (_record && _path.Count < 2000) _path.Add((Time.deltaTime, _last));
            }
            catch (Exception e)
            {
                if (Time.realtimeSinceStartup - _warnAt < 5f) return;
                _warnAt = Time.realtimeSinceStartup;
                MelonLogger.Warning("[bike] passenger tick threw: " + e.Message);
            }
        }

        /// <summary>The look turns with the bike.</summary>
        private static void Turn(float degrees)
        {
            var cam = PlayerCamera.instance;
            if (cam == null || cam.playerBody == null || Mathf.Abs(degrees) < 0.0001f) return;
            var body = cam.playerBody.transform;
            body.rotation = Quaternion.AngleAxis(degrees, Vector3.up) * body.rotation;
        }

        // ---- the use key ----

        /// <summary>The game's own use action, so a changed key or a gamepad works as well.</summary>
        private static bool UsePressed()
        {
            var it = Interaction.instance;
            var action = it != null && it.usePerformedSub != null ? it.usePerformedSub.action : null;
            if (action == null || !action.WasPressedThisFrame()) return false;
            _uses++;
            return Time.time - _since > UseDelay && !UiParts.BackpackOpen()
                && !Hooks.MainMenu_Update_NoPauseFreeze.PersonalPauseActive;
        }

        /// <summary>For every interaction scan: a passenger aims at nothing.</summary>
        internal static void OnScan(Interaction it)
        {
            if (!Riding || it == null) return;
            _scans++;
            it.isUsing = false;
            if (it.isNoScan) return;
            it.isNoScan = true;
            _scanBlocked = true;
        }

        // only during the scan: while it is set the game does not open the backpack either
        private static void Unblock()
        {
            if (!_scanBlocked) return;
            _scanBlocked = false;
            var it = Interaction.instance;
            if (it != null && !DownedState.IsDowned) it.isNoScan = false;
        }

        // ---- no hits between the two on one bike ----

        /// <summary>The rider sits right in front of the passenger's gun. True = the mask was changed.</summary>
        private static bool SetTeammateHits(GunHandler gun, bool on)
        {
            int bit = 1 << PlayerSync.HitLayer;
            var mask = gun.shootLayers;
            if (((mask.value & bit) != 0) == on) return false;
            mask.value = on ? mask.value | bit : mask.value & ~bit;
            gun.shootLayers = mask;
            return true;
        }

        /// <summary>Bench: start = record the seat's place in every frame, else how even its speed was.</summary>
        internal static Dictionary<string, object> BenchPath(bool start)
        {
            _record = start;
            if (start) { _path.Clear(); return new Dictionary<string, object> { ["recording"] = true }; }
            var speed = new List<float>();
            for (int i = 1; i < _path.Count; i++)
                if (_path[i].Dt > 0f) speed.Add(Vector3.Distance(_path[i].Pos, _path[i - 1].Pos) / _path[i].Dt);
            float off = 0f, sum = 0f, worst = 0f;
            int n = 0;
            const int half = 8;
            for (int i = half; i < speed.Count - half; i++)
            {
                float mean = 0f;
                for (int k = -half; k <= half; k++) mean += speed[i + k];
                mean /= 2 * half + 1;
                float d = Mathf.Abs(speed[i] - mean);
                off += d;
                worst = Mathf.Max(worst, d);
                sum += mean;
                n++;
            }
            return new Dictionary<string, object>
            {
                ["frames"] = speed.Count, ["speed"] = n > 0 ? sum / n : 0f, ["jitter"] = sum > 0f ? off / sum : 1f, ["worst"] = worst,
            };
        }

        internal static Dictionary<string, object> Bench()
        {
            var cam = Camera.main;
            return new Dictionary<string, object>
            {
                ["disabled"] = IsDisabled, ["riding"] = Riding, ["color"] = _color, ["placed"] = _placed, ["endedBy"] = _endedBy, ["scans"] = _scans, ["aiming"] = GunHandler.instance != null && GunHandler.instance.isAiming, ["uses"] = _uses,
                ["cam"] = cam != null ? new[] { cam.transform.position.x, cam.transform.position.y, cam.transform.position.z } : null,
                ["fov"] = cam != null ? cam.fieldOfView : 0f, ["yaw"] = cam != null ? cam.transform.eulerAngles.y : 0f,
            };
        }
    }

    // A passenger does not walk, fall, bob or step. canMove stays true, because aiming, healing and kicking ask for it.
    // FixedUpdate is stopped in PlayerSoundDetours, which has a native hook on it: a Harmony patch on top calls itself for ever.
    [HarmonyPatch(typeof(PlayerMovement), nameof(PlayerMovement.Update))]
    internal static class PlayerMovement_Update_Passenger
    {
        private static bool Prefix() => !BikePassenger.Settled;
    }
}
