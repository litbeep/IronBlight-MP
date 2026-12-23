using Il2Cpp;
using Il2CppTMPro;
using UnityEngine;
using UnityEngine.UI;
using UObject = UnityEngine.Object;

namespace IronBlightMP.UI
{
    /// <summary>Building blocks of the co-op overlays (ReviveMeter, DownedScreen).</summary>
    internal static class UiParts
    {
        internal static readonly Color Shadow = new Color(0f, 0f, 0f, 0.7f); // the offset copy behind a label

        /// <summary>A non-interactive overlay canvas (1920x1080 reference) that survives scene loads, fully transparent.</summary>
        internal static GameObject NewCanvas(string name, int order, out CanvasGroup group)
        {
            var go = new GameObject(name);
            try
            {
                UObject.DontDestroyOnLoad(go);
                var canvas = go.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = order;
                var scaler = go.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);
                scaler.matchWidthOrHeight = 0.5f;
                group = go.AddComponent<CanvasGroup>();
                group.blocksRaycasts = false;
                group.interactable = false;
                group.alpha = 0f;
                return go;
            }
            catch
            {
                UObject.Destroy(go);
                throw;
            }
        }

        internal static RectTransform Node(string name, Transform parent, float w, float h, Vector2 pos)
        {
            var go = new GameObject(name);
            var rt = go.AddComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.sizeDelta = new Vector2(w, h);
            rt.anchoredPosition = pos;
            return rt;
        }

        internal static Image Picture(string name, Transform parent, float w, float h, Color colour)
        {
            var img = Node(name, parent, w, h, Vector2.zero).gameObject.AddComponent<Image>();
            img.color = colour;
            img.raycastTarget = false;
            return img;
        }

        internal static RawImage Raw(string name, Transform parent, float w, float h, Texture tex)
        {
            var img = Node(name, parent, w, h, Vector2.zero).gameObject.AddComponent<RawImage>();
            img.texture = tex;
            img.raycastTarget = false;
            return img;
        }

        internal static TextMeshProUGUI Label(string name, Transform parent, float w, float h, Vector2 pos, float size, Color colour)
        {
            var tmp = Node(name, parent, w, h, pos).gameObject.AddComponent<TextMeshProUGUI>();
            tmp.fontSize = size;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = colour;
            tmp.raycastTarget = false;
            return tmp;
        }

        /// <summary>The game's UI font (Molot), or null while there is no Interaction yet.</summary>
        internal static TMP_FontAsset GameFont()
        {
            var interaction = Interaction.instance;
            return interaction != null && interaction.itemName != null ? interaction.itemName.font : null;
        }

        /// <summary>The game's heart/ECG health sprite, or null while there is no Player yet.</summary>
        internal static Sprite HeartSprite()
        {
            var player = Player.instance;
            return player != null && player.backpackHealthRenderer != null ? player.backpackHealthRenderer.sprite : null;
        }

        internal static bool BackpackOpen()
        {
            var inv = InventoryUI.instance;
            return inv != null && inv.isBackpackToggled;
        }
    }
}
