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
            public Transform RideCar;
            public Vector3 RideLocal;
            public Vector3 DollLocal;
            public bool Riding;
            public float TargetYaw;
            public float TargetPitch;   // look pitch (deg) for aiming the flashlight beam
            public float Pitch;         // smoothed current pitch
            public byte Stance;
            public Animator Animator;
            public float SmoothSpeed;
            public bool IsPlayerModel;                 // first-person player-body clone (else soldier)
            public PlayerBodyModel.Driver Driver;      // drives the `Player` controller (player model only)
            public DollWeaponRig Weapon;               // held weapon + arm IK (player model only)
            public DollBike Bike;                      // set once the peer has been on a bicycle
            public RideTrack Track;                    // their ride, for a passenger
            public int Key;
            public bool Seated;                        // on the back of somebody's bike
            public float SeatedFor;
            public Vector3 SeatFrom;
            public bool Down;                          // shown as downed
            public float? DownYaw;                     // body heading held while downed
            public DollBlood Blood;                    // while downed and fading out afterwards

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

            public float LastSeen;   // Time.time of the most recent transform from this peer (heartbeat)

            // Hit colliders (layer HitLayer) and the local controller they last ignored; see ReapplyPlayerIgnore
            public Collider BodyCol, HeadCol;
            public CharacterController IgnoredCc;
            public bool IgnoredCcEnabled;
        }

        private static readonly Dictionary<int, Avatar> _avatars = new Dictionary<int, Avatar>();
        // Native pointer of avatar DamageableObject -> peer key (for friendly-fire hit detection)
        private static readonly Dictionary<IntPtr, int> _avatarDamageables = new Dictionary<IntPtr, int>();

        public static void RegisterAvatarDamageable(DamageableObject dmg, int key)
        {
            if (dmg != null) _avatarDamageables[dmg.Pointer] = key;
        }

        public static void UnregisterAvatarDamageable(DamageableObject dmg)
        {
            if (dmg != null) _avatarDamageables.Remove(dmg.Pointer);
        }

        public static bool TryGetAvatarPeer(DamageableObject dmg, out int peerKey)
        {
            peerKey = 0;
            if (dmg == null) return false;
            return _avatarDamageables.TryGetValue(dmg.Pointer, out peerKey);
        }

        public static GameObject FindAnyAvatar()
        {
            foreach (var kvp in _avatars)
            {
                if (kvp.Value != null && kvp.Value.Go != null)
                    return kvp.Value.Go;
            }
            return null;
        }

        public static GameObject FindAvatar(int peerKey)
        {
            if (_avatars.TryGetValue(peerKey, out Avatar a) && a != null && a.Go != null)
                return a.Go;
            return null;
        }

        internal static void ShowKick(int peerKey)
        {
            if (!ReviveSystem.RemoteDowned && _avatars.TryGetValue(peerKey, out var avatar))
                avatar.Driver?.Kick();
        }

        internal static void ShowHeal(int peerKey, bool mouth)
        {
            if (_avatars.TryGetValue(peerKey, out var avatar))
                avatar.Weapon?.Heal(mouth);
        }

        internal static Dictionary<string, object> SoundDollBench()
        {
            string clip = null;
            float heal = 0f;
            foreach (var avatar in _avatars.Values)
            {
                if (avatar.Go == null) continue;
                var animator = avatar.Animator;
                if (avatar.Driver != null && animator != null && animator.layerCount > 4)
                {
                    var clips = animator.GetCurrentAnimatorClipInfo(4);
                    if (clips != null && clips.Length > 0 && clips[0].clip != null) clip = clips[0].clip.name;
                }
                heal = avatar.Weapon?.HealWeight ?? 0f;
                break;
            }
            return new Dictionary<string, object> { ["kickClip"] = clip, ["heal"] = heal };
        }

        private static bool _bloodWarned;

        internal static Dictionary<string, object> DownedDollBench()
        {
            foreach (var a in _avatars.Values)
            {
                if (a.Go == null) continue;
                Transform head = null, top = null;
                foreach (var t in a.Go.GetComponentsInChildren<Transform>(true))
                {
                    if (t.name == "mixamorig:Head") head = t;
                    else if (t.name == "mixamorig:HeadTop_End") top = t;
                }
                return new Dictionary<string, object>
                {
                    ["hang"] = a.Driver?.Hang,
                    ["blood"] = a.Blood?.Count ?? 0,
                    ["bloodFade"] = a.Blood?.Fade ?? 0f,
                    ["bodyYaw"] = a.Go.transform.eulerAngles.y,
                    ["crouchWeight"] = a.Driver?.CrouchWeight,
                    ["headPitch"] = head != null && top != null ? Vector3.Angle(Vector3.up, top.position - head.position) : (float?)null,
                };
            }
            return null;
        }

        /// <summary>Peer key of the avatar that owns this transform (root, Body or Head), or false.</summary>
        public static bool TryGetAvatarPeer(Transform t, out int peerKey)
        {
            peerKey = 0;
            if (t == null) return false;
            foreach (var kv in _avatars)
            {
                var go = kv.Value?.Go;
                if (go == null) continue;
                if (t == go.transform || t.IsChildOf(go.transform)) { peerKey = kv.Key; return true; }
            }
            return false;
        }

        /// <summary>Client: the host's stand-in (first/only avatar), its Body child when present.</summary>
        public static Transform FirstAvatarBody()
        {
            foreach (var a in _avatars.Values)
            {
                if (a?.Go == null) continue;
                var body = a.Go.transform.Find("Body");
                return body != null ? body : a.Go.transform;
            }
            return null;
        }

        public static bool TryGetAvatarTarget(int key, out Vector3 pos, out float yaw)
        {
            if (_avatars.TryGetValue(key, out Avatar a) && a != null && a.Go != null)
            {
                pos = a.TargetPos;
                yaw = a.TargetYaw;
                return true;
            }
            pos = Vector3.zero;
            yaw = 0f;
            return false;
        }

        internal static IEnumerable<(int key, GameObject go, Vector3 target)> DebugAvatars()
        {
            foreach (var kv in _avatars)
            {
                if (kv.Value != null && kv.Value.Go != null)
                    yield return (kv.Key, kv.Value.Go, kv.Value.TargetPos);
            }
        }

        // Peers we've announced a "joined" message for. Kept ACROSS scene loads (which destroy/respawn
        // avatars) so re-spawning a doll in a new scene doesn't re-fire "joined"; cleared only when a peer
        // actually leaves or the local session ends.
        private static readonly HashSet<int> _knownPeers = new HashSet<int>();
        // peer key → display name (Steam name), exchanged at handshake so join/leave notices can name them.
        private static readonly Dictionary<int, string> _peerNames = new Dictionary<int, string>();
        // peer key → Time.time first seen. The "joined" notice is DEFERRED up to JoinNameGrace so the
        // (reliable) name packet — which can lag the peer's first unreliable transform — can arrive and
        // name the notice, instead of racing and announcing a generic "A teammate joined".
        private static readonly Dictionary<int, float> _seenAt = new Dictionary<int, float>();
        private const float JoinNameGrace = 2f;
        // A peer silent for this long is treated as disconnected, but only once its transport connection is gone
        // too (CoopNet.IsPeerConnected). A stalled main thread (level load ~27 s) stops transforms while
        // LiteNetLib / Steam keep the link alive; a crash or kill drops the link (LiteNetLib ~5 s, Steam relay
        // timeout), and that disconnect path does the real leave (key-item migration + RemovePeer).
        private const float DisconnectTimeout = 8f;
        private static float _lastSend;
        private const float SendInterval = 0.05f; // ~20 Hz
        private const float CarryInterval = 0.03f; // a passenger's camera follows this

        // Stance bit flags
        public const byte StanceCrouch = 1 << 0;
        public const byte StanceSprint = 1 << 1;
        public const byte StanceMoving = 1 << 2;
        public const byte StanceRiding = 1 << 3;
        public const byte StanceLowHealth = 1 << 4;
        public const byte StanceBike = 1 << 5;

        // The game drops canCrashSoundPlay for a moment on each crash; counted every frame, sent with the pose.
        private static bool _couldCrash = true;
        private static byte _crashCount;

        // Where the own bike ended up last frame, and when: the position read in Tick is still that one if the game has not
        // moved it yet this frame, and a passenger's playback needs the time that belongs to it.
        private static Vector3 _ridePos;
        private static float _rideTime;

        // Dev only. IBMP_DEMO_WALK=1: broadcast a 3 m circle around our feet (doll walks forward).
        // IBMP_DEMO_WALK=stances: scripted phases (walk, strafes, back, diagonal, crouch, sprint, idle, turn)
        // so the teammate's doll can be checked state by state. Phase changes log "[demo] phase ...".
        private static readonly string DemoWalkMode =
            (Environment.GetEnvironmentVariable("IBMP_DEMO_WALK") ?? "").Trim().ToLowerInvariant();
        private static bool DemoWalk => DemoWalkMode == "1" || DemoWalkMode == "stances";
        private static readonly bool DollStateLog = Environment.GetEnvironmentVariable("IBMP_DOLL_STATE_LOG") == "1";
        private static float _lastStateLog;

        // name, heading offset (yaw = travel heading + offset), speed m/s, stance bits (moving added if speed > 0),
        // turn rate deg/s when standing still.
        private static readonly (string Name, float YawOffset, float Speed, byte Stance, float TurnRate)[] DemoPhases =
        {
            ("walk forward",        0f,   1.8f, 0,             0f),
            ("strafe right",      -90f,   1.8f, 0,             0f),
            ("walk back",         180f,   1.8f, 0,             0f),
            ("strafe left",        90f,   1.8f, 0,             0f),
            ("diagonal fwd-right", -45f,  1.8f, 0,             0f),
            ("crouch walk",         0f,   1.0f, StanceCrouch,  0f),
            ("crouch strafe right",-90f,  1.0f, StanceCrouch,  0f),
            ("crouch idle",         0f,   0f,   StanceCrouch,  0f),
            ("sprint forward",      0f,   3.5f, StanceSprint,  0f),
            ("sprint back",       180f,   3.5f, StanceSprint,  0f),
            ("idle",                0f,   0f,   0,             0f),
            ("turn in place",       0f,   0f,   0,           120f),
            ("diagonal back-right",-135f, 1.8f, 0,             0f),
            ("diagonal back-left",  135f, 1.8f, 0,             0f),
            ("crouch back",         180f, 1.0f, StanceCrouch,  0f),
            ("crouch strafe left",   90f, 1.0f, StanceCrouch,  0f),
            ("crouch back-right",  -135f, 1.0f, StanceCrouch,  0f),
        };
        private const float DemoPhaseSeconds = 6f;
        private const float DemoRadius = 1.8f;
        private static int _demoPhase = -1;
        private static float _demoAngle, _demoYaw, _demoLastT = -1f;
        private static Vector3 _demoCenter;
        private static bool _demoCenterSet;

        /// <summary>Scripted stance demo: returns the position/yaw/stance to broadcast instead of ours.</summary>
        private static void DemoStances(Vector3 feet, ref Vector3 pos, ref float yaw, ref byte stance)
        {
            if (!_demoCenterSet) { _demoCenter = feet; _demoCenterSet = true; }
            float now = Time.time;
            float dt = _demoLastT < 0f ? 0f : Mathf.Min(now - _demoLastT, 0.5f);
            _demoLastT = now;

            int phase = (int)(now / DemoPhaseSeconds) % DemoPhases.Length;
            var ph = DemoPhases[phase];
            if (phase != _demoPhase)
            {
                _demoPhase = phase;
                MelonLogger.Msg($"[demo] phase {phase} '{ph.Name}' speed={ph.Speed} yawOffset={ph.YawOffset} stance={ph.Stance}");
            }

            // Circle around the fixed centre at the phase speed; facing = travel heading + offset.
            _demoAngle += ph.Speed / DemoRadius * dt;
            pos = _demoCenter + new Vector3(Mathf.Cos(_demoAngle) * DemoRadius, 0f, Mathf.Sin(_demoAngle) * DemoRadius);
            float travelHeading = -_demoAngle * Mathf.Rad2Deg; // velocity (-sin a, cos a) -> Unity yaw = -a
            if (ph.Speed > 0f) _demoYaw = travelHeading + ph.YawOffset;
            else _demoYaw += ph.TurnRate * dt;
            yaw = Mathf.Repeat(_demoYaw, 360f);
            stance = ph.Stance;
            if (ph.Speed > 0f) stance |= StanceMoving;
        }

        /// <summary>Local player's feet world position and horizontal aim yaw (deg).</summary>
        internal static void LocalFeetAndYaw(out Vector3 pos, out float yaw)
        {
            var p = Player.instance;
            if (p == null) { pos = Vector3.zero; yaw = 0f; return; }

            var t = p.transform;
            pos = t.position;
            var cc = p.GetComponent<CharacterController>();
            if (cc != null)
                pos.y += (cc.center.y - cc.height * 0.5f) * t.lossyScale.y;

            // In FPS mode, the player GameObject transform doesn't rotate with the mouse;
            // Camera.main / p.mainCam tracks the player's true horizontal aim heading (yaw).
            yaw = t.eulerAngles.y;
            if (Camera.main != null)
                yaw = Camera.main.transform.eulerAngles.y;
            else
            {
                var cam = p.GetComponentInChildren<Camera>();
                if (cam != null) yaw = cam.transform.eulerAngles.y;
            }
        }

        /// <summary>Broadcast the local player's transform and stance flags (throttled). Call every frame.</summary>
        public static void Tick()
        {
            var p = Player.instance;
            if (p == null) return; // not in-game (menu/loading)

            var bm = BicycleMovement.instance;
            if (bm != null)
            {
                bool canCrash = bm.canCrashSoundPlay;
                if (_couldCrash && !canCrash) _crashCount++;
                _couldCrash = canCrash;
            }

            if (Time.time - _lastSend < (BikeSync.Carrying ? CarryInterval : SendInterval)) return;
            _lastSend = Time.time;

            LocalFeetAndYaw(out Vector3 pos, out float yaw);
            float pitch = 0f;

            // Beam pitch comes from the flashlight's ACTUAL forward, not the camera: the game damps the
            // flashlight so it barely tilts even at full look-up. Fall back to camera pitch if unequipped.
            var fl = Flashlight.instance;
            if (fl != null && fl.flashlight != null)
            {
                Vector3 fwd = fl.flashlight.transform.forward;
                pitch = -Mathf.Asin(Mathf.Clamp(fwd.y, -1f, 1f)) * Mathf.Rad2Deg;
            }
            else if (Camera.main != null)
            {
                Vector3 fwd = Camera.main.transform.forward;
                pitch = -Mathf.Asin(Mathf.Clamp(fwd.y, -1f, 1f)) * Mathf.Rad2Deg;
            }

            byte stance = 0;
            var pm = PlayerMovement.instance;
            if (pm != null)
            {
                if (pm.isCrouch) stance |= StanceCrouch;
                if (pm.isSprinting) stance |= StanceSprint;
                if (pm.isMoving) stance |= StanceMoving;
                if (BikePassenger.Riding) stance = 0;
            }

            BikePose? bike = null;
            if (pm != null && pm.isBikeMode && !BikeSync.IsDisabled && bm != null)
            {
                stance &= unchecked((byte)~(StanceCrouch | StanceSprint | StanceMoving));
                stance |= StanceBike;
                var visual = bm.activeVisual;
                bike = new BikePose
                {
                    Color = (byte)bm.currentBikeColor,
                    Euler = bm.bikeParent.eulerAngles,
                    Steer = bm.currentSteer,
                    Speed = bm.currentSpeed,
                    Light = visual != null && visual.bikeLight != null ? visual.bikeLight.intensity : 0f,
                    Pedalling = DollBike.Pedalling(bm),
                    Braking = !bm.canBrakeSoundPlay,
                    Crash = _crashCount,
                    Time = bm.transform.position == _ridePos ? _rideTime : Time.time,
                };
            }

            if (!DemoWalk && ElevatorSync.LocalRideCar(out Transform car))
            {
                pos = ElevatorSync.ToCar(car, pos);
                stance |= StanceRiding;
            }

            if (DemoWalkMode == "stances")
            {
                DemoStances(pos, ref pos, ref yaw, ref stance);
            }
            else if (DemoWalk && !DemoStancesRx)
            {
                float ang = Time.time;
                pos += new Vector3(Mathf.Cos(ang) * 3f, 0f, Mathf.Sin(ang) * 3f); // around our FEET
                yaw = ang * Mathf.Rad2Deg;
                stance |= StanceMoving;
            }

            if (WeaponSync.DemoActive) { pitch = WeaponSync.DemoPitch(); yaw += WeaponSync.DemoYaw(); }
            if (p.health < 0.22f * p.baseHealth) stance |= StanceLowHealth;
            CoopNet.SendLocalTransform(pos.x, pos.y, pos.z, yaw, stance, pitch, bike);
        }

        /// <summary>Apply a received remote transform, spawning the avatar on first sight.</summary>
        public static void ApplyRemoteTransform(int key, float x, float y, float z, float yaw, byte stance = 0, float pitch = 0f, BikePose? bike = null)
        {
            if (Player.instance == null) return;
            if (SceneSync.Apart) { ClearAvatars(); return; }

            var pos = new Vector3(x, y, z);
            _avatars.TryGetValue(key, out var a);
            bool riding = (stance & StanceRiding) != 0;
            bool haveNear = a != null && a.Go != null;
            Transform car = null;
            Vector3 world = pos;
            if (riding)
            {
                car = ElevatorSync.CarForDoll(haveNear ? a.Go.transform.position : default, haveNear);
                if (car != null) world = ElevatorSync.FromCar(car, pos);
                else if (a == null) return;
            }

            if (a == null)
            {
                a = new Avatar { Key = key };
                a.Go = CreateDoll(key, out a.Animator, out a.IsPlayerModel);
                if (a.IsPlayerModel && a.Animator != null)
                {
                    a.Driver = new PlayerBodyModel.Driver(a.Animator);
                    try { a.Weapon = new DollWeaponRig(a.Animator.transform, a.Go.transform, key); }
                    catch (Exception e) { MelonLogger.Warning("[weapon] rig init failed: " + e.Message); }
                }
                _avatars[key] = a;
                foreach (var c in a.Go.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null || c.gameObject.layer != HitLayer) continue;
                    if (c.gameObject.name == "Body") a.BodyCol = c; else if (c.gameObject.name == "Head") a.HeadCol = c;
                }
                ReapplyPlayerIgnore(a);
                a.Go.transform.position = world;
                if (riding) a.DollLocal = pos;
                a.Go.transform.rotation = Quaternion.Euler(0f, yaw, 0f);
                MelonLogger.Msg($"[sync] spawned remote avatar for peer {key} (hasAnimator={a.Animator != null}, model={(a.IsPlayerModel ? "player" : "soldier")})");
                MarkSeen(key);   // starts the deferred, name-aware join announcement
            }
            a.LastSeen = Time.time;
            a.TargetYaw = yaw;
            a.TargetPitch = pitch;
            a.Stance = stance;
            if (bike.HasValue && a.Bike == null) a.Bike = new DollBike(key);
            a.Bike?.Set(bike);
            if (bike.HasValue) (a.Track ??= new RideTrack()).Add(bike.Value.Time, pos, Quaternion.Euler(bike.Value.Euler));
            else a.Track?.Clear();
            if (riding && car == null) return;

            if (riding)
            {
                if (haveNear && (!a.Riding || a.RideCar != car))
                {
                    Vector3 rendered = a.Go.transform.position;
                    a.DollLocal = ElevatorSync.InCarFootprint(car, rendered)
                        ? ElevatorSync.ToCar(car, rendered)
                        : pos;
                }
                a.RideLocal = pos;
            }
            a.Riding = riding;
            a.RideCar = car;
            a.TargetPos = world;
        }

        /// <summary>Detect peers that have gone silent (disconnect or crash) and remove their avatars.
        /// Called every frame. Skipped while legitimately apart / not networked, when no transforms are
        /// expected, so we don't false-positive during scene transitions.</summary>
        public static void PruneDisconnected()
        {
            if (!CoopNet.IsRunning || SceneSync.Apart) return;

            float now = Time.time;
            List<int> gone = null;
            foreach (var kv in _avatars)
            {
                if (now - kv.Value.LastSeen > DisconnectTimeout && !CoopNet.IsPeerConnected(kv.Key))
                    (gone ?? (gone = new List<int>())).Add(kv.Key);
            }
            if (gone == null) return;

            foreach (int key in gone)
            {
                MelonLogger.Msg($"[sync] peer {key} silent {DisconnectTimeout:0}s — treating as disconnected");
                RemoveAvatar(key);
            }
        }

        /// <summary>The peer's Steam display name (from the handshake), or a generic fallback.</summary>
        private static string PeerNameOr(int key, string fallback)
            => _peerNames.TryGetValue(key, out string n) && !string.IsNullOrEmpty(n) ? n : fallback;

        internal static string PeerName(int key, string fallback) => PeerNameOr(key, fallback);

        /// <summary>Note that we've seen a peer (via avatar spawn or name packet) and (re)evaluate whether
        /// to announce their join now.</summary>
        private static void MarkSeen(int key)
        {
            if (!_seenAt.ContainsKey(key)) _seenAt[key] = Time.time;
            TryAnnounceJoin(key);
        }

        /// <summary>Announce a peer's join exactly once, preferring their real name. Holds off (up to
        /// JoinNameGrace) until the name arrives; after the grace it falls back to a generic notice.
        /// Called from MarkSeen and pumped every frame from UpdateAvatars so the grace fallback fires.</summary>
        private static void TryAnnounceJoin(int key)
        {
            if (_knownPeers.Contains(key)) return;
            bool haveName = _peerNames.ContainsKey(key);
            float seen = _seenAt.TryGetValue(key, out float t) ? t : Time.time;
            if (haveName || Time.time - seen > JoinNameGrace)
            {
                _knownPeers.Add(key);
                CoopMessages.Push($"{PeerNameOr(key, "A teammate")} joined the game");
            }
        }

        /// <summary>Record a peer's display name (from PlayerName). Often the trigger that finally
        /// announces their (named) join, since the name usually lands just after the first transform.</summary>
        public static void SetPeerName(int key, string name)
        {
            if (!string.IsNullOrEmpty(name)) _peerNames[key] = name;
            MarkSeen(key);
        }

        /// <summary>Remove a peer's avatar + announce their departure. Shared by the heartbeat timeout and
        /// the explicit PlayerLeave packet.</summary>
        private static void RemoveAvatar(int key)
        {
            bool wasAnnounced = _knownPeers.Contains(key);
            if (!wasAnnounced && !_avatars.ContainsKey(key)) return; // already gone
            if (_avatars.TryGetValue(key, out Avatar a) && a.Go != null)
                UnityEngine.Object.Destroy(a.Go);
            _avatars.Remove(key);
            if (_avatars.Count == 0) ReviveSystem.PeerLeft();
            WeaponSync.Forget(key);
            FpAnimSync.Forget(key);
            InventorySync.Forget(key);
            _knownPeers.Remove(key);           // allow a fresh "joined" if they reconnect
            _seenAt.Remove(key);
            if (wasAnnounced)                  // only say "left" if we ever announced their "joined"
                CoopMessages.Push($"{PeerNameOr(key, "A teammate")} left the game");
            _peerNames.Remove(key);
        }

        /// <summary>Instant removal — from a PlayerLeave packet or a transport-level disconnect event.
        /// Idempotent (RemoveAvatar no-ops if the peer is already gone), so the leave packet, the
        /// transport disconnect, and the heartbeat timeout can all fire without double-announcing.</summary>
        public static void RemovePeer(int key)
        {
            if (!_knownPeers.Contains(key) && !_avatars.ContainsKey(key)) return; // already gone — stay quiet
            MelonLogger.Msg($"[sync] peer {key} disconnected — removing avatar");
            RemoveAvatar(key);
        }

        /// <summary>Our own display name for the handshake exchange (Steam name, else a fallback).</summary>
        /// <summary>First known remote display name (from the PlayerName handshake), or null.</summary>
        public static string FirstPeerName()
        {
            foreach (var kv in _peerNames) if (!string.IsNullOrEmpty(kv.Value)) return kv.Value;
            return null;
        }

        public static string LocalPlayerName()
        {
            try
            {
                string n = Il2CppSteamworks.SteamClient.Name;
                if (!string.IsNullOrEmpty(n)) return n;
            }
            catch { }
            return "Player";
        }

        /// <summary>Full reset when the local co-op session ends (so a later session re-announces joins).</summary>
        public static void ResetSession()
        {
            ClearAvatars();
            WeaponSync.Reset();
            FpAnimSync.Reset();
            InventorySync.Reset();
            _knownPeers.Clear();
            _peerNames.Clear();
            _seenAt.Clear();
        }

        // The soldier's native "Humanoid" controller drives its locomotion blend tree from a single
        // float, MoveSpeed (thresholds ~1.0 walk / ~3.0 run). That's the only parameter we feed.
        private static readonly int HashMoveSpeed = Animator.StringToHash("MoveSpeed");

        private static GameObject _cachedTemplate;

        /// <summary>Smoothly move avatars toward their latest targets and drive locomotion animations.</summary>
        public static void UpdateAvatars()
        {
            // Pump deferred join announcements (fires the grace fallback if a name never arrived).
            if (_seenAt.Count > _knownPeers.Count)
                foreach (int key in _seenAt.Keys) TryAnnounceJoin(key);

            SyncLaserMask();

            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            foreach (var a in _avatars.Values)
            {
              try
              {
                if (a.Go == null) continue;
                ReapplyPlayerIgnore(a);
                var tr = a.Go.transform;

                if ((WeaponSync.DemoActive || Debugging.DemoInput.NearRx) && DemoNear) DemoPlaceNear(a);
                if (a.Riding && a.RideCar == null)
                {
                    a.Riding = false;
                    a.RideCar = null;
                    a.TargetPos = tr.position;
                }

                float moveDist;
                Vector3 worldDelta;
                if (a.Riding)
                {
                    Vector3 prevLocal = a.DollLocal;
                    a.DollLocal = Vector3.Lerp(prevLocal, a.RideLocal, dt * 12f);
                    tr.position = ElevatorSync.FromCar(a.RideCar, a.DollLocal);
                    Vector3 localDelta = a.DollLocal - prevLocal;
                    moveDist = localDelta.magnitude;
                    worldDelta = a.RideCar.rotation * localDelta;
                }
                else
                {
                    Vector3 prevPos = tr.position;
                    tr.position = Vector3.Lerp(prevPos, a.TargetPos, dt * 12f);
                    worldDelta = tr.position - prevPos;
                    moveDist = worldDelta.magnitude;
                }
                bool onBike = a.Bike != null && a.Bike.Refresh();
                int id = BikeSync.PlayerIdOf(a.Key);
                if (a.Bike != null)
                {
                    a.Bike.Exact = null;
                    if (onBike && a.Track != null && BikePassenger.IsMyRider(id) && a.Track.Play(dt, out Vector3 ridePos, out Quaternion rideRot))
                    {
                        tr.position = ridePos;
                        a.Bike.Exact = rideRot;
                    }
                }
                bool seated = !onBike && !a.Riding && BikePassenger.SeatOf(id, out _);
                if (seated != a.Seated)
                {
                    a.Seated = seated;
                    a.SeatedFor = 0f;
                    a.SeatFrom = tr.position;
                }
                else if (seated) a.SeatedFor += dt;
                bool down = ReviveSystem.RemoteDowned;
                if (a.Driver != null && a.Driver.Downed != down) a.Driver.Downed = down;
                else if (a.Driver == null && a.Down != down && a.Animator != null)
                {
                    try { a.Animator.SetBool(HashIsCrouch, down); } catch {}
                }
                a.Down = down;
                // A downed player looks around; the body does not turn with the camera.
                if (!down || onBike) a.DownYaw = null;
                else if (!a.DownYaw.HasValue) a.DownYaw = tr.eulerAngles.y;
                tr.rotation = Quaternion.Slerp(tr.rotation, Quaternion.Euler(0f, onBike ? a.Bike.Yaw : a.DownYaw ?? a.TargetYaw, 0f), dt * 12f);

                // Smooth look pitch and aim the flashlight beam (the body stays upright).
                a.Pitch = Mathf.LerpAngle(a.Pitch, a.TargetPitch, dt * 12f);
                FlashlightSync.OrientBeam(a.Go, a.Pitch, a.DownYaw.HasValue ? Mathf.DeltaAngle(tr.eulerAngles.y, a.TargetYaw) : 0f);

                float curSpeed = moveDist / dt;
                a.SmoothSpeed = Mathf.Lerp(a.SmoothSpeed, curSpeed, dt * 8f);

                bool isCrouch = (a.Stance & StanceCrouch) != 0;
                bool isSprinting = (a.Stance & StanceSprint) != 0;
                bool isMovingExplicit = (a.Stance & StanceMoving) != 0;
                bool isMoving = isMovingExplicit || a.SmoothSpeed > 0.2f;

                if (a.Driver != null && (onBike || seated))
                {
                    a.Driver.Update(dt, Vector3.zero, tr.eulerAngles.y, false, false, false);
                }
                else if (a.Driver != null)
                {
                    Vector3 wv = worldDelta / dt;
                    if (DemoStancesRx) DemoStanceRx(tr.eulerAngles.y, ref wv, ref isMovingExplicit, ref isSprinting, ref isCrouch);
                    a.Driver.Update(dt, wv, tr.eulerAngles.y, isMovingExplicit, isSprinting, isCrouch);
                    if (DollStateLog && Time.time - _lastStateLog >= 0.5f)
                    {
                        _lastStateLog = Time.time;
                        MelonLogger.Msg($"[doll-state] stance={a.Stance} v={new Vector2(wv.x, wv.z).magnitude:F2} {a.Driver.Describe()}");
                    }
                }
                else if (a.Animator != null && a.Animator.runtimeAnimatorController != null)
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

                if (a.AttackAnimTimer > 0f && !a.IsPlayerModel)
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

        // Dev (IBMP_DEMO_WEAPON=1, receiver side): park the doll in front of our own camera so it can be inspected.
        // IBMP_DEMO_NEAR=0 disables, IBMP_DEMO_DIST=<m> (default 2.4).
        private static readonly bool DemoNear = Environment.GetEnvironmentVariable("IBMP_DEMO_NEAR") != "0";
        private static void DemoPlaceNear(Avatar a)
        {
            var cam = Camera.main; var p = Player.instance;
            if (cam == null || p == null) return;
            float dist = 2.4f;
            if (float.TryParse(Environment.GetEnvironmentVariable("IBMP_DEMO_DIST"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float dv)) dist = dv;
            Vector3 f = cam.transform.forward; f.y = 0f;
            if (f.sqrMagnitude < 1e-4f) return;
            f.Normalize();
            Vector3 feet = p.transform.position;
            var cc = p.GetComponent<CharacterController>();
            if (cc != null) feet.y += (cc.center.y - cc.height * 0.5f) * p.transform.lossyScale.y;
            Vector3 pos = cam.transform.position + f * dist; pos.y = feet.y;
            if (float.TryParse(Environment.GetEnvironmentVariable("IBMP_DEMO_RAISE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float rv)) pos.y += rv;
            float yawFace = cam.transform.eulerAngles.y + 180f;       // facing the camera
            a.Riding = false;
            a.RideCar = null;
            a.TargetPos = pos; a.Go.transform.position = pos;
            a.TargetYaw = yawFace + WeaponSync.DemoYaw() - 0f;
        }

        // Dev (receiver side, with IBMP_DEMO_NEAR_RX=1): IBMP_DEMO_WALK=stances plays the phases on the parked doll, which
        // stays in front of the camera instead of walking a circle.
        private static bool DemoStancesRx => DemoWalkMode == "stances" && Debugging.DemoInput.NearRx;
        private static void DemoStanceRx(float yaw, ref Vector3 vel, ref bool moving, ref bool sprint, ref bool crouch)
        {
            int phase = (int)(Time.time / DemoPhaseSeconds) % DemoPhases.Length;
            var ph = DemoPhases[phase];
            if (phase != _demoPhase)
            {
                _demoPhase = phase;
                MelonLogger.Msg($"[demo] phase {phase} '{ph.Name}'");
            }
            vel = Quaternion.Euler(0f, yaw - ph.YawOffset, 0f) * Vector3.forward * ph.Speed;
            moving = ph.Speed > 0f;
            sprint = (ph.Stance & StanceSprint) != 0;
            crouch = (ph.Stance & StanceCrouch) != 0;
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
            catch (Exception)
            {
                // AnimationClip.events can't be unstripped on this IL2CPP build, so this best-effort
                // pass is inert here. That's OK: remote-move crashes are actually prevented by the
                // per-avatar try/catch in UpdateAvatars. Mark done so we don't retry/spam every spawn.
                _eventsNeutralized = true;
                MelonLogger.Msg("[sync] animation-event neutralize unavailable on this build (harmless; UpdateAvatars guard covers it)");
            }
        }

        /// <summary>Reposition riders after the elevator car has moved this frame.</summary>
        public static void LateGlueRiders()
        {
            var bm = BicycleMovement.instance;
            if (bm != null)
            {
                _ridePos = bm.transform.position;
                _rideTime = Time.time;
            }
            foreach (var a in _avatars.Values)
            {
                if (a.Seated && a.Go != null && BikePassenger.SeatOf(BikeSync.PlayerIdOf(a.Key), out var seat))
                {
                    a.Go.transform.position = Vector3.Lerp(a.SeatFrom, BikePassenger.Root(seat), Mathf.SmoothStep(0f, 1f, a.SeatedFor / 0.3f));
                    continue;
                }
                if (!a.Riding || a.RideCar == null || a.Go == null) continue;
                a.Go.transform.position = ElevatorSync.FromCar(a.RideCar, a.DollLocal);
            }
        }

        /// <summary>LateUpdate: undo the player-body clips' scale-0 head/arm keys after the Animator ran.</summary>
        public static void LateUpdateAvatars()
        {
            foreach (var a in _avatars.Values)
            {
                if (a.Go == null) continue;
                bool onBike = false;
                try { onBike = a.Bike != null && a.Bike.Refresh(); }
                catch (Exception e) { MelonLogger.Warning("[bike] rider check: " + e.Message); }
                SeatFrame? seat = null;
                if (a.Seated && !onBike && BikePassenger.SeatOf(BikeSync.PlayerIdOf(a.Key), out var frame)) seat = frame;
                if (a.Driver != null)
                {
                    try
                    {
                        a.Driver.RestoreBoneScale();
                        if (onBike || seat.HasValue) a.Driver.ResetGround();
                        else
                        {
                            a.Driver.GroundFeet(Time.deltaTime);
                            a.Driver.RelaxArms(a.Weapon != null ? a.Weapon.ArmsBusy : 0f);
                        }
                    }
                    catch (Exception) { }
                }
                if (a.Driver != null && a.Weapon != null)
                {
                    try
                    {
                        bool downed = a.Driver.Downed || ReviveSystem.RemoteDowned;
                        a.Weapon.Seat = seat;
                        a.Weapon.LateTick(Time.deltaTime, a.Pitch, downed);
                        a.Weapon.SeatArms();
                        a.Weapon.HealTick(Time.deltaTime, !onBike && !downed);
                        FollowMuzzle(a);
                        if (!onBike) a.Weapon.BikeOff(Time.deltaTime);
                    }
                    catch (Exception e) { MelonLogger.Warning("[weapon] LateTick: " + e.Message); }
                }
                if (a.Driver != null)
                {
                    try { a.Driver.HangHead(Time.deltaTime, onBike || seat.HasValue); }
                    catch (Exception e) { MelonLogger.Warning("[doll] head hang: " + e.Message); }
                }
                if (onBike)
                {
                    try { a.Bike.LateTick(Time.deltaTime, a.Go.transform, a.Weapon, a.TargetYaw, a.Pitch); }
                    catch (Exception e) { MelonLogger.Warning("[bike] LateTick: " + e.Message); }
                }
                bool down = ReviveSystem.RemoteDowned;
                if (a.Driver != null && (down || a.Blood != null))
                {
                    try
                    {
                        if (a.Blood == null) a.Blood = new DollBlood(a.Go);
                        if (!a.Blood.Tick(Time.deltaTime, down)) a.Blood = null;
                    }
                    catch (Exception e)
                    {
                        if (!_bloodWarned) { _bloodWarned = true; MelonLogger.Warning("[doll] blood: " + e.Message); }
                    }
                }
            }
            DollBike.EndFrame();
        }

        private static float _seatGap;
        private static int _seatFrames, _seatStarts;

        /// <summary>Bench, end of LateUpdate: how far a seated doll is from the rack behind the bike's place in this very frame.</summary>
        internal static void SeatGauge()
        {
            foreach (var a in _avatars.Values)
            {
                if (a.Go == null || !a.Seated) continue;
                if (a.SeatedFor <= 0f) _seatStarts++;
                var bm = BicycleMovement.instance;
                if (a.SeatedFor < 0.4f || !BikeSync.Carrying || bm == null) continue;
                Vector3 rack = bm.transform.position + bm.bikeParent.rotation * new Vector3(0f, 0f, DollWeaponRig.RackBack), at = a.Go.transform.position;
                _seatGap = Mathf.Max(_seatGap, new Vector2(rack.x - at.x, rack.z - at.z).magnitude);
                _seatFrames++;
            }
        }

        internal static Dictionary<string, object> SeatBench()
        {
            float gap = _seatGap;
            int frames = _seatFrames, starts = _seatStarts;
            _seatGap = 0f;
            _seatFrames = _seatStarts = 0;
            foreach (var a in _avatars.Values)
            {
                if (a.Go == null || !a.Seated || a.Weapon == null) continue;
                var p = a.Go.transform.position;
                return new Dictionary<string, object>
                {
                    ["key"] = a.Key, ["gap"] = gap, ["frames"] = frames, ["starts"] = starts, ["pos"] = new[] { p.x, p.y, p.z }, ["back"] = a.Weapon.SeatBackwards,
                    ["handErr"] = a.Weapon.SeatHandError, ["hipErr"] = a.Weapon.SeatHipError, ["armsBusy"] = a.Weapon.ArmsBusy,
                };
            }
            return null;
        }

        /// <summary>Keep the muzzle-flash anchor on the held gun's barrel tip while a gun is shown.</summary>
        private static void FollowMuzzle(Avatar a)
        {
            if (a.Weapon == null || a.MuzzleTransform == null || !a.Weapon.GunVisible || a.Weapon.Muzzle == null) return;
            a.MuzzleTransform.SetPositionAndRotation(a.Weapon.Muzzle.position, a.Weapon.Muzzle.rotation);
        }

        /// <summary>Destroy all avatars — call on scene load so they respawn in the new scene.</summary>
        public static void ClearAvatars()
        {
            DollBike.Silence();
            foreach (var a in _avatars.Values)
                if (a.Go != null) UnityEngine.Object.Destroy(a.Go);
            _avatars.Clear();
            _avatarDamageables.Clear();
            _auditedNpcs.Clear(); _nextMaskAudit = 0f;
            InventorySync.ClearVisuals();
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

        /// <summary>Every teammate shown in this level.</summary>
        internal static IEnumerable<(int Key, Vector3 Position, float Yaw, bool Down)> Teammates()
        {
            foreach (var kv in _avatars)
                if (kv.Value.Go != null && kv.Value.Go.activeInHierarchy)
                    yield return (kv.Key, kv.Value.Go.transform.position, kv.Value.TargetYaw, kv.Value.Down);
        }

        internal static void CollectAvatars(List<Transform> into)
        {
            foreach (var a in _avatars.Values)
                if (a.Go != null) into.Add(a.Go.transform);
        }

        internal static bool AnyTeammateLow()
        {
            if (!SceneSync.SameScene) return false;
            foreach (var a in _avatars.Values)
                if (a.Go != null && (a.Stance & StanceLowHealth) != 0) return true;
            return false;
        }

        internal static bool AnyTeammateSprintingNear(Vector3 pos, float rangeSq)
        {
            if (ReviveSystem.RemoteDowned) return false;
            const byte sprinting = StanceSprint | StanceMoving;
            foreach (var a in _avatars.Values)
            {
                if (a.Go == null || !a.Go.activeInHierarchy || (a.Stance & sprinting) != sprinting) continue;
                if ((a.Go.transform.position - pos).sqrMagnitude <= rangeSq) return true;
            }
            return false;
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
        private static readonly int HashIsCrouch = Animator.StringToHash("IsCrouch");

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
            if (a.Weapon != null) { a.Weapon.OnShot(); FollowMuzzle(a); }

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
            string weaponSound = null;
            if (WeaponSync.TryGetRemote(peerId, out var wst)) weaponSound = WeaponSync.GunshotSoundFor(wst.Id, wst.Attach);
            string soundName = !string.IsNullOrEmpty(weaponSound) ? weaponSound
                : !string.IsNullOrEmpty(a.CachedGunshotSound)
                ? a.CachedGunshotSound
                : (AudioManager.instance != null ? FindGunshotSoundName(AudioManager.instance) : "7.62×25mm Pistol");

            if (AudioManager.instance != null && !string.IsNullOrEmpty(soundName))
            {
                try
                {
                    float pitch = UnityEngine.Random.Range(0.95f, 1.05f);
                    // The player's own gun sounds are 2D events: through AudioManager they have no fade and no direction.
                    bool silenced = soundName.EndsWith(" Silenced", StringComparison.Ordinal);
                    if (!PeerAudio.PlayAt(soundName, soundPos, silenced ? 3f : 10f, silenced ? 30f : 150f, pitch))
                        AudioManager.instance.PlayAtLocationVaried(soundPos, soundName, pitch, 1.0f, true, null);
                }
                catch (Exception e)
                {
                    MelonLogger.Warning($"[sync] AudioManager play failed: {e.Message}");
                    try { AudioManager.instance.Play(soundName); } catch {}
                }
            }

            // 5. Trigger firing animation on the avatar Animator
            // (The first-person `Player` controller has no IsAttack/IsAttacking params and its layer 1 is Walk:
            // skip entirely for the player-body model.)
            if (!a.IsPlayerModel && a.Animator != null && a.Animator.runtimeAnimatorController != null)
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
                a.MuzzleTransform = FindOrCreateMuzzleAnchor(a.Go, a.IsPlayerModel);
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

        private static Transform FindOrCreateMuzzleAnchor(GameObject dollRoot, bool playerModel)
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
                if (playerModel)
                {
                    // Player rig bone scales are unknown/odd: place in WORLD units ~0.3 m ahead of the hand and
                    // cancel the inherited scale so the flash/smoke clones keep their authored size.
                    anchorGo.transform.localRotation = Quaternion.identity;
                    anchorGo.transform.position = handBone.position + dollRoot.transform.forward * 0.3f;
                    var ls = handBone.lossyScale;
                    anchorGo.transform.localScale = new Vector3(
                        Mathf.Abs(ls.x) > 1e-5f ? 1f / ls.x : 1f,
                        Mathf.Abs(ls.y) > 1e-5f ? 1f / ls.y : 1f,
                        Mathf.Abs(ls.z) > 1e-5f ? 1f / ls.z : 1f);
                    MelonLogger.Msg($"[sync] Created IBMP_MuzzleAnchor (player model) on '{handBone.name}'");
                    return anchorGo.transform;
                }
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

        // The doll's visuals (and everything parented under the root) stay on the NPC layer so they render
        // and light like before. Only the Body/Head hit colliders move to HitLayer, because the enemies'
        // sight rays (NPC.obstacleMask: Default, TransparentFX, Ground, NPC, Door, SoundGoThrough) stop at a
        // solid collider on NPC and the stand-in then hides itself. "Critter" (31) is the one layer that is in
        // GunHandler.shootLayers AND meleeLayerMask (so the host's guns and melee still hit the stand-in
        // through the game's own code) and in no enemy's obstacleMask. Looked up by name once; no re-picking.
        // Measurements: docs/sync-gotchas.md "Enemy sight of the doll".
        private const string HitLayerName = "Critter";
        private static int _hitLayer = -2;
        internal static int HitLayer
        {
            get
            {
                if (_hitLayer == -2)
                {
                    _hitLayer = LayerMask.NameToLayer(HitLayerName);
                    if (_hitLayer < 0)
                    {
                        MelonLogger.Error($"[sync] layer '{HitLayerName}' not found in this game build; the doll's hit colliders stay on NPC, so enemies will not see it. Re-check the layer table (docs/sync-gotchas.md, Enemy sight of the stand-in body).");
                        _hitLayer = GetVisualLayer();
                    }
                }
                return _hitLayer;
            }
        }

        private static float _nextLaserFix;
        private static bool _laserLogged;

        /// <summary>Weapon laser sights ray-cast against GunHandler.laserHitLayers, which has NPC (6) but not the doll's hit
        /// layer, so the dot would pass through a teammate. Add the layer to the local mask (once the GunHandler exists).</summary>
        private static void SyncLaserMask()
        {
            if (Time.time < _nextLaserFix) return;
            _nextLaserFix = Time.time + 1f;
            try
            {
                var gh = GunHandler.instance;
                if (gh == null) return;
                int layer = HitLayer;
                if (layer == GetVisualLayer()) return;
                var m = gh.laserHitLayers;
                int bit = 1 << layer;
                if ((m.value & bit) != 0) return;
                m.value |= bit;
                gh.laserHitLayers = m;
                if (!_laserLogged) { _laserLogged = true; MelonLogger.Msg($"[sync] laser sight mask now 0x{m.value:X8} (includes the doll hit layer {layer})"); }
            }
            catch (Exception e) { MelonLogger.Warning("[sync] laser mask fix failed: " + e.Message); }
        }

        /// <summary>The local player's CharacterController, or null before the player exists.</summary>
        private static CharacterController LocalController()
        {
            var pm = PlayerMovement.instance;
            var cc = pm != null ? pm.playerController : null;
            if (cc == null && Player.instance != null) cc = Player.instance.GetComponent<CharacterController>();
            return cc;
        }

        /// <summary>Make the local CharacterController ignore the doll's hit colliders (layer 31 collides with it; the old
        /// NPC layer did not, and walking through a teammate must stay possible). Idempotent. Called from UpdateAvatars
        /// whenever the controller was missing at creation, was replaced, or was re-enabled, since Unity can drop an ignore
        /// when a collider is disabled or recreated.</summary>
        private static void ReapplyPlayerIgnore(Avatar a)
        {
            if (a == null) return;
            try
            {
                var cc = LocalController();
                if (cc == null) return; // retried every frame until it exists
                bool enabled = cc.enabled;
                if (a.IgnoredCc != null && a.IgnoredCc == cc && (a.IgnoredCcEnabled || !enabled)) { a.IgnoredCcEnabled = enabled; return; }
                if (a.BodyCol != null) Physics.IgnoreCollision(cc, a.BodyCol, true);
                if (a.HeadCol != null) Physics.IgnoreCollision(cc, a.HeadCol, true);
                a.IgnoredCc = cc; a.IgnoredCcEnabled = enabled;
            }
            catch (Exception e) { MelonLogger.Warning("[sync] IgnoreCollision(player, doll) failed: " + e.Message); }
        }

        private static int GetVisualLayer()
        {
            int npcLayer = LayerMask.NameToLayer("NPC");
            return npcLayer >= 0 ? npcLayer : 6; // Default NPC layer in Iron Blight
        }

        private static readonly HashSet<int> _auditedNpcs = new HashSet<int>();
        private static readonly List<NPC> _tankNpcs = new List<NPC>();
        private static float _nextMaskAudit;

        /// <summary>Error (once per enemy) if any enemy's sight mask contains the doll's hit layer, which would make the
        /// doll block its own line of sight again. Host only, called from EnemySync.HostTick; throttled to 5 s once
        /// the NPC manager exists. Never throws.</summary>
        internal static void AuditEnemyMasks()
        {
            try
            {
                if (!CoopNet.IsHost || Time.time < _nextMaskAudit) return;
                var mgr = NPCManager.instance;
                TankSync.ActiveNpcs(_tankNpcs);
                if (mgr == null && _tankNpcs.Count == 0) return;
                _nextMaskAudit = Time.time + 5f;
                int layer = HitLayer;
                if (layer == GetVisualLayer()) return; // fallback layer, already reported
                var spawners = mgr != null ? mgr.npcSpawnersWithInactive ?? mgr.npcSpawners : null;
                if (spawners != null)
                    for (int i = 0; i < spawners.Count; i++) { var s = spawners[i]; if (s != null) AuditNpc(s.npcInstance, layer); }
                var list = mgr != null ? mgr.npcs : null;
                if (list != null)
                    for (int i = 0; i < list.Count; i++) AuditNpc(list[i], layer);
                foreach (var npc in _tankNpcs) AuditNpc(npc, layer);
            }
            catch (Exception e) { MelonLogger.Warning("[sync] enemy mask audit failed: " + e.Message); }
        }

        private static void AuditNpc(NPC npc, int layer)
        {
            if (npc == null || !_auditedNpcs.Add(npc.GetInstanceID())) return;
            int mask = npc.obstacleMask;
            if (((mask >> layer) & 1) == 1)
                MelonLogger.Error($"[sync] enemy '{npc.name}' ({npc.npcVariant}) has obstacleMask 0x{mask:X8} containing the doll hit layer {layer} ('{LayerMask.LayerToName(layer)}'): it will not see remote players. Pick another layer.");
        }

        private static GameObject CreateDoll(int key, out Animator animator, out bool isPlayerModel)
        {
            animator = null;
            isPlayerModel = false;
            var root = new GameObject("IBMP_RemotePlayer_" + key);
            root.tag = "Player";
            int hitLayer = HitLayer;
            root.layer = GetVisualLayer();
            MelonLogger.Msg($"[sync] Avatar hit layer = {hitLayer} ('{LayerMask.LayerToName(hitLayer)}'), visuals on {root.layer} ('{LayerMask.LayerToName(root.layer)}')");

            // 1. Perception and combat hit colliders (Body and Head nodes for NPC targeting & friendly fire)
            var body = new GameObject("Body");
            body.transform.SetParent(root.transform, false);
            body.transform.localPosition = new Vector3(0f, 0.9f, 0f);
            body.tag = "Player";
            body.layer = hitLayer;

            var col = body.AddComponent<CapsuleCollider>();
            col.center = Vector3.zero;
            col.height = 1.8f;
            col.radius = 0.4f;
            col.isTrigger = false;

            var surf = body.AddComponent<Surface>();
            surf.surfaceType = Surface.Type.flesh;

            var dmg = body.AddComponent<DamageableObject>();
            dmg.baseHealth = 100f;
            dmg.health = 100f;
            dmg.damageMult = 1.0f;
            RegisterAvatarDamageable(dmg, key);

            var head = new GameObject("Head");
            head.transform.SetParent(root.transform, false);
            head.transform.localPosition = new Vector3(0f, 1.7f, 0f);
            head.tag = "Player";
            head.layer = hitLayer;

            var headCol = head.AddComponent<SphereCollider>();
            headCol.center = Vector3.zero;
            headCol.radius = 0.28f;
            headCol.isTrigger = false;

            var headSurf = head.AddComponent<Surface>();
            headSurf.surfaceType = Surface.Type.flesh;

            var headDmg = head.AddComponent<DamageableObject>();
            headDmg.baseHealth = 100f;
            headDmg.health = 100f;
            headDmg.isHead = true;
            headDmg.damageMult = 2.0f;
            RegisterAvatarDamageable(headDmg, key);

            // The hit colliders collide with the local CharacterController; ReapplyPlayerIgnore (UpdateAvatars) handles it.

            // 2. Opt-in visual model extraction: find rigged visual mesh in memory
            var visual = BuildVisualModel(root.transform, out animator, out isPlayerModel);
            if (visual != null)
            {
                MelonLogger.Msg($"[sync] successfully instantiated 3D character model for peer {key}");
                return root;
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

        /// <summary>Clone the rigged soldier model under <paramref name="parent"/>, strip its AI, select the
        /// soldier animator (destroying sibling variant rigs), keep its native controller/avatar, and
        /// activate + initialize the Animator. Returns the instantiated visual (null if no template / on
        /// failure) and its Animator. Shared by the remote-player doll and the local shadow-caster body.</summary>
        internal static GameObject BuildVisualModel(Transform parent, out Animator animator, out bool isPlayerModel)
        {
            isPlayerModel = false;
            animator = null;
            if (ModEntry.DollModel != "soldier")
            {
                var pv = PlayerBodyModel.TryBuild(parent, out animator, out string fail);
                if (pv != null)
                {
                    isPlayerModel = true;
                    LogModelOnce("player");
                    return pv;
                }
                animator = null;
                if (fail != _lastPlayerFail)
                {
                    _lastPlayerFail = fail;
                    MelonLogger.Warning($"[doll] player-body model unavailable ({fail}); falling back to soldier");
                }
            }
            var sv = BuildSoldierModel(parent, out animator);
            if (sv != null) LogModelOnce("soldier");
            return sv;
        }

        private static string _lastPlayerFail;
        private static string _loggedModel;
        private static void LogModelOnce(string m)
        {
            if (_loggedModel == m) return;
            _loggedModel = m;
            MelonLogger.Msg($"[doll] model chosen: {m} (IBMP_DOLL_MODEL={ModEntry.DollModel})");
        }

        private static GameObject BuildSoldierModel(Transform parent, out Animator animator)
        {
            animator = null;
            var visualTemplate = FindVisualModelTemplate();
            if (visualTemplate == null) return null;

            try
            {
                var visual = UnityEngine.Object.Instantiate(visualTemplate, parent);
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

                // Keep the soldier's native textures — no identity tint.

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

                MelonLogger.Msg($"[sync] Visual model built: ctrl={(animator.runtimeAnimatorController != null ? animator.runtimeAnimatorController.name : "<null>")} params={animator.parameterCount}");
                return visual;
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[sync] failed to instantiate visual model template '{visualTemplate.name}': {e.Message}");
                animator = null;
                return null;
            }
        }

        internal static GameObject FindVisualModelTemplate()
        {
            if (_cachedTemplate != null)
            {
                var cr = _cachedTemplate.transform != null ? _cachedTemplate.transform.root : null;
                if (cr == null || !cr.name.StartsWith("IBMP_", StringComparison.Ordinal)) return _cachedTemplate;
                _cachedTemplate = null; // cached one of our own clones — rescan
            }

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

                    // Never pick one of OUR OWN clones (self-shadow body, remote dolls — all rooted under
                    // an "IBMP_*" object). FindObjectsOfTypeAll sees them too, and their soldier child is
                    // named "Soldier_Pistol"; cloning the ShadowsOnly self-shadow body produced an
                    // invisible remote avatar whenever the cache had been dropped (e.g. after a scene load).
                    var rootT = go.transform != null ? go.transform.root : null;
                    if (rootT != null && rootT.name.StartsWith("IBMP_", StringComparison.Ordinal))
                        continue;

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
                                MelonLogger.Msg($"[sync] Selected Soldier character template: '{go.name}', layer={go.layer} ('{LayerMask.LayerToName(go.layer)}')");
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
                    typeName == "PlayableDirector" || typeName == "DamageableObject" || typeName == "Surface" ||
                    typeName == "Collider" || typeName == "CapsuleCollider" || typeName == "BoxCollider" ||
                    typeName == "SphereCollider" || typeName == "MeshCollider" || typeName == "Rigidbody")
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
