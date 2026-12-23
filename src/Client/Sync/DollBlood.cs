using System;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Blood on a downed teammate's doll: decal projectors parented to its bones, using the game's wall blood. They
    /// only paint the doll because both they and its skinned mesh carry a rendering-layer bit of their own.
    /// </summary>
    internal sealed class DollBlood
    {
        private const float Depth = 0.35f;
        private const float FadeInSeconds = 0.6f, FadeOutSeconds = 5f;

        private struct Patch
        {
            public string Bone;
            public float Along;       // 0..1 from the bone towards its first child
            public Vector3 Offset;    // metres, doll-root axes (right, up, forward)
            public Vector3 Into;      // projection direction, doll-root axes
            public float Size, Roll;
            public int Variant;

            public Patch(string bone, float along, Vector3 offset, Vector3 into, float size, int variant, float roll)
            {
                Bone = "mixamorig:" + bone; Along = along; Offset = offset; Into = into; Size = size; Variant = variant; Roll = roll;
            }
        }

        private static readonly Vector3 Front = Vector3.back, Back = Vector3.forward, FromLeft = Vector3.right, FromRight = Vector3.left, Top = Vector3.down;

        private static readonly Patch[] Patches =
        {
            // the crown and the shoulders face the teammate while the head hangs
            new Patch("Head",         0f,   new Vector3( 0.03f,  0.21f,  0.00f), Top,       0.30f, 0,   35f),
            new Patch("Head",         0f,   new Vector3(-0.04f,  0.20f, -0.04f), Top,       0.24f, 4, -110f),
            new Patch("Head",         0f,   new Vector3( 0.02f,  0.08f,  0.11f), Front,     0.28f, 0,   20f),
            new Patch("Head",         0f,   new Vector3(-0.02f,  0.09f, -0.11f), Back,      0.28f, 1,  -60f),
            new Patch("Head",         0f,   new Vector3( 0.10f,  0.10f,  0.00f), FromRight, 0.26f, 3,  100f),
            new Patch("Head",         0f,   new Vector3(-0.10f,  0.10f,  0.01f), FromLeft,  0.26f, 2,  -30f),
            new Patch("Neck",         0f,   new Vector3(-0.04f,  0.00f,  0.08f), Front,     0.28f, 2,  130f),
            new Patch("Spine2",       0f,   new Vector3( 0.08f,  0.04f,  0.13f), Front,     0.46f, 3,   45f),
            new Patch("Spine2",       0f,   new Vector3(-0.09f, -0.09f,  0.13f), Front,     0.50f, 4, -100f),
            new Patch("Spine2",       0f,   new Vector3(-0.07f,  0.06f, -0.13f), Back,      0.50f, 0,  170f),
            new Patch("Spine1",       0f,   new Vector3( 0.08f, -0.03f, -0.13f), Back,      0.52f, 2,  -20f),
            new Patch("Spine",        0f,   new Vector3( 0.03f,  0.02f,  0.12f), Front,     0.46f, 1,   90f),
            new Patch("LeftArm",      0f,   new Vector3( 0.00f,  0.08f,  0.00f), Top,       0.34f, 1,  -80f),
            new Patch("RightArm",     0f,   new Vector3( 0.00f,  0.08f,  0.00f), Top,       0.34f, 0,   15f),
            new Patch("LeftArm",      0.5f, new Vector3(-0.07f,  0.00f,  0.00f), FromLeft,  0.34f, 3,  -45f),
            new Patch("RightArm",     0.5f, new Vector3( 0.07f,  0.00f,  0.00f), FromRight, 0.34f, 4,   75f),
            new Patch("LeftForeArm",  0.5f, new Vector3(-0.05f,  0.00f,  0.00f), FromLeft,  0.30f, 1,  150f),
            new Patch("RightForeArm", 0.5f, new Vector3( 0.05f,  0.00f,  0.00f), FromRight, 0.30f, 0,  -10f),
            new Patch("LeftHand",     0.5f, new Vector3(-0.04f,  0.00f,  0.00f), FromLeft,  0.20f, 4,   40f),
            new Patch("RightHand",    0.5f, new Vector3( 0.04f,  0.00f,  0.00f), FromRight, 0.20f, 2,  -70f),
            new Patch("LeftUpLeg",    0.5f, new Vector3(-0.09f,  0.00f,  0.00f), FromLeft,  0.44f, 2,   60f),
            new Patch("RightUpLeg",   0.6f, new Vector3( 0.09f,  0.00f,  0.00f), FromRight, 0.44f, 3, -135f),
            new Patch("LeftUpLeg",    0.7f, new Vector3( 0.00f,  0.00f,  0.09f), Front,     0.36f, 0,  -25f),
            new Patch("RightUpLeg",   0.4f, new Vector3( 0.00f,  0.00f,  0.09f), Front,     0.36f, 4,  110f),
            new Patch("LeftLeg",      0.4f, new Vector3( 0.00f,  0.00f,  0.07f), Front,     0.30f, 1,    5f),
            new Patch("RightLeg",     0.5f, new Vector3( 0.06f,  0.00f,  0.00f), FromRight, 0.32f, 1,  -95f),
        };

        private struct Variant { public Material Material; public Vector2 UvScale, UvBias; }

        private static readonly List<Variant> _variants = new List<Variant>();
        private static float _nextTemplateScan;
        private static int _bit = -1;
        private static bool _scanWarned;

        private readonly GameObject _doll;
        private readonly List<(DecalProjector Projector, float Opacity)> _projectors = new List<(DecalProjector, float)>();
        private readonly List<(SkinnedMeshRenderer Renderer, uint Mask)> _renderers = new List<(SkinnedMeshRenderer, uint)>();
        private bool _built;
        private float _fade, _shownFade = -1f;

        public int Count => _projectors.Count;
        public float Fade => _fade;

        public DollBlood(GameObject doll)
        {
            _doll = doll;
            Build();
        }

        /// <summary>Call every frame after the doll is posed. False once faded out and removed.</summary>
        public bool Tick(float dt, bool down)
        {
            if (_doll == null) return false;
            if (!_built) Build();
            if (!_built) return down;

            _fade = Mathf.MoveTowards(_fade, down ? 1f : 0f, dt / (down ? FadeInSeconds : FadeOutSeconds));
            if (!down && _fade <= 0f) { Remove(); return false; }
            if (_fade != _shownFade)
            {
                _shownFade = _fade;
                foreach (var (projector, opacity) in _projectors)
                    if (projector != null) projector.fadeFactor = _fade * opacity;
            }
            return true;
        }

        private void Remove()
        {
            foreach (var (projector, _) in _projectors)
                if (projector != null) UnityEngine.Object.Destroy(projector.gameObject);
            _projectors.Clear();
            foreach (var (renderer, mask) in _renderers)
                if (renderer != null) renderer.renderingLayerMask = mask;
            _renderers.Clear();
        }

        private void Build()
        {
            if (!FindTemplates()) return;
            _built = true;
            if (_bit < 0) _bit = PickBit();
            uint bit = 1u << _bit;

            var bones = new Dictionary<string, Transform>();
            foreach (var t in _doll.GetComponentsInChildren<Transform>(true))
                if (t != null && !bones.ContainsKey(t.name)) bones[t.name] = t;

            var root = _doll.transform;
            foreach (var patch in Patches)
            {
                if (!bones.TryGetValue(patch.Bone, out var bone)) continue;
                Vector3 at = bone.position;
                if (patch.Along > 0f && bone.childCount > 0) at = Vector3.Lerp(at, bone.GetChild(0).position, patch.Along);

                var variant = _variants[patch.Variant % _variants.Count];
                var go = new GameObject("IBMP_Blood");
                go.transform.SetParent(bone, false);
                go.transform.position = at + root.rotation * patch.Offset;
                go.transform.rotation = Quaternion.LookRotation(root.rotation * patch.Into, patch.Into == Top ? root.forward : root.up) * Quaternion.Euler(0f, 0f, patch.Roll);
                var s = bone.lossyScale;
                go.transform.localScale = new Vector3(Inverse(s.x), Inverse(s.y), Inverse(s.z));

                var d = go.AddComponent<DecalProjector>();
                d.material = variant.Material;
                d.uvScale = variant.UvScale;
                d.uvBias = variant.UvBias;
                d.size = new Vector3(patch.Size, patch.Size, Depth);
                d.pivot = Vector3.zero;
                d.startAngleFade = 180f;
                d.endAngleFade = 180f;
                d.drawDistance = 60f;
                d.fadeScale = 0.9f;
                d.fadeFactor = 0f;
                d.renderingLayerMask = (RenderingLayerMask)bit;
                _projectors.Add((d, 0.85f + 0.05f * (_projectors.Count % 4)));
            }

            foreach (var r in _doll.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                _renderers.Add((r, r.renderingLayerMask));
                r.renderingLayerMask |= bit;
            }
        }

        private static float Inverse(float v) => Mathf.Abs(v) > 1e-5f ? 1f / v : 1f;

        // The blood decals the game's guns leave on walls. Loaded with the weapons, so this may need a later retry.
        private static bool FindTemplates()
        {
            if (_variants.Count > 0 && _variants[0].Material != null) return true;
            if (Time.unscaledTime < _nextTemplateScan) return false;
            _nextTemplateScan = Time.unscaledTime + 2f;
            _variants.Clear();
            try
            {
                var copies = new Dictionary<int, Material>(); // the source material is shared with the walls
                var seen = new HashSet<(int, float, float, float, float)>();
                var all = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<GunHandler>());
                for (int i = 0; all != null && i < all.Length; i++)
                {
                    var g = all[i].TryCast<GunHandler>();
                    var wall = g != null ? g.wallBlooddDecals : null;
                    for (int k = 0; wall != null && k < wall.Count; k++)
                    {
                        var prefab = wall[k];
                        var src = prefab != null ? prefab.GetComponentInChildren<DecalProjector>(true) : null;
                        if (src == null || src.material == null) continue;
                        int id = src.material.GetInstanceID();
                        Vector2 scale = src.uvScale, bias = src.uvBias;
                        if (!seen.Add((id, scale.x, scale.y, bias.x, bias.y))) continue;
                        if (!copies.TryGetValue(id, out var copy))
                        {
                            copy = new Material(src.material) { hideFlags = HideFlags.HideAndDontSave };
                            copies[id] = copy;
                        }
                        _variants.Add(new Variant { Material = copy, UvScale = scale, UvBias = bias });
                    }
                }
            }
            catch (Exception e)
            {
                if (!_scanWarned) { _scanWarned = true; MelonLogger.Warning("[doll] blood decal scan failed: " + e.Message); }
            }
            return _variants.Count > 0;
        }

        // The rendering-layer bit (1..7) the fewest scene renderers have, preferring one no light is limited to.
        private static int PickBit()
        {
            var renderers = new int[8];
            var lights = new int[8];
            foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (r == null) continue;
                uint mask = r.renderingLayerMask;
                if (mask == 0xFFFFFFFF || r.transform.root.name.StartsWith("IBMP_", StringComparison.Ordinal)) continue;
                for (int b = 1; b < 8; b++) if ((mask & (1u << b)) != 0) renderers[b]++;
            }
            foreach (var l in Resources.FindObjectsOfTypeAll<Light>())
            {
                if (l == null) continue;
                uint mask = (uint)l.renderingLayerMask;
                for (int b = 1; b < 8; b++) if (mask == 1u << b) lights[b]++;
            }
            int pick = 1;
            for (int b = 2; b < 8; b++)
                if (renderers[b] < renderers[pick] || (renderers[b] == renderers[pick] && lights[b] == 0 && lights[pick] > 0))
                    pick = b;
            MelonLogger.Msg($"[doll] blood rendering-layer bit {pick} ({renderers[pick]} renderer(s), {lights[pick]} light(s) use it)");
            return pick;
        }
    }
}
