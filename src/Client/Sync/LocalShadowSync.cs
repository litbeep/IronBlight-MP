using System;
using UnityEngine;
using UnityEngine.Rendering;
using Il2Cpp;
using MelonLoader;

// Local self-shadow (the "you can't see your own shadow" fix). Iron Blight is first-person: the local
// Player singleton has NO third-person body mesh in the scene, so neither the player's own flashlight
// nor scene lights have anything to cast a shadow from — the local player is effectively invisible to
// the lighting. Remote peers already cast shadows because their doll (PlayerSync) carries the rigged
// soldier mesh.
//
// The fix: clone the SAME rigged soldier the doll uses, follow it to the local player's feet each frame,
// drive it with the local stance, and set every renderer to ShadowCastingMode.ShadowsOnly — the mesh
// renders nothing (so it can never clip into the FP camera) but still casts a real, animated shadow.
//
// The head-mounted flashlight is co-located with the body, so if the flashlight were allowed to cast the
// body it would throw a giant blob onto whatever you light up right in front of you (a wall, a map you're
// reading). So we put the shadow body on a dedicated free layer and remove that layer from the flashlight
// lights' cullingMask: the flashlight ignores the body entirely, while world/scene lights (cullingMask
// = Everything) still cast a natural ground/wall shadow for presence. Toggle off with IBMP_NO_SELF_SHADOW=1.

namespace IronBlightMP.Sync
{
    internal static class LocalShadowSync
    {
        private static readonly bool Disabled =
            Environment.GetEnvironmentVariable("IBMP_NO_SELF_SHADOW") == "1";

        private static GameObject _shadow;
        private static Animator _anim;
        private static float _smoothSpeed;
        private static PlayerBodyModel.Driver _driver;   // player-body model only
        private static DollWeaponRig _bikeRig;           // made on the first ride
        private static BikeHands _bikeHands;
        private static float _bikePhase;
        private static bool _onBike;
        private static Vector3 _prevFeet;
        private static bool _havePrev;
        private static readonly int HashMoveSpeed = Animator.StringToHash("MoveSpeed");

        private static int _shadowLayer = -1;    // dedicated free layer the LOCAL flashlight is told to ignore
        private static bool _flashlightExcluded;  // one-shot: dropped _shadowLayer from the LOCAL flashlight masks

        /// <summary>The dedicated layer the local shadow body lives on. Remote-teammate flashlights (dolls)
        /// must INCLUDE this layer in their cullingMask so their beam casts your body — that's what lets a
        /// player see their own shadow when a teammate lights them. Only the LOCAL player's own flashlight
        /// excludes it (to avoid a self-blob on near surfaces). Resolves the layer on first call.</summary>
        public static int ShadowLayer => ResolveShadowLayer();

        /// <summary>Spawn (once) and follow the local shadow body to the player's feet. Call every frame.</summary>
        public static void Tick()
        {
            if (Disabled) return;

            var p = Player.instance;
            // Transient null (load / cutscene / scene swap): just skip — do NOT Clear here or we thrash the
            // body every flickery frame and it may never stick (this was the client-never-spawned bug).
            // The real teardown happens in Clear() from OnSceneWasInitialized.
            if (p == null) return;

            if (_shadow == null)
            {
                TrySpawn();
                if (_shadow == null) return;
            }

            // Keep the flashlight from casting the co-located body (it resolves after the local player
            // draws a light, so retry until done).
            if (!_flashlightExcluded) ExcludeFromFlashlight();

            var t = p.transform;

            // Feet position — Player's transform sits at the CharacterController centre (same math the
            // doll broadcast uses in PlayerSync.Tick).
            Vector3 pos = t.position;
            var cc = p.GetComponent<CharacterController>();
            if (cc != null)
                pos.y += (cc.center.y - cc.height * 0.5f) * t.lossyScale.y;
            _shadow.transform.position = pos;
            Vector3 feetVel = Vector3.zero;
            float fdt = Time.deltaTime;
            if (_havePrev && fdt > 0f)
            {
                feetVel = (pos - _prevFeet) / fdt;
                if (feetVel.magnitude > 15f) feetVel = Vector3.zero; // teleport / scene snap
            }
            _prevFeet = pos; _havePrev = true;

            // Face the camera's horizontal heading (the Player transform doesn't yaw with the mouse in FPS).
            float yaw = t.eulerAngles.y;
            if (Camera.main != null) yaw = Camera.main.transform.eulerAngles.y;

            var pmd = PlayerMovement.instance;
            var bm = BicycleMovement.instance;
            _onBike = _driver != null && !BikeSync.IsDisabled && pmd != null && pmd.isBikeMode && bm != null && bm.bikeParent != null;
            if (_onBike) yaw = bm.bikeParent.eulerAngles.y;
            _shadow.transform.rotation = Quaternion.Euler(0f, yaw, 0f);

            // Drive locomotion from the local movement state (same blend-tree thresholds as the doll).
            if (_onBike)
            {
                _driver.Update(fdt, Vector3.zero, yaw, false, false, false);
            }
            else if (_driver != null)
            {
                bool mv = pmd != null && (pmd.isMoving || pmd.isSprinting);
                _driver.Downed = DownedState.IsDowned;
                if (BikePassenger.Riding) feetVel = Vector3.zero;
                _driver.Update(fdt, feetVel, yaw, mv, pmd != null && pmd.isSprinting, pmd != null && pmd.isCrouch);
            }
            else if (_anim != null && _anim.runtimeAnimatorController != null)
            {
                float target = 0f;
                var pm = PlayerMovement.instance;
                if (pm != null && (pm.isMoving || pm.isSprinting))
                    target = pm.isSprinting ? 3.5f : (pm.isCrouch ? 1.0f : 1.8f);
                _smoothSpeed = Mathf.Lerp(_smoothSpeed, target, Time.deltaTime * 8f);
                try { _anim.SetFloat(HashMoveSpeed, _smoothSpeed); } catch { }
            }
        }

        private static void TrySpawn()
        {
            try
            {
                var root = new GameObject("IBMP_LocalShadow");
                var visual = PlayerSync.BuildVisualModel(root.transform, out _anim, out bool isPlayerModel);
                if (visual == null)
                {
                    // Template not loaded into memory yet — destroy and retry next frame.
                    UnityEngine.Object.Destroy(root);
                    return;
                }

                // Make every renderer shadow-only: casts a shadow, renders no visible pixels. This is what
                // lets the body sit right on top of the FP camera without ever being seen.
                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                    r.shadowCastingMode = ShadowCastingMode.ShadowsOnly;

                // Move the whole body onto a dedicated layer so we can tell the flashlight to ignore it.
                int layer = ResolveShadowLayer();
                if (layer >= 0) SetLayerRecursively(root, layer);

                _driver = (isPlayerModel && _anim != null) ? new PlayerBodyModel.Driver(_anim) : null;
                _havePrev = false;
                _shadow = root;
                _flashlightExcluded = false; // re-apply the flashlight exclusion for this fresh body
                MelonLogger.Msg($"[shadow] local self-shadow body spawned (ShadowsOnly, layer={layer}, model={(isPlayerModel ? "player" : "soldier")})");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[shadow] spawn failed: " + e.Message);
            }
        }

        // Remove the shadow body's layer from the flashlight's (and its fill lights') cullingMask so the
        // head-mounted beam never casts the co-located body — only world/scene lights do.
        private static void ExcludeFromFlashlight()
        {
            var fl = Flashlight.instance;
            if (fl == null || _shadowLayer < 0) return;
            int mask = ~(1 << _shadowLayer);
            try
            {
                if (fl.flashlight != null)      fl.flashlight.cullingMask      &= mask;
                if (fl.flashPointLight != null) fl.flashPointLight.cullingMask &= mask;
                if (fl.itemLight != null)       fl.itemLight.cullingMask       &= mask;
                _flashlightExcluded = true;
                MelonLogger.Msg($"[shadow] flashlight set to ignore self-shadow layer {_shadowLayer}");
            }
            catch (Exception e) { MelonLogger.Warning("[shadow] flashlight exclude failed: " + e.Message); }
        }

        // Pick a layer (>= 8) that NOTHING in the game uses, so excluding it from the local flashlight can't
        // hide real content. A late-2026 game update named every layer (31 became 'Critter'), so "first
        // unnamed layer" no longer works — the old fallback put the body on the Critter layer and the local
        // flashlight stopped lighting critters. Instead we count layer usage over every loaded GameObject
        // (scene objects + the prefabs PlayerSync's Resources.LoadAll pulled in), skipping our own IBMP_*
        // objects, and take the first layer with zero users that the main camera renders (a layer the camera
        // culls would not cast shadows). Preference: unnamed, then named-but-unused. Resolved once.
        private static int ResolveShadowLayer()
        {
            if (_shadowLayer >= 0) return _shadowLayer;

            var cam = Camera.main;
            if (cam == null) return 31; // too early (no camera) — don't cache; retried at spawn time
            int camMask = cam.cullingMask;

            var counts = new int[32];
            try
            {
                var all = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<GameObject>());
                for (int i = 0; i < all.Length; i++)
                {
                    var go = all[i].TryCast<GameObject>();
                    if (go == null) continue;
                    var root = go.transform != null ? go.transform.root : null;
                    if (root != null && root.name.StartsWith("IBMP_", StringComparison.Ordinal)) continue;
                    int l = go.layer;
                    if (l >= 0 && l < 32) counts[l]++;
                }
            }
            catch (Exception e) { MelonLogger.Warning("[shadow] layer usage scan failed: " + e.Message); }

            int pick = -1;
            for (int pass = 0; pass < 2 && pick < 0; pass++)
            {
                for (int i = 8; i < 32; i++)
                {
                    bool unnamed = string.IsNullOrEmpty(LayerMask.LayerToName(i));
                    if (pass == 0 && !unnamed) continue;          // pass 0: unnamed only
                    if (counts[i] != 0) continue;                 // must be unused by the game
                    if ((camMask & (1 << i)) == 0) continue;      // must be rendered → can cast shadows
                    pick = i; break;
                }
            }

            if (pick >= 0)
            {
                _shadowLayer = pick;
                MelonLogger.Msg($"[shadow] self-shadow layer = {pick} ('{LayerMask.LayerToName(pick)}') — unused by the game, rendered by the main camera");
            }
            else
            {
                _shadowLayer = 31; // nothing free: the local flashlight will ignore whatever else lives here
                MelonLogger.Warning($"[shadow] no unused camera-visible layer found — falling back to 31 ('{LayerMask.LayerToName(31)}', {counts[31]} game objects)");
            }
            return _shadowLayer;
        }

        private static void SetLayerRecursively(GameObject go, int layer)
        {
            if (go == null) return;
            go.layer = layer;
            for (int i = 0; i < go.transform.childCount; i++)
            {
                var child = go.transform.GetChild(i);
                if (child != null) SetLayerRecursively(child.gameObject, layer);
            }
        }

        /// <summary>After the Animator: undo the player-body clips' scale-0 head/arm keys.</summary>
        public static void LateTick()
        {
            try
            {
                if (_shadow == null || _driver == null) return;
                _driver.RestoreBoneScale();
                _bikeRig?.UndoBones();
                if (_onBike)
                {
                    _driver.ResetGround();
                    RideTick(Time.deltaTime);
                    _driver.HangHead(Time.deltaTime, true);
                    return;
                }
                if (BikePassenger.LocalSeat(out var seat))
                {
                    if (_bikeRig == null) _bikeRig = new DollWeaponRig(_anim.transform, _shadow.transform, DollWeaponRig.LocalShadowKey);
                    _shadow.transform.position = BikePassenger.Root(seat);
                    _driver.ResetGround();
                    _bikeRig.Seat = seat;
                    _bikeRig.SeatTick(Time.deltaTime);
                    _bikeRig.SeatArms();
                    _driver.HangHead(Time.deltaTime, true);
                    return;
                }
                if (_bikeRig != null)
                {
                    _bikeRig.Seat = null;
                    _bikeRig.SeatTick(Time.deltaTime);
                }
                _driver.GroundFeet(Time.deltaTime);
                _driver.RelaxArms(0f);
                _bikeRig?.BikeOff(Time.deltaTime);
                _driver.HangHead(Time.deltaTime, false);
            }
            catch (Exception) { }
        }

        private static void RideTick(float dt)
        {
            var bm = BicycleMovement.instance;
            var visual = bm != null ? bm.activeVisual : null;
            if (visual == null || visual.hands == null || _anim == null) return;
            var hands = visual.hands.transform;
            if (_bikeHands == null || _bikeHands.Root != hands) _bikeHands = BikeHands.From(hands);
            if (_bikeHands == null) return;
            if (_bikeRig == null) _bikeRig = new DollWeaponRig(_anim.transform, _shadow.transform, DollWeaponRig.LocalShadowKey);

            _bikePhase = DollBike.Advance(_bikePhase, dt, DollBike.Pedalling(bm), bm.currentSpeed, bm);
            var rot = bm.bikeParent.rotation;
            var look = Camera.main != null ? Camera.main.transform.eulerAngles : rot.eulerAngles;
            _bikeRig.BikeTick(dt, new BikeFrame
            {
                Pos = bm.transform.position,
                Rot = rot,
                Hands = _bikeHands,
                Phase = _bikePhase,
                HeadYaw = Mathf.DeltaAngle(rot.eulerAngles.y, look.y),
                HeadPitch = Mathf.DeltaAngle(0f, look.x),
            });
        }

        /// <summary>Destroy the shadow body — call on scene load so it respawns from the new scene's prefabs.</summary>
        public static void Clear()
        {
            if (_shadow != null) UnityEngine.Object.Destroy(_shadow);
            _shadow = null;
            _anim = null;
            _driver = null;
            _bikeRig = null;
            _bikeHands = null;
            _onBike = false;
            _havePrev = false;
            _smoothSpeed = 0f;
            _flashlightExcluded = false;
        }
    }
}
