using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Synchronizes spent/unspent bullet casing ejections and dropped magazines across multiplayer peers.
    /// Spawns authentic weapon-specific casings and magazines from remote player avatars with real-time physics.
    /// </summary>
    internal static class EjectionSync
    {
        public enum CasingType : byte
        {
            Pistol = 0,
            Shotgun = 1,
            SMG = 2,
            Rifle = 3,
            Revolver = 4,
            Melee = 5,
            AssaultRifle = 6,
            Jammed = 10
        }

        // Prefab cache
        private static GameObject _cachedPistolCasing;
        private static GameObject _cachedShotgunShell;
        private static GameObject _cachedRifleCasing;
        private static GameObject _cachedJammedBullet;
        private static GameObject _cachedMagNormal;
        private static GameObject _cachedMagExtended;
        private static GameObject _cachedPP91Mag;
        private static GameObject _cachedPP91ExtendedMag;
        private static bool _prefabsDiscovered;

        // Flips per casing so consecutive (incl. same-frame double-barrel) shells alternate sides.
        private static bool _ejectToggle;

        // Scene-permanent object pools with safety FIFO caps
        private const int MaxActiveCasings = 400;
        private const int MaxActiveMagazines = 100;
        private static readonly Queue<GameObject> _spawnedCasings = new Queue<GameObject>();
        private static readonly Queue<GameObject> _spawnedMagazines = new Queue<GameObject>();

        public static void ClearOnSceneLoad()
        {
            _spawnedCasings.Clear();
            _spawnedMagazines.Clear();
            _prefabsDiscovered = false;

            // Drop cached refs: any that pointed at a scene-owned object are now destroyed.
            // GunHandler-sourced prefab fields are re-cached on the next ejection.
            _cachedPistolCasing = null;
            _cachedShotgunShell = null;
            _cachedRifleCasing = null;
            _cachedJammedBullet = null;
            _cachedMagNormal = null;
            _cachedMagExtended = null;
            _cachedPP91Mag = null;
            _cachedPP91ExtendedMag = null;
        }

        internal static void TrackCasing(GameObject casing)
        {
            if (casing == null) return;
            _spawnedCasings.Enqueue(casing);
            while (_spawnedCasings.Count > MaxActiveCasings)
            {
                var old = _spawnedCasings.Dequeue();
                if (old != null) UnityEngine.Object.Destroy(old);
            }
        }

        internal static void TrackMagazine(GameObject mag)
        {
            if (mag == null) return;
            _spawnedMagazines.Enqueue(mag);
            while (_spawnedMagazines.Count > MaxActiveMagazines)
            {
                var old = _spawnedMagazines.Dequeue();
                if (old != null) UnityEngine.Object.Destroy(old);
            }
        }

        public static void CachePrefabsFromGunHandler(GunHandler gh)
        {
            if (gh == null) return;

            if (gh.pumpShotgunLastShell != null) _cachedShotgunShell = gh.pumpShotgunLastShell;
            if (gh.jammedBullet != null) _cachedJammedBullet = gh.jammedBullet;
            if (gh.magPrefab != null) _cachedMagNormal = gh.magPrefab;
            if (gh.magPrefabExtended != null) _cachedMagExtended = gh.magPrefabExtended;
            if (gh.pp91NormalMag != null) _cachedPP91Mag = gh.pp91NormalMag;
            if (gh.pp91ExtendedMag != null) _cachedPP91ExtendedMag = gh.pp91ExtendedMag;

            if (gh.bulletPrefab != null)
            {
                var gun = gh.currentGun;
                if (gun != null)
                {
                    if (gun.gunType == Ammo.Type.rifle || gun.gunType == Ammo.Type.assaultRifle)
                        _cachedRifleCasing = gh.bulletPrefab;
                    else if (gun.gunType == Ammo.Type.pistol || gun.gunType == Ammo.Type.smg)
                        _cachedPistolCasing = gh.bulletPrefab;
                }
                else if (_cachedPistolCasing == null)
                {
                    _cachedPistolCasing = gh.bulletPrefab;
                }
            }
        }

        public static void DiscoverAllPrefabs()
        {
            try
            {
                if (GunHandler.instance != null) CachePrefabsFromGunHandler(GunHandler.instance);

                if (_prefabsDiscovered && _cachedShotgunShell != null && _cachedPistolCasing != null) return;

                foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>())
                {
                    if (go == null) continue;
                    string n = go.name;

                    // Never bind to an ephemeral runtime instance — it gets destroyed by the
                    // engine and leaves us with a fake-null cached reference. Only base prefab
                    // assets (which never carry the "(Clone)" suffix) are stable to cache.
                    if (n.IndexOf("(Clone)", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    // Skip our own IBMP_* objects (cloned doll guns carry parts like "PP-91_Magazine_20").
                    try { var rt = go.transform.root; if (rt != null && rt.name.StartsWith("IBMP_", StringComparison.Ordinal)) continue; } catch { continue; }

                    if (_cachedShotgunShell == null && (n.Equals("Empty Shell - Shotgun", StringComparison.OrdinalIgnoreCase) || (n.Contains("Empty Shell", StringComparison.OrdinalIgnoreCase) && n.Contains("Shotgun", StringComparison.OrdinalIgnoreCase))))
                    {
                        _cachedShotgunShell = go;
                        MelonLogger.Msg($"[ejection] registered shotgun shell prefab: '{n}'");
                    }
                    else if (_cachedPistolCasing == null && (n.Equals("Empty Shell - Small Arms", StringComparison.OrdinalIgnoreCase) || (n.Contains("Empty Shell", StringComparison.OrdinalIgnoreCase) && n.Contains("Small Arms", StringComparison.OrdinalIgnoreCase))))
                    {
                        _cachedPistolCasing = go;
                        MelonLogger.Msg($"[ejection] registered pistol casing prefab: '{n}'");
                    }
                    else if (_cachedJammedBullet == null && n.Contains("Jammed", StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedJammedBullet = go;
                        MelonLogger.Msg($"[ejection] registered jammed bullet prefab: '{n}'");
                    }
                    else if (_cachedMagNormal == null && (n.Equals("TT33 Mag", StringComparison.OrdinalIgnoreCase) || n.Equals("MagPrefab", StringComparison.OrdinalIgnoreCase)))
                    {
                        _cachedMagNormal = go;
                        MelonLogger.Msg($"[ejection] registered magazine prefab: '{n}'");
                    }
                    else if (_cachedPP91Mag == null && n.Contains("PP-91_Magazine_20", StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedPP91Mag = go;
                        MelonLogger.Msg($"[ejection] registered PP91 magazine prefab: '{n}'");
                    }
                    else if (_cachedPP91ExtendedMag == null && n.Contains("PP-91 Extended Mag", StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedPP91ExtendedMag = go;
                        MelonLogger.Msg($"[ejection] registered PP91 extended magazine prefab: '{n}'");
                    }
                }
                _prefabsDiscovered = true;
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[ejection] DiscoverAllPrefabs error: {ex.Message}");
            }
        }

        public static GameObject ResolveCasingPrefab(byte casingType)
        {
            DiscoverAllPrefabs();

            if (casingType == (byte)CasingType.Shotgun)
            {
                if (_cachedShotgunShell != null) return _cachedShotgunShell;
                if (GunHandler.instance != null && GunHandler.instance.pumpShotgunLastShell != null) return GunHandler.instance.pumpShotgunLastShell;
            }
            else if (casingType == (byte)CasingType.Jammed)
            {
                if (_cachedJammedBullet != null) return _cachedJammedBullet;
                if (GunHandler.instance != null && GunHandler.instance.jammedBullet != null) return GunHandler.instance.jammedBullet;
            }
            else if (casingType == (byte)CasingType.Rifle || casingType == (byte)CasingType.AssaultRifle)
            {
                if (_cachedRifleCasing != null) return _cachedRifleCasing;
                if (_cachedPistolCasing != null) return _cachedPistolCasing;
            }

            // Pistol / SMG / Default
            if (_cachedPistolCasing != null) return _cachedPistolCasing;
            if (GunHandler.instance != null && GunHandler.instance.bulletPrefab != null) return GunHandler.instance.bulletPrefab;

            return _cachedShotgunShell;
        }

        public static GameObject ResolveMagazinePrefab(bool isExtended)
        {
            DiscoverAllPrefabs();

            if (isExtended)
            {
                if (_cachedMagExtended != null) return _cachedMagExtended;
                if (_cachedPP91ExtendedMag != null) return _cachedPP91ExtendedMag;
                if (GunHandler.instance != null && GunHandler.instance.magPrefabExtended != null) return GunHandler.instance.magPrefabExtended;
            }

            if (_cachedMagNormal != null) return _cachedMagNormal;
            if (_cachedPP91Mag != null) return _cachedPP91Mag;
            if (GunHandler.instance != null && GunHandler.instance.magPrefab != null) return GunHandler.instance.magPrefab;

            return _cachedMagNormal;
        }

        public static void ApplyRemoteCasing(int peerKey, byte weaponId, byte casingType, Vector3 pos, Quaternion rot, Vector3 localVel, Vector3 localAngVel)
        {
            if (SceneSync.Apart) return;

            try
            {
                GameObject template = null;
                if (weaponId != 0)
                {
                    var gh = WeaponSync.HandlerFor(weaponId);
                    if (gh != null)
                    {
                        if (casingType == (byte)CasingType.Jammed && gh.jammedBullet != null) template = gh.jammedBullet;
                        else if (casingType == (byte)CasingType.Shotgun && gh.pumpShotgunLastShell != null) template = gh.pumpShotgunLastShell;
                        else if (gh.bulletPrefab != null) template = gh.bulletPrefab;
                    }
                }
                if (template == null) template = ResolveCasingPrefab(casingType);

                if (template != null)
                {
                    Vector3 spawnPos = pos;
                    Quaternion spawnRot = rot;
                    Vector3 spawnVel = rot * localVel;
                    Vector3 spawnAngVel = rot * localAngVel;
                    float ejectDist = -1f;

                    // Attach to the shooter's own doll eject point; fall back to shoulder offset or raw world pose.
                    var avatar = PlayerSync.FindAvatar(peerKey) ?? PlayerSync.FindAnyAvatar();
                    if (DollWeaponRig.TryGetEjectPoint(peerKey, avatar, mag: false, out Transform ejectPt, out Vector3 dollVel))
                    {
                        spawnPos = ejectPt.position;
                        spawnRot = ejectPt.rotation;
                        spawnVel = spawnRot * localVel + dollVel;
                        spawnAngVel = spawnRot * localAngVel;
                        ejectDist = Vector3.Distance(spawnPos, ejectPt.position);
                    }
                    else if (avatar != null)
                    {
                        // Deterministic left/right separation so two same-frame double-barrel
                        // shells never spawn at identical coordinates and mesh-overlap into one.
                        _ejectToggle = !_ejectToggle;
                        float side = _ejectToggle ? 0.04f : -0.04f;
                        Vector3 offset = avatar.transform.right * side + avatar.transform.up * (side * 0.5f);
                        spawnPos = avatar.transform.position + avatar.transform.up * 1.15f + avatar.transform.right * 0.25f + avatar.transform.forward * 0.35f + offset;
                        spawnVel = rot * localVel;
                        spawnAngVel = rot * localAngVel;
                    }

                    var casing = UnityEngine.Object.Instantiate(template, spawnPos, spawnRot);
                    if (casing != null)
                    {
                        casing.transform.position = spawnPos;
                        casing.transform.rotation = spawnRot;
                        casing.SetActive(true);

                        var rb = casing.GetComponentInChildren<Rigidbody>() ?? casing.AddComponent<Rigidbody>();
                        rb.isKinematic = false;
                        rb.useGravity = true;
                        rb.mass = 0.05f;
                        rb.collisionDetectionMode = CollisionDetectionMode.Continuous;
                        rb.velocity = spawnVel;
                        rb.angularVelocity = spawnAngVel.magnitude > 0.1f ? spawnAngVel : UnityEngine.Random.insideUnitSphere * 20f;

                        if (casing.GetComponentInChildren<Collider>() == null)
                        {
                            var cap = rb.gameObject.AddComponent<CapsuleCollider>();
                            cap.radius = 0.015f;
                            cap.height = 0.05f;
                        }

                        TrackCasing(casing);
                    }
                    string distStr = ejectDist >= 0f ? $"{ejectDist:F3}m" : "fallback";
                    MelonLogger.Msg($"[ejection] spawned remote casing (wid={weaponId}, type={(CasingType)casingType}, prefab='{template.name}', ejectDist={distStr})");
                }
                else
                {
                    MelonLogger.Warning($"[ejection] could not resolve casing template for wid={weaponId} type={(CasingType)casingType}");
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[ejection] ApplyRemoteCasing error: {ex.Message}");
            }
        }

        public static void ApplyRemoteMagazine(int peerKey, byte weaponId, bool isExtended, Vector3 pos, Quaternion rot, Vector3 localVel)
        {
            if (SceneSync.Apart) return;

            try
            {
                GameObject template = null;
                if (weaponId != 0)
                {
                    var gh = WeaponSync.HandlerFor(weaponId);
                    if (gh != null)
                    {
                        if (isExtended)
                            template = gh.magPrefabExtended ?? gh.pp91ExtendedMag ?? gh.magPrefab;
                        else
                            template = gh.magPrefab ?? gh.pp91NormalMag;
                    }
                }
                if (template == null) template = ResolveMagazinePrefab(isExtended);

                if (template != null)
                {
                    Vector3 spawnPos = pos;
                    Quaternion spawnRot = rot;
                    Vector3 spawnVel = rot * localVel;

                    var avatar = PlayerSync.FindAvatar(peerKey) ?? PlayerSync.FindAnyAvatar();
                    if (DollWeaponRig.TryGetEjectPoint(peerKey, avatar, mag: true, out Transform magPt, out Vector3 dollVel))
                    {
                        spawnPos = magPt.position;
                        spawnRot = magPt.rotation;
                        spawnVel = spawnRot * localVel + dollVel;
                    }
                    else if (avatar != null)
                    {
                        spawnPos = avatar.transform.position + avatar.transform.up * 0.9f + avatar.transform.forward * 0.25f;
                        spawnVel = rot * localVel;
                    }

                    var mag = UnityEngine.Object.Instantiate(template, spawnPos, spawnRot);
                    if (mag != null)
                    {
                        mag.transform.position = spawnPos;
                        mag.transform.rotation = spawnRot;
                        mag.SetActive(true);

                        var rb = mag.GetComponentInChildren<Rigidbody>() ?? mag.AddComponent<Rigidbody>();
                        rb.isKinematic = false;
                        rb.useGravity = true;
                        rb.mass = 0.35f;
                        rb.collisionDetectionMode = CollisionDetectionMode.Continuous;
                        rb.velocity = spawnVel;
                        rb.angularVelocity = UnityEngine.Random.insideUnitSphere * 6f;

                        if (mag.GetComponentInChildren<Collider>() == null)
                        {
                            var box = rb.gameObject.AddComponent<BoxCollider>();
                            box.size = new Vector3(0.04f, 0.12f, 0.04f);
                        }

                        TrackMagazine(mag);
                    }
                    MelonLogger.Msg($"[ejection] spawned remote magazine (wid={weaponId}, extended={isExtended}, prefab='{template.name}')");
                }
                else
                {
                    MelonLogger.Warning("[ejection] could not resolve magazine template");
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[ejection] ApplyRemoteMagazine error: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Intercepts local bullet casing ejection when firing, cocking, or racking the gun.
    /// </summary>
    [HarmonyPatch(typeof(GunHandler), "DoEjectBullet")]
    internal static class GunHandler_DoEjectBullet_Patch
    {
        private static void Prefix(GunHandler __instance)
        {
            if (__instance == null || !CoopNet.IsRunning || SceneSync.Apart) return;

            try
            {
                EjectionSync.CachePrefabsFromGunHandler(__instance);

                Transform ejectT = __instance.ejectTransform;
                if (ejectT == null && __instance.muzzle != null) ejectT = __instance.muzzle;
                if (ejectT == null && Camera.main != null) ejectT = Camera.main.transform;

                Vector3 pos = ejectT != null ? ejectT.position : Vector3.zero;
                Quaternion rot = ejectT != null ? ejectT.rotation : Quaternion.identity;

                byte casingType = (byte)EjectionSync.CasingType.Pistol;
                if (__instance.currentGun != null)
                {
                    if (__instance.currentGun.isJammed)
                    {
                        casingType = (byte)EjectionSync.CasingType.Jammed;
                    }
                    else if (__instance.currentGun.gunType == Ammo.Type.shotgun || __instance.currentGun.isPumpAction)
                    {
                        casingType = (byte)EjectionSync.CasingType.Shotgun;
                    }
                    else
                    {
                        casingType = (byte)__instance.currentGun.gunType;
                    }
                }

                byte weaponId = WeaponSync.IdForName(__instance.gameObject.name);
                float speed = 2.5f;
                Vector3 localVel = new Vector3(speed, speed * 0.5f, 0f) + UnityEngine.Random.insideUnitSphere * 0.3f;
                Vector3 localAngVel = UnityEngine.Random.insideUnitSphere * 15f;

                CoopNet.SendCasingEjection(weaponId, casingType, pos, rot, localVel, localAngVel);
                MelonLogger.Msg($"[ejection] synced casing ejection: wid={weaponId}, type={(EjectionSync.CasingType)casingType}, gun={(__instance.currentGun != null ? __instance.currentGun.gunType.ToString() : "none")}");
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[ejection] DoEjectBullet hook error: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Intercepts local magazine drop during reload.
    /// </summary>
    [HarmonyPatch(typeof(GunHandler), "EjectMagazine")]
    internal static class GunHandler_EjectMagazine_Patch
    {
        private static void Prefix(GunHandler __instance)
        {
            if (__instance == null || !CoopNet.IsRunning || SceneSync.Apart) return;

            try
            {
                EjectionSync.CachePrefabsFromGunHandler(__instance);

                Transform magT = __instance.magEjectTransform;
                if (magT == null && __instance.ejectTransform != null) magT = __instance.ejectTransform;
                if (magT == null && Camera.main != null) magT = Camera.main.transform;

                byte weaponId = WeaponSync.IdForName(__instance.gameObject.name);
                Vector3 pos = magT != null ? magT.position : Vector3.zero;
                Quaternion rot = magT != null ? magT.rotation : Quaternion.identity;
                bool isExtended = __instance.hasExtendedMag;
                Vector3 worldVel = Vector3.down * 1.5f + (magT != null ? magT.forward * 0.3f : Vector3.forward * 0.3f) + UnityEngine.Random.insideUnitSphere * 0.2f;
                Vector3 localVel = magT != null ? Quaternion.Inverse(rot) * worldVel : worldVel;

                CoopNet.SendMagazineEjection(weaponId, isExtended, pos, rot, localVel);
                MelonLogger.Msg($"[ejection] synced magazine drop (wid={weaponId}, isExtended={isExtended})");
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[ejection] EjectMagazine hook error: {ex.Message}");
            }
        }
    }
}
