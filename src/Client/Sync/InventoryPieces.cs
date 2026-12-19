using System;
using System.Collections.Generic;
using UnityEngine;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// SENDER side of one separately placed piece of the 3D inventory (bag, item panel, clipboard, belt, journal).
    /// The game draws these on top of the world, so the owner never notices that they swing in from behind, hang around
    /// out of view or sink into the floor. Peers see them in the world, so per piece we work out whether the owner can
    /// see it and how far it must come towards the owner's eye to rest on the floor.
    /// </summary>
    internal sealed class InventoryPiece
    {
        private const float RescanInterval = 0.5f;   // item models come and go inside a piece
        private const float MinScale = 0.02f;        // the game hides pieces by scaling them to 0
        private const float MinLift = 0.3f;

        private static Camera _cam;
        private static Matrix4x4 _viewProj;
        private static Vector3 _eye;
        private static float _floorY;

        private readonly Transform _t;
        private readonly List<Renderer> _rends = new List<Renderer>();
        private float _nextScan = -1f;

        public bool HasMesh;
        public bool Visible;
        /// <summary>1 = leave it alone; below 1 = move it towards the eye and shrink it by this factor (looks the same to the owner).</summary>
        public float Lift = 1f;

        public InventoryPiece(Transform t) { _t = t; }

        /// <summary>Read the camera that draws the inventory (narrower FOV than the main one). False = no camera: show everything.</summary>
        public static bool BeginTick(float floorY)
        {
            var main = Camera.main;
            if (main == null) return false;
            if (_cam == null || !_cam.isActiveAndEnabled)
            {
                _cam = main;
                foreach (var c in Camera.allCameras) if (c != null && c.name == "OverlayCam") _cam = c;
            }
            _viewProj = _cam.projectionMatrix * _cam.worldToCameraMatrix;
            _eye = _cam.transform.position;
            _floorY = floorY + 0.01f;
            return true;
        }

        public void Evaluate()
        {
            Visible = false;
            Lift = 1f;
            if (_t == null || !_t.gameObject.activeInHierarchy) return;

            float now = Time.unscaledTime;
            if (now >= _nextScan)
            {
                _nextScan = now + RescanInterval;
                _rends.Clear();
                foreach (var r in _t.GetComponentsInChildren<Renderer>(true))
                    if (r != null && !InventorySync.IsSkippedName(r.name)) _rends.Add(r);
                HasMesh = _rends.Count > 0;
            }
            if (!HasMesh || Mathf.Abs(_t.lossyScale.x) < MinScale * Mathf.Min(1f, Mathf.Abs(_fullScale))) return;

            float bottom = float.MaxValue;
            for (int i = 0; i < _rends.Count; i++)
            {
                var r = _rends[i];
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                bottom = Mathf.Min(bottom, r.bounds.min.y);
                if (!Visible) Visible = InView(r);
            }
            _fullScale = Mathf.Max(_fullScale, Mathf.Abs(_t.lossyScale.x));
            if (bottom < _floorY && _eye.y > _floorY)
                Lift = Mathf.Clamp((_eye.y - _floorY) / (_eye.y - bottom), MinLift, 1f);
        }

        private float _fullScale;   // largest scale seen: the belt is 0.08 when open, the bags 17 to 120

        /// <summary>True when any of 27 sample points of the renderer's own box falls inside the owner's view.</summary>
        private static bool InView(Renderer r)
        {
            var lb = r.localBounds;
            Vector3 c = lb.center, e = lb.extents;
            Matrix4x4 m = _viewProj * r.localToWorldMatrix;
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                    {
                        float px = c.x + e.x * x, py = c.y + e.y * y, pz = c.z + e.z * z;
                        float w = m.m30 * px + m.m31 * py + m.m32 * pz + m.m33;
                        if (w <= 0.01f) continue;
                        if (Mathf.Abs(m.m00 * px + m.m01 * py + m.m02 * pz + m.m03) <= w
                            && Mathf.Abs(m.m10 * px + m.m11 * py + m.m12 * pz + m.m13) <= w) return true;
                    }
            return false;
        }

        public Vector3 LiftedPosition(Vector3 world) => Lift < 1f ? _eye + (world - _eye) * Lift : world;
    }

    /// <summary>
    /// RECEIVER side: fades one cloned piece in and out. Materials are swapped for transparent copies only while a fade
    /// runs, so a fully shown piece keeps its normal materials.
    /// </summary>
    internal sealed class PieceFader
    {
        private const float FadeSeconds = 0.25f;

        private struct Swapped { public Renderer R; public Il2CppReferenceArray<Material> Orig; }
        private struct FadeMat { public Material M; public string[] Props; public Color[] Base; public float Cutoff; }
        private struct FadeLight { public Light L; public float Intensity; }

        private static readonly string[] ColorProps = { "_BaseColor", "_Color", "_FaceColor", "_OutlineColor", "_UnderlayColor" };

        public readonly Transform T;
        public bool NodeActive;   // last state received for this piece (pack pieces only)
        private bool _want;
        private float _alpha;
        private bool _swapped;
        private readonly List<Swapped> _rends = new List<Swapped>();
        private readonly List<FadeMat> _mats = new List<FadeMat>();
        private readonly List<FadeLight> _lights = new List<FadeLight>();

        public PieceFader(Transform t) { T = t; t.gameObject.SetActive(false); }

        public bool Gone => _alpha <= 0f && !_want;

        public void Show(bool on)
        {
            _want = on;
            if (on && T != null && !T.gameObject.activeSelf) T.gameObject.SetActive(true);
        }

        /// <summary>An item model was added or removed inside the piece: collect its renderers again if a fade is running.</summary>
        public void ContentChanged() { if (_swapped) Restore(); }

        public void Tick(float dt)
        {
            if (T == null) return;
            float target = _want ? 1f : 0f;
            if (_alpha == target && !_swapped) return;
            _alpha = Mathf.MoveTowards(_alpha, target, dt / FadeSeconds);
            if (_alpha >= 1f) { Restore(); return; }
            if (_alpha <= 0f)
            {
                Restore();
                if (!_want) T.gameObject.SetActive(false);
                return;
            }
            if (!_swapped) Swap();
            for (int i = 0; i < _mats.Count; i++)
            {
                var fm = _mats[i];
                if (fm.M == null) continue;
                for (int k = 0; k < fm.Props.Length; k++)
                {
                    var c = fm.Base[k]; c.a *= _alpha;
                    fm.M.SetColor(fm.Props[k], c);
                }
                if (fm.Cutoff >= 0f) fm.M.SetFloat("_Cutoff", fm.Cutoff * _alpha);
            }
            for (int i = 0; i < _lights.Count; i++)
                if (_lights[i].L != null) _lights[i].L.intensity = _lights[i].Intensity * _alpha;
        }

        public void Clear()
        {
            Restore();
            _want = false;
            _alpha = 0f;
            if (T != null) T.gameObject.SetActive(false);
        }

        private void Swap()
        {
            _swapped = true;
            var byId = new Dictionary<int, Material>();
            foreach (var r in T.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || InventorySync.IsSkippedName(r.name)) continue;
                var orig = r.sharedMaterials;
                if (orig == null || orig.Length == 0) continue;
                var mats = new Il2CppReferenceArray<Material>(orig.Length);
                for (int i = 0; i < orig.Length; i++)
                {
                    var src = orig[i];
                    if (src == null) continue;
                    int id = src.GetInstanceID();
                    if (!byId.TryGetValue(id, out var copy)) byId[id] = copy = MakeFadeCopy(src);
                    mats[i] = copy;
                }
                r.sharedMaterials = mats;
                _rends.Add(new Swapped { R = r, Orig = orig });
            }
            foreach (var l in T.GetComponentsInChildren<Light>(true))
                if (l != null) _lights.Add(new FadeLight { L = l, Intensity = l.intensity });
        }

        private Material MakeFadeCopy(Material src)
        {
            var m = new Material(src);
            float cutoff = -1f;
            if (src.HasProperty("_SrcBlend") && src.HasProperty("_DstBlend") && src.HasProperty("_Surface"))
            {
                // URP Lit/Unlit: blending is plain render state and the shader takes its output alpha from _Surface.
                m.SetFloat("_Surface", 1f);
                m.SetFloat("_SrcBlend", 5f); m.SetFloat("_DstBlend", 10f);          // SrcAlpha, OneMinusSrcAlpha
                if (m.HasProperty("_SrcBlendAlpha")) { m.SetFloat("_SrcBlendAlpha", 1f); m.SetFloat("_DstBlendAlpha", 10f); }
                m.SetFloat("_ZWrite", 1f);                                             // a piece must not show its own inside
                m.renderQueue = 2900;                                                  // before the text and icons drawn on it (3000)
                if (src.HasProperty("_Cutoff")) cutoff = src.GetFloat("_Cutoff");
            }
            else if (src.renderQueue <= 2500)
            {
                // Opaque shader without blending (Unlit/Texture pouches, dithered post-it).
                var sh = Shader.Find("Sprites/Default");
                if (sh != null)
                {
                    var tex = src.HasProperty("_MainTex") ? src.mainTexture : null;
                    m.shader = sh;
                    if (tex != null) m.mainTexture = tex;
                    m.renderQueue = 2950;
                }
            }
            var props = new List<string>(); var cols = new List<Color>();
            foreach (var p in ColorProps) if (m.HasProperty(p)) { props.Add(p); cols.Add(m.GetColor(p)); }
            _mats.Add(new FadeMat { M = m, Props = props.ToArray(), Base = cols.ToArray(), Cutoff = cutoff });
            return m;
        }

        private void Restore()
        {
            if (!_swapped) return;
            _swapped = false;
            for (int i = 0; i < _rends.Count; i++) if (_rends[i].R != null) _rends[i].R.sharedMaterials = _rends[i].Orig;
            for (int i = 0; i < _lights.Count; i++) if (_lights[i].L != null) _lights[i].L.intensity = _lights[i].Intensity;
            for (int i = 0; i < _mats.Count; i++) if (_mats[i].M != null) UnityEngine.Object.Destroy(_mats[i].M);
            _rends.Clear(); _lights.Clear(); _mats.Clear();
        }
    }
}
