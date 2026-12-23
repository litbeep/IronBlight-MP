using System;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;
using Il2CppTMPro;
using UnityEngine;
using UnityEngine.UI;
using IronBlightMP.Hooks;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using UObject = UnityEngine.Object;

namespace IronBlightMP.UI
{
    /// <summary>
    /// Screen side of the downed state: the pulsing message for the downed player, and for the teammate the beating
    /// heart over a downed player who called out, visible from anywhere.
    /// </summary>
    internal static class DownedScreen
    {
        public static void LateTick()
        {
            Message.LateTick();
            Marker.LateTick();
        }

        internal static Dictionary<string, object> Bench() => new Dictionary<string, object>
        {
            ["message"] = Message.Bench(),
            ["marker"] = Marker.Bench(),
        };

        private static class Message
        {
            private const float ScreenHeight = 0.27f;              // block centre, from the bottom
            private const float FadeIn = 0.5f, FadeOut = 0.3f;
            private const float CallingSeconds = 2f;

            private static GameObject _canvas;
            private static CanvasGroup _group, _pulse;
            private static RectTransform _title;
            private static readonly List<TextMeshProUGUI> _labels = new List<TextMeshProUGUI>();
            private static TextMeshProUGUI _call, _callShadow;
            private static TMP_FontAsset _font;
            private static float _alpha;
            private static string _line = "";
            private static bool _buildFailed, _logged;

            internal static void LateTick()
            {
                if (_buildFailed) return;
                try { Update(); }
                catch (Exception e)
                {
                    if (_logged) return;
                    _logged = true;
                    MelonLogger.Warning("[downed] message: " + e);
                }
            }

            private static void Update()
            {
                if (!CoopNet.IsRunning || DownedState.GameOver || MainMenu_Update_NoPauseFreeze.PersonalPauseActive)
                {
                    Hide();
                    return;
                }
                bool downed = DownedState.IsDowned;
                if (!downed && _alpha <= 0f) { Hide(); return; }

                if (_canvas == null) Build();
                if (!_canvas.activeSelf) _canvas.SetActive(true);
                if (_font == null)
                {
                    _font = UiParts.GameFont();
                    if (_font != null) foreach (var label in _labels) label.font = _font;
                }

                _alpha = Mathf.MoveTowards(_alpha, downed ? 1f : 0f, Time.unscaledDeltaTime / (downed ? FadeIn : FadeOut));
                _group.alpha = _alpha;

                float now = Time.unscaledTime;
                float wave = 0.5f + 0.5f * Mathf.Sin(now * 2f * Mathf.PI * 0.6f);
                _pulse.alpha = Mathf.Lerp(0.45f, 1f, wave);
                float scale = 1f + 0.03f * wave;
                _title.localScale = new Vector3(scale, scale, 1f);

                if (downed)
                {
                    string line = now - DownedState.CalledAt < CallingSeconds
                        ? "CALLING OUT..."
                        : "[" + ReviveSystem.InteractKey + "]  CALL OUT";
                    if (line != _line)
                    {
                        _line = line;
                        _call.text = line;
                        _callShadow.text = line;
                    }
                }
            }

            private static void Hide()
            {
                _alpha = 0f;
                if (_canvas != null && _canvas.activeSelf) _canvas.SetActive(false);
            }

            private static void Build()
            {
                try
                {
                    _canvas = UiParts.NewCanvas("IBMP_DownedMessage", 6, out _group);
                    var root = UiParts.Node("Root", _canvas.transform, 0f, 0f, Vector2.zero);
                    root.anchorMin = root.anchorMax = new Vector2(0.5f, ScreenHeight);

                    _labels.Clear();
                    var pulse = UiParts.Node("Pulse", root, 0f, 0f, Vector2.zero);
                    _pulse = pulse.gameObject.AddComponent<CanvasGroup>();
                    _title = UiParts.Node("Title", pulse, 0f, 0f, new Vector2(0f, 42f));
                    Line(_title, 0f, 58f, new Color(0.78f, 0.06f, 0.05f), "YOU ARE DOWNED");
                    Line(pulse, -12f, 30f, new Color(0.9f, 0.88f, 0.83f), "A PARTNER MUST REVIVE YOU");

                    var steady = UiParts.Node("Steady", root, 0f, 0f, Vector2.zero);
                    steady.gameObject.AddComponent<CanvasGroup>().alpha = 0.8f;
                    (_callShadow, _call) = Line(steady, -68f, 26f, Color.white, "");

                    _font = null;
                    _line = "";
                    _alpha = 0f;
                }
                catch
                {
                    _buildFailed = true;
                    if (_canvas != null) UObject.Destroy(_canvas);
                    _canvas = null;
                    throw;
                }
            }

            private static (TextMeshProUGUI, TextMeshProUGUI) Line(Transform parent, float y, float size, Color colour, string text)
            {
                var shadow = UiParts.Label("Shadow", parent, 900f, size * 1.4f, new Vector2(2f, y - 2f), size, UiParts.Shadow);
                var label = UiParts.Label("Text", parent, 900f, size * 1.4f, new Vector2(0f, y), size, colour);
                shadow.text = text;
                label.text = text;
                _labels.Add(shadow);
                _labels.Add(label);
                return (shadow, label);
            }

            internal static Dictionary<string, object> Bench() => new Dictionary<string, object>
            {
                ["visible"] = _canvas != null && _canvas.activeSelf,
                ["alpha"] = _alpha,
                ["text"] = _line,
            };
        }

        private static class Marker
        {
            private const float HeadHeight = 1.9f;                 // metres above the doll's feet
            private const float NearDistance = 3f, FarDistance = 50f;
            private const float NearSize = 36f, FarSize = 110f;    // heart height, reference px
            private const float BaseSize = 100f;                   // built at this height, then scaled
            private const float Margin = 0.06f;                    // of the screen, when clamped to its edge
            private const float FadeSeconds = 0.3f, ExpirySeconds = 1.5f;
            private const float BeatsPerSecond = 1.2f;

            // The heart's part of the sprite (the ECG line on both sides is left out).
            private const float U = 0.36f, V = 0.05f, UW = 0.26f, VH = 0.9f;

            private static GameObject _canvas;
            private static CanvasGroup _group;
            private static RectTransform _root;
            private static RawImage _heart, _outline;
            private static Vector3 _anchor;
            private static Vector2 _pos;
            private static float _fade, _expiry = 1f, _alpha, _beat, _size, _distance;
            private static bool _offScreen;
            private static bool _buildFailed, _logged;

            internal static void LateTick()
            {
                if (_buildFailed) return;
                try { Update(); }
                catch (Exception e)
                {
                    if (_logged) return;
                    _logged = true;
                    MelonLogger.Warning("[downed] marker: " + e);
                }
            }

            private static void Update()
            {
                bool blocked = !CoopNet.IsRunning || DownedState.IsDowned || SceneSync.Apart
                    || MainMenu_Update_NoPauseFreeze.PersonalPauseActive || Player.instance == null || UiParts.BackpackOpen();
                var cam = blocked ? null : Camera.main;
                if (cam == null) { Hide(); return; }

                float dt = Time.unscaledDeltaTime;
                float left = ReviveSystem.CalledUntil - Time.unscaledTime;
                bool called = ReviveSystem.RemoteDowned && left > 0f;
                bool show = called && !ReviveSystem.InReach;   // in reach the revive meter takes over
                if (!show && _fade <= 0f) { Hide(); return; }

                if (_canvas == null) Build();
                bool wasHidden = _fade <= 0f || !_canvas.activeSelf;
                if (!_canvas.activeSelf) _canvas.SetActive(true);
                FetchSprite();

                _fade = Mathf.MoveTowards(_fade, show ? 1f : 0f, dt / FadeSeconds);
                // Kept once the call ends: an expired marker stays faded, a cleared one fades from where it was.
                if (called) _expiry = Mathf.Clamp01(left / ExpirySeconds);
                if (ReviveSystem.RemoteDowned) _anchor = ReviveSystem.DownedPos + Vector3.up * HeadHeight;

                // A heartbeat: sharp rise, slow fall.
                _beat = Mathf.Repeat(_beat + BeatsPerSecond * dt, 1f);
                float fall = 1f - Mathf.Clamp01((_beat - 0.12f) / 0.6f);
                float pulse = _beat < 0.12f ? _beat / 0.12f : fall * fall;

                _alpha = _fade * _expiry * (0.75f + 0.25f * pulse);
                _group.alpha = _alpha;

                _distance = Vector3.Distance(cam.transform.position, _anchor);
                _size = Mathf.Lerp(NearSize, FarSize, Mathf.InverseLerp(NearDistance, FarDistance, _distance));
                float scale = _size / BaseSize * (1f + 0.18f * pulse);
                _root.localScale = new Vector3(scale, scale, 1f);

                Place(cam, wasHidden, dt);
            }

            private static void Place(Camera cam, bool snap, float dt)
            {
                var centre = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                var half = centre - new Vector2(Screen.width * Margin, Screen.height * Margin);

                // Behind the camera the projection is mirrored, so the direction is taken in camera space there.
                Vector3 local = cam.transform.InverseTransformPoint(_anchor);
                bool behind = local.z <= 0.1f;
                Vector2 v;
                if (behind)
                {
                    v = new Vector2(local.x, local.y);
                    if (v.sqrMagnitude < 0.0001f) v = new Vector2(0f, -1f);
                }
                else
                {
                    Vector3 sp = cam.WorldToScreenPoint(_anchor);
                    v = new Vector2(sp.x, sp.y) - centre;
                }

                float edge = Mathf.Min(half.x / Mathf.Max(Mathf.Abs(v.x), 0.0001f), half.y / Mathf.Max(Mathf.Abs(v.y), 0.0001f));
                _offScreen = behind || edge < 1f;
                if (_offScreen) v *= edge;

                Vector2 goal = centre + v;
                _pos = snap ? goal : Vector2.Lerp(_pos, goal, 1f - Mathf.Exp(-20f * dt));
                _root.position = new Vector3(_pos.x, _pos.y, 0f);
            }

            private static void Hide()
            {
                _fade = 0f;
                _alpha = 0f;
                _expiry = 1f;
                if (_canvas != null && _canvas.activeSelf) _canvas.SetActive(false);
            }

            // The sprite can be unloaded with its scene.
            private static void FetchSprite()
            {
                if (_heart.texture != null) return;
                var sprite = UiParts.HeartSprite();
                var tex = sprite != null ? sprite.texture : null;
                _heart.texture = tex;
                _outline.texture = tex;
                _heart.enabled = tex != null;   // a RawImage without a texture draws a white box
                _outline.enabled = tex != null;
            }

            private static void Build()
            {
                try
                {
                    _canvas = UiParts.NewCanvas("IBMP_DownedMarker", 4, out _group);
                    _root = UiParts.Node("Root", _canvas.transform, 0f, 0f, Vector2.zero);
                    float width = BaseSize * (UW * 512f) / (VH * 288f);
                    _outline = Heart("Outline", width * 1.12f, BaseSize * 1.12f, new Color(0f, 0f, 0f, 0.75f));
                    _heart = Heart("Heart", width, BaseSize, new Color(0.95f, 0.08f, 0.06f));
                    _fade = 0f;
                }
                catch
                {
                    _buildFailed = true;
                    if (_canvas != null) UObject.Destroy(_canvas);
                    _canvas = null;
                    throw;
                }
            }

            private static RawImage Heart(string name, float w, float h, Color colour)
            {
                var img = UiParts.Raw(name, _root, w, h, null);
                img.uvRect = new UnityEngine.Rect(U, V, UW, VH);
                img.color = colour;
                img.enabled = false;
                return img;
            }

            internal static Dictionary<string, object> Bench() => new Dictionary<string, object>
            {
                ["visible"] = _canvas != null && _canvas.activeSelf,
                ["alpha"] = _alpha,
                ["size"] = _size,
                ["pos"] = new[] { _pos.x, _pos.y },
                ["offScreen"] = _offScreen,
                ["distance"] = _distance,
                ["left"] = Mathf.Max(0f, ReviveSystem.CalledUntil - Time.unscaledTime),
            };
        }
    }
}
