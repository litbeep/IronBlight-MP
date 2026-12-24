using System;
using System.Collections.Generic;
using Il2Cpp;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using UnityEngine.SceneManagement;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Shared explored map. Each FogArea (one per floor or zone) keeps a byte per cell, 0 or 255, and the game only
    /// ever adds to it. We send newly explored cells, not positions: the mask is per floor, so revealing around the
    /// teammate's doll would hit the wrong one. CELLS carries runs of explored cells; HELLO asks the others for all
    /// they have, after a load. A receiver that is not ready or is elsewhere drops the packet, because its own HELLO
    /// brings everything later. FogOfWarManager.Load overwrites the cells from the map file, so nothing counts before it.
    /// Kill switch: IBMP_NO_MAP_SYNC=1.
    /// </summary>
    internal static unsafe class MapSync
    {
        private static readonly bool Disabled =
            Environment.GetEnvironmentVariable("IBMP_NO_MAP_SYNC") == "1";

        private const byte OpCells = 0, OpHello = 1;
        private const float TickInterval = 0.5f;
        private const float NoLoadSeconds = 10f;
        private const int MaxRuns = 1000, MaxId = 128, MaxCells = 1 << 20;

        private sealed class Area
        {
            public FogArea Fog;
            public string Id;
            public int Cells;
            public byte[] Known;   // one bit per cell: already sent to or received from the team
            public bool Dirty;     // cells were added: the picture needs a refresh
        }

        private static readonly List<Area> _areas = new List<Area>();
        private static readonly HashSet<string> _warned = new HashSet<string>();
        private static IntPtr _mgr, _loadMgr;
        private static int _loadFrame, _areaCount, _epoch, _next;
        private static float _seenAt, _nextTick;
        private static bool _ready, _linked, _logReceived, _badPacket;
        private static int _loads, _sentPackets, _sentCells, _recvPackets, _gained, _dropped, _hellos;

        /// <summary>Prefix of FogOfWarManager.Load. The cells are overwritten right after it, so they count from the next frame on.</summary>
        internal static void OnFogLoad(FogOfWarManager m)
        {
            if (m == null) return;
            _loadMgr = m.Pointer;
            _loadFrame = Time.frameCount;
            _ready = false;
            _linked = false;
            _loads++;
        }

        internal static void Tick()
        {
            try
            {
                if (Disabled || !CoopNet.IsRunning) { Reset(); _badPacket = false; return; }
                float now = Time.unscaledTime;
                if (now < _nextTick) return;
                _nextTick = now + TickInterval;

                var manager = FogOfWarManager.instance;
                if (manager == null) { Reset(); return; }
                if (manager.Pointer != _mgr)
                {
                    Reset();
                    _mgr = manager.Pointer;
                    _seenAt = Time.time;
                }
                if (!_ready)
                {
                    bool loaded = _loadMgr == _mgr;
                    if (loaded ? Time.frameCount <= _loadFrame : Time.time - _seenAt < NoLoadSeconds) return;
                    if (!loaded) MelonLogger.Msg($"[map] the game loaded no map file in {NoLoadSeconds:0} s: sharing what is there");
                    _ready = true;
                    _areaCount = -1;
                }
                var known = manager.areas;
                int count = known != null ? known.Count : 0;
                if (count != _areaCount) { _areaCount = count; Rebuild(); }

                bool linked = CoopNet.HasPeer && !CoopNet.IsLoopback && SaveSync.CampaignMatch;
                if (linked && (!_linked || _epoch != SaveSync.CampaignEpoch))
                {
                    _epoch = SaveSync.CampaignEpoch;
                    _logReceived = true;
                    Send(Packet(OpHello, SceneName()), -1);
                    SendFull(-1);
                }
                _linked = linked;
                if (linked) DiffPass();

                RefreshPictures();
            }
            catch (Exception e) { Warn("tick", e); }
        }

        private static void RefreshPictures()
        {
            foreach (var a in _areas)
            {
                if (!a.Dirty || a.Fog == null) continue;
                a.Dirty = false;
                a.Fog.LoadExploredData(a.Fog.pixels);   // copies the array onto itself and uploads the texture
            }
        }

        private static void Reset()
        {
            _areas.Clear();
            _mgr = IntPtr.Zero;
            _ready = false;
            _linked = false;
        }

        private static void Rebuild()
        {
            RefreshPictures();   // cells received since the last pass
            _areas.Clear();
            _linked = false;   // send and ask again: the new areas have had nothing yet
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var fog in UnityEngine.Object.FindObjectsOfType<FogArea>(true))
            {
                if (fog == null) continue;
                var pixels = fog.pixels;
                if (pixels == null || pixels.Length == 0 || pixels.Length % 8 != 0 || pixels.Length > MaxCells) continue;
                string id = fog.areaId;
                if (string.IsNullOrEmpty(id) || id.Length > MaxId || !ids.Add(id)) continue;
                _areas.Add(new Area { Fog = fog, Id = id, Cells = pixels.Length, Known = new byte[pixels.Length / 8] });
            }
        }

        // ---- cells ----

        private static byte* Data(FogArea fog, int cells)
        {
            if (fog == null) return null;
            var pixels = fog.pixels;
            if (pixels == null || pixels.Length != cells) return null;
            return (byte*)pixels.Pointer + 4 * IntPtr.Size;   // past the il2cpp array header
        }

        /// <summary>The explored state of 8 cells: bit i is set when byte i is 255.</summary>
        private static byte Mask(byte* data, int word)
        {
            ulong v = ((ulong*)data)[word];
            return v == 0 ? (byte)0 : (byte)(((v & 0x8080808080808080UL) * 0x0002040810204081UL) >> 56);
        }

        /// <summary>The areas being walked in, plus one other: an area can go inactive between a reveal and our pass.</summary>
        private static void DiffPass()
        {
            int extra = _areas.Count > 0 ? (_next = (_next + 1) % _areas.Count) : -1;
            for (int i = 0; i < _areas.Count; i++)
            {
                var a = _areas[i];
                if (a.Fog == null) continue;
                var target = a.Fog.visibilityTarget;
                if (i == extra || target != null && target.activeSelf) SendArea(a, false, -1);
            }
        }

        private static int SendArea(Area a, bool all, int peerId)
        {
            byte* data = Data(a.Fog, a.Cells);
            if (data == null) return 0;
            var runs = new List<(int Start, int Length)>();
            int start = -1, length = 0, cells = 0;
            for (int word = 0; word < a.Known.Length; word++)
            {
                int mask = Mask(data, word);
                if (!all) mask &= ~a.Known[word];
                if (mask == 0) continue;
                a.Known[word] |= (byte)mask;
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((mask & (1 << bit)) == 0) continue;
                    int cell = word * 8 + bit;
                    cells++;
                    if (start >= 0 && cell == start + length) { length++; continue; }
                    if (start >= 0) runs.Add((start, length));
                    start = cell;
                    length = 1;
                }
            }
            if (start < 0) return 0;
            runs.Add((start, length));

            string scene = SceneName();
            for (int first = 0; first < runs.Count; first += MaxRuns)
                Send(CellsPacket(scene, a.Id, a.Cells, runs, first, Math.Min(MaxRuns, runs.Count - first)), peerId);
            _sentCells += cells;
            return cells;
        }

        /// <summary>Everything explored here. peerId &gt;= 0 (host only) sends to that client alone.</summary>
        private static void SendFull(int peerId)
        {
            int cells = 0, areas = 0;
            foreach (var a in _areas)
            {
                // A full marks cells known: give the other clients the fresh ones first, or they would miss them.
                if (peerId >= 0) SendArea(a, false, -1);
                int n = SendArea(a, true, peerId);
                if (n > 0) { cells += n; areas++; }
            }
            MelonLogger.Msg($"[map] linked: sent {cells} cells in {areas} areas");
        }

        // ---- wire ----

        private static string SceneName() => SceneManager.GetActiveScene().name;

        private static NetDataWriter Packet(byte op, string scene)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.MapReveal);
            w.Put(op);
            w.Put(scene);
            return w;
        }

        private static NetDataWriter CellsPacket(string scene, string id, int cells,
                                                 List<(int Start, int Length)> runs, int first, int count)
        {
            var w = Packet(OpCells, scene);
            w.Put(id);
            w.Put(cells);
            w.Put((ushort)count);
            int end = 0;
            for (int i = first; i < first + count; i++)
            {
                PutVar(w, runs[i].Start - end);
                PutVar(w, runs[i].Length);
                end = runs[i].Start + runs[i].Length;
            }
            return w;
        }

        private static void Send(NetDataWriter w, int peerId)
        {
            CoopNet.SendMap(w, peerId);
            _sentPackets++;
        }

        private static void PutVar(NetDataWriter w, int value)
        {
            uint v = (uint)value;
            for (; v >= 0x80; v >>= 7) w.Put((byte)(v | 0x80));
            w.Put((byte)v);
        }

        private static bool TryVar(NetDataReader r, out int value)
        {
            value = 0;
            for (int shift = 0; shift < 28 && r.AvailableBytes > 0; shift += 7)
            {
                byte b = r.GetByte();
                value |= (b & 0x7F) << shift;
                if (b < 0x80) return true;
            }
            return false;
        }

        private static bool TryRead(NetDataReader r, out byte op, out string scene, out string id, out int cells,
                                    out List<(int Start, int Length)> runs)
        {
            id = null; cells = 0; runs = null;
            op = r.GetByte();
            scene = r.GetString();
            if (op == OpHello) return r.AvailableBytes == 0;
            if (op != OpCells) return false;
            id = r.GetString();
            cells = r.GetInt();
            int count = r.GetUShort();
            if (string.IsNullOrEmpty(id) || id.Length > MaxId || cells <= 0 || cells > MaxCells || count > MaxRuns) return false;
            runs = new List<(int, int)>(count);
            int end = 0;
            for (int i = 0; i < count; i++)
            {
                if (!TryVar(r, out int gap) || !TryVar(r, out int length)) return false;
                if (length <= 0 || gap > cells - end || length > cells - end - gap) return false;
                runs.Add((end + gap, length));
                end += gap + length;
            }
            return r.AvailableBytes == 0;
        }

        internal static void OnPacket(NetDataReader reader, int peerId, bool isHost)
        {
            if (Disabled) return;
            try
            {
                byte op; string scene, id; int cells; List<(int Start, int Length)> runs;
                bool ok;
                try { ok = TryRead(reader, out op, out scene, out id, out cells, out runs); }
                catch (Exception) { ok = false; op = 0; scene = id = null; cells = 0; runs = null; }   // truncated
                if (!ok)
                {
                    _dropped++;
                    if (!_badPacket) MelonLogger.Warning("[map] dropped a malformed map packet");
                    _badPacket = true;
                    return;
                }
                _recvPackets++;
                if (op == OpHello) _hellos++;
                else if (isHost) CoopNet.SendMap(CellsPacket(scene, id, cells, runs, 0, runs.Count), -1, peerId);

                if (!_ready || scene != SceneName()) { _dropped++; return; }
                if (op == OpHello)
                {
                    if (_linked) SendFull(isHost ? peerId : -1);
                    return;
                }

                var a = _areas.Find(x => x.Id == id);
                byte* data = a != null && a.Cells == cells ? Data(a.Fog, cells) : null;
                if (data == null) { _dropped++; return; }
                int gained = 0;
                foreach (var run in runs)
                    for (int c = run.Start; c < run.Start + run.Length; c++)
                    {
                        if (data[c] == 0) { data[c] = 255; gained++; }
                        a.Known[c >> 3] |= (byte)(1 << (c & 7));
                    }
                if (gained == 0) return;
                a.Dirty = true;
                _gained += gained;
                if (_logReceived) MelonLogger.Msg($"[map] received {gained} new cells from the team");
                _logReceived = false;
            }
            catch (Exception e) { Warn("receive", e); }
        }

        internal static void Warn(string action, Exception e)
        {
            string msg = $"[map] {action}: {e.Message}";
            if (_warned.Add(msg)) MelonLogger.Warning(msg);
        }

        /// <summary>Bench (AiTest mapfog). Scans the scene itself, so it also answers with the kill switch on.</summary>
        internal static Dictionary<string, object> Bench()
        {
            var areas = new List<Dictionary<string, object>>();
            int total = 0;
            foreach (var fog in UnityEngine.Object.FindObjectsOfType<FogArea>(true))
            {
                var pixels = fog != null ? fog.pixels : null;
                if (pixels == null || pixels.Length % 8 != 0) continue;
                byte* data = Data(fog, pixels.Length);
                int cells = 0;
                uint hash = 2166136261;
                for (int word = 0; word < pixels.Length / 8; word++)
                {
                    byte mask = Mask(data, word);
                    hash = (hash ^ mask) * 16777619;
                    for (int m = mask; m != 0; m &= m - 1) cells++;
                }
                if (cells == 0) continue;
                total += cells;
                int shown = -1;
                try
                {
                    var tex = fog.maskTex;
                    int channel = tex.format == TextureFormat.Alpha8 ? 3 : 0;   // one byte of the r,g,b,a of each pixel
                    var colors = tex.GetPixels32();
                    if (colors.Length == pixels.Length)
                    {
                        shown = 0;
                        byte* t = (byte*)colors.Pointer + 4 * IntPtr.Size;
                        for (int i = 0; i < pixels.Length; i++) if (t[i * 4 + channel] != 0) shown++;
                    }
                }
                catch (Exception e) { Warn("mask texture", e); }
                var target = fog.visibilityTarget;
                areas.Add(new Dictionary<string, object>
                {
                    ["id"] = fog.areaId, ["active"] = target != null && target.activeSelf,
                    ["cells"] = cells, ["shown"] = shown, ["hash"] = hash.ToString("x8"),
                });
            }
            return new Dictionary<string, object>
            {
                ["ready"] = _ready, ["linked"] = _linked, ["loads"] = _loads,
                ["sentPackets"] = _sentPackets, ["sentCells"] = _sentCells, ["recvPackets"] = _recvPackets,
                ["gained"] = _gained, ["dropped"] = _dropped, ["hellos"] = _hellos,
                ["areas"] = areas, ["total"] = total,
            };
        }
    }
}
