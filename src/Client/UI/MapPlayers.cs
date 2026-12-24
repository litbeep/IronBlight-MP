using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using UnityEngine;
using UObject = UnityEngine.Object;

namespace IronBlightMP.UI
{
    /// <summary>
    /// Teammates on the paper map: the game's own player arrow in the color they picked in the lobby (PlayerColors). A camera looks straight down on the level and draws
    /// only the map layer, so an icon at a player's world position is at the right place on every map. Outside the shown map it stays
    /// at the edge; a small mark above or below it says that the teammate is higher or lower; it blinks while they
    /// are downed. Nothing is sent. Kill switch: IBMP_NO_MAP_PLAYERS=1.
    /// </summary>
    internal static class MapPlayers
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_MAP_PLAYERS") == "1";

        private const float HeightOn = 2.5f, HeightOff = 2f;   // metres
        private const float Shown = 0.7f;   // the paper shows about 0.8 of the camera's picture, from the middle to the torn edge
        private const float BelowCamera = 10f;

        private sealed class Icon
        {
            public GameObject Go;
            public SpriteRenderer Arrow, Edge, Mark;
            public int Level;        // -1 lower, 0 same height, 1 higher
            public int Color = -1;
            public bool Pinned, Down, Town;
        }

        private static readonly Dictionary<int, Icon> _icons = new Dictionary<int, Icon>();
        private static readonly List<int> _gone = new List<int>();
        private static readonly HashSet<int> _seen = new HashSet<int>();
        private static Sprite _mark;
        private static bool _town;   // the whole town's map is unfolded: the game has a larger player icon for it
        private static GameObject _map;
        private static Camera _camera;
        private static float _nextLook;
        private static readonly List<SpriteRenderer> _own = new List<SpriteRenderer>();   // our arrows, for the area maps and the town
        private static int _ownColor;
        private static int _errors;

        internal static void LateTick()
        {
            if (Disabled) return;
            try { Tick(); }
            catch (Exception e)
            {
                if (_errors++ < 5) MelonLogger.Warning("[map] teammates: " + e);
            }
        }

        private static void Tick()
        {
            var player = Player.instance;
            if (!CoopNet.IsRunning) { if (_icons.Count > 0) Clear(); TintOwn(player); return; }
            var camera = player != null && !SceneSync.Apart ? MapCamera() : null;

            _seen.Clear();
            if (camera != null)
                foreach (var mate in PlayerSync.Teammates())
                {
                    var icon = IconFor(mate.Key);
                    if (icon == null) break;
                    _seen.Add(mate.Key);
                    int color = PlayerColors.Of(mate.Key);
                    if (color != icon.Color)
                    {
                        icon.Color = color;
                        icon.Edge = Paint(icon.Arrow, color >= 0 ? color : 1);
                        icon.Mark.color = icon.Arrow.color;
                    }
                    Place(icon, camera, mate.Position, mate.Yaw, mate.Position.y - player.transform.position.y, mate.Down);
                }

            TintOwn(player);
            _gone.Clear();
            foreach (var kv in _icons) if (!_seen.Contains(kv.Key)) _gone.Add(kv.Key);
            foreach (int key in _gone) Remove(key);
        }

        /// <summary>Colors an arrow. The game's thin outline is enough for its red, not for white on explored ground: the others get
        /// a wider black edge, the same sprite larger and behind. Returns it, null for red.</summary>
        private static SpriteRenderer Paint(SpriteRenderer arrow, int color)
        {
            arrow.color = PlayerColors.Palette[color];
            var old = arrow.transform.Find("IBMP_Edge");
            var edge = old != null ? old.GetComponent<SpriteRenderer>() : null;
            if (color == 0)
            {
                if (edge != null) UObject.Destroy(edge.gameObject);
                return null;
            }
            if (edge != null) return edge;
            var go = new GameObject("IBMP_Edge");
            go.layer = arrow.gameObject.layer;
            go.transform.SetParent(arrow.transform, false);
            go.transform.localScale = Vector3.one * 1.4f;
            edge = go.AddComponent<SpriteRenderer>();
            edge.sprite = arrow.sprite;
            edge.sharedMaterial = arrow.sharedMaterial;
            edge.sortingLayerID = arrow.sortingLayerID;
            edge.sortingOrder = arrow.sortingOrder - 1;
            edge.color = Color.black;
            return edge;
        }

        /// <summary>Our own arrow in our own color; red again after the session.</summary>
        private static void TintOwn(Player player)
        {
            int color = CoopNet.IsRunning ? Mathf.Max(PlayerColors.Mine, 0) : 0;
            if (_own.Count > 0 && _own[0] == null) { _own.Clear(); _ownColor = 0; }   // a new level has new ones
            if (player == null || color == _ownColor) return;
            if (_own.Count == 0)
                foreach (var i in player.GetComponentsInChildren<MapIcon>(true))
                {
                    if (i.iconPrefab == null || !i.iconPrefab.name.StartsWith("PlayerIcon", StringComparison.Ordinal)) continue;
                    var arrow = i.iconInstance != null ? i.iconInstance.GetComponentInChildren<SpriteRenderer>(true) : null;
                    if (arrow == null) { _own.Clear(); return; }   // made in its Start: next frame
                    _own.Add(arrow);
                }
            if (_own.Count == 0) return;
            foreach (var arrow in _own) if (arrow != null) Paint(arrow, color);
            _ownColor = color;
        }

        private static void Place(Icon icon, Camera camera, Vector3 pos, float yaw, float height, bool down)
        {
            var view = camera.transform;
            // by hand: the camera objects are scaled, which InverseTransformPoint would include
            var origin = view.position;
            var at = Quaternion.Inverse(view.rotation) * (pos - origin);
            float half = camera.orthographicSize * Shown, halfWide = half * camera.aspect;
            float x = Mathf.Clamp(at.x, -halfWide, halfWide), y = Mathf.Clamp(at.y, -half, half);
            icon.Pinned = x != at.x || y != at.y;
            icon.Down = down;
            // Cutscene cameras draw every layer: keep it up at the map, never at the teammate's feet.
            icon.Go.transform.SetPositionAndRotation(origin + view.rotation * new Vector3(x, y, BelowCamera), Quaternion.Euler(0f, yaw, 0f));
            icon.Arrow.enabled = !down || Time.unscaledTime % 0.8f < 0.5f;
            if (icon.Edge != null) icon.Edge.enabled = icon.Arrow.enabled;

            float limit = icon.Level == 0 ? HeightOn : HeightOff;
            icon.Level = height > limit ? 1 : height < -limit ? -1 : 0;
            icon.Mark.enabled = icon.Level != 0 && !_town && icon.Arrow.enabled;   // across the town the ground itself goes up and down
            if (!icon.Mark.enabled) return;
            // upright on the paper, whatever way the teammate looks. The camera's picture is upside down on it.
            var size = icon.Arrow.bounds.size;
            float beside = Mathf.Max(size.x, size.z) * 0.62f;
            var mark = icon.Mark.transform;
            mark.SetPositionAndRotation(origin + view.rotation * new Vector3(x, y - icon.Level * beside, BelowCamera),
                view.rotation * Quaternion.Euler(0f, 0f, icon.Level > 0 ? 180f : 0f));
        }

        /// <summary>The camera of the map on the paper: the whole town's while that is unfolded, else the current area's.</summary>
        private static Camera MapCamera()
        {
            if (_map != null && _map.activeInHierarchy && _camera != null && Time.unscaledTime < _nextLook) return _camera;
            _nextLook = Time.unscaledTime + 0.25f;
            GameObject map = null;
            var world = WorldMap.instance;
            if (world != null && world.OveralMap != null && world.OveralMap.activeInHierarchy) map = world.OveralMap;
            else
            {
                var manager = MapManager.instance;
                var areas = manager != null ? manager.mapObjects : null;
                for (int i = 0; areas != null && i < areas.Count; i++)
                    if (areas[i] != null && areas[i].activeInHierarchy) { map = areas[i]; break; }
            }
            if (map == null) { _map = null; return _camera = null; }
            if (map != _map || _camera == null)
            {
                _map = map;
                _town = world != null && map == world.OveralMap;
                _camera = map.GetComponentInChildren<Camera>(true);
            }
            return _camera != null && _camera.orthographic ? _camera : null;
        }

        private static Icon IconFor(int key)
        {
            if (_icons.TryGetValue(key, out var icon) && icon.Go != null)
            {
                if (icon.Town == _town) return icon;
                Remove(key);
            }
            MapIcon own = null;   // the player has two, and only the one for the area maps is marked isPlayer
            foreach (var i in Player.instance.GetComponentsInChildren<MapIcon>(true))
                if (i.isPlayer != _town && i.iconPrefab != null) { own = i; break; }
            if (own == null) return null;

            var go = UObject.Instantiate(own.iconPrefab);
            try
            {
                go.name = "IBMP_MapIcon_" + key;
                foreach (var mesh in go.GetComponentsInChildren<MeshRenderer>(true)) mesh.enabled = false;   // on a world layer
                var arrow = go.GetComponentInChildren<SpriteRenderer>(true);
                if (arrow == null) throw new InvalidOperationException("the player's icon has no sprite");
                arrow.sortingOrder--;   // your own arrow stays on top

                var markGo = new GameObject("Height");
                markGo.layer = arrow.gameObject.layer;
                markGo.transform.SetParent(go.transform, false);
                var mark = markGo.AddComponent<SpriteRenderer>();
                mark.sharedMaterial = arrow.sharedMaterial;
                mark.sortingLayerID = arrow.sortingLayerID;
                mark.sortingOrder = arrow.sortingOrder;
                mark.sprite = _mark != null ? _mark : _mark = MarkSprite();
                markGo.transform.localScale = Vector3.one * (Mathf.Max(arrow.bounds.size.x, arrow.bounds.size.z) * 0.5f);
                mark.enabled = false;

                icon = new Icon { Go = go, Town = _town, Arrow = arrow, Mark = mark };
                _icons[key] = icon;
                return icon;
            }
            catch
            {
                UObject.Destroy(go);
                throw;
            }
        }

        /// <summary>A white triangle with a dark edge, one unit wide, pointing up.</summary>
        private static Sprite MarkSprite()
        {
            const int n = 16;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float wide = (n - 1 - y) * 0.5f, off = Mathf.Abs(x - (n - 1) * 0.5f);
                    bool inside = off <= wide, edge = off > wide - 2f || y < 2;
                    tex.SetPixel(x, y, !inside ? Color.clear : edge ? Color.black : Color.white);
                }
            tex.Apply();
            tex.filterMode = FilterMode.Point;
            tex.hideFlags = HideFlags.HideAndDontSave;
            var sprite = Sprite.Create(tex, new Rect(0f, 0f, n, n), new Vector2(0.5f, 0.5f), n);
            sprite.hideFlags = HideFlags.HideAndDontSave;
            return sprite;
        }

        private static void Remove(int key)
        {
            if (_icons.TryGetValue(key, out var icon) && icon.Go != null) UObject.Destroy(icon.Go);
            _icons.Remove(key);
        }

        private static void Clear()
        {
            foreach (var icon in _icons.Values) if (icon.Go != null) UObject.Destroy(icon.Go);
            _icons.Clear();
        }

        /// <summary>Bench (AiTest mapplayers).</summary>
        internal static Dictionary<string, object> Bench()
        {
            var rows = new List<object>();
            foreach (var kv in _icons)
            {
                if (kv.Value.Go == null) continue;
                var at = kv.Value.Go.transform;
                rows.Add(new Dictionary<string, object>
                {
                    ["peer"] = kv.Key, ["x"] = Math.Round(at.position.x, 2), ["y"] = Math.Round(at.position.y, 2), ["z"] = Math.Round(at.position.z, 2),
                    ["yaw"] = Math.Round(at.eulerAngles.y, 1), ["pinned"] = kv.Value.Pinned, ["color"] = kv.Value.Color, ["level"] = kv.Value.Level, ["down"] = kv.Value.Down,
                    ["drawn"] = kv.Value.Arrow.enabled, ["mark"] = kv.Value.Mark.enabled,
                });
            }
            return new Dictionary<string, object>
            {
                ["disabled"] = Disabled, ["map"] = _map != null ? _map.name : null, ["town"] = _town, ["icons"] = rows, ["own"] = _own.Count > 0 && _own[0] != null ? _ownColor : 0, ["errors"] = _errors,
            };
        }
    }
}
