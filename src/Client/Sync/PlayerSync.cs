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
            // Send FEET position, not the transform origin: the player's transform sits at the
            // CharacterController centre (~1 m up), which would leave the doll (feet at its root)
            // floating. Drop to the bottom of the controller so remote avatars stand on the ground.
            Vector3 pos = t.position;
            var cc = p.GetComponent<CharacterController>();
            if (cc != null)
                pos.y += (cc.center.y - cc.height * 0.5f) * t.lossyScale.y;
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

            // Hide the teammate only when we KNOW they're in a different scene (their avatar
            // respawns when we're co-located again). "Unknown" during the connect window counts as
            // together, so we don't wrongly clear the avatar before the scene exchange completes.
            if (SceneSync.Apart) { ClearAvatars(); return; }

            var pos = new Vector3(x, y, z);
            Avatar a;
            if (!_avatars.TryGetValue(key, out a))
            {
                a = new Avatar { Go = CreateDoll(key) };
                _avatars[key] = a;
                // Snap to the first known position so it doesn't slide in from the world origin.
                a.Go.transform.position = pos;
                a.Go.transform.rotation = Quaternion.Euler(0f, yaw, 0f);
                MelonLogger.Msg($"[sync] spawned remote avatar for peer {key}");
            }
            a.TargetPos = pos;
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

        /// <summary>Collects all potential player targets (local player + remote avatar dolls).</summary>
        /// <summary>Nearest remote-avatar position to <paramref name="from"/>. False if no avatars.</summary>
        public static bool TryGetNearestAvatarPos(Vector3 from, out Vector3 pos)
        {
            pos = Vector3.zero;
            float best = float.MaxValue;
            foreach (var a in _avatars.Values)
            {
                if (a.Go == null) continue;
                float d = (a.Go.transform.position - from).sqrMagnitude;
                if (d < best) { best = d; pos = a.Go.transform.position; }
            }
            return best < float.MaxValue;
        }

        /// <summary>Tint all remote avatars to signal a downed teammate (or restore their color).</summary>
        public static void SetAvatarsDowned(bool downed)
        {
            Color c = downed ? new Color(0.5f, 0.5f, 0.5f) : Color.clear; // clear = restore per-peer hue
            foreach (var kv in _avatars)
            {
                var go = kv.Value.Go;
                if (go == null) continue;
                Color tint = downed ? c : ColorForPeer(kv.Key);
                foreach (var r in go.GetComponentsInChildren<Renderer>(true))
                {
                    if (r.material == null) continue;
                    r.material.SetColor("_BaseColor", tint);
                    r.material.color = tint;
                }
            }
        }

        public static void PopulatePlayerTargets(List<Transform> targets)
        {
            targets.Clear();
            // A DOWNED player is incapacitated and shouldn't draw aggro — enemies should retarget
            // to the standing teammate. Skip the local player if we're down, and skip the remote
            // avatar(s) if that teammate is down.
            if (Player.instance != null && !DownedState.IsDowned)
            {
                targets.Add(Player.instance.transform);
            }
            if (!ReviveSystem.RemoteDowned)
            {
                foreach (var a in _avatars.Values)
                {
                    if (a.Go != null)
                    {
                        var body = a.Go.transform.Find("Body");
                        targets.Add(body != null ? body : a.Go.transform);
                    }
                }
            }
        }

        // The remote avatar is a primitive humanoid (body capsule + head sphere), not a clone of
        // the game's own body. Iron Blight is first-person and has NO usable third-person body to
        // borrow: "oldBody" is a gutted stub (null mesh & material) and "Death Anim" is the real
        // rigged model but it's coupled to the game's death sequence (cloning it snapped the view
        // and faded the screen to black). A real character model belongs in a custom AssetBundle
        // (as SkyCoop does); until then this primitive silhouette is robust, always-visible, and
        // unblocks position/animation/other sync work.

        private static GameObject CreateDoll(int key)
        {
            // Root we drive over the network; the visible parts hang beneath it.
            var root = new GameObject("IBMP_RemotePlayer_" + key);
            root.tag = "Player";
            if (Player.instance != null) root.layer = Player.instance.gameObject.layer;

            var color = ColorForPeer(key);
            // Body: a capsule ~1.8 m tall, centered ~0.9 m up so its feet sit at the root origin
            // (the received transform is the remote player's feet position).
            var body = MakePart(PrimitiveType.Capsule, root.transform,
                                 localPos: new Vector3(0f, 0.9f, 0f),
                                 localScale: new Vector3(0.5f, 0.9f, 0.5f), color: color, isTrigger: true);
            body.name = "Body";
            body.tag = "Player";
            if (Player.instance != null) body.layer = Player.instance.gameObject.layer;

            // Head: a sphere on top.
            var head = MakePart(PrimitiveType.Sphere, root.transform,
                                 localPos: new Vector3(0f, 1.9f, 0f),
                                 localScale: new Vector3(0.45f, 0.45f, 0.45f), color: color, isTrigger: true);
            head.name = "Head";
            head.tag = "Player";
            if (Player.instance != null) head.layer = Player.instance.gameObject.layer;

            return root;
        }

        // Distinct-but-stable color per peer so multiple remote players are tellable apart.
        private static Color ColorForPeer(int key)
        {
            float hue = (key * 0.61803398875f) % 1f; // golden-ratio hue spacing
            return Color.HSVToRGB(hue, 0.6f, 1f);
        }

        private static GameObject MakePart(PrimitiveType type, Transform parent,
                                           Vector3 localPos, Vector3 localScale, Color color, bool isTrigger = false)
        {
            var go = GameObject.CreatePrimitive(type);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = localScale;

            // Trigger collider: doesn't block local player or shove anything, but triggers NPC perception.
            var col = go.GetComponent<Collider>();
            if (col != null)
            {
                if (isTrigger) col.isTrigger = true;
                else UnityEngine.Object.Destroy(col);
            }

            // Primitives ship with the built-in Standard shader, which this game's URP pipeline
            // can't render (mesh casts a shadow but the surface is invisible). Use URP Unlit so the
            // avatar is always visible regardless of the dark scene lighting.
            var rend = go.GetComponent<Renderer>();
            if (rend != null)
            {
                var shader = Shader.Find("Universal Render Pipeline/Unlit")
                          ?? Shader.Find("Universal Render Pipeline/Lit");
                if (shader != null)
                {
                    var mat = new Material(shader);
                    mat.SetColor("_BaseColor", color); // URP color property
                    mat.color = color;                 // fallback (_Color)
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
