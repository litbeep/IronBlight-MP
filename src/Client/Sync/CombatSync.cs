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
        private static bool Prefix(GunHandler __instance, out int __state)
        {
            // Snapshot the shot counter so the postfix can tell whether a round actually
            // discharged. TryShoot runs on every left-click, but only fires (and increments
            // shotCount) when the gun is loaded, raised, not reloading, and no menu is up.
            __state = __instance != null ? __instance.shotCount : 0;

            // Suppress shooting when clicking inside the debug menu
            if (Debugging.DebugMenu.IsOpen) return false;
            return true;
        }

        private static void Postfix(GunHandler __instance, int __state)
        {
            if (__instance == null) return;

            // No real shot happened (empty gun, menu/inventory open, mid-reload, click while
            // stowed, …) — TryShoot returned without firing, so don't fake a shot to peers.
            if (__instance.shotCount == __state) return;

            MelonLogger.Msg($"[sync] local shot (shotCount={__instance.shotCount}, aiming={__instance.isAiming}, shootLayersMask={__instance.shootLayers.value})");

            // Broadcast the shot event (for muzzle flash & remote audio)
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
                            if (isFlesh)
                            {
                                MelonLogger.Msg($"[decal] broadcast NPC blood splatter: '{col.name}' at {hit.point}");
                                DecalSync.SpawnBloodSplatterDecals(hit.point, ray.direction, broadcast: true, spawnLocal: false);
                            }
                            else
                            {
                                MelonLogger.Msg($"[decal] synced shot surface decal: '{col.name}' (layer {col.gameObject.layer} '{LayerMask.LayerToName(col.gameObject.layer)}', surfType={surfType}, pos={hit.point})");
                                CoopNet.SendSurfaceDecal(surfType, hit.point, hit.normal, Vector3.one);
                            }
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
    [HarmonyPatch(typeof(DamageableObject), nameof(DamageableObject.TakeDamage), new System.Type[] {
        typeof(float), typeof(float), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool)
    })]
    internal static class DamageableObject_TakeDamage_FriendlyFire_Patch
    {
        private static float _lastHitTime;
        private static int _lastHitTargetPeer;

        public static void ApplyFriendlyFireHit(DamageableObject dmg, int targetPeerKey, float damage, Vector3 hitPos)
        {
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

        private static bool Prefix(DamageableObject __instance, float damage, float penetrationFactor, bool isFirst, bool isPositionalShake, bool isNonRandom, bool isMelee, bool isSilenced)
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
