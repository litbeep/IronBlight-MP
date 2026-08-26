using System.Collections.Generic;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Lightweight, diegetic-respecting co-op notices (join / leave). Messages fade in a small stack at
    /// the top-center of the screen and expire on their own — no persistent HUD. Rendered from
    /// ModEntry.OnGUI on the main thread; Push() is safe to call from packet handlers (also main thread).
    /// </summary>
    internal static class CoopMessages
    {
        private const float LifeSeconds = 5f;
        private const float FadeSeconds = 1f;
        private const int MaxShown = 4;

        private struct Note { public string Text; public float ExpireAt; }
        private static readonly List<Note> _notes = new List<Note>();

        private static GUIStyle _style;

        public static void Push(string text)
        {
            // Newest at the top of the stack; cap the backlog.
            _notes.Insert(0, new Note { Text = text, ExpireAt = Time.time + LifeSeconds });
            if (_notes.Count > MaxShown) _notes.RemoveRange(MaxShown, _notes.Count - MaxShown);
            MelonLoader.MelonLogger.Msg("[coop] " + text);
        }

        public static void Clear() => _notes.Clear();

        public static void OnGUI()
        {
            if (_notes.Count == 0) return;

            if (_style == null)
            {
                // Object-initializer form (Il2CppInterop has no GUIStyle copy-constructor). Text is white;
                // we tint + fade via GUI.color at draw time rather than mutating the style each frame.
                _style = new GUIStyle
                {
                    alignment = TextAnchor.MiddleLeft,
                    fontSize = 18,
                    fontStyle = FontStyle.Bold,
                    wordWrap = false,
                    normal = { textColor = Color.white }
                };
            }

            float now = Time.time;
            const float rowH = 26f;
            float w = 480f;
            float x = 28f;                                          // left margin
            float y = (Screen.height - _notes.Count * rowH) * 0.5f; // vertically centered block

            for (int i = 0; i < _notes.Count; i++)
            {
                Note n = _notes[i];
                float remaining = n.ExpireAt - now;
                if (remaining <= 0f) continue;

                float alpha = remaining < FadeSeconds ? (remaining / FadeSeconds) : 1f;

                var rect = new Rect(x, y, w, 28f);
                Color prev = GUI.color;
                // Shadow for legibility over bright scenes, then the tinted text (style text is white,
                // GUI.color tints + fades it).
                GUI.color = new Color(0f, 0f, 0f, 0.7f * alpha);
                GUI.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), n.Text, _style);
                GUI.color = new Color(1f, 0.92f, 0.6f, alpha);
                GUI.Label(rect, n.Text, _style);
                GUI.color = prev;

                y += rowH;
            }

            // Drop fully-expired notes (do this after drawing so indices stay stable above).
            for (int i = _notes.Count - 1; i >= 0; i--)
                if (_notes[i].ExpireAt <= now) _notes.RemoveAt(i);
        }
    }
}
