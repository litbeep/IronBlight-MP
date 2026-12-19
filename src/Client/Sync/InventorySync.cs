using System;
using System.Collections.Generic;
using Il2Cpp;
using Il2CppTMPro;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Remote 3D inventory sync (visual only — never writes to local PlayerInventory/InventoryUI).
    /// Sender walks the local player's Backpack Parent (root A) and BeltUI (root B) hierarchies at 15 Hz
    /// while open, emitting diffs (plus a full snapshot on open and every 5 s). Receiver merges records
    /// into a per-peer RemotePack and drives a DollInventory visual for each open peer.
    /// </summary>
    internal static class InventorySync
    {
        private static readonly bool Disabled =
            Environment.GetEnvironmentVariable("IBMP_NO_INVENTORY_SYNC") == "1";

        // ---------------------------------------------------------------- shared path hashing (FNV-1a 32)

        internal const uint FnvOffset = 2166136261u;
        internal const uint FnvPrime = 16777619u;
        internal static readonly uint RootSeedA = FnvHash(FnvOffset, "A");
        internal static readonly uint RootSeedB = FnvHash(FnvOffset, "B");
        internal static readonly uint RootSeedC = FnvHash(FnvOffset, "C");   // journal clipboard (ReadableSwapper.journalObject)

        /// <summary>Slot-content prefix for the journal's current page (a Readable prefab spawned under readableParent).</summary>
        internal const string PagePrefix = "page:";
        internal static bool IsSpawnedName(string n) => n != null && n.EndsWith("(Clone)", StringComparison.Ordinal);

        internal static uint FnvHash(uint seed, string s)
        {
            uint h = seed;
            if (s != null)
            {
                for (int i = 0; i < s.Length; i++)
                {
                    h ^= s[i];
                    h *= FnvPrime;
                }
            }
            return h;
        }

        internal static uint FnvChild(uint parentHash, string name, int ordinal)
        {
            uint h = FnvHash(parentHash, name);
            h ^= '#';
            h *= FnvPrime;
            if (ordinal <= 0)
            {
                h ^= '0';
                h *= FnvPrime;
                return h;
            }
            Span<char> buf = stackalloc char[12];
            int len = 0;
            int v = ordinal;
            while (v > 0)
            {
                buf[len++] = (char)('0' + (v % 10));
                v /= 10;
            }
            for (int i = len - 1; i >= 0; i--)
            {
                h ^= buf[i];
                h *= FnvPrime;
            }
            return h;
        }

        internal static uint FnvSlotItem(uint slotHash) => FnvHash(slotHash, "item");

        internal static bool IsSkippedName(string name, bool underRootC = false)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.StartsWith("Binding", StringComparison.Ordinal) || name == "Gamepad Icons") return true;
            if (name.StartsWith("Arms_", StringComparison.Ordinal))
                return !(underRootC && name == "Arms_Rig");   // allow Arms_Rig under root C only; keep Arms_Mesh* and any Arms_* under A/B skipped
            return false;
        }

        // ---------------------------------------------------------------- rate-limited logging

        private static float _nextWarnTime;

        internal static void WarnRateLimited(string msg)
        {
            float now = Time.unscaledTime;
            if (now < _nextWarnTime) return;
            _nextWarnTime = now + 2f;
            MelonLogger.Warning("[inv] " + msg);
        }

        // ---------------------------------------------------------------- wire / remote state types

        internal struct RootPose
        {
            public bool Present;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Scale;
        }

        internal sealed class NodeState
        {
            public bool Active;
            public bool RendEnabled;
            public bool HasTrs;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Scale;
            public bool HasText;
            public string Text;
            public bool HasSprite;
            public string SpriteName;
            public byte ColR, ColG, ColB, ColA;
            public bool HasSlot;
            public string SlotItem;
            public int SlotKey;
        }

        internal sealed class RemotePack
        {
            public bool Open;
            public bool JustOpened;
            public Vector3 Feet;
            public float Yaw;
            public float Spin;
            public RootPose RootA;
            public RootPose RootB;
            public RootPose RootC;
            public readonly Dictionary<uint, NodeState> Nodes = new Dictionary<uint, NodeState>();
            public readonly List<uint> Dirty = new List<uint>();
            public readonly HashSet<uint> DirtySet = new HashSet<uint>();
        }

        // ---------------------------------------------------------------- sender

        private const float SendInterval = 1f / 15f;
        private const float FullInterval = 5f;
        private const float PosEpsSq = 0.0005f * 0.0005f;
        private const float RotEpsDeg = 0.2f;
        private const int MaxTextLen = 8192;

        private static readonly byte[] ClosedBody = { 0 };

        private sealed class Node
        {
            public Transform T;
            public uint Hash;
            public bool Skip;
            public bool IsRoot;
            public bool UnderRootC;
            public InventoryPiece Piece;   // direct children of the pack root only
            public Node[] Children;
            public Renderer R;
            public SpriteRenderer S;
            public TextMeshPro Txt;
            public InventorySlot Slot;
            public bool PageHost;   // journal board: static children plus one spawned page

            // Dynamic item model child (only used when Slot != null)
            public IntPtr ItemModelPtr;
            public Node ItemNode;

            // Last-sent values
            public bool HasSent;
            public bool LastActive;
            public bool LastRendEnabled;
            public int SentEpoch;
            public int InactiveEpoch;
            public Vector3 LastPos;
            public Quaternion LastRot;
            public Vector3 LastScale;
            public string LastText;
            public string LastSpriteName;
            public byte LastColR, LastColG, LastColB, LastColA;
            public string LastSlotItem;
            public int LastSlotKey;
        }

        private static bool _wasOpen;
        private static float _nextSend;
        private static float _lastFullSend;
        private static int _fullEpoch;

        private static IntPtr _cachedPtrA;
        private static IntPtr _cachedPtrB;
        private static IntPtr _cachedPtrC;
        private static IntPtr _pageHostPtr;
        private static Node _rootNodeA;
        private static Node _rootNodeB;
        private static Node _rootNodeC;
        private static InventoryPiece _pieceB, _pieceC;

        private static bool _hasSentHeader;
        private static Vector3 _lastFeet;
        private static float _lastYaw;
        private static float _lastSpin;
        private static RootPose _lastPoseA;
        private static RootPose _lastPoseB;
        private static RootPose _lastPoseC;

        private static bool _haveSpin;
        private static bool _haveSpinFromItem;
        private static float _spinAngle;
        private static int _recCount;

        private static readonly NetDataWriter _bodyWriter = new NetDataWriter();
        private static readonly NetDataWriter _recWriter = new NetDataWriter();
        private static readonly Dictionary<string, int> _ordScratch = new Dictionary<string, int>();

        private static void DropSenderCache()
        {
            _rootNodeA = null;
            _rootNodeB = null;
            _rootNodeC = null;
            _cachedPtrA = IntPtr.Zero;
            _cachedPtrB = IntPtr.Zero;
            _cachedPtrC = IntPtr.Zero;
            _hasSentHeader = false;
        }

        private static Node CreateNode(Transform t, uint hash, bool isRoot, bool inItemModel, bool underRootC)
        {
            string name = t.name;
            bool skip = !isRoot && IsSkippedName(name, underRootC);
            var n = new Node
            {
                T = t,
                Hash = hash,
                Skip = skip,
                IsRoot = isRoot,
                UnderRootC = underRootC,
                LastSlotItem = "",
                LastSlotKey = -1,
            };
            if (!skip)
            {
                n.R = t.GetComponent<Renderer>();
                n.S = n.R != null ? n.R.TryCast<SpriteRenderer>() : null;
                n.Txt = t.GetComponent<TextMeshPro>();
                if (!inItemModel)
                {
                    n.Slot = t.GetComponent<InventorySlot>();
                    n.PageHost = _pageHostPtr != IntPtr.Zero && t.Pointer == _pageHostPtr;
                }
            }
            return n;
        }

        private static void BuildChildren(Node n, bool inItemModel)
        {
            int count = n.T.childCount;
            if (count == 0)
            {
                n.Children = Array.Empty<Node>();
                return;
            }
            var arr = new List<Node>(count);
            _ordScratch.Clear();
            for (int i = 0; i < count; i++)
            {
                var c = n.T.GetChild(i);
                string cname = c.name ?? "";
                if (n.PageHost && IsSpawnedName(cname)) continue;   // journal page: dynamic, see Walk
                _ordScratch.TryGetValue(cname, out int ord);
                _ordScratch[cname] = ord + 1;
                arr.Add(CreateNode(c, FnvChild(n.Hash, cname, ord), isRoot: false, inItemModel: inItemModel, underRootC: n.UnderRootC));
            }
            _ordScratch.Clear();
            n.Children = arr.ToArray();
        }

        private static Transform FindSlotModelChild(Transform mp)
        {
            if (mp == null) return null;
            int count = mp.childCount;
            Transform fallback = null;
            for (int i = 0; i < count; i++)
            {
                var ch = mp.GetChild(i);
                if (ch == null) continue;
                string nm = ch.name;
                if (nm != null && nm.EndsWith("(Clone)", StringComparison.Ordinal))
                {
                    if (ch.gameObject.activeSelf) return ch;
                    fallback = ch;
                }
            }
            return fallback;
        }

        private static bool AxisScaleChanged(float a, float b)
        {
            float d = Mathf.Abs(a - b);
            float mag = Mathf.Max(Mathf.Abs(a), Mathf.Abs(b));
            float eps = Mathf.Min(0.0005f, Mathf.Max(1e-6f, mag * 0.01f));
            return d > eps;
        }

        private static bool ScaleChanged(Vector3 a, Vector3 b) =>
            AxisScaleChanged(a.x, b.x) || AxisScaleChanged(a.y, b.y) || AxisScaleChanged(a.z, b.z);

        private static byte ToByte(float f) => (byte)Mathf.Clamp(Mathf.RoundToInt(f * 255f), 0, 255);

        private static RootPose ReadRootPose(GameObject go)
        {
            if (go == null || !go.activeInHierarchy)
            {
                return new RootPose
                {
                    Present = false,
                    Pos = Vector3.zero,
                    Rot = Quaternion.identity,
                    Scale = Vector3.one,
                };
            }
            var t = go.transform;
            return new RootPose
            {
                Present = true,
                Pos = t.position,
                Rot = t.rotation,
                Scale = t.lossyScale,
            };
        }

        private static bool RootPoseChanged(RootPose a, RootPose b)
        {
            if (a.Present != b.Present) return true;
            if (!a.Present) return false;
            return (a.Pos - b.Pos).sqrMagnitude > PosEpsSq
                || Quaternion.Angle(a.Rot, b.Rot) > RotEpsDeg
                || ScaleChanged(a.Scale, b.Scale);
        }

        private static void WriteRootPose(NetDataWriter w, RootPose p)
        {
            w.Put(p.Present ? (byte)1 : (byte)0);
            w.Put(p.Pos.x); w.Put(p.Pos.y); w.Put(p.Pos.z);
            w.Put(p.Rot.x); w.Put(p.Rot.y); w.Put(p.Rot.z); w.Put(p.Rot.w);
            w.Put(p.Scale.x); w.Put(p.Scale.y); w.Put(p.Scale.z);
        }

        private static void Walk(Node n, bool full, bool inItemModel)
        {
            if (n == null || n.T == null) return;

            if (n.Skip)
            {
                if (full || !n.HasSent || n.LastActive || n.InactiveEpoch != _fullEpoch)
                {
                    if (_recCount < ushort.MaxValue)
                    {
                        _recWriter.Put(n.Hash);
                        _recWriter.Put((byte)0);
                        _recCount++;
                    }
                    n.HasSent = true;
                    n.LastActive = false;
                    n.InactiveEpoch = _fullEpoch;
                }
                return;
            }

            if (n.IsRoot)
            {
                if (n.Children == null) BuildChildren(n, inItemModel: false);
                var rch = n.Children;
                for (int i = 0; i < rch.Length; i++) Walk(rch[i], full, inItemModel: false);
                return;
            }

            // A piece its owner cannot see is sent as inactive; peers fade it out.
            bool active = n.T.gameObject.activeSelf && (n.Piece == null || n.Piece.Visible);
            if (!active)
            {
                if (full || !n.HasSent || n.LastActive || n.InactiveEpoch != _fullEpoch)
                {
                    if (_recCount < ushort.MaxValue)
                    {
                        _recWriter.Put(n.Hash);
                        _recWriter.Put((byte)0);
                        _recCount++;
                    }
                    n.HasSent = true;
                    n.LastActive = false;
                    n.InactiveEpoch = _fullEpoch;
                }
                return;
            }

            bool needAll = full || !n.HasSent || !n.LastActive || n.SentEpoch != _fullEpoch;

            bool rendEnabled = n.R != null && n.R.enabled;
            bool rendChanged = n.R != null && (needAll || rendEnabled != n.LastRendEnabled);

            bool isInvSlot = !inItemModel && n.Slot != null;
            bool isSlot = isInvSlot || n.PageHost;
            bool isRotSlot = isInvSlot && n.Slot.isRotate;

            bool sendSlot = false;
            string slotItem = "";
            int slotKey = -1;
            Transform itemT = null;
            if (n.PageHost)
            {
                var page = ReadableSwapper.instance != null ? ReadableSwapper.instance.currentReadable : null;
                if (page != null && IsSpawnedName(page.name))
                {
                    itemT = page.transform;
                    slotItem = PagePrefix + page.name.Substring(0, page.name.Length - "(Clone)".Length);
                }
                sendSlot = needAll || slotItem != n.LastSlotItem;
            }
            else if (isSlot)
            {
                Transform mp = n.Slot.modelParent != null ? n.Slot.modelParent : n.T;
                itemT = FindSlotModelChild(mp);
                if (itemT != null)
                {
                    var it = n.Slot.item;
                    if (it != null)
                    {
                        slotItem = it.name ?? "";
                        slotKey = -1;
                    }
                    else
                    {
                        slotItem = "";
                        slotKey = (int)n.Slot.puzzleKeyType;
                    }
                }
                sendSlot = needAll || slotItem != n.LastSlotItem || slotKey != n.LastSlotKey;
            }

            if (isRotSlot)
            {
                if (itemT != null && !_haveSpinFromItem)
                {
                    _spinAngle = n.T.localEulerAngles.y;
                    _haveSpin = true;
                    _haveSpinFromItem = true;
                }
                else if (!_haveSpin)
                {
                    _spinAngle = n.T.localEulerAngles.y;
                    _haveSpin = true;
                }
            }

            Vector3 pos = n.T.localPosition;
            Quaternion rot = n.T.localRotation;
            Vector3 scl = n.T.localScale;
            if (n.Piece != null && n.Piece.Lift < 1f)
            {
                pos = n.T.parent.InverseTransformPoint(n.Piece.LiftedPosition(n.T.position));
                scl *= n.Piece.Lift;
            }
            bool trsChanged = needAll
                || (pos - n.LastPos).sqrMagnitude > PosEpsSq
                || (!isRotSlot && Quaternion.Angle(rot, n.LastRot) > RotEpsDeg)
                || ScaleChanged(scl, n.LastScale);

            bool sendText = false;
            string txt = null;
            if (n.Txt != null)
            {
                txt = n.Txt.text ?? "";
                if (txt.Length > MaxTextLen) txt = txt.Substring(0, MaxTextLen);
                sendText = needAll || txt != n.LastText;
            }

            bool sendSprite = false;
            string sprName = null;
            byte cr = 0, cg = 0, cb = 0, ca = 0;
            if (n.S != null)
            {
                var sp = n.S.sprite;
                sprName = sp != null ? (sp.name ?? "") : "";
                Color col = n.S.color;
                cr = ToByte(col.r); cg = ToByte(col.g); cb = ToByte(col.b); ca = ToByte(col.a);
                sendSprite = needAll || sprName != n.LastSpriteName
                    || cr != n.LastColR || cg != n.LastColG || cb != n.LastColB || ca != n.LastColA;
            }

            if (needAll || rendChanged || trsChanged || sendText || sendSprite || sendSlot)
            {
                if (_recCount < ushort.MaxValue)
                {
                    byte mask = 1;
                    if (rendEnabled) mask |= 2;
                    if (trsChanged) mask |= 4;
                    if (sendText) mask |= 8;
                    if (sendSprite) mask |= 16;
                    if (sendSlot) mask |= 32;

                    _recWriter.Put(n.Hash);
                    _recWriter.Put(mask);

                    if (trsChanged)
                    {
                        _recWriter.Put(pos.x); _recWriter.Put(pos.y); _recWriter.Put(pos.z);
                        _recWriter.Put(rot.x); _recWriter.Put(rot.y); _recWriter.Put(rot.z); _recWriter.Put(rot.w);
                        _recWriter.Put(scl.x); _recWriter.Put(scl.y); _recWriter.Put(scl.z);
                        n.LastPos = pos;
                        n.LastRot = rot;
                        n.LastScale = scl;
                    }
                    if (sendText)
                    {
                        _recWriter.Put(txt);
                        n.LastText = txt;
                    }
                    if (sendSprite)
                    {
                        _recWriter.Put(sprName);
                        _recWriter.Put(cr); _recWriter.Put(cg); _recWriter.Put(cb); _recWriter.Put(ca);
                        n.LastSpriteName = sprName;
                        n.LastColR = cr; n.LastColG = cg; n.LastColB = cb; n.LastColA = ca;
                    }
                    if (sendSlot)
                    {
                        _recWriter.Put(slotItem);
                        _recWriter.Put(slotKey);
                        n.LastSlotItem = slotItem;
                        n.LastSlotKey = slotKey;
                    }
                    _recCount++;
                }

                n.HasSent = true;
                n.LastActive = true;
                n.LastRendEnabled = rendEnabled;
                n.SentEpoch = _fullEpoch;
            }

            if (isSlot)
            {
                IntPtr itemPtr = itemT != null ? itemT.Pointer : IntPtr.Zero;
                if (itemPtr != n.ItemModelPtr || (n.ItemNode != null && n.ItemNode.T == null))
                {
                    n.ItemModelPtr = itemPtr;
                    n.ItemNode = itemT != null ? CreateNode(itemT, FnvSlotItem(n.Hash), isRoot: false, inItemModel: true, underRootC: false) : null;
                }
                if (n.ItemNode != null)
                    Walk(n.ItemNode, full || sendSlot, inItemModel: true);
            }
            if (!isInvSlot)
            {
                if (n.Children == null) BuildChildren(n, inItemModel);
                var ch = n.Children;
                for (int i = 0; i < ch.Length; i++) Walk(ch[i], full, inItemModel);
            }
        }

        /// <summary>Decide per piece whether its owner sees it, and lift pieces that the game sinks into the floor.</summary>
        private static void EvaluatePieces(float floorY, ref RootPose poseB, ref RootPose poseC)
        {
            if (_rootNodeA != null && _rootNodeA.Children == null)
            {
                BuildChildren(_rootNodeA, inItemModel: false);
                foreach (var c in _rootNodeA.Children) if (!c.Skip) c.Piece = new InventoryPiece(c.T);
            }
            bool haveView = InventoryPiece.BeginTick(floorY);
            bool any = false;
            if (_rootNodeA != null)
            {
                foreach (var c in _rootNodeA.Children)
                {
                    if (c.Piece == null) continue;
                    if (haveView) c.Piece.Evaluate(); else c.Piece.Visible = true;
                    any |= c.Piece.Visible;
                }
                // Pieces without a mesh are the pack's lights: on while anything is seen.
                foreach (var c in _rootNodeA.Children) if (c.Piece != null && !c.Piece.HasMesh) c.Piece.Visible = any;
            }
            if (haveView)
            {
                EvaluateRoot(_pieceB, ref poseB);
                EvaluateRoot(_pieceC, ref poseC);
            }
        }

        private static void EvaluateRoot(InventoryPiece piece, ref RootPose pose)
        {
            if (piece == null || !pose.Present) return;
            piece.Evaluate();
            pose.Present = piece.Visible;
            if (piece.Lift < 1f) { pose.Pos = piece.LiftedPosition(pose.Pos); pose.Scale *= piece.Lift; }
        }

        /// <summary>Poll local 3D inventory open state and stream diffs at 15 Hz while open.</summary>
        public static void Tick()
        {
            if (Disabled || !CoopNet.IsRunning) return;
            try
            {
                var pl = Player.instance;
                var ui = InventoryUI.instance;
                GameObject rootA = (pl != null && ui != null) ? ui.inventoryBackpack : null;
                var rsw = pl != null ? ReadableSwapper.instance : null;
                GameObject rootC = rsw != null ? rsw.journalObject : null;
                bool packOpen = rootA != null && (ui.isBackpackToggled || ui.isMoving);
                bool journalOpen = rootC != null && rootC.activeInHierarchy;   // can be open without the pack
                bool open = rootA != null && (packOpen || journalOpen);

                if (!open)
                {
                    if (_wasOpen)
                    {
                        _wasOpen = false;
                        CoopNet.SendInventory(ClosedBody, 1);
                    }
                    if (_rootNodeA != null || _rootNodeB != null)
                    {
                        if (rootA == null || BeltUI.instance == null) DropSenderCache();
                    }
                    return;
                }

                float now = Time.unscaledTime;
                bool justOpened = !_wasOpen;
                if (!justOpened && now < _nextSend) return;
                _nextSend = now + SendInterval;
                _wasOpen = true;

                var belt = BeltUI.instance;
                GameObject rootB = belt != null ? belt.gameObject : null;
                IntPtr ptrA = rootA.transform.Pointer;
                IntPtr ptrB = rootB != null ? rootB.transform.Pointer : IntPtr.Zero;

                IntPtr ptrC = rootC != null ? rootC.transform.Pointer : IntPtr.Zero;

                bool cacheRebuilt = false;
                if (_rootNodeA == null || _rootNodeA.T == null
                    || _cachedPtrA != ptrA || _cachedPtrB != ptrB
                    || (ptrB != IntPtr.Zero && (_rootNodeB == null || _rootNodeB.T == null))
                    || _cachedPtrC != ptrC || (ptrC != IntPtr.Zero && (_rootNodeC == null || _rootNodeC.T == null)))
                {
                    DropSenderCache();
                    _cachedPtrA = ptrA;
                    _cachedPtrB = ptrB;
                    _cachedPtrC = ptrC;
                    _pageHostPtr = rsw != null && rsw.readableParent != null ? rsw.readableParent.Pointer : IntPtr.Zero;
                    _rootNodeA = CreateNode(rootA.transform, RootSeedA, isRoot: true, inItemModel: false, underRootC: false);
                    _rootNodeB = rootB != null ? CreateNode(rootB.transform, RootSeedB, isRoot: true, inItemModel: false, underRootC: false) : null;
                    _rootNodeC = rootC != null ? CreateNode(rootC.transform, RootSeedC, isRoot: true, inItemModel: false, underRootC: true) : null;
                    _pieceB = rootB != null ? new InventoryPiece(rootB.transform) : null;
                    _pieceC = rootC != null ? new InventoryPiece(rootC.transform) : null;
                    cacheRebuilt = true;
                }

                bool full = justOpened || cacheRebuilt || (now - _lastFullSend >= FullInterval);
                if (full)
                {
                    _lastFullSend = now;
                    _fullEpoch++;
                }

                PlayerSync.LocalFeetAndYaw(out Vector3 feet, out float yaw);
                RootPose poseA = ReadRootPose(packOpen ? rootA : null);
                RootPose poseB = ReadRootPose(packOpen ? rootB : null);
                RootPose poseC = ReadRootPose(rootC);
                EvaluatePieces(feet.y, ref poseB, ref poseC);

                _recWriter.Reset();
                _recCount = 0;
                _haveSpin = false;
                _haveSpinFromItem = false;
                _spinAngle = 0f;

                if (poseA.Present && _rootNodeA != null) Walk(_rootNodeA, full, inItemModel: false);
                if (poseB.Present && _rootNodeB != null) Walk(_rootNodeB, full, inItemModel: false);
                if (poseC.Present && _rootNodeC != null) Walk(_rootNodeC, full, inItemModel: false);

                float spin = _haveSpin ? _spinAngle : 0f;
                bool headerChanged = !_hasSentHeader
                    || (feet - _lastFeet).sqrMagnitude > PosEpsSq
                    || Mathf.Abs(Mathf.DeltaAngle(yaw, _lastYaw)) > RotEpsDeg
                    || Mathf.Abs(Mathf.DeltaAngle(spin, _lastSpin)) > RotEpsDeg
                    || RootPoseChanged(poseA, _lastPoseA)
                    || RootPoseChanged(poseB, _lastPoseB)
                    || RootPoseChanged(poseC, _lastPoseC);

                if (!full && _recCount == 0 && !headerChanged) return;

                _bodyWriter.Reset();
                byte flags = (byte)(1 | (full ? 2 : 0));
                _bodyWriter.Put(flags);
                _bodyWriter.Put(feet.x); _bodyWriter.Put(feet.y); _bodyWriter.Put(feet.z); _bodyWriter.Put(yaw);
                _bodyWriter.Put(spin);
                WriteRootPose(_bodyWriter, poseA);
                WriteRootPose(_bodyWriter, poseB);
                WriteRootPose(_bodyWriter, poseC);
                _bodyWriter.Put((ushort)_recCount);
                if (_recWriter.Length > 0) _bodyWriter.Put(_recWriter.Data, 0, _recWriter.Length);

                _hasSentHeader = true;
                _lastFeet = feet;
                _lastYaw = yaw;
                _lastSpin = spin;
                _lastPoseA = poseA;
                _lastPoseB = poseB;
                _lastPoseC = poseC;

                CoopNet.SendInventory(_bodyWriter.Data, _bodyWriter.Length);
            }
            catch (Exception e)
            {
                WarnRateLimited("Tick failed: " + e.Message);
            }
        }

        // ---------------------------------------------------------------- receiver

        private struct ParsedRecord
        {
            public uint Hash;
            public byte Mask;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Scale;
            public string Text;
            public string SpriteName;
            public byte ColR, ColG, ColB, ColA;
            public string SlotItem;
            public int SlotKey;
        }

        private static readonly Dictionary<int, RemotePack> _packs = new Dictionary<int, RemotePack>();
        private static readonly Dictionary<int, DollInventory> _visuals = new Dictionary<int, DollInventory>();
        private static readonly HashSet<int> _malformedLogged = new HashSet<int>();
        private static readonly List<ParsedRecord> _parseBuf = new List<ParsedRecord>();

        private static void LogMalformedOnce(int key, string reason)
        {
            if (_malformedLogged.Add(key))
                MelonLogger.Warning($"[inv] peer {key} sent malformed InventoryState: {reason}");
        }

        private static bool IsFiniteVec3(Vector3 v) =>
            float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

        private static bool TryReadQuat(NetDataReader r, bool allowZero, out Quaternion q)
        {
            float x = r.GetFloat(), y = r.GetFloat(), z = r.GetFloat(), w = r.GetFloat();
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(w))
            {
                q = Quaternion.identity;
                return false;
            }
            float lenSq = x * x + y * y + z * z + w * w;
            if (!float.IsFinite(lenSq) || lenSq < 1e-8f)
            {
                q = Quaternion.identity;
                return allowZero;
            }
            float inv = 1f / Mathf.Sqrt(lenSq);
            q = new Quaternion(x * inv, y * inv, z * inv, w * inv);
            return true;
        }

        private static bool TryReadRootPose(NetDataReader r, out RootPose p)
        {
            p = default;
            if (r.AvailableBytes < 41) return false;
            bool present = r.GetByte() != 0;
            var pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
            if (!TryReadQuat(r, allowZero: !present, out Quaternion rot)) return false;
            var scl = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
            if (!IsFiniteVec3(pos) || !IsFiniteVec3(scl)) return false;
            p = new RootPose { Present = present, Pos = pos, Rot = rot, Scale = scl };
            return true;
        }

        /// <summary>Decode and merge a remote InventoryState payload for <paramref name="key"/>.</summary>
        public static void ApplyRemote(int key, byte[] body)
        {
            if (Disabled) return;
            try
            {
                if (body == null || body.Length < 1)
                {
                    LogMalformedOnce(key, "empty body");
                    return;
                }

                var r = new NetDataReader(body);
                byte flags = r.GetByte();
                bool open = (flags & 1) != 0;
                bool full = (flags & 2) != 0;

                if (!_packs.TryGetValue(key, out var pack))
                {
                    pack = new RemotePack();
                    _packs[key] = pack;
                }

                if (!open)
                {
                    if (pack.Open)
                        MelonLogger.Msg($"[inv] peer {key} closed inventory ({pack.Nodes.Count} nodes)");
                    pack.Open = false;
                    pack.JustOpened = false;
                    pack.Nodes.Clear();
                    pack.Dirty.Clear();
                    pack.DirtySet.Clear();
                    return;
                }

                // A diff is only meaningful on top of a snapshot (e.g. after ClearVisuals dropped our state): wait for the next full.
                if (!full && !pack.Open) return;

                // Header after flags: feet(12) + yaw(4) + spin(4) + rootA(41) + rootB(41) + rootC(41) + count(2) = 145 bytes
                if (r.AvailableBytes < 145)
                {
                    LogMalformedOnce(key, $"short header ({r.AvailableBytes} B)");
                    return;
                }

                var feet = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                float yaw = r.GetFloat();
                float spin = r.GetFloat();
                if (!IsFiniteVec3(feet) || !float.IsFinite(yaw) || !float.IsFinite(spin))
                {
                    LogMalformedOnce(key, "non-finite header float");
                    return;
                }

                if (!TryReadRootPose(r, out RootPose rootA) || !TryReadRootPose(r, out RootPose rootB)
                    || !TryReadRootPose(r, out RootPose rootC))
                {
                    LogMalformedOnce(key, "invalid root pose");
                    return;
                }

                ushort recCount = r.GetUShort();
                if (recCount * 5 > r.AvailableBytes)
                {
                    LogMalformedOnce(key, $"record count {recCount} exceeds {r.AvailableBytes} B");
                    return;
                }

                _parseBuf.Clear();
                for (int i = 0; i < recCount; i++)
                {
                    if (r.AvailableBytes < 5)
                    {
                        LogMalformedOnce(key, "truncated record header");
                        _parseBuf.Clear();
                        return;
                    }
                    var rec = new ParsedRecord
                    {
                        Hash = r.GetUInt(),
                        Mask = r.GetByte(),
                    };

                    if ((rec.Mask & 4) != 0)
                    {
                        if (r.AvailableBytes < 40)
                        {
                            LogMalformedOnce(key, "truncated TRS");
                            _parseBuf.Clear();
                            return;
                        }
                        rec.Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                        if (!TryReadQuat(r, allowZero: false, out rec.Rot))
                        {
                            LogMalformedOnce(key, "invalid record quaternion");
                            _parseBuf.Clear();
                            return;
                        }
                        rec.Scale = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                        if (!IsFiniteVec3(rec.Pos) || !IsFiniteVec3(rec.Scale))
                        {
                            LogMalformedOnce(key, "non-finite record TRS");
                            _parseBuf.Clear();
                            return;
                        }
                    }

                    if ((rec.Mask & 8) != 0)
                    {
                        if (r.AvailableBytes < 2)
                        {
                            LogMalformedOnce(key, "truncated text");
                            _parseBuf.Clear();
                            return;
                        }
                        rec.Text = r.GetString() ?? "";
                    }

                    if ((rec.Mask & 16) != 0)
                    {
                        if (r.AvailableBytes < 2)
                        {
                            LogMalformedOnce(key, "truncated sprite name");
                            _parseBuf.Clear();
                            return;
                        }
                        rec.SpriteName = r.GetString() ?? "";
                        if (r.AvailableBytes < 4)
                        {
                            LogMalformedOnce(key, "truncated sprite color");
                            _parseBuf.Clear();
                            return;
                        }
                        rec.ColR = r.GetByte();
                        rec.ColG = r.GetByte();
                        rec.ColB = r.GetByte();
                        rec.ColA = r.GetByte();
                    }

                    if ((rec.Mask & 32) != 0)
                    {
                        if (r.AvailableBytes < 2)
                        {
                            LogMalformedOnce(key, "truncated slot item");
                            _parseBuf.Clear();
                            return;
                        }
                        rec.SlotItem = r.GetString() ?? "";
                        if (r.AvailableBytes < 4)
                        {
                            LogMalformedOnce(key, "truncated slot key");
                            _parseBuf.Clear();
                            return;
                        }
                        rec.SlotKey = r.GetInt();
                    }

                    _parseBuf.Add(rec);
                }

                bool wasOpen = pack.Open;
                pack.Open = true;
                if (!wasOpen) pack.JustOpened = true;
                pack.Feet = feet;
                pack.Yaw = yaw;
                pack.Spin = spin;
                pack.RootA = rootA;
                pack.RootB = rootB;
                pack.RootC = rootC;

                if (full)
                {
                    pack.Nodes.Clear();
                    pack.Dirty.Clear();
                    pack.DirtySet.Clear();
                }

                for (int i = 0; i < _parseBuf.Count; i++)
                {
                    var rec = _parseBuf[i];
                    if (!pack.Nodes.TryGetValue(rec.Hash, out var st))
                    {
                        st = new NodeState();
                        pack.Nodes[rec.Hash] = st;
                    }
                    st.Active = (rec.Mask & 1) != 0;
                    st.RendEnabled = (rec.Mask & 2) != 0;
                    if ((rec.Mask & 4) != 0)
                    {
                        st.HasTrs = true;
                        st.Pos = rec.Pos;
                        st.Rot = rec.Rot;
                        st.Scale = rec.Scale;
                    }
                    if ((rec.Mask & 8) != 0)
                    {
                        st.HasText = true;
                        st.Text = rec.Text;
                    }
                    if ((rec.Mask & 16) != 0)
                    {
                        st.HasSprite = true;
                        st.SpriteName = rec.SpriteName;
                        st.ColR = rec.ColR;
                        st.ColG = rec.ColG;
                        st.ColB = rec.ColB;
                        st.ColA = rec.ColA;
                    }
                    if ((rec.Mask & 32) != 0)
                    {
                        st.HasSlot = true;
                        st.SlotItem = rec.SlotItem;
                        st.SlotKey = rec.SlotKey;
                    }
                    if (pack.DirtySet.Add(rec.Hash)) pack.Dirty.Add(rec.Hash);
                }
                _parseBuf.Clear();

                if (!wasOpen)
                    MelonLogger.Msg($"[inv] peer {key} opened inventory ({pack.Nodes.Count} nodes)");
            }
            catch (Exception e)
            {
                _parseBuf.Clear();
                LogMalformedOnce(key, e.Message);
            }
        }

        /// <summary>Drive remote 3D inventory visuals. Call each frame right after PlayerSync.UpdateAvatars.</summary>
        public static void UpdateVisuals(float dt)
        {
            if (Disabled) return;
            if (_packs.Count == 0 && _visuals.Count == 0) return;

            try
            {
                foreach (var kv in _packs)
                {
                    int key = kv.Key;
                    var pack = kv.Value;
                    bool show = pack.Open && !SceneSync.Apart && PlayerSync.FindAvatar(key) != null;
                    if (show)
                    {
                        if (!_visuals.TryGetValue(key, out var vis))
                        {
                            vis = new DollInventory(key);
                            _visuals[key] = vis;
                        }
                        vis.Tick(pack, dt);
                    }
                    else if (_visuals.TryGetValue(key, out var vis))
                    {
                        // Closed: let it fade out where it stands. Gone or in another scene: hide at once.
                        if (!pack.Open && !SceneSync.Apart && PlayerSync.FindAvatar(key) != null) vis.FadeOut(dt); else vis.Hide();
                    }
                }
            }
            catch (Exception e)
            {
                WarnRateLimited("UpdateVisuals failed: " + e.Message);
            }
        }

        /// <summary>
        /// Expose the cloned journal's arm bones for <paramref name="key"/> while the pack is open,
        /// root C is present, and the clone is shown and alive.
        /// </summary>
        public static bool TryGetJournalArms(int key, out DollInventory.JournalArms arms)
        {
            arms = null;
            if (Disabled) return false;
            if (!_packs.TryGetValue(key, out var pack) || !pack.Open || !pack.RootC.Present) return false;
            if (!_visuals.TryGetValue(key, out var vis) || vis == null) return false;
            return vis.TryGetJournalArms(out arms);
        }

        public static void Forget(int key)
        {
            try
            {
                _packs.Remove(key);
                _malformedLogged.Remove(key);
                if (_visuals.TryGetValue(key, out var vis))
                {
                    vis.Dispose();
                    _visuals.Remove(key);
                }
            }
            catch (Exception e)
            {
                WarnRateLimited("Forget failed: " + e.Message);
            }
        }

        public static void ClearVisuals()
        {
            try
            {
                if (_visuals.Count > 0)
                {
                    foreach (var vis in _visuals.Values) vis.Dispose();
                    _visuals.Clear();
                }
                if (_packs.Count > 0) _packs.Clear();
                DropSenderCache();
                // Keep _wasOpen: the closed edge must still reach peers. Just make the next send a full snapshot.
                _lastFullSend = -100f;
            }
            catch (Exception e)
            {
                WarnRateLimited("ClearVisuals failed: " + e.Message);
            }
        }

        public static void Reset()
        {
            ClearVisuals();
            _malformedLogged.Clear();
            DollInventory.ClearStaticCaches();
        }
    }
}
