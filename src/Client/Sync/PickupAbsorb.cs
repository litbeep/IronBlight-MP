using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Peer-side replay of the vanilla pickup "absorb": instead of vanishing, a world item taken by a
    /// teammate flies into that teammate's doll over ~0.35 s (ease-in-out), then the caller's
    /// <c>finish</c> deactivates it. Main thread only. Fails open: any problem runs <c>finish</c> at once.
    /// Kill switch: IBMP_NO_PICKUP_ABSORB=1.
    /// </summary>
    internal static class PickupAbsorb
    {
        private static readonly bool Disabled =
            Environment.GetEnvironmentVariable("IBMP_NO_PICKUP_ABSORB") == "1";

        private const float Duration = 0.35f;
        private const float MaxDistance = 6f;
        private const float TorsoHeight = 1.0f;

        private sealed class Entry
        {
            public GameObject Go;
            public int PeerKey;
            public Action Finish;
            public Vector3 Start;
            public float T0;
            public List<Collider> Colliders = new List<Collider>();
            public List<Rigidbody> Bodies = new List<Rigidbody>();
        }

        private static readonly List<Entry> _active = new List<Entry>();

        public static void Begin(GameObject go, int peerKey, Action finish)
        {
            if (finish == null) finish = () => { };
            try
            {
                if (Disabled) { finish(); return; }
                if (go == null || !go.activeInHierarchy) { Log(go, peerKey, "item inactive"); finish(); return; }
                var doll = PlayerSync.FindAvatar(peerKey) ?? PlayerSync.FindAnyAvatar();
                if (doll == null) { Log(go, peerKey, "no doll"); finish(); return; }
                Vector3 torso = doll.transform.position + Vector3.up * TorsoHeight;
                float dist = Vector3.Distance(go.transform.position, torso);
                if (dist > MaxDistance) { Log(go, peerKey, $"too far ({dist:F1} m)"); finish(); return; }

                var e = new Entry { Go = go, PeerKey = peerKey, Finish = finish, Start = go.transform.position, T0 = Time.unscaledTime };
                foreach (var c in go.GetComponentsInChildren<Collider>(true))
                    if (c != null && c.enabled) { c.enabled = false; e.Colliders.Add(c); }
                foreach (var rb in go.GetComponentsInChildren<Rigidbody>(true))
                    if (rb != null && !rb.isKinematic) { rb.isKinematic = true; e.Bodies.Add(rb); }
                _active.Add(e);
                MelonLogger.Msg($"[absorb] begin '{go.name}' peer={peerKey} dist={dist:F2}");
            }
            catch (Exception ex)
            {
                MelonLogger.Warning("[absorb] begin threw: " + ex.Message);
                try { finish(); } catch { }
            }
        }

        public static void Tick()
        {
            if (_active.Count == 0) return;
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                var e = _active[i];
                try
                {
                    if (e.Go == null) { _active.RemoveAt(i); continue; } // destroyed: touch nothing
                    var doll = PlayerSync.FindAvatar(e.PeerKey) ?? PlayerSync.FindAnyAvatar();
                    float t = (Time.unscaledTime - e.T0) / Duration;
                    if (t >= 1f || doll == null || !e.Go.activeInHierarchy)
                    {
                        _active.RemoveAt(i);
                        Complete(e);
                        continue;
                    }
                    float eased = t * t * (3f - 2f * t);
                    Vector3 torso = doll.transform.position + Vector3.up * TorsoHeight;
                    e.Go.transform.position = Vector3.Lerp(e.Start, torso, eased);
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning("[absorb] tick threw: " + ex.Message);
                    _active.RemoveAt(i);
                    try { Complete(e); } catch { }
                }
            }
        }

        /// <summary>Finish one in-flight pickup before a save captures its world object.</summary>
        internal static void Finish(GameObject go)
        {
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                var entry = _active[i];
                if (entry.Go != go) continue;
                _active.RemoveAt(i);
                Complete(entry);
                return;
            }
        }

        /// <summary>Scene load / session end: finish every in-flight entry (only live objects are touched).</summary>
        public static void Clear()
        {
            if (_active.Count == 0) return;
            var list = _active.ToArray();
            _active.Clear();
            foreach (var e in list)
            {
                try { if (e.Go != null) Complete(e); }
                catch (Exception ex) { MelonLogger.Warning("[absorb] clear threw: " + ex.Message); }
            }
        }

        private static void Complete(Entry e)
        {
            try { e.Finish(); } catch (Exception ex) { MelonLogger.Warning("[absorb] finish threw: " + ex.Message); }
            foreach (var c in e.Colliders) { try { if (c != null) c.enabled = true; } catch { } }
            foreach (var rb in e.Bodies) { try { if (rb != null) rb.isKinematic = false; } catch { } }
        }

        private static void Log(GameObject go, int peerKey, string reason)
        {
            string n = go != null ? go.name : "(null)";
            MelonLogger.Msg($"[absorb] instant '{n}' peer={peerKey}: {reason}");
        }
    }
}
