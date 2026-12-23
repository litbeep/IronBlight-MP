using System;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

// Flashlight sync (docs/coop-sync-design.md §4-ish, environment/lighting): a player's flashlight
// beam — shadows and all — is visible to the other player, including the game's random flicker.
//
// Like everything in this game the flashlight is a singleton (Flashlight.instance) bound to the
// LOCAL player's camera, so a remote peer has no flashlight of their own. We recreate one on the
// doll: a Spot light (the beam, with shadows) + a Point light (the near fill), cloned from the
// owner's own Flashlight so it matches range/angle/colour/shadows exactly.
//
// We SAMPLE the live light each frame rather than patching TurnOn/Off/Flicker: the game's flicker
// is a coroutine that varies enabled/intensity, and sampling the real Light catches on/off AND
// flicker with one code path. Edges (on<->off) go reliable; intensity changes stream unreliably;
// a slow reliable heartbeat heals any lost final edge.

namespace IronBlightMP.Sync
{
    internal static class FlashlightSync
    {
        private const string SpotName = "IBMP_Flashlight";
        private const string PointName = "IBMP_FlashPoint";
        private const float SendHz = 30f;
        private const float IntensityEps = 0.05f;
        private const float HeartbeatInterval = 1.0f;

        private static bool _lastOn;
        private static float _lastIntensity;
        private static float _lastSend;
        private static float _lastReliable;

        private static readonly bool Probe =
            Environment.GetEnvironmentVariable("IBMP_FLASHLIGHT_PROBE") == "1";
        private static bool _probed;

        // One-shot dump of the local Flashlight's hierarchy (meshes/materials/lights) so we can see
        // whether the game ships a visible beam mesh we could clone onto the doll. IBMP_FLASHLIGHT_PROBE=1.
        private static void RunProbe()
        {
            var fl = Flashlight.instance;
            if (fl == null) return;
            _probed = true;
            try
            {
                MelonLogger.Msg("[flashlight:probe] === Flashlight.instance hierarchy ===");
                foreach (var t in fl.gameObject.GetComponentsInChildren<Transform>(true))
                {
                    string path = t.name;
                    for (var p = t.parent; p != null && p != fl.transform.parent; p = p.parent) path = p.name + "/" + path;
                    var parts = new System.Collections.Generic.List<string>();
                    foreach (var c in t.GetComponents<Component>())
                    {
                        if (c == null) continue;
                        string tn = c.GetIl2CppType().Name;
                        var mf = c.TryCast<MeshFilter>();
                        if (mf != null && mf.sharedMesh != null) tn += $"(mesh='{mf.sharedMesh.name}')";
                        var r = c.TryCast<Renderer>();
                        if (r != null)
                        {
                            var sh = r.sharedMaterial != null && r.sharedMaterial.shader != null ? r.sharedMaterial.shader.name : "?";
                            var mn = r.sharedMaterial != null ? r.sharedMaterial.name : "?";
                            tn += $"(mat='{mn}', shader='{sh}', enabled={r.enabled})";
                        }
                        var li = c.TryCast<Light>();
                        if (li != null) tn += $"(light={li.type}, range={li.range}, spot={li.spotAngle}, shadows={li.shadows}, cookie={(li.cookie != null ? li.cookie.name : "none")})";
                        parts.Add(tn);
                    }
                    MelonLogger.Msg($"[flashlight:probe] {path}  active={t.gameObject.activeSelf}  [{string.Join(", ", parts)}]");
                }
                MelonLogger.Msg("[flashlight:probe] === end ===");
            }
            catch (Exception e) { MelonLogger.Warning($"[flashlight:probe] failed: {e.Message}"); }
        }

        /// <summary>Sample the local flashlight and broadcast its state (throttled). Call every frame.</summary>
        public static void Tick()
        {
            if (Probe && !_probed) RunProbe();
            if (!CoopNet.IsRunning || SceneSync.Apart) return;

            bool on = false;
            float intensity = 0f;
            var fl = Flashlight.instance;
            if (fl != null && fl.flashlight != null)
            {
                on = fl.flashlight.enabled && fl.flashlight.gameObject.activeInHierarchy;
                intensity = fl.flashlight.intensity;
            }

            float now = Time.time;
            bool edge = on != _lastOn;
            bool intensityChanged = on && Mathf.Abs(intensity - _lastIntensity) > IntensityEps;

            if (edge || intensityChanged)
            {
                if (now - _lastSend < 1f / SendHz && !edge) return; // rate-limit streaming, never an edge
                CoopNet.SendFlashlight(on, intensity, reliable: edge);
                _lastOn = on; _lastIntensity = intensity; _lastSend = now;
                if (edge) _lastReliable = now;
            }
            else if (now - _lastReliable >= HeartbeatInterval)
            {
                // Periodic reliable resync so a dropped final edge can't leave a doll's beam stuck.
                CoopNet.SendFlashlight(on, intensity, reliable: true);
                _lastOn = on; _lastIntensity = intensity; _lastSend = now; _lastReliable = now;
            }
        }

        /// <summary>Aim a doll's flashlight beam to match the owner's look pitch. Called every frame
        /// from PlayerSync.UpdateAvatars (the doll body itself stays upright). No-op if no beam yet.
        /// <paramref name="yawOffset"/>: look heading relative to the body, when the body does not follow it.</summary>
        public static void OrientBeam(GameObject dollRoot, float pitch, float yawOffset = 0f)
        {
            if (dollRoot == null) return;
            var spot = dollRoot.transform.Find(SpotName);
            if (spot != null)
            {
                // Euler.x = pitch relative to the doll's forward (root carries the body yaw).
                // Camera pitch comes in as 0..360; Unity's Euler handles the wrap (350 == -10).
                spot.localRotation = Quaternion.Euler(pitch, yawOffset, 0f);
            }
        }

        public static void ApplyRemote(int peerKey, bool on, float intensity)
        {
            if (SceneSync.Apart) return;
            var go = PlayerSync.FindAvatar(peerKey);
            if (go == null) return;

            try
            {
                var spot = EnsureDollLight(go, SpotName, LightType.Spot);
                if (spot != null) { spot.intensity = intensity; spot.enabled = on; }

                var point = EnsureDollLight(go, PointName, LightType.Point);
                if (point != null)
                {
                    // Fill light tracks the beam on/off but keeps its cloned intensity (it doesn't flicker
                    // as hard as the beam); scale it a little with the beam so a flicker dims the fill too.
                    point.enabled = on;
                }
            }
            catch (Exception e) { MelonLogger.Warning($"[flashlight] apply failed: {e.Message}"); }
        }

        // Find-or-create the doll's beam/fill light, cloning parameters from the local Flashlight the
        // first time (every client has its own Flashlight.instance to copy from).
        private static Light EnsureDollLight(GameObject dollRoot, string name, LightType role)
        {
            var existing = dollRoot.transform.Find(name);
            if (existing != null) return existing.GetComponent<Light>();

            var host = new GameObject(name);
            host.transform.SetParent(dollRoot.transform, false);
            // Emit from ~head height; OrientBeam then tilts the spot to the owner's synced look pitch.
            host.transform.localPosition = new Vector3(0f, 1.6f, 0.15f);
            host.transform.localRotation = Quaternion.identity;

            var light = host.AddComponent<Light>();

            // 'role' picks which game light to clone; the real component type comes from that template
            // (both the beam and the "point" fill are actually Spot lights — see the flashlight probe).
            var tmpl = Flashlight.instance != null
                ? (role == LightType.Spot ? Flashlight.instance.flashlight : Flashlight.instance.flashPointLight)
                : null;

            if (tmpl != null)
            {
                light.type = tmpl.type;
                light.color = tmpl.color;
                light.range = tmpl.range;
                light.intensity = tmpl.intensity;
                light.shadows = tmpl.shadows;
                light.shadowStrength = tmpl.shadowStrength;
                light.renderMode = tmpl.renderMode;
                light.cookie = tmpl.cookie;
                // Clone the owner's cull mask, but FORCE-INCLUDE the local shadow-body layer. The local
                // flashlight clears that bit (so your own beam never casts your body); a remote teammate's
                // beam, however, MUST cast it — that's the whole point: you see your own shadow when your
                // teammate shines their flashlight on you.
                light.cullingMask = tmpl.cullingMask | (1 << LocalShadowSync.ShadowLayer);
                if (light.type == LightType.Spot)
                {
                    light.spotAngle = tmpl.spotAngle;
                    try { light.innerSpotAngle = tmpl.innerSpotAngle; } catch { }
                }
            }
            else
            {
                // Sensible fallback if the local flashlight isn't resolved yet.
                light.type = LightType.Spot;
                if (role == LightType.Spot)
                {
                    light.range = 30f; light.spotAngle = 55f; light.intensity = 3f;
                    light.shadows = LightShadows.Soft; light.color = new Color(1f, 0.96f, 0.85f);
                }
                else
                {
                    light.range = 5f; light.spotAngle = 170f; light.intensity = 1f;
                    light.shadows = LightShadows.None; light.color = new Color(1f, 0.96f, 0.85f);
                }
            }

            light.enabled = false; // starts off; ApplyRemote sets the real state
            return light;
        }
    }
}
