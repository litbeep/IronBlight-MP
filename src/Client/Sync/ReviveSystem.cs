using UnityEngine;
using UnityEngine.InputSystem;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// Co-op revive (docs/coop-sync-design.md §9). When a teammate is downed ([[DownedState]]), a
// standing player walks up and HOLDS the interact key to revive them; a circle fills as they hold.
//
// Flow: the downed player broadcasts PlayerDowned(true). The other player, if close enough and
// holding the key, accumulates progress; at 100% it sends PlayerRevive to the downed peer, who
// runs DownedState.Revive() and broadcasts PlayerDowned(false).

namespace IronBlightMP.Sync
{
    internal static class ReviveSystem
    {
        // Is the REMOTE teammate currently downed (so we can revive them)?
        private static bool _remoteDowned;

        /// <summary>Whether the remote teammate is currently downed.</summary>
        public static bool RemoteDowned => _remoteDowned;

        /// <summary>Clear all revive state (call on scene (re)load).</summary>
        public static void Reset() { _remoteDowned = false; _progress = 0f; }

        private static float _progress;         // 0..1 revive hold progress
        private const float ReviveSeconds = 3f; // hold time to revive
        private const float ReviveRange = 3f;   // metres from the downed teammate

        // Revive is held with the interact key. Iron Blight's interact is 'E'; change here if needed.
        private static readonly Key InteractKey = Key.E;

        /// <summary>Local player's downed state changed — tell the peer.</summary>
        public static void NotifyLocalDowned(bool downed) => CoopNet.SendDowned(downed);

        /// <summary>Peer reported their downed state.</summary>
        public static void ApplyRemoteDowned(bool downed)
        {
            _remoteDowned = downed;
            if (!downed) _progress = 0f;
            PlayerSync.SetAvatarsDowned(downed); // grey out / restore the teammate avatar
            MelonLogger.Msg($"[revive] remote teammate {(downed ? "is DOWN — hold " + InteractKey + " near them to revive" : "revived")}");

            // If we're already down too, the whole party is down → game over.
            if (downed && DownedState.IsDowned) DownedState.TriggerGameOver();
        }

        /// <summary>Reviver logic — call every frame. Returns nothing; drives _progress.</summary>
        public static void Tick()
        {
            // Can't revive if there's no downed teammate, or WE are downed ourselves.
            if (!_remoteDowned || DownedState.IsDowned || Player.instance == null) { _progress = 0f; return; }

            Vector3 me = Player.instance.transform.position;
            if (!PlayerSync.TryGetNearestAvatarPos(me, out Vector3 downedPos)) { _progress = 0f; return; }

            bool inRange = (downedPos - me).sqrMagnitude <= ReviveRange * ReviveRange;
            var kb = Keyboard.current;
            bool holding = inRange && kb != null && kb[InteractKey].isPressed;

            if (!holding) { _progress = 0f; return; }

            _progress += Time.deltaTime / ReviveSeconds;
            if (_progress >= 1f)
            {
                _progress = 0f;
                CoopNet.SendRevive();  // tell the downed peer to get up
                _remoteDowned = false; // optimistic; the peer's PlayerDowned(false) confirms
                PlayerSync.SetAvatarsDowned(false);
                MelonLogger.Msg("[revive] revive complete — teammate up");
            }
        }

        // ---- Filling-circle indicator (IMGUI). Drawn while reviving. ----

        private static Texture2D _ring;   // static ring background
        private static Texture2D _fill;   // radial fill, rebuilt as progress changes
        private static float _fillBuiltAt = -1f;
        private const int Size = 96;

        public static void OnGUI()
        {
            if (_progress <= 0f) return;
            EnsureTextures();

            float x = (Screen.width - Size) * 0.5f;
            float y = (Screen.height - Size) * 0.5f + 60f; // a little below centre
            var rect = new UnityEngine.Rect(x, y, Size, Size);

            GUI.DrawTexture(rect, _ring);
            if (Mathf.Abs(_progress - _fillBuiltAt) > 0.02f) BuildFill(_progress);
            GUI.DrawTexture(rect, _fill);

            GUI.Label(new UnityEngine.Rect(x - 40f, y + Size + 2f, Size + 80f, 20f),
                      "Reviving " + Mathf.RoundToInt(_progress * 100f) + "%");
        }

        private static void EnsureTextures()
        {
            if (_ring == null)
            {
                _ring = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
                _ring.hideFlags = HideFlags.HideAndDontSave;
                PaintRing(_ring, 0f, new Color(1f, 1f, 1f, 0.25f)); // faint full ring backdrop
            }
            if (_fill == null)
            {
                _fill = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
                _fill.hideFlags = HideFlags.HideAndDontSave;
                BuildFill(_progress);
            }
        }

        private static void BuildFill(float progress)
        {
            PaintRing(_fill, progress, new Color(0.4f, 0.85f, 1f, 0.95f));
            _fillBuiltAt = progress;
        }

        // Paint a ring (annulus) into tex, filled clockwise from the top for `progress` of the way.
        // progress<=0 with a full-alpha color paints the whole ring (used for the backdrop when 1f).
        private static void PaintRing(Texture2D tex, float progress, Color color)
        {
            int s = Size; float c = s * 0.5f;
            float rOuter = c - 2f, rInner = c - 12f;
            float rOut2 = rOuter * rOuter, rIn2 = rInner * rInner;
            bool full = progress <= 0f;
            var clear = new Color(0f, 0f, 0f, 0f);
            for (int py = 0; py < s; py++)
            {
                for (int px = 0; px < s; px++)
                {
                    float dx = px - c, dy = py - c;
                    float d2 = dx * dx + dy * dy;
                    bool inRing = d2 <= rOut2 && d2 >= rIn2;
                    bool on = inRing;
                    if (inRing && !full)
                    {
                        // angle clockwise from top (12 o'clock), 0..1
                        float ang = Mathf.Atan2(dx, dy);            // 0 at top, +clockwise
                        float frac = (ang < 0f ? ang + 2f * Mathf.PI : ang) / (2f * Mathf.PI);
                        on = frac <= progress;
                    }
                    tex.SetPixel(px, py, on ? color : clear);
                }
            }
            tex.Apply(false);
        }
    }
}
