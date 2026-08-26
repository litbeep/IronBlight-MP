using System;
using System.Text;
using UnityEngine;
using Il2Cpp;
using MelonLoader;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Runtime probe to inspect live GunHandler, muzzle VFX (ParticleSystem, Light, GunSmoke),
    /// AudioSource/AudioManager sounds, and remote avatar weapon bone/muzzle transforms.
    /// Enabled when IBMP_MUZZLE_PROBE=1 (or IBMP_PROBE=1).
    /// </summary>
    internal static class MuzzleProbe
    {
        private static readonly bool AutoProbe =
            Environment.GetEnvironmentVariable("IBMP_MUZZLE_PROBE") == "1" ||
            Environment.GetEnvironmentVariable("IBMP_PROBE") == "1";

        private static bool _gunHandlerDumped;
        private static bool _audioDumped;
        private static bool _avatarHierarchyDumped;
        private static float _playerSeenAt = -1f;

        public static void Tick()
        {
            if (!AutoProbe) return;

            if (!_gunHandlerDumped && GunHandler.instance != null)
            {
                if (_playerSeenAt < 0f) _playerSeenAt = Time.time;
                if (Time.time - _playerSeenAt >= 2f)
                {
                    _gunHandlerDumped = true;
                    DumpGunHandler(GunHandler.instance);
                }
            }

            if (!_audioDumped && AudioManager.instance != null)
            {
                _audioDumped = true;
                DumpAudioManager(AudioManager.instance);
            }

            if (!_avatarHierarchyDumped)
            {
                var template = PlayerSync.FindVisualModelTemplate();
                if (template != null)
                {
                    _avatarHierarchyDumped = true;
                    DumpAvatarWeaponBones(template);
                }
            }
        }

        public static void DumpGunHandler(GunHandler gh)
        {
            if (gh == null) return;

            MelonLogger.Msg("===============================================================");
            MelonLogger.Msg("[probe:muzzle] ===== LIVE GUNHANDLER & MUZZLE VFX =====");
            MelonLogger.Msg("===============================================================");
            MelonLogger.Msg($"[probe:muzzle] GunHandler GameObject='{gh.gameObject.name}', active={gh.gameObject.activeSelf}");

            // Muzzle transform
            var muzzle = gh.muzzle;
            if (muzzle != null)
            {
                MelonLogger.Msg($"[probe:muzzle] gh.muzzle: Path='{GetPath(muzzle, gh.transform)}', Pos={muzzle.position}, LocalPos={muzzle.localPosition}");
            }
            else
            {
                MelonLogger.Msg("[probe:muzzle] gh.muzzle is <null>!");
            }

            // MuzzleFlash ParticleSystem
            var mf = gh.muzzleFlash;
            if (mf != null)
            {
                MelonLogger.Msg($"[probe:muzzle] gh.muzzleFlash: GameObject='{mf.gameObject.name}', Path='{GetPath(mf.transform, gh.transform)}', " +
                                $"active={mf.gameObject.activeSelf}, isPlaying={mf.isPlaying}, particleCount={mf.particleCount}");
                var main = mf.main;
                MelonLogger.Msg($"[probe:muzzle]   mf.main: duration={main.duration}, loop={main.loop}");
                var rend = mf.GetComponent<ParticleSystemRenderer>();
                if (rend != null)
                {
                    MelonLogger.Msg($"[probe:muzzle]   mf.renderer: material={(rend.sharedMaterial != null ? rend.sharedMaterial.name : "<null>")}, mode={rend.renderMode}");
                }
            }
            else
            {
                MelonLogger.Msg("[probe:muzzle] gh.muzzleFlash is <null>!");
            }

            // GunSmoke ParticleSystem
            var smoke = gh.gunSmoke;
            if (smoke != null)
            {
                MelonLogger.Msg($"[probe:muzzle] gh.gunSmoke: GameObject='{smoke.gameObject.name}', Path='{GetPath(smoke.transform, gh.transform)}', " +
                                $"active={smoke.gameObject.activeSelf}, isPlaying={smoke.isPlaying}");
            }
            else
            {
                MelonLogger.Msg("[probe:muzzle] gh.gunSmoke is <null>!");
            }

            // MuzzleFlashLight
            var light = gh.muzzleFlashLight;
            if (light != null)
            {
                MelonLogger.Msg($"[probe:muzzle] gh.muzzleFlashLight: GameObject='{light.gameObject.name}', Path='{GetPath(light.transform, gh.transform)}', " +
                                $"type={light.type}, color={light.color}, intensity={light.intensity}, range={light.range}, enabled={light.enabled}");
            }
            else
            {
                MelonLogger.Msg("[probe:muzzle] gh.muzzleFlashLight is <null>!");
            }

            // Current Gun info
            var gun = gh.currentGun;
            if (gun != null)
            {
                MelonLogger.Msg($"[probe:muzzle] gh.currentGun: type={gun.gunType}, damage={gun.damage}, rof={gun.rof}, " +
                                $"projectilesPerShot={gun.projectilesPerShot}, ammoCount={gun.ammoCount}");
            }

            // AudioSources under GunHandler / Player
            MelonLogger.Msg("[probe:muzzle] AudioSources on GunHandler and children:");
            var sources = gh.GetComponentsInChildren<AudioSource>(true);
            foreach (var src in sources)
            {
                if (src == null) continue;
                MelonLogger.Msg($"[probe:muzzle]   AudioSource at '{GetPath(src.transform, gh.transform)}': " +
                                $"clip={(src.clip != null ? src.clip.name : "<null>")}, volume={src.volume}, pitch={src.pitch}, " +
                                $"spatialBlend={src.spatialBlend}, isPlaying={src.isPlaying}");
            }

            // Walk full GunHandler hierarchy
            MelonLogger.Msg("[probe:muzzle] Full GunHandler transform hierarchy:");
            var sb = new StringBuilder();
            WalkHierarchy(gh.transform, 0, sb);
            MelonLogger.Msg(sb.ToString());
        }

        public static void DumpAudioManager(AudioManager am)
        {
            if (am == null) return;

            MelonLogger.Msg("===============================================================");
            MelonLogger.Msg("[probe:muzzle] ===== LIVE AUDIOMANAGER SOUND DEFINITIONS =====");
            MelonLogger.Msg("===============================================================");

            DumpSoundArray(am.playerSounds, "playerSounds");
            DumpSoundArray(am.equipmentSounds, "equipmentSounds");
            DumpSoundArray(am.npcSounds, "npcSounds");
            DumpSoundArray(am.combinedArray, "combinedArray");
        }

        private static void DumpSoundArray(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Sound> array, string label)
        {
            if (array == null)
            {
                MelonLogger.Msg($"[probe:muzzle] {label}: <null>");
                return;
            }

            MelonLogger.Msg($"[probe:muzzle] {label} ({array.Length} entries):");
            for (int i = 0; i < array.Length; i++)
            {
                var s = array[i];
                if (s == null) continue;
                string sName = s.name ?? "<unnamed>";
                bool isGunRelated = sName.IndexOf("shot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   sName.IndexOf("gun", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   sName.IndexOf("pistol", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   sName.IndexOf("rifle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   sName.IndexOf("fire", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   sName.IndexOf("shoot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   sName.IndexOf("bullet", StringComparison.OrdinalIgnoreCase) >= 0;

                string prefix = isGunRelated ? "  *** [GUN] " : "      ";
                MelonLogger.Msg($"[probe:muzzle] {prefix}[{i}] '{sName}'");
            }
        }

        public static void DumpAvatarWeaponBones(GameObject template)
        {
            if (template == null) return;

            MelonLogger.Msg("===============================================================");
            MelonLogger.Msg($"[probe:muzzle] ===== AVATAR TEMPLATE '{template.name}' WEAPON HIERARCHY =====");
            MelonLogger.Msg("===============================================================");

            var transforms = template.GetComponentsInChildren<Transform>(true);
            MelonLogger.Msg($"[probe:muzzle] Searching {transforms.Length} transforms on '{template.name}' for weapon / muzzle / barrel / hand bones:");
            foreach (var t in transforms)
            {
                if (t == null) continue;
                string n = t.name;
                if (n.IndexOf("muzzle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("barrel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("pistol", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("gun", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("weapon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("righthand", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("hand.r", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("fire", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    MelonLogger.Msg($"[probe:muzzle]   Found candidate node: '{n}' at Path='{GetPath(t, template.transform)}' " +
                                    $"localPos={t.localPosition} localRot={t.localEulerAngles}");
                }
            }
        }

        private static string GetPath(Transform t, Transform root)
        {
            var parts = new System.Collections.Generic.List<string>();
            while (t != null && t != root)
            {
                parts.Insert(0, t.name);
                t = t.parent;
            }
            return string.Join("/", parts.ToArray());
        }

        private static void WalkHierarchy(Transform t, int depth, StringBuilder sb)
        {
            if (t == null || depth > 8) return;
            var pad = new string(' ', depth * 2);
            var go = t.gameObject;

            var comps = new StringBuilder();
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) continue;
                comps.Append(c.GetIl2CppType().Name).Append(' ');
            }

            sb.Append(pad).Append(t.name)
              .Append("  [active=").Append(go.activeSelf)
              .Append(" pos=").Append(t.localPosition)
              .Append("]  {").Append(comps.ToString().TrimEnd()).Append('}')
              .AppendLine();

            for (int i = 0; i < t.childCount; i++)
                WalkHierarchy(t.GetChild(i), depth + 1, sb);
        }
    }
}
