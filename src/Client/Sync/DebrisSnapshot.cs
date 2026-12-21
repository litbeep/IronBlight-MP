using System;
using System.Collections.Generic;
using Il2Cpp;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Host-side snapshot of the spent casings and dropped magazines lying in the scene, sent to a client right after a
    /// catch-up load (rejoin). Casings/mags are runtime-only and spawn from the doll's gun with velocities, so they cannot
    /// be replayed from the live packets; instead the settled poses are scanned and the client spawns each one asleep.
    /// Objects are recognised by name: the root is "&lt;resolved prefab name&gt;(Clone)" for the prefabs EjectionSync
    /// resolves (one per CasingType plus the normal/extended magazine). Kill switch: IBMP_NO_DEBRIS_REPLAY=1.
    /// </summary>
    internal static class DebrisSnapshot
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_DEBRIS_REPLAY") == "1";

        private const byte KindMag = 100, KindMagExt = 101;
        private const int MaxCasings = 400, MaxMags = 100, ChunkBytes = 200 * 1024, EntryBytes = 29, ApplyPerTick = 25;
        private const float ApplyTimeout = 30f, MuteSeconds = 1f;

        private struct Item { public byte Kind; public Vector3 Pos; public Quaternion Rot; }

        // client
        private static readonly List<Item> _incoming = new List<Item>();
        private static List<Item> _pending;
        private static int _pendingPos, _pendingOk;
        private static float _pendingAt;
        private static string _lastResult = "none";
        private static readonly List<AudioSource> _muted = new List<AudioSource>();
        private static float _unmuteAt;

        // ---- scan (both sides) ----

        /// <summary>Scene casings/mags: kind, pose of the Rigidbody (it sits on a child, the root stays at the spawn point).</summary>
        private static List<Item> Scan()
        {
            var casings = new List<Item>(); var mags = new List<Item>();
            EjectionSync.DiscoverAllPrefabs();
            // Match by the physics body's MESH: once spawned, the game unparents a casing's body ("Model", Rigidbody) to the
            // scene root and leaves the prefab root ("Empty Shell - Small Arms(Clone)") at the ejection point, so the root
            // name says nothing about where the casing lies (bench 2026-12-21).
            var meshes = new Dictionary<string, byte>();
            byte[] kinds = { (byte)EjectionSync.CasingType.Shotgun, (byte)EjectionSync.CasingType.Jammed, (byte)EjectionSync.CasingType.Pistol,
                             (byte)EjectionSync.CasingType.Rifle, KindMag, KindMagExt };
            foreach (var k in kinds)
            {
                var p = Resolve(k);
                if (p == null) continue;
                var prb = p.GetComponentInChildren<Rigidbody>(true);
                string m = MeshName(prb != null ? prb.gameObject : p);
                if (m != null && !meshes.ContainsKey(m)) meshes[m] = k;
            }
            if (meshes.Count == 0) return casings;

            var player = Player.instance != null ? Player.instance.transform : null;
            var cam = Camera.main != null ? Camera.main.transform : null;
            foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
            {
                if (rb == null) continue;
                var own = rb.GetComponent<MeshFilter>();   // the body's OWN mesh: an enemy root body would find its gun's mesh in children
                string m = own != null && own.sharedMesh != null ? own.sharedMesh.name : null;
                if (m == null || !meshes.TryGetValue(m, out byte kind)) continue;
                var t = rb.transform;
                if ((cam != null && t.IsChildOf(cam)) || (player != null && t.IsChildOf(player))) continue;   // held / first-person rig
                // World loot (ammo/magazine pickups) shares these meshes: anything saved or interactable is not debris.
                if (rb.GetComponentInParent<NPC>() != null) continue;
                if (rb.GetComponentInParent<InteractionObject>() != null || rb.GetComponentInParent<ObjectStateSave>() != null) continue;
                if (_samplePaths != null && _samplePaths.Count < 8) _samplePaths.Add($"{kind}:{PathOf(t)}");
                var it = new Item { Kind = kind, Pos = t.position, Rot = t.rotation };
                (kind >= KindMag ? mags : casings).Add(it);
            }
            if (casings.Count > MaxCasings) casings.RemoveRange(0, casings.Count - MaxCasings);
            if (mags.Count > MaxMags) mags.RemoveRange(0, mags.Count - MaxMags);
            casings.AddRange(mags);
            return casings;
        }

        private static List<string> _samplePaths;   // bench only

        private static string PathOf(Transform t)
        {
            string p = t.name;
            for (var x = t.parent; x != null; x = x.parent) p = x.name + "/" + p;
            return p;
        }

        private static string MeshName(GameObject go)
        {
            if (go == null) return null;
            var mf = go.GetComponent<MeshFilter>() ?? go.GetComponentInChildren<MeshFilter>(true);
            var mesh = mf != null ? mf.sharedMesh : null;
            return mesh != null ? mesh.name : null;
        }

        private static GameObject Resolve(byte kind) =>
            kind == KindMag ? EjectionSync.ResolveMagazinePrefab(false)
            : kind == KindMagExt ? EjectionSync.ResolveMagazinePrefab(true)
            : EjectionSync.ResolveCasingPrefab(kind);

        // ---- host: send ----

        internal static void Send(int peerId)
        {
            if (Disabled) return;
            try
            {
                var items = Scan();
                if (items.Count == 0) { MelonLogger.Msg("[debris] nothing to send"); return; }
                int per = Math.Max(1, ChunkBytes / EntryBytes);
                int chunks = (items.Count + per - 1) / per;
                for (int c = 0; c < chunks; c++)
                {
                    int start = c * per, n = Math.Min(per, items.Count - start);
                    var w = new NetDataWriter();
                    w.Put((byte)PacketType.DebrisSnapshot);
                    w.Put(c); w.Put(chunks); w.Put(n);
                    for (int i = start; i < start + n; i++)
                    {
                        var it = items[i];
                        w.Put(it.Kind);
                        w.Put(it.Pos.x); w.Put(it.Pos.y); w.Put(it.Pos.z);
                        w.Put(it.Rot.x); w.Put(it.Rot.y); w.Put(it.Rot.z); w.Put(it.Rot.w);
                    }
                    CoopNet.SendToPeer(peerId, w);
                }
                MelonLogger.Msg($"[debris] sent {items.Count} casings/mags in {chunks} chunk(s) to peer {peerId}");
            }
            catch (Exception e) { MelonLogger.Warning("[debris] send threw: " + e.Message); }
        }

        // ---- client: receive + apply ----

        internal static void OnSnapshot(NetDataReader r)
        {
            if (Disabled) return;
            try
            {
                int index = r.GetInt(), chunkCount = r.GetInt(), n = r.GetInt();
                if (n < 0 || n > 5000 || chunkCount < 1 || chunkCount > 1000) { MelonLogger.Warning($"[debris] bad chunk header {index}/{chunkCount} n={n}"); return; }
                if (index == 0) _incoming.Clear();
                for (int i = 0; i < n; i++)
                {
                    byte k = r.GetByte();
                    var pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                    var rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
                    _incoming.Add(new Item { Kind = k, Pos = pos, Rot = rot });
                }
                if (index == chunkCount - 1)
                {
                    _pending = new List<Item>(_incoming); _incoming.Clear();
                    _pendingPos = _pendingOk = 0; _pendingAt = Time.realtimeSinceStartup;
                    MelonLogger.Msg($"[debris] received {_pending.Count} casings/mags - applying once the world is settled");
                }
            }
            catch (Exception e) { MelonLogger.Warning("[debris] receive threw: " + e.Message); }
        }

        internal static void Tick()
        {
            if (_muted.Count > 0 && Time.realtimeSinceStartup >= _unmuteAt)
            {
                foreach (var a in _muted) { try { if (a != null) a.mute = false; } catch { } }
                _muted.Clear();
            }
            if (!CoopNet.IsRunning)
            {
                if (_pending != null || _incoming.Count > 0) { _incoming.Clear(); _pending = null; }
                return;
            }
            if (_pending == null) return;
            if (Time.realtimeSinceStartup - _pendingAt > ApplyTimeout)
            {
                _lastResult = $"dropped {_pending.Count - _pendingPos} of {_pending.Count} (world never settled in {ApplyTimeout:0}s)";
                MelonLogger.Warning("[debris] " + _lastResult);
                _pending = null; return;
            }
            if (!ChangeLog.WorldSettled) return;
            int end = Math.Min(_pending.Count, _pendingPos + ApplyPerTick);
            for (; _pendingPos < end; _pendingPos++)
            {
                try { if (Spawn(_pending[_pendingPos])) _pendingOk++; }
                catch (Exception ex) { MelonLogger.Warning("[debris] spawn threw: " + ex.Message); }
            }
            if (_pendingPos >= _pending.Count)
            {
                _lastResult = $"applied {_pendingOk} of {_pending.Count}";
                MelonLogger.Msg("[debris] " + _lastResult);
                _pending = null;
            }
        }

        private static bool Spawn(Item it)
        {
            var template = Resolve(it.Kind);
            if (template == null) return false;
            var go = UnityEngine.Object.Instantiate(template, it.Pos, it.Rot);
            if (go == null) return false;
            go.SetActive(true);
            var rb = go.GetComponentInChildren<Rigidbody>();
            if (rb != null)
            {
                rb.transform.SetPositionAndRotation(it.Pos, it.Rot);   // the body sits on a child of the root
                rb.isKinematic = false; rb.useGravity = true;
                rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero;
                rb.Sleep();   // stays physical: a kick wakes it
            }
            foreach (var a in go.GetComponentsInChildren<AudioSource>())
                if (a != null) { a.mute = true; _muted.Add(a); }
            _unmuteAt = Time.realtimeSinceStartup + MuteSeconds;
            if (it.Kind >= KindMag) EjectionSync.TrackMagazine(go); else EjectionSync.TrackCasing(go);
            return true;
        }

        // ---- bench ----

        internal static Dictionary<string, object> Bench()
        {
            var d = new Dictionary<string, object> { ["disabled"] = Disabled, ["host"] = CoopNet.IsHost };
            try
            {
                _samplePaths = new List<string>();
                List<Item> items;
                try { items = Scan(); d["samples"] = _samplePaths; } finally { _samplePaths = null; }
                var by = new Dictionary<string, int>();
                foreach (var it in items)
                {
                    string k = it.Kind == KindMag ? "mag" : it.Kind == KindMagExt ? "magExtended" : ((EjectionSync.CasingType)it.Kind).ToString();
                    by[k] = by.TryGetValue(k, out int c) ? c + 1 : 1;
                }
                d["scanned"] = items.Count;
                foreach (var kv in by) d["n_" + kv.Key] = kv.Value;
            }
            catch (Exception e) { d["scanError"] = e.Message; }
            d["pending"] = _pending == null ? 0 : _pending.Count - _pendingPos;
            d["lastApply"] = _lastResult;
            return d;
        }
    }
}
