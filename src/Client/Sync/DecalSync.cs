using System;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Synchronizes environmental decals (surface bullet holes, wall blood splatters, and explosions)
    /// bi-directionally between host and clients. Re-entrancy guards prevent network echo loops.
    /// </summary>
    internal static class DecalSync
    {
        private static bool _isApplyingRemote;
        public static bool IsApplyingRemote => _isApplyingRemote;

        /// <summary>Apply a received surface bullet hole decal from a peer.</summary>
        public static void ApplyRemoteSurfaceDecal(byte surfaceType, Vector3 pos, Vector3 normal, Vector3 holeSize)
        {
            if (SceneSync.Apart) return;

            _isApplyingRemote = true;
            try
            {
                GameObject template = null;
                var type = (Surface.Type)surfaceType;

                if (GunHandler.instance != null)
                {
                    if (type == Surface.Type.flesh)
                        template = GunHandler.instance.fleshDecal ?? GunHandler.instance.decal;
                    else if (type == Surface.Type.metal)
                        template = GunHandler.instance.metalDecal ?? GunHandler.instance.decal;
                    else
                        template = GunHandler.instance.decal;
                }

                var rot = Quaternion.LookRotation(normal != Vector3.zero ? -normal : Vector3.forward, Vector3.up)
                        * Quaternion.Euler(0, 0, UnityEngine.Random.Range(0, 360));

                Vector3 spawnPos = pos + (normal != Vector3.zero ? normal : Vector3.up) * (0.004f + UnityEngine.Random.Range(0.001f, 0.005f));

                if (template != null)
                {
                    var projGo = UnityEngine.Object.Instantiate(template, spawnPos, rot);
                    if (projGo != null)
                    {
                        projGo.transform.position = spawnPos;
                        projGo.transform.rotation = rot;
                        if (holeSize != Vector3.zero) projGo.transform.localScale = holeSize;
                        projGo.SetActive(true);
                    }
                }
                else if (PrefabHandler.instance != null)
                {
                    UnityEngine.Rendering.Universal.DecalProjector prefab = null;
                    if (type == Surface.Type.flesh)
                        prefab = PrefabHandler.instance.fleshHole;
                    else if (type == Surface.Type.metal)
                        prefab = PrefabHandler.instance.metalHole;
                    else
                        prefab = PrefabHandler.instance.concreteHole;

                    if (prefab != null)
                    {
                        var holeProj = UnityEngine.Object.Instantiate(prefab, spawnPos, rot);
                        if (holeProj != null)
                        {
                            holeProj.gameObject.SetActive(true);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[decal] ApplyRemoteSurfaceDecal failed: {e.Message}");
            }
            finally
            {
                _isApplyingRemote = false;
            }
            MelonLogger.Msg($"[decal] applied remote surface decal: type={(Surface.Type)surfaceType}, pos={pos}");
        }

        /// <summary>
        /// Proactively projects blood splatters on nearby walls and floor around an impact point.
        /// </summary>
        public static void SpawnBloodSplatterDecals(Vector3 hitPos, Vector3 bulletDir, bool broadcast)
        {
            if (SceneSync.Apart) return;

            // Directions to check for wall/floor blood projection:
            Vector3[] rayDirs = new Vector3[]
            {
                bulletDir.normalized,
                (bulletDir + Vector3.right * 0.35f).normalized,
                (bulletDir - Vector3.right * 0.35f).normalized,
                Vector3.down,
                (bulletDir + Vector3.down * 0.6f).normalized
            };

            int mask = ~((1 << 6) | (1 << 10) | (1 << 2)); // Ignore NPC (6), PlayerBody (10), IgnoreRaycast (2)

            for (int i = 0; i < rayDirs.Length; i++)
            {
                var dir = rayDirs[i];
                if (Physics.Raycast(hitPos, dir, out RaycastHit wallHit, 4.0f, mask))
                {
                    SpawnSingleBloodDecal(wallHit.point, wallHit.normal);
                    if (broadcast && CoopNet.IsRunning)
                    {
                        CoopNet.SendWallBloodDecal(wallHit.point, wallHit.normal);
                    }
                }
            }
        }

        public static void SpawnSingleBloodDecal(Vector3 pos, Vector3 normal)
        {
            try
            {
                GameObject template = null;
                // 1. Try PrefabHandler blood decals
                if (PrefabHandler.instance != null && PrefabHandler.instance.bloodDecalList != null && PrefabHandler.instance.bloodDecalList.Length > 0)
                {
                    int idx = UnityEngine.Random.Range(0, PrefabHandler.instance.bloodDecalList.Length);
                    template = PrefabHandler.instance.bloodDecalList[idx];
                }

                // 2. Try GunHandler blood decals
                if (template == null && GunHandler.instance != null)
                {
                    if (GunHandler.instance.wallBlooddDecals != null && GunHandler.instance.wallBlooddDecals.Count > 0)
                    {
                        int idx = UnityEngine.Random.Range(0, GunHandler.instance.wallBlooddDecals.Count);
                        template = GunHandler.instance.wallBlooddDecals[idx];
                    }
                    else if (GunHandler.instance.fleshDecal != null)
                    {
                        template = GunHandler.instance.fleshDecal;
                    }
                }

                if (template != null)
                {
                    var rot = Quaternion.LookRotation(normal != Vector3.zero ? -normal : Vector3.forward, Vector3.up)
                            * Quaternion.Euler(0, 0, UnityEngine.Random.Range(0, 360));
                    // Micro-offset along surface normal to eliminate Z-fighting against geometry and overlapping decals
                    Vector3 offsetPos = pos + (normal != Vector3.zero ? normal : Vector3.up) * (0.006f + UnityEngine.Random.Range(0.001f, 0.008f));
                    var decalObj = UnityEngine.Object.Instantiate(template, offsetPos, rot);
                    if (decalObj != null)
                    {
                        decalObj.transform.position = offsetPos;
                        decalObj.transform.rotation = rot;
                        decalObj.transform.localScale = Vector3.one * UnityEngine.Random.Range(0.85f, 1.35f);
                        decalObj.SetActive(true);
                        if (PrefabHandler.instance != null)
                        {
                            PrefabHandler.instance.SetBloodDecals(decalObj);
                        }
                    }
                }
                else if (GunHandler.instance != null)
                {
                    // Fallback to vanilla routine
                    GunHandler.instance.SpawnWallBloodDecal(pos, normal);
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[decal] SpawnSingleBloodDecal error: {ex.Message}");
            }
        }

        /// <summary>Apply a received wall blood decal from a peer.</summary>
        public static void ApplyRemoteWallBloodDecal(Vector3 position, Vector3 normal)
        {
            if (SceneSync.Apart) return;

            _isApplyingRemote = true;
            try
            {
                SpawnSingleBloodDecal(position, normal);
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[decal] ApplyRemoteWallBloodDecal failed: {e.Message}");
            }
            finally
            {
                _isApplyingRemote = false;
            }
            MelonLogger.Msg($"[decal] applied remote wall blood decal: pos={position}");
        }

        /// <summary>Apply a received explosion decal from a peer.</summary>
        public static void ApplyRemoteExplosionDecal(Vector3 pos, Quaternion rot)
        {
            if (SceneSync.Apart) return;

            _isApplyingRemote = true;
            try
            {
                if (PrefabHandler.instance != null)
                {
                    PrefabHandler.instance.GetRandomExplosionDecal(pos, rot);
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[decal] ApplyRemoteExplosionDecal failed: {e.Message}");
            }
            finally
            {
                _isApplyingRemote = false;
            }
            MelonLogger.Msg($"[decal] applied remote explosion decal: pos={pos}");
        }
    }

    /// <summary>Broadcast bullet hole decals when created locally.</summary>
    [HarmonyPatch(typeof(Surface), nameof(Surface.CreateBulletHole), new Type[] { typeof(Vector3), typeof(Vector3), typeof(Vector3) })]
    internal static class Surface_CreateBulletHole_3Param_Patch
    {
        private static void Postfix(Surface __instance, Vector3 pos, Vector3 normal, Vector3 holeSize)
        {
            if (DecalSync.IsApplyingRemote || !CoopNet.IsRunning || SceneSync.Apart || __instance == null) return;
            MelonLogger.Msg($"[decal] broadcast 3p surface decal: type={__instance.surfaceType}, pos={pos}");
            CoopNet.SendSurfaceDecal((byte)__instance.surfaceType, pos, normal, holeSize);
        }
    }

    /// <summary>Broadcast bullet hole decals with parent transform when created locally.</summary>
    [HarmonyPatch(typeof(Surface), nameof(Surface.CreateBulletHole), new Type[] { typeof(Vector3), typeof(Vector3), typeof(Vector3), typeof(Transform) })]
    internal static class Surface_CreateBulletHole_4Param_Patch
    {
        private static void Postfix(Surface __instance, Vector3 pos, Vector3 normal, Vector3 holeSize, Transform parent)
        {
            if (DecalSync.IsApplyingRemote || !CoopNet.IsRunning || SceneSync.Apart || __instance == null) return;
            MelonLogger.Msg($"[decal] broadcast 4p surface decal: type={__instance.surfaceType}, pos={pos}");
            CoopNet.SendSurfaceDecal((byte)__instance.surfaceType, pos, normal, holeSize);
        }
    }

    /// <summary>Broadcast wall blood splatters generated by gunshot/melee impacts on flesh.</summary>
    [HarmonyPatch(typeof(GunHandler), "SpawnWallBloodDecal")]
    internal static class GunHandler_SpawnWallBloodDecal_Patch
    {
        private static void Postfix(Vector3 position, Vector3 normal)
        {
            if (DecalSync.IsApplyingRemote || !CoopNet.IsRunning || SceneSync.Apart) return;
            MelonLogger.Msg($"[decal] broadcast wall blood decal from NPC hit: pos={position}");
            Vector3 bulletDir = Camera.main != null ? Camera.main.transform.forward : normal;
            DecalSync.SpawnBloodSplatterDecals(position, bulletDir, true);
        }
    }

    /// <summary>Broadcast explosion decals generated on explosive detonations.</summary>
    [HarmonyPatch(typeof(PrefabHandler), nameof(PrefabHandler.GetRandomExplosionDecal))]
    internal static class PrefabHandler_GetRandomExplosionDecal_Patch
    {
        private static void Postfix(Vector3 pos, Quaternion rot)
        {
            if (DecalSync.IsApplyingRemote || !CoopNet.IsRunning || SceneSync.Apart) return;
            MelonLogger.Msg($"[decal] broadcast explosion decal: pos={pos}");
            CoopNet.SendExplosionDecal(pos, rot);
        }
    }
}
