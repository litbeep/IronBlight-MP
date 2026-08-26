using System;
using System.Collections.Generic;
using UnityEngine;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using IronBlightMP.Net;

// Remote-player presence (docs/coop-sync-design.md §1). The local player stays the real
// game singleton; each *remote* player is a lightweight network-driven avatar ("doll") —
// never a second Player. Extracted from the game's rigged 3D character models and driven
// via humanoid animations and stance synchronization.

namespace IronBlightMP.Sync
{
    internal static class PlayerSync
    {
        private sealed class Avatar
        {
            public GameObject Go;
            public Vector3 TargetPos;
            public float TargetYaw;
            public byte Stance;
            public Animator Animator;
            public float SmoothSpeed;

            // Weapon & shot effects
            public Transform MuzzleTransform;
            public ParticleSystem ClonedMuzzleFlash;
            public ParticleSystem ClonedGunSmoke;
            public Light ClonedMuzzleLight;
            public GameObject MuzzleFlashVisual;
            public float MuzzleLightTimer;
            public float AttackAnimTimer;
            public string CachedGunshotSound;
            public bool EffectsInitialized;
        }

        private static readonly Dictionary<int, Avatar> _avatars = new Dictionary<int, Avatar>();
        private static float _lastSend;
        private const float SendInterval = 0.05f; // ~20 Hz

        // Stance bit flags
        public const byte StanceCrouch = 1 << 0;
        public const byte StanceSprint = 1 << 1;
        public const byte StanceMoving = 1 << 2;

        private static readonly bool DemoWalk =
            Environment.GetEnvironmentVariable("IBMP_DEMO_WALK") == "1";

        /// <summary>Broadcast the local player's transform and stance flags (throttled). Call every frame.</summary>
        public static void Tick()
        {
            var p = Player.instance;
            if (p == null) return; // not in-game (menu/loading)

            if (Time.time - _lastSend < SendInterval) return;
            _lastSend = Time.time;

            var t = p.transform;
            Vector3 pos = t.position;
            var cc = p.GetComponent<CharacterController>();
            if (cc != null)
                pos.y += (cc.center.y - cc.height * 0.5f) * t.lossyScale.y;

            // In FPS mode, the player GameObject transform doesn't rotate with the mouse;
            // Camera.main / p.mainCam tracks the player's true horizontal aim heading (yaw).
            float yaw = t.eulerAngles.y;
            if (Camera.main != null)
                yaw = Camera.main.transform.eulerAngles.y;
            else
            {
                var cam = p.GetComponentInChildren<Camera>();
                if (cam != null) yaw = cam.transform.eulerAngles.y;
            }

            if (DemoWalk)
            {
                float ang = Time.time;
                pos = t.position + new Vector3(Mathf.Cos(ang) * 3f, 0f, Mathf.Sin(ang) * 3f);
                yaw = ang * Mathf.Rad2Deg;
            }

            byte stance = 0;
            var pm = PlayerMovement.instance;
            if (pm != null)
            {
                if (pm.isCrouch) stance |= StanceCrouch;
                if (pm.isSprinting) stance |= StanceSprint;
                if (pm.isMoving) stance |= StanceMoving;
            }

            CoopNet.SendLocalTransform(pos.x, pos.y, pos.z, yaw, stance);
        }

        /// <summary>Apply a received remote transform, spawning the avatar on first sight.</summary>
        public static void ApplyRemoteTransform(int key, float x, float y, float z, float yaw, byte stance = 0)
        {
            if (Player.instance == null) return;
            if (SceneSync.Apart) { ClearAvatars(); return; }

            var pos = new Vector3(x, y, z);
            Avatar a;
            if (!_avatars.TryGetValue(key, out a))
            {
                a = new Avatar();
                a.Go = CreateDoll(key, out a.Animator);
                _avatars[key] = a;
                a.Go.transform.position = pos;
                a.Go.transform.rotation = Quaternion.Euler(0f, yaw, 0f);
                MelonLogger.Msg($"[sync] spawned remote avatar for peer {key} (hasAnimator={a.Animator != null})");
            }
            a.TargetPos = pos;
            a.TargetYaw = yaw;
            a.Stance = stance;
        }

        // The soldier's native "Humanoid" controller drives its locomotion blend tree from a single
        // float, MoveSpeed (thresholds ~1.0 walk / ~3.0 run). That's the only parameter we feed.
        private static readonly int HashMoveSpeed = Animator.StringToHash("MoveSpeed");

        private static GameObject _cachedTemplate;

        /// <summary>Smoothly move avatars toward their latest targets and drive locomotion animations.</summary>
        public static void UpdateAvatars()
        {
            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            foreach (var a in _avatars.Values)
            {
              try
              {
                if (a.Go == null) continue;
                var tr = a.Go.transform;

                Vector3 prevPos = tr.position;
                tr.position = Vector3.Lerp(tr.position, a.TargetPos, dt * 12f);
                tr.rotation = Quaternion.Slerp(tr.rotation, Quaternion.Euler(0f, a.TargetYaw, 0f), dt * 12f);

                float moveDist = (tr.position - prevPos).magnitude;
                float curSpeed = moveDist / dt;
                a.SmoothSpeed = Mathf.Lerp(a.SmoothSpeed, curSpeed, dt * 8f);

                bool isCrouch = (a.Stance & StanceCrouch) != 0;
                bool isSprinting = (a.Stance & StanceSprint) != 0;
                bool isMovingExplicit = (a.Stance & StanceMoving) != 0;
                bool isMoving = isMovingExplicit || a.SmoothSpeed > 0.2f;

                if (a.Animator != null && a.Animator.runtimeAnimatorController != null)
                {
                    // Humanoid blend tree: MoveSpeed 0 -> idle, ~1.8 -> walk, ~3.5 -> run.
                    float animMoveSpeed = 0f;
                    if (isMoving)
                    {
                        animMoveSpeed = isSprinting ? 3.5f : (isCrouch ? 1.0f : 1.8f);
                    }

                    DriveAnimatorLocomotion(a.Animator, animMoveSpeed);
                }

                if (a.ClonedMuzzleLight != null && a.ClonedMuzzleLight.enabled)
                {
                    a.MuzzleLightTimer -= dt;
                    if (a.MuzzleLightTimer <= 0f)
                    {
                        a.ClonedMuzzleLight.enabled = false;
                        if (a.MuzzleFlashVisual != null) a.MuzzleFlashVisual.SetActive(false);
                    }
                }

                if (a.AttackAnimTimer > 0f)
                {
                    a.AttackAnimTimer -= dt;
                    if (a.AttackAnimTimer <= 0f)
                    {
                        if (a.Animator != null && a.Animator.runtimeAnimatorController != null)
                        {
                            try
                            {
                                a.Animator.SetBool(HashIsAttacking, false);
                                a.Animator.ResetTrigger(HashIsAttack);
                                if (a.Animator.layerCount > 1)
                                {
                                    a.Animator.SetLayerWeight(1, 0.0f);
                                }
                            }
                            catch (Exception) {}
                        }
                    }
                }
              }
              catch (Exception e) { MelonLogger.Warning("[sync] UpdateAvatars: " + e.Message); }
            }
        }

        private static void DriveAnimatorLocomotion(Animator anim, float animSpeed)
        {
            if (anim == null) return;
            anim.enabled = true;
            anim.speed = 1f;
            anim.SetFloat(HashMoveSpeed, animSpeed);
        }

        // Strip AnimationEvents from every clip the doll's controller can play. The game's NPC clips
        // fire footstep/attack events at methods on the (stripped) NPC component; on this rig those
        // events hard-crash IL2CPP once a non-idle state plays. Clearing them is the standard fix.
        // NB: clips are shared assets, so this also silences those events on live NPCs using the same
        // clips — an acceptable tradeoff (footstep-event audio) vs. crashing on every remote move.
        private static bool _eventsNeutralized;
        private static void NeutralizeAnimationEvents(Animator anim)
        {
            if (_eventsNeutralized) return; // clips are shared — clearing once covers every doll
            try
            {
                var rac = anim != null ? anim.runtimeAnimatorController : null;
                if (rac == null) return;
                var clips = rac.animationClips;
                if (clips == null) return;
                int totalEvents = 0, clipsCleared = 0;
                foreach (var clip in clips)
                {
                    if (clip == null) continue;
                    var ev = clip.events;
                    int n = ev != null ? ev.Length : 0;
                    if (n > 0)
                    {
                        totalEvents += n;
                        clipsCleared++;
                        clip.events = new Il2CppReferenceArray<AnimationEvent>(0);
                    }
                }
                _eventsNeutralized = true;
                MelonLogger.Msg($"[sync] neutralized {totalEvents} animation event(s) across {clipsCleared} clip(s)");
            }
            catch (Exception e) { MelonLogger.Warning("[sync] neutralize events: " + e.Message); }
        }

        /// <summary>Destroy all avatars — call on scene load so they respawn in the new scene.</summary>
        public static void ClearAvatars()
        {
            foreach (var a in _avatars.Values)
                if (a.Go != null) UnityEngine.Object.Destroy(a.Go);
            _avatars.Clear();
        }

        /// <summary>Nearest remote-avatar position to <paramref name="from"/>. False if no avatars.</summary>
        public static bool TryGetNearestAvatarPos(Vector3 from, out Vector3 pos)
        {
            pos = Vector3.zero;
            float best = float.MaxValue;
            foreach (var a in _avatars.Values)
            {
                if (a.Go == null) continue;
                float d = (a.Go.transform.position - from).sqrMagnitude;
                if (d < best) { best = d; pos = a.Go.transform.position; }
            }
            return best < float.MaxValue;
        }

        /// <summary>Tint all remote avatars to signal a downed teammate (or restore their color).</summary>
        public static void SetAvatarsDowned(bool downed)
        {
            Color c = downed ? new Color(0.5f, 0.5f, 0.5f) : Color.clear;
            foreach (var kv in _avatars)
            {
                var a = kv.Value;
                if (a.Go == null) continue;
                Color tint = downed ? c : ColorForPeer(kv.Key);
                foreach (var r in a.Go.GetComponentsInChildren<Renderer>(true))
                {
                    if (r.material == null) continue;
                    r.material.SetColor("_BaseColor", tint);
                    r.material.color = tint;
                }
                if (downed && a.Animator != null)
                {
                    try { a.Animator.SetBool("IsCrouch", true); } catch {}
                }
            }
        }

        public static void PopulatePlayerTargets(List<Transform> targets)
        {
            targets.Clear();
            if (Player.instance != null && !DownedState.IsDowned)
            {
                targets.Add(Player.instance.transform);
            }
            if (!ReviveSystem.RemoteDowned)
            {
                foreach (var a in _avatars.Values)
                {
                    if (a.Go != null)
                    {
                        var body = a.Go.transform.Find("Body");
                        targets.Add(body != null ? body : a.Go.transform);
                    }
                }
            }
        }

        private static readonly int HashIsAttack = Animator.StringToHash("IsAttack");
        private static readonly int HashIsAttacking = Animator.StringToHash("IsAttacking");

        /// <summary>
        /// Trigger muzzle flash VFX, smoke, light flash, gunshot audio, and avatar firing
        /// animation for the avatar corresponding to peerId.
        /// </summary>
        public static void ShowMuzzleFlash(int peerId)
        {
            Avatar a;
            if (!_avatars.TryGetValue(peerId, out a) || a == null || a.Go == null)
            {
                MelonLogger.Msg($"[sync] ShowMuzzleFlash: no active avatar for peer {peerId}");
                return;
            }

            EnsureAvatarEffects(a);

            // 1. Play Muzzle Flash particle systems
            if (a.ClonedMuzzleFlash != null)
            {
                a.ClonedMuzzleFlash.gameObject.SetActive(true);
                a.ClonedMuzzleFlash.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                a.ClonedMuzzleFlash.Play(true);
            }

            // 2. Play Gun Smoke particle system
            if (a.ClonedGunSmoke != null)
            {
                a.ClonedGunSmoke.gameObject.SetActive(true);
                a.ClonedGunSmoke.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                a.ClonedGunSmoke.Play(true);
            }

            // 3. Flash dynamic muzzle light
            if (a.ClonedMuzzleLight != null)
            {
                a.ClonedMuzzleLight.enabled = true;
                a.MuzzleLightTimer = 0.07f; // active for 70ms
            }

            // 4. Play gunshot audio via AudioManager
            Vector3 soundPos = a.MuzzleTransform != null ? a.MuzzleTransform.position : a.Go.transform.position;
            string soundName = !string.IsNullOrEmpty(a.CachedGunshotSound)
                ? a.CachedGunshotSound
                : (AudioManager.instance != null ? FindGunshotSoundName(AudioManager.instance) : "7.62×25mm Pistol");

            if (AudioManager.instance != null && !string.IsNullOrEmpty(soundName))
            {
                try
                {
                    float pitch = UnityEngine.Random.Range(0.95f, 1.05f);
                    // 3D spatialized with long range
                    AudioManager.instance.PlayAtLocationVaried(soundPos, soundName, pitch, 1.0f, true, null);
                    MelonLogger.Msg($"[sync] AudioManager played '{soundName}' at pos {soundPos}");
                }
                catch (Exception e)
                {
                    MelonLogger.Warning($"[sync] AudioManager play failed: {e.Message}");
                    try { AudioManager.instance.Play(soundName); } catch {}
                }
            }

            // 5. Trigger firing animation on the avatar Animator
            if (a.Animator != null && a.Animator.runtimeAnimatorController != null)
            {
                try
                {
                    if (a.Animator.layerCount > 1)
                    {
                        a.Animator.SetLayerWeight(1, 1.0f);
                    }
                    a.Animator.SetTrigger(HashIsAttack);
                    a.Animator.SetBool(HashIsAttacking, true);
                    a.AttackAnimTimer = 0.25f; // Recoil animation duration
                }
                catch (Exception) {}
            }

            MelonLogger.Msg($"[sync] played muzzle flash + light + audio on avatar for peer {peerId} (anchorPos={soundPos})");
        }

        private static void EnsureAvatarEffects(Avatar a)
        {
            if (a == null || a.Go == null) return;
            if (a.EffectsInitialized && a.MuzzleTransform != null) return;

            // 1. Locate / create dedicated weapon muzzle anchor on the avatar's right hand
            if (a.MuzzleTransform == null)
            {
                a.MuzzleTransform = FindOrCreateMuzzleAnchor(a.Go);
            }

            var parentAnchor = a.MuzzleTransform != null ? a.MuzzleTransform : a.Go.transform;

            // 2. Clone game's muzzle flash ParticleSystem (from GunHandler or memory template)
            if (a.ClonedMuzzleFlash == null)
            {
                try
                {
                    var template = FindParticleTemplate("WFX_MF") ?? FindParticleTemplate("MuzzleFlash");
                    if (template != null)
                    {
                        var clone = UnityEngine.Object.Instantiate(template, parentAnchor);
                        clone.name = "IBMP_ClonedMuzzleFlash";
                        clone.transform.localPosition = Vector3.zero;
                        clone.transform.localRotation = Quaternion.identity;
                        clone.transform.localScale = Vector3.one * 1.5f;
                        SetLayerRecursively(clone, 0); // Layer 0 = Default
                        clone.SetActive(true);
                        a.ClonedMuzzleFlash = clone.GetComponent<ParticleSystem>();
                        if (a.ClonedMuzzleFlash != null)
                        {
                            a.ClonedMuzzleFlash.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                        }
                        MelonLogger.Msg($"[sync] Instantiated MuzzleFlash from '{template.name}' on avatar");
                    }
                }
                catch (Exception e)
                {
                    MelonLogger.Warning($"[sync] Setup muzzle flash failed: {e.Message}");
                }
            }

            // 3. Clone game's gun smoke ParticleSystem
            if (a.ClonedGunSmoke == null)
            {
                try
                {
                    var template = FindParticleTemplate("Gun Smoke") ?? FindParticleTemplate("Smoke");
                    if (template != null)
                    {
                        var clone = UnityEngine.Object.Instantiate(template, parentAnchor);
                        clone.name = "IBMP_ClonedGunSmoke";
                        clone.transform.localPosition = Vector3.zero;
                        clone.transform.localRotation = Quaternion.identity;
                        clone.transform.localScale = Vector3.one * 1.2f;
                        SetLayerRecursively(clone, 0);
                        clone.SetActive(true);
                        a.ClonedGunSmoke = clone.GetComponent<ParticleSystem>();
                        if (a.ClonedGunSmoke != null)
                        {
                            a.ClonedGunSmoke.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                        }
                        MelonLogger.Msg($"[sync] Instantiated GunSmoke from '{template.name}' on avatar");
                    }
                }
                catch (Exception e)
                {
                    MelonLogger.Warning($"[sync] Setup gun smoke failed: {e.Message}");
                }
            }

            // 4. Setup Dynamic Muzzle Flash Light
            if (a.ClonedMuzzleLight == null)
            {
                try
                {
                    var lightGo = new GameObject("IBMP_ClonedMuzzleLight");
                    lightGo.transform.SetParent(parentAnchor, false);
                    lightGo.transform.localPosition = Vector3.zero;
                    lightGo.layer = 0;
                    var l = lightGo.AddComponent<Light>();
                    l.type = LightType.Point;
                    l.color = new Color(1.0f, 0.75f, 0.35f);
                    l.intensity = 30.0f;
                    l.range = 16.0f;
                    l.enabled = false;
                    a.ClonedMuzzleLight = l;
                }
                catch (Exception e)
                {
                    MelonLogger.Warning($"[sync] Setup muzzle light failed: {e.Message}");
                }
            }

            // 5. Setup glowing flash visual billboard
            if (a.MuzzleFlashVisual == null)
            {
                try
                {
                    var flashGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    flashGo.name = "IBMP_MuzzleFlashVisual";
                    flashGo.transform.SetParent(parentAnchor, false);
                    flashGo.transform.localPosition = Vector3.zero;
                    flashGo.transform.localScale = new Vector3(0.18f, 0.18f, 0.18f);
                    var col = flashGo.GetComponent<Collider>();
                    if (col != null) UnityEngine.Object.Destroy(col);

                    var rend = flashGo.GetComponent<Renderer>();
                    if (rend != null)
                    {
                        var s = Shader.Find("Universal Render Pipeline/Unlit")
                             ?? Shader.Find("Universal Render Pipeline/Lit");
                        if (s != null)
                        {
                            var mat = new Material(s);
                            mat.SetColor("_BaseColor", new Color(1.0f, 0.9f, 0.4f, 1.0f));
                            mat.color = new Color(1.0f, 0.9f, 0.4f, 1.0f);
                            rend.material = mat;
                        }
                    }
                    flashGo.SetActive(false);
                    a.MuzzleFlashVisual = flashGo;
                }
                catch (Exception) {}
            }

            // 6. Cache gunshot sound name from AudioManager
            if (string.IsNullOrEmpty(a.CachedGunshotSound) && AudioManager.instance != null)
            {
                a.CachedGunshotSound = FindGunshotSoundName(AudioManager.instance);
            }

            a.EffectsInitialized = true;
        }

        private static GameObject FindParticleTemplate(string prefix)
        {
            if (GunHandler.instance != null)
            {
                if (prefix.IndexOf("smoke", StringComparison.OrdinalIgnoreCase) >= 0 && GunHandler.instance.gunSmoke != null)
                    return GunHandler.instance.gunSmoke.gameObject;
                if (prefix.IndexOf("flash", StringComparison.OrdinalIgnoreCase) >= 0 && GunHandler.instance.muzzleFlash != null)
                    return GunHandler.instance.muzzleFlash.gameObject;
            }

            var allGos = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<GameObject>());
            if (allGos != null)
            {
                for (int i = 0; i < allGos.Length; i++)
                {
                    var go = allGos[i].TryCast<GameObject>();
                    if (go == null) continue;
                    if (go.name.IndexOf(prefix, StringComparison.OrdinalIgnoreCase) >= 0 &&
                        go.GetComponent<ParticleSystem>() != null)
                    {
                        return go;
                    }
                }
            }
            return null;
        }

        private static Transform FindOrCreateMuzzleAnchor(GameObject dollRoot)
        {
            if (dollRoot == null) return null;

            // Check if we already created an anchor
            foreach (var t in dollRoot.GetComponentsInChildren<Transform>(true))
            {
                if (t != null && t.name == "IBMP_MuzzleAnchor") return t;
            }

            // Locate right hand bone on the mixamo skeleton
            Transform handBone = null;
            foreach (var t in dollRoot.GetComponentsInChildren<Transform>(true))
            {
                if (t == null) continue;
                string n = t.name;
                if (n.Equals("mixamorig:RightHandIndex1", StringComparison.OrdinalIgnoreCase) ||
                    n.Equals("mixamorig:RightHand", StringComparison.OrdinalIgnoreCase) ||
                    n.Equals("RightHand", StringComparison.OrdinalIgnoreCase))
                {
                    handBone = t;
                    break;
                }
            }

            var anchorGo = new GameObject("IBMP_MuzzleAnchor");
            anchorGo.layer = 0;
            if (handBone != null)
            {
                anchorGo.transform.SetParent(handBone, false);
                // Offset along the gun barrel held in the soldier's right hand
                anchorGo.transform.localPosition = new Vector3(-0.02f, 0.22f, 0.08f);
                anchorGo.transform.localRotation = Quaternion.Euler(0f, 90f, 0f);
            }
            else
            {
                anchorGo.transform.SetParent(dollRoot.transform, false);
                anchorGo.transform.localPosition = new Vector3(0.25f, 1.25f, 0.5f);
                anchorGo.transform.localRotation = Quaternion.identity;
            }
            anchorGo.transform.localScale = Vector3.one;

            MelonLogger.Msg($"[sync] Created IBMP_MuzzleAnchor parented to '{(handBone != null ? handBone.name : dollRoot.name)}' at localPos={anchorGo.transform.localPosition}");
            return anchorGo.transform;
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

        private static string FindGunshotSoundName(AudioManager am)
        {
            if (am == null) return "7.62×25mm Pistol";

            // Search equipmentSounds first (where Iron Blight stores all weapon fire sounds)
            string name = SearchSoundArray(am.equipmentSounds);
            if (!string.IsNullOrEmpty(name)) return name;

            name = SearchSoundArray(am.playerSounds);
            if (!string.IsNullOrEmpty(name)) return name;

            name = SearchSoundArray(am.npcSounds);
            if (!string.IsNullOrEmpty(name)) return name;

            name = SearchSoundArray(am.combinedArray);
            if (!string.IsNullOrEmpty(name)) return name;

            return "7.62×25mm Pistol"; // fallback default
        }

        private static string SearchSoundArray(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Sound> array)
        {
            if (array == null) return null;
            for (int i = 0; i < array.Length; i++)
            {
                var s = array[i];
                if (s == null) continue;
                string sName = s.name;
                if (string.IsNullOrEmpty(sName)) continue;

                // Priority 1: Exact pistol sound from equipmentSounds
                if (sName.IndexOf("7.62", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    sName.IndexOf("Pistol", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    sName.IndexOf("Reload", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return sName;
                }

                // Priority 2: Other weapon fire sounds (excluding reload/empty/holster)
                if (sName.IndexOf("reload", StringComparison.OrdinalIgnoreCase) < 0 &&
                    sName.IndexOf("empty", StringComparison.OrdinalIgnoreCase) < 0 &&
                    sName.IndexOf("holster", StringComparison.OrdinalIgnoreCase) < 0 &&
                    sName.IndexOf("select", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    if (sName.IndexOf("pistol", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sName.IndexOf("smg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sName.IndexOf("double-barrel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sName.IndexOf("rifle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sName.IndexOf("magnum", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sName.IndexOf("gunshot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sName.IndexOf("shoot", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return sName;
                    }
                }
            }
            return null;
        }

        private static GameObject CreateDoll(int key, out Animator animator)
        {
            animator = null;
            var root = new GameObject("IBMP_RemotePlayer_" + key);
            root.tag = "Player";
            int playerLayer = Player.instance != null ? Player.instance.gameObject.layer : 0;
            root.layer = playerLayer;

            // 1. Perception trigger collider (Body node for NPC targeting & combat)
            var body = new GameObject("Body");
            body.transform.SetParent(root.transform, false);
            body.transform.localPosition = new Vector3(0f, 0.9f, 0f);
            body.tag = "Player";
            body.layer = playerLayer;

            var col = body.AddComponent<CapsuleCollider>();
            col.center = Vector3.zero;
            col.height = 1.8f;
            col.radius = 0.35f;
            col.isTrigger = true;

            var head = new GameObject("Head");
            head.transform.SetParent(root.transform, false);
            head.transform.localPosition = new Vector3(0f, 1.7f, 0f);
            head.tag = "Player";
            head.layer = playerLayer;

            // 2. Opt-in visual model extraction: find rigged visual mesh in memory
            var visualTemplate = FindVisualModelTemplate();
            if (visualTemplate != null)
            {
                try
                {
                    var visual = UnityEngine.Object.Instantiate(visualTemplate, root.transform);
                    visual.name = "VisualModel";
                    visual.transform.localPosition = Vector3.zero;
                    visual.transform.localRotation = Quaternion.identity;
                    visual.transform.localScale = Vector3.one;

                    // Strip the game's AI/logic components while the clone is still INACTIVE, so their
                    // Awake/OnEnable never runs (a live NavMeshAgent/NPC would register this doll as a
                    // real enemy for a frame). The Animator + mixamorig skeleton + SkinnedMeshRenderer
                    // are left untouched.
                    visual.SetActive(false);
                    StripNpcLogic(visual);

                    // The NPC_Soldier prefab BUNDLES multiple body variants as sibling rigs — a Mutant_3
                    // body (ctrl "Ranged Mutant") and the Soldier_Pistol_Rigged body (its own animator,
                    // ctrl "Soldier_Pistol"). Pick the soldier's animator, then destroy every other variant
                    // rig so we don't render/animate a mutant stacked on the soldier.
                    animator = null;
                    var allAnims = visual.GetComponentsInChildren<Animator>(true);
                    foreach (var an in allAnims)
                    {
                        string ctrlName = an.runtimeAnimatorController != null ? an.runtimeAnimatorController.name : "";
                        if (an.gameObject.name.Contains("Soldier", StringComparison.OrdinalIgnoreCase) ||
                            ctrlName.Contains("Soldier", StringComparison.OrdinalIgnoreCase))
                        {
                            animator = an;
                            break;
                        }
                    }
                    if (animator == null && allAnims.Length > 0) animator = allAnims[0];
                    // Destroy the other variant rigs (e.g. Mutant_3) — but not an ancestor of the soldier rig.
                    if (animator != null)
                    {
                        foreach (var an in allAnims)
                        {
                            if (an == animator) continue;
                            if (animator.transform.IsChildOf(an.transform)) continue; // shared parent, keep
                            UnityEngine.Object.Destroy(an.gameObject);
                        }
                    }
                    if (animator == null)
                    {
                        animator = visual.AddComponent<Animator>();
                    }

                    // Keep the soldier's OWN controller and avatar: those clips already animate this exact
                    // generic mixamorig rig when the NPC is alive in-game. Do NOT null the avatar and do NOT
                    // swap in the first-person "Player" controller (its clips are humanoid-muscle, authored
                    // against ViewModelRiggedAvatar — playing them on this generic rig leaves it in bind pose).
                    // Only fall back to the Player controller if the clone somehow shipped without one.
                    if (animator.runtimeAnimatorController == null &&
                        PlayerMovement.instance != null && PlayerMovement.instance.animator != null &&
                        PlayerMovement.instance.animator.runtimeAnimatorController != null)
                    {
                        animator.runtimeAnimatorController = PlayerMovement.instance.animator.runtimeAnimatorController;
                        MelonLogger.Warning($"[sync] clone had no controller — fell back to '{animator.runtimeAnimatorController.name}'");
                    }

                    animator.applyRootMotion = false;
                    animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;

                    // The game's NPC locomotion clips carry AnimationEvents (footsteps, etc.) that call
                    // methods on the NPC script we strip off the doll. Idle has none, but the walk/run
                    // states do — so the moment a remote player MOVES, those events fire into a missing
                    // receiver and hard-crash IL2CPP. Clear the events so the doll can safely animate.
                    NeutralizeAnimationEvents(animator);

                    // Prevent mesh culling when the camera turns.
                    foreach (var smr in visual.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                    {
                        smr.updateWhenOffscreen = true;
                    }

                    // Apply peer tint to materials.
                    var peerColor = ColorForPeer(key);
                    foreach (var rend in visual.GetComponentsInChildren<Renderer>(true))
                    {
                        if (rend.material != null)
                        {
                            rend.material.SetColor("_BaseColor", peerColor);
                        }
                    }

                    // Activate BEFORE initializing the Animator — Rebind()/parameter init are no-ops on an
                    // inactive Animator (the tell was parameterCount==0, active==False). The soldier prefab
                    // ships with its rigged body child DISABLED, so activating only `visual` leaves the
                    // Animator's own GameObject inactive-in-hierarchy. Walk the Animator's ancestor chain and
                    // activate every link so anim.gameObject.activeInHierarchy becomes true and it initializes.
                    visual.SetActive(true);
                    for (var t = animator.transform; t != null; t = t.parent)
                        t.gameObject.SetActive(true);
                    try
                    {
                        animator.Rebind();
                        animator.Update(0f);
                    }
                    catch (Exception) {}

                    MelonLogger.Msg($"[sync] Avatar Animator: ctrl={(animator.runtimeAnimatorController != null ? animator.runtimeAnimatorController.name : "<null>")} params={animator.parameterCount}");
                    MelonLogger.Msg($"[sync] successfully instantiated 3D character model '{visualTemplate.name}' for peer {key}");
                    return root;
                }
                catch (Exception e)
                {
                    MelonLogger.Warning($"[sync] failed to instantiate visual model template '{visualTemplate.name}': {e.Message} — falling back to silhouette");
                }
            }

            // 3. Fallback: lightweight colored silhouette if no 3D template available
            var color = ColorForPeer(key);
            var capsulePart = MakeSilhouettePart(PrimitiveType.Capsule, root.transform,
                                                 localPos: new Vector3(0f, 0.9f, 0f),
                                                 localScale: new Vector3(0.5f, 0.9f, 0.5f), color: color);
            capsulePart.name = "SilhouetteBody";

            var headPart = MakeSilhouettePart(PrimitiveType.Sphere, root.transform,
                                              localPos: new Vector3(0f, 1.9f, 0f),
                                              localScale: new Vector3(0.45f, 0.45f, 0.45f), color: color);
            headPart.name = "SilhouetteHead";

            return root;
        }

        internal static GameObject FindVisualModelTemplate()
        {
            if (_cachedTemplate != null) return _cachedTemplate;

            // 1. Preload all GameObject prefabs from resources into memory so soldier models are available in the tutorial room!
            try
            {
                Resources.LoadAll("", Il2CppInterop.Runtime.Il2CppType.Of<GameObject>());
            }
            catch (Exception) {}

            // 2. Search GameObjects in memory for soldier / rigged character prefabs
            var allGos = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<GameObject>());
            if (allGos != null)
            {
                MelonLogger.Msg($"[sync] Searching {allGos.Length} GameObjects for visual character template...");
                GameObject fallbackChar = null;
                for (int i = 0; i < allGos.Length; i++)
                {
                    var go = allGos[i].TryCast<GameObject>();
                    if (go == null) continue;
                    string name = go.name;

                    if (name.Contains("Death", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Alpha_", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (name == "Soldier_Pistol_Rigged" || name == "Soldier_Shotgun_Rigged" ||
                        name == "Soldier_Sniper_Rigged" || name == "NPC_Soldier_Pistol" ||
                        name == "NPC_Soldier_Rifle" || name.StartsWith("Soldier_") ||
                        name.StartsWith("NPC_Soldier") || name == "NPC_Police" ||
                        name == "NPC_Goon" || name == "NPC_Goon_B" || name == "NPC_Fast" ||
                        name == "Mutant_3")
                    {
                        var smr = go.GetComponentInChildren<SkinnedMeshRenderer>(true);
                        if (smr != null)
                        {
                            MelonLogger.Msg($"[sync] Found candidate character prefab: '{name}'");
                            if (name.Contains("Soldier", StringComparison.OrdinalIgnoreCase))
                            {
                                _cachedTemplate = go;
                                MelonLogger.Msg($"[sync] Selected Soldier character template: '{go.name}'");
                                return go;
                            }
                            if (fallbackChar == null) fallbackChar = go;
                        }
                    }
                }
                if (fallbackChar != null)
                {
                    _cachedTemplate = fallbackChar;
                    MelonLogger.Msg($"[sync] Selected fallback character template: '{fallbackChar.name}'");
                    return fallbackChar;
                }
            }

            return null;
        }

        private static void StripNpcLogic(GameObject go)
        {
            if (go == null) return;
            foreach (var comp in go.GetComponentsInChildren<Component>(true))
            {
                if (comp == null) continue;
                string typeName = comp.GetIl2CppType().Name;
                if (typeName == "NPC" || typeName == "NavMeshAgent" || typeName == "CharacterController" ||
                    typeName == "NPCProjectile" || typeName == "AudioSource" || typeName == "NPCProjectilePool" ||
                    typeName == "Camera" || typeName == "AudioListener" || typeName == "Light" ||
                    typeName == "PlayableDirector")
                {
                    UnityEngine.Object.Destroy(comp);
                }
            }
        }

        private static Color ColorForPeer(int key)
        {
            float hue = (key * 0.61803398875f) % 1f;
            return Color.HSVToRGB(hue, 0.6f, 1f);
        }

        private static GameObject MakeSilhouettePart(PrimitiveType type, Transform parent,
                                                   Vector3 localPos, Vector3 localScale, Color color)
        {
            var go = GameObject.CreatePrimitive(type);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = localScale;

            var col = go.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.Destroy(col);

            var rend = go.GetComponent<Renderer>();
            if (rend != null)
            {
                var shader = Shader.Find("Universal Render Pipeline/Unlit")
                          ?? Shader.Find("Universal Render Pipeline/Lit");
                if (shader != null)
                {
                    var mat = new Material(shader);
                    mat.SetColor("_BaseColor", color);
                    mat.color = color;
                    rend.material = mat;
                }
            }

            return go;
        }
    }
}
