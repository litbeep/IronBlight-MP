using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Host-side record of the persistent marks made since the host's scene load (bullet holes, wall blood, explosion
    /// marks, bullet impacts, gib blood decals), replayed to a client right after a catch-up load (rejoin). Decals are
    /// runtime-only (not in the save), so a client that loads the host save has none of them. The raw outgoing packets
    /// are kept and fed back through the normal receive handlers, with <see cref="Replaying"/> set so the handlers
    /// skip sound / particle effects. Cleared on host scene change, host load and session end.
    /// Kill switch: IBMP_NO_VISUAL_REPLAY=1.
    /// </summary>
    internal static class VisualHistory
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_VISUAL_REPLAY") == "1";

        /// <summary>True while a recorded packet is being applied: handlers keep the mark but skip sound and particles.</summary>
        internal static bool Replaying { get; private set; }

        private const int Cap = 6000, ChunkBytes = 200 * 1024, ApplyPerTick = 150;
        private const float ApplyTimeout = 30f;
        private const byte SubDecal = 3;   // GibSync.SubDecal

        private static readonly List<byte[]> _log = new List<byte[]>();
        private static bool _capWarned;

        // client
        private static readonly List<byte[]> _incoming = new List<byte[]>();
        private static List<byte[]> _pending;
        private static int _pendingPos, _pendingOk, _pendingFail;
        private static float _pendingAt;
        private static string _lastResult = "none";

        // ---- record (host only, never throws) ----

        internal static void Record(NetDataWriter w)
        {
            if (Disabled || w == null || w.Length < 1) return;
            try
            {
                if (!CoopNet.IsRunning || !CoopNet.IsHost) return;
                var d = w.CopyData();
                if (IsPersistentMark(d)) Add(d);
            }
            catch (Exception e) { MelonLogger.Warning("[visreplay] record threw: " + e.Message); }
        }

        internal static void Record(byte[] d)
        {
            if (Disabled || d == null || d.Length < 1) return;
            try
            {
                if (!CoopNet.IsRunning || !CoopNet.IsHost) return;
                if (IsPersistentMark(d)) Add((byte[])d.Clone());
            }
            catch (Exception e) { MelonLogger.Warning("[visreplay] record threw: " + e.Message); }
        }

        private static bool IsPersistentMark(byte[] d)
        {
            switch ((PacketType)d[0])
            {
                case PacketType.SurfaceDecal:
                case PacketType.WallBloodDecal:
                case PacketType.ExplosionDecal:
                case PacketType.BulletImpacts:
                    return true;
                case PacketType.Gib:
                    return d.Length > 1 && d[1] == SubDecal;
                default:
                    return false;
            }
        }

        private static void Add(byte[] d)
        {
            _log.Add(d);
            if (_log.Count > Cap)
            {
                _log.RemoveAt(0);
                if (!_capWarned) { _capWarned = true; MelonLogger.Warning($"[visreplay] history hit {Cap} packets - dropping the oldest"); }
            }
        }

        internal static void Clear()
        {
            if (_log.Count > 0) MelonLogger.Msg($"[visreplay] history cleared ({_log.Count} packets)");
            _log.Clear(); _capWarned = false;
        }

        // ---- host: send ----

        internal static void SendReplay(int peerId)
        {
            if (Disabled) return;
            try
            {
                // Rested gib chunks ride at the end: GibSync's own resend (roster request) lands during the rejoin load
                // and is wiped by it, so a catch-up needs them again once the client's world is settled.
                var all = new List<byte[]>(_log);
                all.AddRange(GibSync.RestedPackets());
                if (all.Count == 0) { MelonLogger.Msg("[visreplay] nothing to replay"); return; }
                var chunks = new List<List<byte[]>>();
                var cur = new List<byte[]>(); int bytes = 0;
                foreach (var d in all)
                {
                    if (d.Length > ushort.MaxValue) continue;
                    if (bytes + d.Length > ChunkBytes && cur.Count > 0) { chunks.Add(cur); cur = new List<byte[]>(); bytes = 0; }
                    cur.Add(d); bytes += d.Length + 2;
                }
                if (cur.Count > 0) chunks.Add(cur);
                int total = 0;
                for (int i = 0; i < chunks.Count; i++)
                {
                    var w = new NetDataWriter();
                    w.Put((byte)PacketType.VisualReplay);
                    w.Put(i); w.Put(chunks.Count); w.Put(chunks[i].Count);
                    foreach (var d in chunks[i]) w.PutBytesWithLength(d);
                    CoopNet.SendToPeer(peerId, w);
                    total += chunks[i].Count;
                }
                MelonLogger.Msg($"[visreplay] sent {total} packets in {chunks.Count} chunk(s) to peer {peerId}");
            }
            catch (Exception e) { MelonLogger.Warning("[visreplay] send threw: " + e.Message); }
        }

        // ---- client: receive + apply ----

        internal static void OnReplay(NetDataReader r)
        {
            if (Disabled) return;
            try
            {
                int index = r.GetInt(), chunkCount = r.GetInt(), n = r.GetInt();
                if (n < 0 || n > Cap || chunkCount < 1 || chunkCount > Cap) { MelonLogger.Warning($"[visreplay] bad chunk header {index}/{chunkCount} n={n}"); return; }
                if (index == 0) _incoming.Clear();
                for (int i = 0; i < n; i++) _incoming.Add(r.GetBytesWithLength());
                if (index == chunkCount - 1)
                {
                    _pending = new List<byte[]>(_incoming); _incoming.Clear();
                    _pendingPos = _pendingOk = _pendingFail = 0; _pendingAt = Time.realtimeSinceStartup;
                    MelonLogger.Msg($"[visreplay] received {_pending.Count} packets - applying once the world is settled");
                }
            }
            catch (Exception e) { MelonLogger.Warning("[visreplay] receive threw: " + e.Message); }
        }

        internal static void Tick()
        {
            if (!CoopNet.IsRunning)
            {
                if (_log.Count > 0 || _pending != null || _incoming.Count > 0) { _log.Clear(); _incoming.Clear(); _pending = null; _capWarned = false; }
                return;
            }
            if (_pending == null) return;
            if (Time.realtimeSinceStartup - _pendingAt > ApplyTimeout)
            {
                _lastResult = $"dropped {_pending.Count - _pendingPos} of {_pending.Count} (world never settled in {ApplyTimeout:0}s)";
                MelonLogger.Warning("[visreplay] " + _lastResult);
                _pending = null; return;
            }
            if (!ChangeLog.WorldSettled) return;
            Replaying = true;
            try
            {
                int end = Math.Min(_pending.Count, _pendingPos + ApplyPerTick);
                for (; _pendingPos < end; _pendingPos++)
                {
                    try { PacketRouter.DispatchFromHost(_pending[_pendingPos]); _pendingOk++; }
                    catch (Exception ex) { _pendingFail++; MelonLogger.Warning("[visreplay] apply threw: " + ex.Message); }
                }
            }
            finally { Replaying = false; }
            if (_pendingPos >= _pending.Count)
            {
                _lastResult = $"applied {_pendingOk} of {_pending.Count}, failed {_pendingFail}";
                MelonLogger.Msg("[visreplay] " + _lastResult);
                _pending = null;
            }
        }

        // ---- bench ----

        internal static Dictionary<string, object> Bench()
        {
            var d = new Dictionary<string, object> { ["disabled"] = Disabled, ["host"] = CoopNet.IsHost };
            if (CoopNet.IsHost)
            {
                int sd = 0, wb = 0, ex = 0, imp = 0, gib = 0;
                foreach (var p in _log)
                {
                    switch ((PacketType)p[0])
                    {
                        case PacketType.SurfaceDecal: sd++; break;
                        case PacketType.WallBloodDecal: wb++; break;
                        case PacketType.ExplosionDecal: ex++; break;
                        case PacketType.BulletImpacts: imp++; break;
                        case PacketType.Gib: gib++; break;
                    }
                }
                d["recorded"] = _log.Count;
                d["surfaceDecal"] = sd; d["wallBlood"] = wb; d["explosion"] = ex; d["impacts"] = imp; d["gibDecal"] = gib;
            }
            else
            {
                d["pending"] = _pending == null ? 0 : _pending.Count - _pendingPos;
                d["lastReplay"] = _lastResult;
            }
            int proj = 0;
            try
            {
                foreach (var dp in UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.Universal.DecalProjector>())
                    if (dp != null && dp.gameObject.activeInHierarchy) proj++;
            }
            catch (Exception e) { d["decalProjectorsError"] = e.Message; }
            d["decalProjectors"] = proj;
            return d;
        }
    }
}
