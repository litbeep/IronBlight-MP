using System;
using System.Collections.Generic;
using Il2Cpp;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Visual 3D inventory clone for one remote peer. Cloned lazily from the local player's
    /// Backpack Parent (root A) and BeltUI (root B) while inactive, stripped of gameplay scripts,
    /// moved to layer 0, made double-sided for rear viewing, and driven from RemotePack snapshots/diffs.
    /// </summary>
    internal sealed class DollInventory
    {
        private sealed class NodeRef
        {
            public uint Hash;
            public Transform T;
            public Renderer R;
            public SpriteRenderer S;
            public TextMeshPro Txt;
            public bool IsSlot;
            public bool IsRotatingSlotA;
            public bool WasActive;
            public bool HasApplied;
            public PieceFader Piece;   // direct children of root A: shown and hidden with a fade

            public string LastText;
            public string LastSpriteName;
            public bool HasLastColor;
            public byte LastR, LastG, LastB, LastA;

            public bool Moving;
            public Vector3 TargetPos;
            public Quaternion TargetRot;
            public Vector3 TargetScale;
        }

        private sealed class SlotInfo
        {
            public uint Hash;
            public Transform SlotTransform;
            public Transform ModelParent;
            public bool UnderRootA;

            public string CurrentItem = "";
            public int CurrentKey = -1;
            public GameObject CurrentModel;
            public readonly List<uint> ModelHashes = new List<uint>();
        }

        /// <summary>Cached Transform references for the journal clone's Arms_Rig bones (built once with cloneC).</summary>
        internal sealed class JournalArms
        {
            public Transform Rig;
            public Transform UpperL, ForeL, HandL, MidL, ThumbL;
            public Transform UpperR, ForeR, HandR, MidR, ThumbR;
            // Fixed 5-slot order: 0=Thumb, 1=Index, 2=Middle, 3=Ring, 4=Pinky (null entry if missing)
            public Transform[][] FingL;
            public Transform[][] FingR;

            public bool HasLeft => UpperL != null && ForeL != null && HandL != null;
            public bool HasRight => UpperR != null && ForeR != null && HandR != null;
            public bool IsAlive => Rig != null && (HasLeft || HasRight);
        }

        private static readonly string[] JournalFingerNames = { "Thumb", "Index", "Middle", "Ring", "Pinkie" };
        private static readonly string[] JournalFingerAltNames = { null, null, null, null, "Pinky" };

        /// <summary>The doll's arms are shorter than the first-person ones: bring the journal closer (camera axes, metres) so the
        /// left elbow can bend behind the board instead of the forearm piercing it. IBMP_JOURNAL_OFF="x,y,z" overrides.</summary>
        private static readonly Vector3 JournalOffset = ReadJournalOffset(new Vector3(0f, -0.03f, -0.30f));
        /// <summary>The pack makes the player crouch and lean over it, which already brings the shoulder closer.</summary>
        private static readonly Vector3 JournalOffsetCrouched = ReadJournalOffset(new Vector3(0f, 0f, -0.09f));
        private static Vector3 ReadJournalOffset(Vector3 def)
        {
            if (DollWeaponRig.JournalHandsDisabled) return Vector3.zero;
            var p = (Environment.GetEnvironmentVariable("IBMP_JOURNAL_OFF") ?? "").Split(',');
            var inv = System.Globalization.CultureInfo.InvariantCulture; var fl = System.Globalization.NumberStyles.Float;
            if (p.Length == 3 && float.TryParse(p[0], fl, inv, out float x) && float.TryParse(p[1], fl, inv, out float y)
                && float.TryParse(p[2], fl, inv, out float z)) return new Vector3(x, y, z);
            return def;
        }

        private readonly int _key;
        private GameObject _holder;
        private Transform _rootA;
        private Transform _rootB;
        private Transform _rootC;        // journal clipboard; null when the scene had none at build time
        private JournalArms _journalArms;
        private readonly List<PieceFader> _pieces = new List<PieceFader>();
        private PieceFader _pieceB, _pieceC;
        private string _pageHostName;    // name of ReadableSwapper.readableParent (set only while registering root C)
        private bool _shown;
        private float _nextBuildRetry;

        private readonly Dictionary<uint, NodeRef> _nodes = new Dictionary<uint, NodeRef>();
        private readonly Dictionary<uint, SlotInfo> _slots = new Dictionary<uint, SlotInfo>();
        private readonly List<SlotInfo> _rotSlotsA = new List<SlotInfo>();
        private readonly List<NodeRef> _moving = new List<NodeRef>();
        private readonly Dictionary<int, Material> _matCopies = new Dictionary<int, Material>();

        private bool _haveRootAPose;
        private bool _haveRootBPose;
        private bool _haveRootCPose;
        private bool _haveSpin;
        private float _smoothSpin;

        // Static shared asset lookup caches (rescanned at most every 5 s on a miss)
        private static readonly Dictionary<string, Sprite> _spriteCache = new Dictionary<string, Sprite>();
        private static float _lastSpriteScan = -100f;
        private static readonly Dictionary<string, GameObject> _itemPrefabCache = new Dictionary<string, GameObject>();
        private static float _lastItemScan = -100f;
        private static readonly HashSet<string> _unknownLogged = new HashSet<string>();
        private static readonly Dictionary<string, int> _ordScratch = new Dictionary<string, int>();

        public DollInventory(int key)
        {
            _key = key;
        }

        public static void ClearStaticCaches()
        {
            _spriteCache.Clear();
            _lastSpriteScan = -100f;
            _itemPrefabCache.Clear();
            _lastItemScan = -100f;
            _unknownLogged.Clear();
        }

        // ---------------------------------------------------------------- build & strip

        private bool TryEnsureBuilt()
        {
            if (_holder != null) return true;

            // Clear stale state (e.g. if the holder was destroyed by a scene load)
            ClearInternalState();

            float now = Time.unscaledTime;
            if (now < _nextBuildRetry) return false;

            var ui = InventoryUI.instance;
            GameObject srcA = ui != null ? ui.inventoryBackpack : null;
            GameObject srcB = BeltUI.instance != null ? BeltUI.instance.gameObject : null;
            if (srcA == null || srcB == null)
            {
                _nextBuildRetry = now + 1f;
                return false;
            }

            GameObject holder = null;
            try
            {
                // Keep holder INACTIVE during cloning + stripping so no Awake/OnEnable runs on scripts.
                holder = new GameObject("IBMP_RemoteInv_" + _key);
                holder.SetActive(false);
                holder.transform.position = Vector3.zero;
                holder.transform.rotation = Quaternion.identity;
                holder.transform.localScale = Vector3.one;

                var cloneA = UnityEngine.Object.Instantiate(srcA, holder.transform, false)?.TryCast<GameObject>();
                var cloneB = UnityEngine.Object.Instantiate(srcB, holder.transform, false)?.TryCast<GameObject>();
                if (cloneA == null || cloneB == null)
                {
                    UnityEngine.Object.Destroy(holder);
                    _nextBuildRetry = now + 1f;
                    return false;
                }
                cloneA.name = "IBMP_Inv_A";
                cloneB.name = "IBMP_Inv_B";

                var rsw = ReadableSwapper.instance;
                GameObject cloneC = null;
                if (rsw != null && rsw.journalObject != null)
                {
                    cloneC = UnityEngine.Object.Instantiate(rsw.journalObject, holder.transform, false)?.TryCast<GameObject>();
                    if (cloneC != null) cloneC.name = "IBMP_Inv_C";
                }

                // 1. Remove any cloned item models inside slots before hashing/stripping.
                PurgeSlotItemModels(cloneA);
                PurgeSlotItemModels(cloneB);

                // 2. Hash-walk all nodes (active or not) without descending into slots; capture slot metadata.
                WalkRegisterChildren(cloneA.transform, InventorySync.RootSeedA, underRootA: true, underRootC: false, recordHashes: null, scanSlots: true);
                WalkRegisterChildren(cloneB.transform, InventorySync.RootSeedB, underRootA: false, underRootC: false, recordHashes: null, scanSlots: true);

                if (cloneC != null)
                {
                    _pageHostName = rsw.readableParent != null ? rsw.readableParent.name : null;
                    WalkRegisterChildren(cloneC.transform, InventorySync.RootSeedC, underRootA: false, underRootC: true, recordHashes: null, scanSlots: true);
                    _pageHostName = null;
                }

                // 3. Strip unwanted components, move to layer 0, tune lights/renderers/materials.
                int stripped = Strip(cloneA) + Strip(cloneB) + (cloneC != null ? Strip(cloneC) : 0);

                // 4. Cache surviving Renderer / SpriteRenderer / TextMeshPro refs after stripping.
                foreach (var nr in _nodes.Values)
                {
                    if (nr.T == null) continue;
                    nr.R = nr.T.GetComponent<Renderer>();
                    nr.S = nr.R != null ? nr.R.TryCast<SpriteRenderer>() : null;
                    nr.Txt = nr.T.GetComponent<TextMeshPro>();
                }

                _holder = holder;
                _rootA = cloneA.transform;
                _rootB = cloneB.transform;
                _rootC = cloneC != null ? cloneC.transform : null;
                _journalArms = _rootC != null ? CacheJournalArms(_rootC) : null;
                _shown = false;
                foreach (var nr in _nodes.Values)
                    if (nr.T != null && nr.T.parent == _rootA) _pieces.Add(nr.Piece = new PieceFader(nr.T));
                _pieces.Add(_pieceB = new PieceFader(_rootB));
                if (_rootC != null) _pieces.Add(_pieceC = new PieceFader(_rootC));

                MelonLogger.Msg($"[inv] built remote inventory for peer {_key}: nodes={_nodes.Count} slots={_slots.Count} stripped={stripped} journalArms={_journalArms != null}");
                return true;
            }
            catch (Exception e)
            {
                InventorySync.WarnRateLimited($"build for peer {_key} failed: {e.Message}");
                if (holder != null) UnityEngine.Object.Destroy(holder);
                ClearInternalState();
                _nextBuildRetry = now + 1f;
                return false;
            }
        }

        private static void PurgeSlotItemModels(GameObject root)
        {
            var slots = root.GetComponentsInChildren<InventorySlot>(true);
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                if (slot == null) continue;
                Transform mp = slot.modelParent != null ? slot.modelParent : slot.transform;
                for (int c = mp.childCount - 1; c >= 0; c--)
                {
                    var ch = mp.GetChild(c);
                    if (ch != null && ch.name != null && ch.name.EndsWith("(Clone)", StringComparison.Ordinal))
                        UnityEngine.Object.DestroyImmediate(ch.gameObject);
                }
            }
        }

        private void WalkRegisterChildren(Transform parent, uint parentHash, bool underRootA, bool underRootC, List<uint> recordHashes, bool scanSlots)
        {
            int count = parent.childCount;
            if (count == 0) return;

            var children = new Transform[count];
            var hashes = new uint[count];
            _ordScratch.Clear();
            for (int i = 0; i < count; i++)
            {
                var ch = parent.GetChild(i);
                string nm = ch.name ?? "";
                _ordScratch.TryGetValue(nm, out int ord);
                _ordScratch[nm] = ord + 1;
                children[i] = ch;
                hashes[i] = InventorySync.FnvChild(parentHash, nm, ord);
            }
            _ordScratch.Clear();

            for (int i = 0; i < count; i++)
                RegisterSubtree(children[i], hashes[i], underRootA, underRootC, recordHashes, scanSlots);
        }

        private void RegisterSubtree(Transform t, uint hash, bool underRootA, bool underRootC, List<uint> recordHashes, bool scanSlots)
        {
            if (t == null) return;

            bool skipped = InventorySync.IsSkippedName(t.name, underRootC);
            if (skipped && t.gameObject.activeSelf)
                t.gameObject.SetActive(false);

            InventorySlot slot = (scanSlots && !skipped) ? t.GetComponent<InventorySlot>() : null;
            bool isSlot = slot != null;
            if (_pageHostName != null && !skipped && t.name == _pageHostName)
            {
                // Journal board: its spawned page is slot content, the rest are ordinary static children.
                _pageHostName = null;
                for (int i = t.childCount - 1; i >= 0; i--)
                    if (InventorySync.IsSpawnedName(t.GetChild(i).name)) UnityEngine.Object.DestroyImmediate(t.GetChild(i).gameObject);
                _nodes[hash] = new NodeRef { Hash = hash, T = t, IsSlot = true, WasActive = t.gameObject.activeSelf };
                _slots[hash] = new SlotInfo { Hash = hash, SlotTransform = t, ModelParent = t };
                WalkRegisterChildren(t, hash, underRootA, underRootC, recordHashes, scanSlots);
                return;
            }
            bool isRotA = isSlot && slot.isRotate && underRootA;

            var nr = new NodeRef
            {
                Hash = hash,
                T = t,
                IsSlot = isSlot,
                IsRotatingSlotA = isRotA,
                WasActive = t.gameObject.activeSelf,
            };

            // For post-strip item models (scanSlots == false), cache components immediately.
            if (!scanSlots)
            {
                nr.R = t.GetComponent<Renderer>();
                nr.S = nr.R != null ? nr.R.TryCast<SpriteRenderer>() : null;
                nr.Txt = t.GetComponent<TextMeshPro>();
            }

            _nodes[hash] = nr;
            if (recordHashes != null) recordHashes.Add(hash);

            if (isSlot)
            {
                var si = new SlotInfo
                {
                    Hash = hash,
                    SlotTransform = t,
                    ModelParent = slot.modelParent != null ? slot.modelParent : t,
                    UnderRootA = underRootA,
                };
                _slots[hash] = si;
                if (isRotA) _rotSlotsA.Add(si);
                // Do not descend into children of an InventorySlot.
                return;
            }

            WalkRegisterChildren(t, hash, underRootA, underRootC, recordHashes, scanSlots);
        }

        private static bool IsKeptLightObject(string name) =>
            name == "Point Light"
            || name == "Inventory Light"
            || name == "Selected Slot Light"
            || name == "Pouch Light"
            || name == "Map Light";

        private static bool IsKeptComponent(Component c, string typeName)
        {
            if (typeName == "Transform" || typeName == "RectTransform"
                || typeName == "MeshFilter" || typeName == "MeshRenderer"
                || typeName == "SkinnedMeshRenderer" || typeName == "SpriteRenderer"
                || typeName == "TextMeshPro")
                return true;
            if ((typeName == "Light" || typeName == "UniversalAdditionalLightData")
                && IsKeptLightObject(c.gameObject.name))
                return true;
            return false;
        }

        private static int RemovalPassOf(string typeName)
        {
            // UniversalAdditionalLightData before Light; scripts before colliders/renderers.
            if (typeName == "UniversalAdditionalLightData" || typeName == "UniversalAdditionalCameraData") return 0;
            if (typeName == "Light" || typeName == "Camera" || typeName == "CanvasRenderer"
                || typeName == "ParticleSystemRenderer" || typeName == "AudioListener"
                || typeName.EndsWith("Collider", StringComparison.Ordinal)
                || typeName.EndsWith("Collider2D", StringComparison.Ordinal))
                return 1;
            if (typeName == "Rigidbody" || typeName == "Rigidbody2D"
                || typeName == "ParticleSystem" || typeName == "Canvas"
                || typeName == "AudioSource"
                || typeName.EndsWith("Renderer", StringComparison.Ordinal))
                return 2;
            return 0;
        }

        private int Strip(GameObject go)
        {
            var comps = go.GetComponentsInChildren<Component>(true);
            int stripped = 0;

            for (int pass = 0; pass < 4; pass++)
            {
                for (int i = 0; i < comps.Length; i++)
                {
                    var comp = comps[i];
                    if (comp == null) continue;
                    string tn = comp.GetIl2CppType().Name;
                    if (IsKeptComponent(comp, tn)) continue;
                    if (pass < 3 && RemovalPassOf(tn) > pass) continue;
                    try { UnityEngine.Object.DestroyImmediate(comp); }
                    catch (Exception) { }
                    if (comp == null) stripped++;
                }
            }

            // Move every object onto Default layer (0) so the world camera renders it in 3D space.
            var trs = go.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < trs.Length; i++)
            {
                if (trs[i] != null) trs[i].gameObject.layer = 0;
            }

            // Kept lights: disable shadows and ensure layer 0 is lit.
            var lights = go.GetComponentsInChildren<Light>(true);
            for (int i = 0; i < lights.Length; i++)
            {
                var l = lights[i];
                if (l == null) continue;
                l.shadows = LightShadows.None;
                l.cullingMask |= 1;
            }

            // Renderers: no shadows on sprites/TMP; double-sided (_Cull = 0) copies for meshes.
            var rends = go.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < rends.Length; i++)
            {
                var r = rends[i];
                if (r == null) continue;
                if (InventorySync.IsSkippedName(r.name))
                {
                    r.enabled = false;
                    continue;
                }
                bool isSprite = r.TryCast<SpriteRenderer>() != null;
                var tmp = r.GetComponent<TextMeshPro>();
                bool isTmp = tmp != null;
                if (isTmp) UseDepthTestedText(tmp);
                if (isSprite || isTmp)
                {
                    r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    if (isTmp) MakeTextOneSided(tmp);
                    continue;
                }
                if (r.TryCast<MeshRenderer>() != null || r.TryCast<SkinnedMeshRenderer>() != null)
                {
                    FillMissingMaterials(r);
                    MakeDoubleSided(r);
                }
            }

            return stripped;
        }

        /// <summary>The RMB-93 pump's skinned renderer has empty material slots (magenta): borrow from the same object or a sibling.</summary>
        private static void FillMissingMaterials(Renderer r)
        {
            var mats = r.sharedMaterials;
            bool missing = mats == null || mats.Length == 0;
            for (int i = 0; !missing && i < mats.Length; i++) missing = mats[i] == null;
            if (!missing || r.transform.parent == null) return;

            Material donor = null;
            foreach (var o in r.GetComponents<Renderer>())
                if (donor == null && o != null) donor = o.sharedMaterial;
            var par = r.transform.parent;
            for (int i = 0; donor == null && i < par.childCount; i++)
            {
                var o = par.GetChild(i).GetComponent<Renderer>();
                if (o != null && (o.TryCast<MeshRenderer>() != null || o.TryCast<SkinnedMeshRenderer>() != null)) donor = o.sharedMaterial;
            }
            if (donor == null) return;
            var fixedMats = new Il2CppReferenceArray<Material>(Math.Max(1, mats != null ? mats.Length : 0));
            for (int i = 0; i < fixedMats.Length; i++) fixedMats[i] = mats != null && i < mats.Length && mats[i] != null ? mats[i] : donor;
            r.sharedMaterials = fixedMats;
        }

        /// <summary>TMP draws both faces: from behind, the journal's post-it label would float in the air (its paper is one-sided).</summary>
        private void MakeTextOneSided(TextMeshPro tmp)
        {
            var src = tmp.fontSharedMaterial;
            if (src == null || !src.HasProperty("_CullMode") || src.GetFloat("_CullMode") == 2f) return;
            int id = src.GetInstanceID();
            if (!_matCopies.TryGetValue(id, out var copy) || copy == null)
            {
                copy = new Material(src);
                copy.SetFloat("_CullMode", 2f);
                _matCopies[id] = copy;
            }
            tmp.fontSharedMaterial = copy;
        }

        /// <summary>Button captions use TMP "... Overlay" shaders, which ignore depth: on a doll they would show through bodies and walls.</summary>
        private void UseDepthTestedText(TextMeshPro tmp)
        {
            var src = tmp.fontSharedMaterial;
            if (src == null || src.shader == null || !src.shader.name.EndsWith(" Overlay", StringComparison.Ordinal)) return;
            int id = src.GetInstanceID();
            if (!_matCopies.TryGetValue(id, out var copy) || copy == null)
            {
                string plain = src.shader.name.Substring(0, src.shader.name.Length - " Overlay".Length);
                var sh = Shader.Find(plain) ?? Shader.Find("TextMeshPro/Distance Field");
                if (sh == null) { MelonLogger.Warning($"[inv] no depth-tested shader for '{src.shader.name}'"); return; }
                copy = new Material(src) { shader = sh, renderQueue = 3000 };
                _matCopies[id] = copy;
            }
            tmp.fontSharedMaterial = copy;
        }

        private void MakeDoubleSided(Renderer r)
        {
            var mats = r.sharedMaterials;
            if (mats == null || mats.Length == 0) return;

            bool anyChanged = false;
            for (int i = 0; i < mats.Length; i++)
            {
                var m = mats[i];
                if (m != null && m.HasProperty("_Cull") && m.GetFloat("_Cull") != 0f)
                {
                    anyChanged = true;
                    break;
                }
            }
            if (!anyChanged) return;

            var newMats = new Il2CppReferenceArray<Material>(mats.Length);
            for (int i = 0; i < mats.Length; i++)
            {
                var src = mats[i];
                if (src != null && src.HasProperty("_Cull") && src.GetFloat("_Cull") != 0f)
                {
                    int id = src.GetInstanceID();
                    if (!_matCopies.TryGetValue(id, out var copy) || copy == null)
                    {
                        copy = new Material(src);
                        copy.SetFloat("_Cull", 0f);
                        _matCopies[id] = copy;
                    }
                    newMats[i] = copy;
                }
                else
                {
                    newMats[i] = src;
                }
            }
            r.sharedMaterials = newMats;
        }

        // ---------------------------------------------------------------- tick & apply

        public void Tick(InventorySync.RemotePack p, float dt)
        {
            try
            {
                if (!TryEnsureBuilt()) return;
                if (p.RootC.Present && _rootC == null && ReadableSwapper.instance != null && ReadableSwapper.instance.journalObject != null)
                {
                    Dispose();   // built before the journal existed
                    if (!TryEnsureBuilt()) return;
                }

                dt = Mathf.Clamp(dt, 0f, 0.1f);
                bool snap = !_shown || p.JustOpened;
                if (!_shown)
                {
                    _holder.SetActive(true);
                    _shown = true;
                }
                p.JustOpened = false;

                // Root poses (with NearRx frame remapping when active)
                Vector3 avPos = Vector3.zero; float avYaw = 0f;
                bool remap = Debugging.DemoInput.NearRx && PlayerSync.TryGetAvatarTarget(_key, out avPos, out avYaw);

                float rootT = 1f - Mathf.Exp(-12f * dt);
                ApplyRootPose(_rootA, null, p.RootA, ref _haveRootAPose, snap, rootT, remap, p.Feet, p.Yaw, avPos, avYaw);
                ApplyRootPose(_rootB, _pieceB, p.RootB, ref _haveRootBPose, snap, rootT, remap, p.Feet, p.Yaw, avPos, avYaw);
                var poseC = p.RootC;   // copy: the stored pose must stay as received
                poseC.Pos += poseC.Rot * (p.RootA.Present ? JournalOffsetCrouched : JournalOffset);
                ApplyRootPose(_rootC, _pieceC, poseC, ref _haveRootCPose, snap, rootT, remap, p.Feet, p.Yaw, avPos, avYaw);

                // Node states
                if (snap)
                {
                    ClearMoving();
                    foreach (var kv in p.Nodes)
                        ApplyNode(kv.Key, kv.Value, p, snap: true);
                    p.Dirty.Clear();
                    p.DirtySet.Clear();
                }
                else if (p.Dirty.Count > 0)
                {
                    for (int i = 0; i < p.Dirty.Count; i++)
                    {
                        uint h = p.Dirty[i];
                        if (p.Nodes.TryGetValue(h, out var st))
                            ApplyNode(h, st, p, snap: false);
                    }
                    p.Dirty.Clear();
                    p.DirtySet.Clear();
                }

                // Smooth moving node TRS targets
                if (_moving.Count > 0)
                {
                    float nodeT = 1f - Mathf.Exp(-15f * dt);
                    for (int i = _moving.Count - 1; i >= 0; i--)
                    {
                        var nr = _moving[i];
                        if (!nr.Moving || nr.T == null || !nr.WasActive)
                        {
                            nr.Moving = false;
                            SwapRemoveMoving(i);
                            continue;
                        }
                        bool skipRot = nr.IsRotatingSlotA && HasSlotItem(nr.Hash);
                        var lp = Vector3.Lerp(nr.T.localPosition, nr.TargetPos, nodeT);
                        var lr = skipRot ? nr.T.localRotation : Quaternion.Slerp(nr.T.localRotation, nr.TargetRot, nodeT);
                        var ls = Vector3.Lerp(nr.T.localScale, nr.TargetScale, nodeT);

                        bool posDone = (lp - nr.TargetPos).sqrMagnitude <= 1e-8f;
                        bool rotDone = skipRot || Quaternion.Angle(lr, nr.TargetRot) <= 0.05f;
                        bool sclDone = (ls - nr.TargetScale).sqrMagnitude <= 1e-8f;

                        if (posDone && rotDone && sclDone)
                        {
                            nr.T.localPosition = nr.TargetPos;
                            if (!skipRot) nr.T.localRotation = nr.TargetRot;
                            nr.T.localScale = nr.TargetScale;
                            nr.Moving = false;
                            SwapRemoveMoving(i);
                        }
                        else
                        {
                            nr.T.localPosition = lp;
                            if (!skipRot) nr.T.localRotation = lr;
                            nr.T.localScale = ls;
                        }
                    }
                }

                for (int i = 0; i < _pieces.Count; i++)
                {
                    var pc = _pieces[i];
                    if (pc != _pieceB && pc != _pieceC) pc.Show(pc.NodeActive && p.RootA.Present);   // the journal can outlive the pack
                    pc.Tick(dt);
                }

                // Rotating slots under root A: drive local Y rotation with smoothed spin angle
                if (snap || !_haveSpin)
                {
                    _smoothSpin = p.Spin;
                    _haveSpin = true;
                }
                else
                {
                    float spinT = 1f - Mathf.Exp(-15f * dt);
                    _smoothSpin = Mathf.LerpAngle(_smoothSpin, p.Spin, spinT);
                }

                if (_rotSlotsA.Count > 0)
                {
                    Quaternion spinRot = Quaternion.Euler(0f, _smoothSpin, 0f);
                    for (int i = 0; i < _rotSlotsA.Count; i++)
                    {
                        var sl = _rotSlotsA[i];
                        if (sl.CurrentModel != null && sl.SlotTransform != null && sl.SlotTransform.gameObject.activeInHierarchy)
                            sl.SlotTransform.localRotation = spinRot;
                    }
                }
            }
            catch (Exception e)
            {
                InventorySync.WarnRateLimited($"Tick for peer {_key} failed: {e.Message}");
            }
        }

        private static void ApplyRootPose(
            Transform root,
            PieceFader piece,
            InventorySync.RootPose rp,
            ref bool havePose,
            bool snap,
            float lerpT,
            bool remap,
            Vector3 pktFeet,
            float pktYaw,
            Vector3 avPos,
            float avYaw)
        {
            if (root == null) return;
            if (!rp.Present)
            {
                if (piece != null) piece.Show(false);
                havePose = false;
                return;
            }

            if (piece != null) piece.Show(true); else if (!root.gameObject.activeSelf) root.gameObject.SetActive(true);

            Vector3 targetPos = rp.Pos;
            Quaternion targetRot = rp.Rot;
            if (remap)
            {
                Quaternion qDelta = Quaternion.Euler(0f, avYaw - pktYaw, 0f);
                targetPos = avPos + qDelta * (rp.Pos - pktFeet);
                targetRot = qDelta * rp.Rot;
            }

            bool doSnap = snap || !havePose || (root.position - targetPos).sqrMagnitude > 9f; // > 3 m
            if (doSnap)
            {
                root.SetPositionAndRotation(targetPos, targetRot);
                root.localScale = rp.Scale;
            }
            else
            {
                root.position = Vector3.Lerp(root.position, targetPos, lerpT);
                root.rotation = Quaternion.Slerp(root.rotation, targetRot, lerpT);
                root.localScale = Vector3.Lerp(root.localScale, rp.Scale, lerpT);
            }
            havePose = true;
        }

        private bool HasSlotItem(uint hash) =>
            _slots.TryGetValue(hash, out var sl) && sl.CurrentModel != null;

        private void ClearMoving()
        {
            for (int i = 0; i < _moving.Count; i++)
                _moving[i].Moving = false;
            _moving.Clear();
        }

        private void SwapRemoveMoving(int index)
        {
            int last = _moving.Count - 1;
            if (index < last) _moving[index] = _moving[last];
            _moving.RemoveAt(last);
        }

        private void ApplyNode(uint hash, InventorySync.NodeState st, InventorySync.RemotePack p, bool snap)
        {
            if (!_nodes.TryGetValue(hash, out var nr) || nr.T == null) return;

            bool nodeSnap = snap || !nr.HasApplied || !nr.WasActive;

            if (nr.Piece != null) nr.Piece.NodeActive = st.Active;
            else if (nr.T.gameObject.activeSelf != st.Active) nr.T.gameObject.SetActive(st.Active);
            nr.WasActive = st.Active;

            if (!st.Active)
            {
                nr.HasApplied = true;
                nr.Moving = false;
                return;
            }

            if (nr.R != null && nr.R.enabled != st.RendEnabled)
                nr.R.enabled = st.RendEnabled;

            if (st.HasText && nr.Txt != null)
            {
                string txt = st.Text ?? "";
                if (nr.LastText != txt)
                {
                    nr.Txt.text = txt;
                    nr.LastText = txt;
                }
            }

            if (st.HasSprite && nr.S != null)
            {
                string sname = st.SpriteName ?? "";
                if (nr.LastSpriteName != sname)
                {
                    nr.LastSpriteName = sname;
                    if (sname.Length == 0)
                    {
                        nr.S.sprite = null;
                    }
                    else
                    {
                        var sp = FindSprite(sname);
                        if (sp != null) nr.S.sprite = sp;
                    }
                }
                if (!nr.HasLastColor || nr.LastR != st.ColR || nr.LastG != st.ColG
                    || nr.LastB != st.ColB || nr.LastA != st.ColA)
                {
                    nr.S.color = new Color(st.ColR / 255f, st.ColG / 255f, st.ColB / 255f, st.ColA / 255f);
                    nr.HasLastColor = true;
                    nr.LastR = st.ColR; nr.LastG = st.ColG; nr.LastB = st.ColB; nr.LastA = st.ColA;
                }
            }

            if (st.HasSlot && nr.IsSlot && _slots.TryGetValue(hash, out var sl))
            {
                ApplySlotContent(sl, st.SlotItem ?? "", st.SlotKey, p);
            }

            if (st.HasTrs)
            {
                bool skipRot = nr.IsRotatingSlotA && HasSlotItem(hash);
                if (nodeSnap)
                {
                    nr.T.localPosition = st.Pos;
                    if (!skipRot) nr.T.localRotation = st.Rot;
                    nr.T.localScale = st.Scale;
                    nr.Moving = false;
                }
                else
                {
                    bool alreadyThere = (nr.T.localPosition - st.Pos).sqrMagnitude <= 1e-8f
                        && (skipRot || Quaternion.Angle(nr.T.localRotation, st.Rot) <= 0.05f)
                        && (nr.T.localScale - st.Scale).sqrMagnitude <= 1e-8f;
                    if (!alreadyThere)
                    {
                        nr.TargetPos = st.Pos;
                        nr.TargetRot = st.Rot;
                        nr.TargetScale = st.Scale;
                        if (!nr.Moving)
                        {
                            nr.Moving = true;
                            _moving.Add(nr);
                        }
                    }
                }
            }

            nr.HasApplied = true;
        }

        private void ApplySlotContent(SlotInfo sl, string itemName, int keyType, InventorySync.RemotePack p)
        {
            bool emptyWant = itemName.Length == 0 && keyType < 0;
            if (sl.CurrentItem == itemName && sl.CurrentKey == keyType && (emptyWant || sl.CurrentModel != null))
                return;

            // Remove old model and unregister its hashes
            for (int i = 0; i < sl.ModelHashes.Count; i++)
            {
                uint oh = sl.ModelHashes[i];
                if (_nodes.TryGetValue(oh, out var oldNr)) oldNr.Moving = false;
                _nodes.Remove(oh);
            }
            sl.ModelHashes.Clear();
            for (int i = 0; i < _pieces.Count; i++) _pieces[i].ContentChanged();

            if (sl.CurrentModel != null)
            {
                UnityEngine.Object.Destroy(sl.CurrentModel);
                sl.CurrentModel = null;
            }

            sl.CurrentItem = itemName;
            sl.CurrentKey = keyType;

            if (emptyWant) return;

            GameObject prefab = itemName.Length > 0
                ? FindItemPrefab(itemName)
                : FindPuzzleKeyPrefab(keyType);

            if (prefab == null)
            {
                string logKey = itemName.Length > 0 ? "item:" + itemName : "key:" + keyType;
                if (_unknownLogged.Add(logKey))
                    MelonLogger.Warning($"[inv] unknown slot prefab ({logKey})");
                return;
            }

            if (sl.ModelParent == null) return;

            GameObject tempHolder = null;
            GameObject inst = null;
            try
            {
                tempHolder = new GameObject("IBMP_InvItemTemp");
                tempHolder.SetActive(false);
                inst = UnityEngine.Object.Instantiate(prefab, tempHolder.transform, false)?.TryCast<GameObject>();
                if (inst == null)
                {
                    UnityEngine.Object.Destroy(tempHolder);
                    return;
                }

                Strip(inst);
                uint rootHash = InventorySync.FnvSlotItem(sl.Hash);
                RegisterSubtree(inst.transform, rootHash, underRootA: sl.UnderRootA, underRootC: false, recordHashes: sl.ModelHashes, scanSlots: false);

                inst.transform.SetParent(sl.ModelParent, false);
                UnityEngine.Object.Destroy(tempHolder);
                tempHolder = null;
                sl.CurrentModel = inst;

                // Apply any stored NodeStates for the newly registered hashes with snap
                for (int i = 0; i < sl.ModelHashes.Count; i++)
                {
                    uint mh = sl.ModelHashes[i];
                    if (p.Nodes.TryGetValue(mh, out var mst))
                        ApplyNode(mh, mst, p, snap: true);
                }
            }
            catch (Exception e)
            {
                InventorySync.WarnRateLimited("slot spawn failed: " + e.Message);
                if (inst != null) UnityEngine.Object.Destroy(inst);
                if (tempHolder != null) UnityEngine.Object.Destroy(tempHolder);
            }
        }

        // ---------------------------------------------------------------- asset lookups

        private static Sprite FindSprite(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (_spriteCache.TryGetValue(name, out var sp) && sp != null) return sp;

            float now = Time.unscaledTime;
            if (now - _lastSpriteScan >= 5f)
            {
                _lastSpriteScan = now;
                try
                {
                    var all = Resources.FindObjectsOfTypeAll(Il2CppType.Of<Sprite>());
                    if (all != null)
                    {
                        for (int i = 0; i < all.Length; i++)
                        {
                            var s = all[i] != null ? all[i].TryCast<Sprite>() : null;
                            if (s == null) continue;
                            string sn = s.name;
                            if (!string.IsNullOrEmpty(sn)) _spriteCache[sn] = s;
                        }
                    }
                }
                catch (Exception e)
                {
                    InventorySync.WarnRateLimited("sprite scan failed: " + e.Message);
                }
                if (_spriteCache.TryGetValue(name, out sp) && sp != null) return sp;
            }
            return null;
        }

        private static GameObject FindItemPrefab(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (name.StartsWith(InventorySync.PagePrefix, StringComparison.Ordinal)) return FindPagePrefab(name.Substring(InventorySync.PagePrefix.Length));
            if (_itemPrefabCache.TryGetValue(name, out var go) && go != null) return go;

            float now = Time.unscaledTime;
            if (now - _lastItemScan >= 5f)
            {
                _lastItemScan = now;
                try
                {
                    var all = Resources.FindObjectsOfTypeAll(Il2CppType.Of<AbstractInventoryItem>());
                    if (all != null)
                    {
                        for (int i = 0; i < all.Length; i++)
                        {
                            var it = all[i] != null ? all[i].TryCast<AbstractInventoryItem>() : null;
                            if (it == null || it.inventorySlotObject == null) continue;
                            string nm = it.name;
                            if (!string.IsNullOrEmpty(nm)) _itemPrefabCache[nm] = it.inventorySlotObject;
                        }
                    }
                }
                catch (Exception e)
                {
                    InventorySync.WarnRateLimited("item scan failed: " + e.Message);
                }
                if (_itemPrefabCache.TryGetValue(name, out go) && go != null) return go;
            }
            return null;
        }

        private static GameObject FindPagePrefab(string prefabName)
        {
            var all = ReadableSwapper.instance != null ? ReadableSwapper.instance.allReadables : null;
            if (all == null) return null;
            for (int i = 0; i < all.Count; i++)
            {
                var rd = all[i];
                if (rd != null && rd.prefab != null && rd.prefab.name == prefabName) return rd.prefab;
            }
            return null;
        }

        private static GameObject FindPuzzleKeyPrefab(int keyType)
        {
            if (keyType < 0) return null;
            try
            {
                var pkh = PuzzleKeyHandler.instance;
                if (pkh == null || pkh.puzzleKeys == null) return null;
                var list = pkh.puzzleKeys;
                int count = list.Count;
                for (int i = 0; i < count; i++)
                {
                    var pk = list[i];
                    if (pk != null && (int)pk.keyType == keyType)
                        return pk.slotObject;
                }
            }
            catch (Exception e)
            {
                InventorySync.WarnRateLimited("puzzleKey lookup failed: " + e.Message);
            }
            return null;
        }

        // ---------------------------------------------------------------- journal arms cache & access

        /// <summary>
        /// Return the cached journal arm bones only while the pack is shown, root C is present and active,
        /// and the underlying Unity Transforms are still alive.
        /// </summary>
        public bool TryGetJournalArms(out JournalArms arms)
        {
            arms = null;
            if (!_shown || _holder == null || !_haveRootCPose || _rootC == null
                || !_rootC.gameObject.activeInHierarchy || _journalArms == null)
                return false;
            if (!_journalArms.IsAlive)
            {
                _journalArms = null;
                return false;
            }
            if (!_journalArms.Rig.gameObject.activeInHierarchy)
                return false;
            arms = _journalArms;
            return true;
        }

        private static JournalArms CacheJournalArms(Transform rootC)
        {
            if (rootC == null) return null;
            Transform rig = rootC.Find("Arms_Rig");
            if (rig == null)
            {
                var all = rootC.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && all[i].name == "Arms_Rig") { rig = all[i]; break; }
                }
            }
            if (rig == null) return null;

            var byName = new Dictionary<string, Transform>();
            var bones = rig.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < bones.Length; i++)
            {
                var b = bones[i];
                if (b != null && !byName.ContainsKey(b.name)) byName[b.name] = b;
            }

            Transform Find(string n) => byName.TryGetValue(n, out var t) ? t : null;

            Transform handL = Find("Hand_L");
            Transform handR = Find("Hand_R");
            var ja = new JournalArms
            {
                Rig = rig,
                UpperL = Find("Upper_Arm_L"),
                ForeL = Find("Lower_Arm_L"),
                HandL = handL,
                MidL = Find("Middle_L.001"),
                ThumbL = Find("Thumb_L.001"),
                UpperR = Find("Upper_Arm_R"),
                ForeR = Find("Lower_Arm_R"),
                HandR = handR,
                MidR = Find("Middle_R.001"),
                ThumbR = Find("Thumb_R.001"),
                FingL = BuildFingerChains(handL, "L"),
                FingR = BuildFingerChains(handR, "R"),
            };
            return ja.IsAlive ? ja : null;
        }

        private static Transform[][] BuildFingerChains(Transform hand, string side)
        {
            var chains = new Transform[JournalFingerNames.Length][];
            if (hand == null) return chains;
            for (int f = 0; f < JournalFingerNames.Length; f++)
            {
                string primary = JournalFingerNames[f] + "_" + side + ".001";
                string alt = JournalFingerAltNames[f] != null ? JournalFingerAltNames[f] + "_" + side + ".001" : null;
                Transform start = null;
                for (int ci = 0; ci < hand.childCount; ci++)
                {
                    var ch = hand.GetChild(ci);
                    if (ch == null) continue;
                    string nm = ch.name;
                    if (nm == primary || (alt != null && nm == alt)) { start = ch; break; }
                }
                if (start == null) continue;
                var list = new List<Transform>(4);
                for (var q = start; q != null && list.Count < 5; q = q.childCount > 0 ? q.GetChild(0) : null)
                    list.Add(q);
                if (list.Count >= 2) chains[f] = list.ToArray();
            }
            return chains;
        }

        // ---------------------------------------------------------------- lifecycle

        /// <summary>The owner closed it: fade what is still showing, then hide.</summary>
        public void FadeOut(float dt)
        {
            if (!_shown) return;
            bool gone = true;
            for (int i = 0; i < _pieces.Count; i++)
            {
                _pieces[i].Show(false);
                _pieces[i].Tick(Mathf.Clamp(dt, 0f, 0.1f));
                gone &= _pieces[i].Gone;
            }
            _haveRootCPose = false;   // the hand lets go now, not when the fade ends
            if (gone) Hide();
        }

        public void Hide()
        {
            for (int i = 0; i < _pieces.Count; i++) _pieces[i].Clear();
            if (_shown && _holder != null)
                _holder.SetActive(false);
            _shown = false;
            _haveRootAPose = false;
            _haveRootBPose = false;
            _haveRootCPose = false;
            _haveSpin = false;
            ClearMoving();
        }

        public void Dispose()
        {
            if (_holder != null)
                UnityEngine.Object.Destroy(_holder);
            _holder = null;
            _rootA = null;
            _rootB = null;
            _rootC = null;
            ClearInternalState();
        }

        private void ClearInternalState()
        {
            _shown = false;
            _haveRootAPose = false;
            _haveRootBPose = false;
            _haveRootCPose = false;
            _haveSpin = false;
            for (int i = 0; i < _pieces.Count; i++) _pieces[i].Clear();
            _pieces.Clear();
            _pieceB = _pieceC = null;
            _journalArms = null;
            _nodes.Clear();
            _slots.Clear();
            _rotSlotsA.Clear();
            _moving.Clear();
            foreach (var m in _matCopies.Values)
            {
                if (m != null) UnityEngine.Object.Destroy(m);
            }
            _matCopies.Clear();
        }
    }
}
