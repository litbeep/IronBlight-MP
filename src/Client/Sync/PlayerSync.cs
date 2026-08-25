using System.Collections.Generic;
using UnityEngine;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// Remote-player presence (docs/coop-sync-design.md §1). The local player stays the real
// game singleton; each *remote* player is a lightweight network-driven avatar ("doll") —
// never a second Player. For now the doll is a red capsule placeholder; a real character
// model comes later.

namespace IronBlightMP.Sync
{
    internal static class PlayerSync
    {
        private sealed class Avatar
        {
            public GameObject Go;
            public Vector3 TargetPos;
            public float TargetYaw;
        }

        private static readonly Dictionary<int, Avatar> _avatars = new Dictionary<int, Avatar>();
        private static float _lastSend;
        private const float SendInterval = 0.05f; // ~20 Hz

        // Debug: broadcast a synthetic orbiting position instead of the real one, so the
        // remote capsule moves on its own and smoothness can be judged in a *focused* window
        // (a single-machine test can only focus one window at a time). IBMP_DEMO_WALK=1.
        private static readonly bool DemoWalk =
            System.Environment.GetEnvironmentVariable("IBMP_DEMO_WALK") == "1";

        /// <summary>Broadcast the local player's transform (throttled). Call every frame.</summary>
        public static void Tick()
        {
            var p = Player.instance;
            if (p == null) return; // not in-game (menu/loading)

            if (Time.time - _lastSend < SendInterval) return;
            _lastSend = Time.time;

            var t = p.transform;
            Vector3 pos = t.position;
            float yaw = t.eulerAngles.y;

            if (DemoWalk)
            {
                float ang = Time.time; // ~1 rad/s
                pos = t.position + new Vector3(Mathf.Cos(ang) * 3f, 0f, Mathf.Sin(ang) * 3f);
                yaw = ang * Mathf.Rad2Deg;
            }

            CoopNet.SendLocalTransform(pos.x, pos.y, pos.z, yaw);
        }

        /// <summary>Apply a received remote transform, spawning the avatar on first sight.</summary>
        public static void ApplyRemoteTransform(int key, float x, float y, float z, float yaw)
        {
            // Only track/spawn avatars while in-game; a doll made at the menu would be
            // destroyed by the next scene load and never come back.
            if (Player.instance == null) return;

            Avatar a;
            if (!_avatars.TryGetValue(key, out a))
            {
                a = new Avatar { Go = CreateDoll(key) };
                _avatars[key] = a;
                MelonLogger.Msg($"[sync] spawned remote avatar for peer {key}");
            }
            a.TargetPos = new Vector3(x, y, z);
            a.TargetYaw = yaw;
        }

        /// <summary>Smoothly move avatars toward their latest targets. Call every frame.</summary>
        public static void UpdateAvatars()
        {
            float dt = Time.deltaTime;
            foreach (var a in _avatars.Values)
            {
                if (a.Go == null) continue;
                var tr = a.Go.transform;
                tr.position = Vector3.Lerp(tr.position, a.TargetPos, dt * 12f);
                tr.rotation = Quaternion.Slerp(tr.rotation, Quaternion.Euler(0f, a.TargetYaw, 0f), dt * 12f);
            }
        }

        /// <summary>Destroy all avatars — call on scene load so they respawn in the new scene.</summary>
        public static void ClearAvatars()
        {
            foreach (var a in _avatars.Values)
                if (a.Go != null) UnityEngine.Object.Destroy(a.Go);
            _avatars.Clear();
        }

        private static GameObject CreateDoll(int key)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "IBMP_RemotePlayer_" + key;

            // Don't let the avatar's collider shove the local player around.
            var col = go.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.Destroy(col);

            // The primitive ships with the built-in Standard shader, which this game's URP
            // pipeline can't render (mesh casts a shadow but the surface is invisible). Give
            // it a URP shader — Unlit = a flat, bright, always-visible debug marker.
            var rend = go.GetComponent<Renderer>();
            if (rend != null)
            {
                var shader = Shader.Find("Universal Render Pipeline/Unlit")
                          ?? Shader.Find("Universal Render Pipeline/Lit");
                if (shader != null)
                {
                    var mat = new Material(shader);
                    mat.SetColor("_BaseColor", Color.red); // URP color property
                    mat.color = Color.red;                 // fallback (_Color)
                    rend.material = mat;
                }
                else
                {
                    MelonLogger.Warning("[sync] no URP shader found for avatar — it may be invisible");
                }
            }

            return go;
        }
    }
}
