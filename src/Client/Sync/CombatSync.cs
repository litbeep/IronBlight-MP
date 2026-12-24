using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

// First real co-op sync: replicate the local player's shots to peers.
// (docs/coop-sync-design.md §3 — combat.)

namespace IronBlightMP.Sync
{
    /// <summary>
    /// When the local player fires, report it to the host so it can be shown on the remote
    /// player's avatar. Postfix (not Prefix) so we only send for shots the game actually
    /// took. Reading <see cref="GunHandler"/> fields here is safe: LiteNetLib is pumped on
    /// the main thread, and Harmony postfixes run on the calling (main) thread too.
    /// </summary>
    [HarmonyPatch(typeof(GunHandler), "TryShoot")]
    internal static class GunHandler_TryShoot_Sync
    {
        private static bool Prefix(GunHandler __instance)
        {
            // Suppress shooting when clicking inside the debug menu
            if (Debugging.DebugMenu.IsOpen) return false;
            Hooks.GibDetours.SwapDifficulty();
            return true;
        }

        // Detecting "a shot actually discharged" used to be a Postfix reading shotCount after
        // TryShoot. Postfix trampolines AV on Iron Blight 1.01, so instead we POLL shotCount from
        // ModEntry.OnUpdate: when it advances, a round fired. (Rapid fire in a single frame collapses
        // to one broadcast — acceptable.) Every gun has its own GunHandler with its own count, so a weapon
        // swap changes the number without a shot: the count is only compared within the same gun.
        private static int _lastShotCount = -1, _lastShotGun;

        public static void LocalShotTick()
        {
            var gun = GunHandler.instance;
            if (gun == null) { _lastShotCount = -1; return; }

            int sc = gun.shotCount, id = gun.GetInstanceID();
            if (_lastShotCount < 0 || id != _lastShotGun) { _lastShotCount = sc; _lastShotGun = id; return; } // first look at this gun — no shot yet
            if (sc == _lastShotCount) return;                        // no new shot this frame
            _lastShotCount = sc;

            OnLocalShot(gun);
            ImpactProbe.OnLocalShot(gun);
            ImpactSync.OnLocalShot(gun);
        }

        private static void OnLocalShot(GunHandler __instance)
        {
            if (__instance == null) return;

            MelonLogger.Msg($"[sync] local shot (shotCount={__instance.shotCount}, aiming={__instance.isAiming}, shootLayersMask={__instance.shootLayers.value})");

            // Broadcast the shot event (for muzzle flash & remote audio)
            WeaponSync.FlushBeforeShot();
            CoopNet.ReportLocalShot(__instance.shotCount, __instance.isAiming);

            // Replicate bullet impact decal on walls/surfaces and ensure avatar hits
            if (Camera.main != null && CoopNet.IsRunning && !SceneSync.Apart)
            {
                var ray = new Ray(Camera.main.transform.position, Camera.main.transform.forward);
                int shootMask = __instance.shootLayers.value != 0 ? __instance.shootLayers.value : ~0;
                // Ignore local player body layer (10)
                shootMask &= ~(1 << 10);

                if (Physics.Raycast(ray, out RaycastHit hit, 100f, shootMask))
                {
                    var col = hit.collider;
                    if (col != null)
                    {
                        var dmg = col.GetComponent<DamageableObject>() ?? col.GetComponentInParent<DamageableObject>();
                        if (dmg != null && PlayerSync.TryGetAvatarPeer(dmg, out int targetPeer))
                        {
                            MelonLogger.Msg($"[combat] Crosshair struck teammate avatar (peer {targetPeer}) on '{col.name}' at {hit.point}");
                            float baseDmg = __instance.currentGun != null ? __instance.currentGun.damage : 25f;
                            DamageableObject_TakeDamage_FriendlyFire_Patch.ApplyFriendlyFireHit(dmg, targetPeer, baseDmg, hit.point);
                        }
                        else
                        {
                            var surf = col.GetComponent<Surface>() ?? col.GetComponentInParent<Surface>();
                            byte surfType = surf != null ? (byte)surf.surfaceType : (byte)Surface.Type.concrete;
                            if (col.gameObject.layer == LayerMask.NameToLayer("Ground")) surfType = (byte)Surface.Type.dirt;

                            // A living target = an NPC (has a DamageableObject) or a flesh surface. The game
                            // draws local blood via its own path (which never calls the SpawnWallBloodDecal we
                            // patch), so replicate blood splatters to peers WITHOUT re-spawning locally.
                            bool isFlesh = (surf != null && surf.surfaceType == Surface.Type.flesh) || dmg != null;
                            if (isFlesh && col.GetComponentInParent<NPC>() != null) { }   // enemy blood: GibSync sends what the game placed
                            else if (isFlesh)
                            {
                                MelonLogger.Msg($"[decal] broadcast NPC blood splatter: '{col.name}' at {hit.point}");
                                DecalSync.SpawnBloodSplatterDecals(hit.point, ray.direction, broadcast: true, spawnLocal: false);
                            }
                            // Surface bullet impacts (concrete/metal/water, pellets, penetration) are now captured by ImpactSync.
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Intercepts damage applied to a remote player's avatar (friendly-fire).
    /// Emits blood/impact effects and forwards the damage over the network to the victim.
    /// </summary>
    // NOTE: DamageableObject.TakeDamage(float,float,bool×5) CANNOT be Harmony-patched on Iron Blight
    // 1.01 — the Il2CppInterop trampoline access-violates boxing its by-value float/bool args. It's
    // hooked with a RAW NATIVE DETOUR instead (Hooks/CombatDamageDetours.cs); this class now just holds
    // the plain co-op logic the detour shim calls (§6 of docs/handoff-native-detours.md).
    internal static class DamageableObject_TakeDamage_FriendlyFire_Patch
    {
        private static float _lastHitTime;
        private static int _lastHitTargetPeer;

        public static void ApplyFriendlyFireHit(DamageableObject dmg, int targetPeerKey, float damage, Vector3 hitPos)
        {
            if (BikeSync.SharesBike(BikeSync.PlayerIdOf(targetPeerKey))) return;   // rider and passenger sit in each other's way

            // Debounce hits in the same frame
            if (Time.time == _lastHitTime && targetPeerKey == _lastHitTargetPeer) return;
            _lastHitTime = Time.time;
            _lastHitTargetPeer = targetPeerKey;

            float mult = dmg != null && dmg.damageMult > 0f ? dmg.damageMult : 1.0f;
            float effectiveDamage = damage * mult;

            MelonLogger.Msg($"[combat] friendly fire applied on peer {targetPeerKey}: base={damage:F1}, mult={mult:F1}, effective={effectiveDamage:F1}, isHead={(dmg != null && dmg.isHead)}");

            // 1. Trigger blood spray particles & wall blood decals locally
            if (GunHandler.instance != null)
            {
                try
                {
                    if (GunHandler.instance.bloodSpray != null)
                    {
                        var ps = GunHandler.instance.bloodSpray.GetComponent<UnityEngine.ParticleSystem>();
                        if (ps != null)
                        {
                            ps.transform.position = hitPos;
                            ps.Play();
                        }
                        else
                        {
                            GunHandler.instance.bloodSpray.transform.position = hitPos;
                            GunHandler.instance.bloodSpray.SetActive(true);
                        }
                    }
                    Vector3 bulletDir = Camera.main != null ? Camera.main.transform.forward : Vector3.forward;
                    DecalSync.SpawnBloodSplatterDecals(hitPos, bulletDir, true);
                }
                catch (System.Exception ex)
                {
                    MelonLogger.Warning($"[combat] blood FX failed: {ex.Message}");
                }
            }

            // 2. Play flesh hit sound
            if (AudioManager.instance != null && dmg != null && !string.IsNullOrEmpty(dmg.damageSFXName))
            {
                try { AudioManager.instance.PlayAtLocationVaried(hitPos, dmg.damageSFXName, 1.0f, 1.0f, true, null); } catch {}
            }

            // 3. Send damage to target peer over network
            CoopNet.SendPlayerDamage(effectiveDamage, targetPeerKey);
        }

        // Called from the native detour shim. Returns whether the original TakeDamage should run.
        // Only the first (`damage`) arg matters to us; the rest are passed through to the original.
        public static bool HandleTakeDamage(DamageableObject __instance, float damage)
        {
            if (__instance == null || !CoopNet.IsRunning || SceneSync.Apart) return true;

            if (PlayerSync.TryGetAvatarPeer(__instance, out int targetPeerKey))
            {
                ApplyFriendlyFireHit(__instance, targetPeerKey, damage, __instance.transform.position);
                return false; // suppress vanilla NPC/DamageableObject destruction on the avatar doll
            }

            return true;
        }
    }
}
