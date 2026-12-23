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
    /// Hold-to-revive meter floating over the downed teammate: a worn plate with the game's heart/ECG sprite that
    /// fills as the key is held, and a prompt underneath in the game's font. State comes from ReviveSystem.
    /// </summary>
    internal static class ReviveMeter
    {
        private const float PlateW = 264f, PlateH = 156f;      // reference px (1920x1080)
        private const float HeartW = 220f, HeartH = 123.75f;   // the sprite's 16:9
        private const int TexW = 88, TexH = 52;
        private const float HeadHeight = 1.75f;                // metres above the doll's feet
        private const float WaitAlpha = 0.75f;
        private const float FlashSeconds = 0.15f, DoneHold = 0.6f, DoneFade = 0.4f;
        private const float DrainPerSecond = 2.5f;

        private static GameObject _canvas;
        private static CanvasGroup _group;
        private static RectTransform _root, _heart, _sweepRect;
        private static Image _dim, _fill, _sweep;
        private static TextMeshProUGUI _text, _shadow;
        private static Texture2D _plateTex, _scanTex;
        private static Sprite _sprite;
        private static TMP_FontAsset _font;

        private static float _alpha, _shown, _beat;
        private static Vector3 _anchor;
        private static Vector2 _pos;
        private static string _label = "";
        private static bool _buildFailed, _logged;

        public static void LateTick()
        {
            if (_buildFailed) return;
            try { Update(); }
            catch (Exception e)
            {
                if (_logged) return;
                _logged = true;
                MelonLogger.Warning("[revive] meter: " + e);
            }
        }

        private static void Update()
        {
            var cam = Blocked() ? null : Camera.main;
            if (cam == null) { Hide(); return; }

            float now = Time.unscaledTime;
            float dt = Time.unscaledDeltaTime;
            bool downed = ReviveSystem.RemoteDowned;
            float age = now - ReviveSystem.RevivedAt;
            bool done = !downed && age < DoneHold + DoneFade;
            bool holding = !done && ReviveSystem.Holding;
            bool waiting = downed && ReviveSystem.InReach;

            float target = done ? Mathf.Clamp01(1f - (age - DoneHold) / DoneFade)
                         : holding ? 1f
                         : waiting ? WaitAlpha : 0f;
            if (target <= 0f && _alpha <= 0f) { Hide(); return; }

            if (_canvas == null) Build();
            bool wasHidden = _alpha <= 0f || !_canvas.activeSelf;
            if (!_canvas.activeSelf) _canvas.SetActive(true);
            FetchAssets();

            _alpha = Mathf.MoveTowards(_alpha, target, 8f * dt);
            _group.alpha = _alpha;

            float progress = ReviveSystem.Progress;
            if (done) _shown = 1f;
            else _shown = progress >= _shown ? progress : Mathf.Max(progress, _shown - DrainPerSecond * dt);

            float hz = holding ? Mathf.Lerp(1f, 2.2f, progress) : 0.8f;
            _beat = Mathf.Repeat(_beat + hz * dt, 1f);
            float scale = done ? 1f : 1f + 0.04f * (0.5f - 0.5f * Mathf.Cos(_beat * 2f * Mathf.PI));
            _heart.localScale = new Vector3(scale, scale, 1f);

            Color colour;
            if (done) colour = Color.Lerp(Color.white, Color.green, age / FlashSeconds);
            else
            {
                float flicker = 0.9f + 0.1f * Mathf.Clamp01(Mathf.PerlinNoise(now * 14f, 0.37f));
                colour = HealthColour(_shown) * flicker;
                colour.a = 1f;
            }
            _fill.color = colour;
            _fill.fillAmount = _shown;

            if (_sweep.gameObject.activeSelf != holding) _sweep.gameObject.SetActive(holding);
            if (holding)
            {
                _sweepRect.anchoredPosition = new Vector2(HeartW * (_shown - 0.5f), 0f);
                _sweep.color = Color.Lerp(colour, Color.white, 0.6f);
            }

            if (target > 0f)
            {
                string key = "[" + ReviveSystem.InteractKey + "]  ";
                SetLabel(done ? "REVIVED" : key + (holding ? "REVIVING" : "REVIVE"));
            }

            if (downed && !done) _anchor = ReviveSystem.DownedPos + Vector3.up * HeadHeight;
            Place(cam, wasHidden, dt);
        }

        private static bool Blocked()
        {
            if (!CoopNet.IsRunning || DownedState.IsDowned || SceneSync.Apart) return true;
            if (MainMenu_Update_NoPauseFreeze.PersonalPauseActive || Player.instance == null) return true;
            return UiParts.BackpackOpen();
        }

        private static void Hide()
        {
            _alpha = 0f;
            _shown = 0f;
            if (_canvas != null && _canvas.activeSelf) _canvas.SetActive(false);
        }

        private static void Place(Camera cam, bool snap, float dt)
        {
            float w = Screen.width, h = Screen.height;
            Vector3 sp = cam.WorldToScreenPoint(_anchor);
            Vector2 goal = sp.z <= 0.1f
                ? new Vector2(w * 0.5f, h * 0.3f)
                : new Vector2(Mathf.Clamp(sp.x, w * 0.12f, w * 0.88f), Mathf.Clamp(sp.y, h * 0.14f, h * 0.86f));
            _pos = snap ? goal : Vector2.Lerp(_pos, goal, 1f - Mathf.Exp(-20f * dt));
            _root.position = new Vector3(_pos.x, _pos.y, 0f);
        }

        private static Color HealthColour(float p)
        {
            Color c = Color.Lerp(new Color(1f, 0f, 0f), new Color(1f, 0.45f, 0f), Step(0.25f, p));
            c = Color.Lerp(c, new Color(1f, 0.9f, 0.1f), Step(0.5f, p));
            return Color.Lerp(c, new Color(0f, 1f, 0f), Step(0.8f, p));
        }

        private static float Step(float edge, float p) => Mathf.Clamp01((p - edge) / 0.06f + 0.5f);

        private static void SetLabel(string label)
        {
            if (_label == label) return;
            _label = label;
            _text.text = label;
            _shadow.text = label;
        }

        // The game's sprite and font may not exist yet, and the sprite can be unloaded with its scene.
        private static void FetchAssets()
        {
            if (_sprite == null)
            {
                _sprite = UiParts.HeartSprite();
                bool has = _sprite != null;
                if (has) { _dim.sprite = _sprite; _fill.sprite = _sprite; }
                _dim.enabled = has;   // an Image without a sprite draws a white box
                _fill.enabled = has;
            }
            if (_font == null)
            {
                _font = UiParts.GameFont();
                if (_font != null) { _shadow.font = _font; _text.font = _font; }
            }
        }

        private static void Build()
        {
            try
            {
                _canvas = UiParts.NewCanvas("IBMP_ReviveMeter", 5, out _group);

                _root = UiParts.Node("Root", _canvas.transform, 0f, 0f, Vector2.zero);

                if (_plateTex == null) _plateTex = PlateTexture();
                UiParts.Raw("Plate", _root, PlateW, PlateH, _plateTex);

                _heart = UiParts.Node("Heart", _root, HeartW, HeartH, Vector2.zero);
                _dim = UiParts.Picture("Dim", _heart, HeartW, HeartH, new Color(0.5f, 0.62f, 0.5f, 0.22f));
                _dim.preserveAspect = true;
                _fill = UiParts.Picture("Fill", _heart, HeartW, HeartH, Color.green);
                _fill.preserveAspect = true;
                _fill.type = Image.Type.Filled;
                _fill.fillMethod = Image.FillMethod.Horizontal;
                _fill.fillOrigin = (int)Image.OriginHorizontal.Left;
                _fill.fillAmount = 0f;
                _sweep = UiParts.Picture("Sweep", _heart, 3f, HeartH * 0.9f, Color.white);
                _sweepRect = _sweep.rectTransform;
                _sweep.gameObject.SetActive(false);

                if (_scanTex == null) _scanTex = ScanlineTexture();
                var scan = UiParts.Raw("Scanlines", _root, PlateW - 24f, PlateH - 24f, _scanTex);
                scan.uvRect = new UnityEngine.Rect(0f, 0f, 1f, (PlateH - 24f) / 6f);

                float textY = -(PlateH * 0.5f + 26f);
                _shadow = UiParts.Label("Shadow", _root, 500f, 44f, new Vector2(2f, textY - 2f), 30f, UiParts.Shadow);
                _text = UiParts.Label("Text", _root, 500f, 44f, new Vector2(0f, textY), 30f, Color.white);

                _sprite = null;
                _font = null;
                _label = "";
                _dim.enabled = false;
                _fill.enabled = false;
                _alpha = 0f;
            }
            catch
            {
                _buildFailed = true; // don't leak a half-built canvas every frame
                if (_canvas != null) UObject.Destroy(_canvas);
                _canvas = null;
                throw;
            }
        }

        private static Texture2D NewTexture(int w, int h, TextureWrapMode wrap)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.filterMode = FilterMode.Point;
            tex.wrapMode = wrap;
            return tex;
        }

        // Worn monitor badge: clipped corners like the backpack slots, chipped light rim, grime, scratches.
        private static Texture2D PlateTexture()
        {
            const int cut = 7;
            const float alpha = 0.92f;
            var tex = NewTexture(TexW, TexH, TextureWrapMode.Clamp);
            var clear = new Color(0f, 0f, 0f, 0f);
            for (int y = 0; y < TexH; y++)
            {
                for (int x = 0; x < TexW; x++)
                {
                    int dx = Math.Min(x, TexW - 1 - x), dy = Math.Min(y, TexH - 1 - y);
                    int d = Math.Min(Math.Min(dx, dy), dx + dy - cut); // texels in from the outline
                    if (d < 0) { tex.SetPixel(x, y, clear); continue; }

                    float grain = 0.72f + 0.45f * ValueNoise(x / 5f, y / 5f) + 0.16f * Hash(x, y, 1);
                    float shade = grain * Mathf.Lerp(0.5f, 1f, Mathf.Clamp01(d / 12f));
                    var c = new Color(0.115f * shade, 0.102f * shade, 0.09f * shade, alpha);

                    if (d <= 1)
                    {
                        float chip = Hash(x / 3, y / 3, 2);
                        if (d == 0 && chip < 0.08f) { tex.SetPixel(x, y, clear); continue; }
                        if (chip > 0.22f)
                        {
                            float wear = (d == 0 ? 1f : 0.75f) * (0.75f + 0.5f * Hash(x, y, 3));
                            c = new Color(0.34f * wear, 0.31f * wear, 0.27f * wear, alpha);
                        }
                    }
                    else if (d == 2) c = new Color(c.r * 0.5f, c.g * 0.5f, c.b * 0.5f, alpha);

                    tex.SetPixel(x, y, c);
                }
            }

            for (int i = 0; i < 6; i++)
            {
                int x = 6 + (int)(Hash(i, 0, 4) * (TexW - 26));
                int y = 5 + (int)(Hash(i, 1, 4) * (TexH - 18));
                int len = 4 + (int)(Hash(i, 2, 4) * 9f);
                float slope = Hash(i, 3, 4) - 0.3f;
                for (int k = 0; k < len; k++)
                {
                    int py = y + Mathf.RoundToInt(k * slope);
                    if (py < 3 || py >= TexH - 3) continue;
                    tex.SetPixel(x + k, py, new Color(0.23f, 0.215f, 0.19f, alpha));
                }
            }
            tex.Apply(false);
            return tex;
        }

        private static Texture2D ScanlineTexture()
        {
            var tex = NewTexture(1, 3, TextureWrapMode.Repeat);
            tex.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.18f));
            tex.SetPixel(0, 1, new Color(0f, 0f, 0f, 0f));
            tex.SetPixel(0, 2, new Color(0f, 0f, 0f, 0f));
            tex.Apply(false);
            return tex;
        }

        // Own hash: UnityEngine.Random's state belongs to the game.
        private static float Hash(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + y * 668265263 + seed * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                return ((h ^ (h >> 16)) & 0xFFFF) / 65535f;
            }
        }

        private static float ValueNoise(float x, float y)
        {
            int ix = (int)x, iy = (int)y;
            float fx = x - ix, fy = y - iy;
            float a = Mathf.Lerp(Hash(ix, iy, 0), Hash(ix + 1, iy, 0), fx);
            float b = Mathf.Lerp(Hash(ix, iy + 1, 0), Hash(ix + 1, iy + 1, 0), fx);
            return Mathf.Lerp(a, b, fy);
        }

        internal static Dictionary<string, object> Bench()
        {
            var c = _fill != null ? _fill.color : Color.clear;
            return new Dictionary<string, object>
            {
                ["visible"] = _canvas != null && _canvas.activeSelf,
                ["alpha"] = _alpha,
                ["fill"] = _shown,
                ["colour"] = new[] { c.r, c.g, c.b },
                ["text"] = _label,
                ["pos"] = new[] { _pos.x, _pos.y },
                ["hasSprite"] = _sprite != null,
                ["hasFont"] = _font != null,
            };
        }
    }
}
