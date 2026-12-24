using System;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;
using Il2CppTMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using IronBlightMP.Hooks;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using UObject = UnityEngine.Object;

namespace IronBlightMP.UI
{
    /// <summary>
    /// Co-op lobby panel cloned from DDOL Canvas/LoadGameMenu/Content.
    /// Players view (player slots 1-4) and Save File view: the host's three campaigns (CampaignSlots), each with its
    /// latest save, picked by clicking the row; Continue / New Campaign / Delete act on the picked one.
    /// A client only reads that the host's save is used.
    /// </summary>
    internal static class LobbyMenu
    {
        private const string TemplatePath = "Canvas/LoadGameMenu/Content";
        private const string NewGamePath = "Canvas/NewGameMenu/Content";
        private static GameObject _newGameContent;   // cached while the difficulty panel is open (no per-frame scene scan)
        private const string ButtonGridPath = "3d GUI/MainMenu/Button Grid";
        private const string LoadGameBtnPath = "3d GUI/MainMenu/Button Grid/Load Game";
        private const string PanelName = "IBMP_Lobby";

        private enum View { Players, Save }

        private sealed class RowRefs
        {
            public Transform Root;
            public Button Button;
            public GameObject Highlight;
            public Transform SlotName, SceneName, Date, PlayTime;
            public Image Arrow;   // the player's map color (Players view)
        }

        private static GameObject _panel;
        private static Transform _header;
        private static Transform _scaled;
        private static readonly List<RowRefs> _rows = new List<RowRefs>();
        private static GameObject _actionsRoot;

        // Players view buttons
        private static Button _btnStart;
        private static Button _btnInvite;
        private static Button _btnSaveFile;

        // Players view: the map color row
        private const string ColorsName = "IBMP_Colors";
        private static GameObject _colorsRoot;
        private static readonly List<(Button Button, Image Arrow, GameObject Mark)> _colors = new List<(Button, Image, GameObject)>();
        private static Sprite _arrowSprite;

        // Save view buttons
        private static Button _btnContinue;
        private static Button _btnNewCampaign;
        private static Button _btnDelete;
        private static Button _btnBack;

        private static bool _installed;
        private static bool _loggedInstall;
        private static bool _openPending;
        private static bool _newGameOpen;
        private static float _reopenAt = -1f;           // vanilla New Game / Modifiers X pressed: re-show the lobby at this time
        private static bool _wasActive;                 // CoopSession.Active last frame (invite / +connect_lobby opens the lobby)
        private static Transform _gridCache;            // main-menu Button Grid while the lobby is open
        private static readonly HashSet<int> _hookedExits = new HashSet<int>();
        private const string ModifiersPath = "Canvas/NewGameMenu/Modifiers";
        private static bool _inMainMenu;
        private static View _view = View.Players;
        private static float _nextRefresh;
        private static Button _armed;            // Delete / New Campaign waiting for its second click
        private static string _armedLabel;
        private static float _armedUntil;

        public static bool IsOpen => _panel != null && _panel.activeSelf;

        public static void OnScene(string sceneName)
        {
            _inMainMenu = sceneName == "MainMenu";
            if (_inMainMenu)
            {
                if (CoopSession.Active && !CoopSession.Disabled && !CoopSession.LeavingAtMenu)
                    _openPending = true;
            }
            else
            {
                _newGameOpen = false;
                _openPending = false;
                _reopenAt = -1f;
                Hide();   // the panel lives on the DontDestroyOnLoad canvas: never carry it into gameplay
            }
        }

        public static void OpenFromMainMenu()
        {
            if (CoopSession.Disabled) return;
            if (!CoopSession.Active)
                CoopSession.OpenLobbyAsHost();
            if (CoopSession.Active)
                Show();
        }

        public static void CloseAndLeave()
        {
            if (SaveSync.LoadInFlight) return;   // LeaveLobby refuses too; keep the panel and the session consistent
            Disarm();
            _newGameOpen = false;
            _openPending = false;
            CoopSession.LeaveLobby();
            Hide();
            RestoreButtonGrid();
        }

        public static void ShowSaveView()
        {
            if (!EnsureInstalled()) return;
            _view = View.Save;
            Disarm();
            CampaignSlots.ForgetInfo();   // a save made since the last look
            ApplyView();
            Refresh();
        }

        public static void ShowPlayersView()
        {
            if (!EnsureInstalled()) return;
            _view = View.Players;
            Disarm();
            ApplyView();
            Refresh();
        }

        public static void ClickStart()
        {
            if (!CoopNet.IsHost || !SaveSync.RedirectVerified) return;
            bool hasSave = false;
            try { hasSave = SaveSystem.IsThereSave(); } catch { }
            if (hasSave)
            {
                Hide();
                SaveDetours.CallOnContinue(true, viaDetour: true);
            }
            else
            {
                ClickNewCampaign();
            }
        }

        /// <summary>Adds a runtime listener (persistent vanilla handlers stay) to a New Game panel's X so a cancelled
        /// New Campaign returns to the lobby instead of the vanilla menu.</summary>
        private static void HookVanillaExit(Transform exit)
        {
            var b = exit != null ? exit.GetComponent<Button>() : null;
            if (b == null || !_hookedExits.Add(b.GetInstanceID())) return;
            MenuClone.OnClick(b, () => { if (_newGameOpen) _reopenAt = Time.realtimeSinceStartup + 0.4f; });
        }

        private static readonly string[] DifficultyButtons = { "Easy", "Medium", "Hard", "Very Hard" };   // index = game mode
        private static readonly string[] ModifierRows = { "Cassette", "Realistic Reload", "No Running While Reloading", "Sickness", "Iron Man", "Iron Sights" };   // as DifficultySync.ModKeys
        private static int _pickedMode = -1;

        /// <summary>The panel outlives the menu scene, but its difficulty buttons and toggles call the MainMenuCaller of the FIRST
        /// menu scene. Back at the menu that one is gone and the choice is lost, so remember it ourselves.</summary>
        private static void HookDifficultyButtons(Transform newGame)
        {
            foreach (var b in newGame.GetComponentsInChildren<Button>(true))
            {
                int mode = b == null ? -1 : Array.IndexOf(DifficultyButtons, b.name);
                if (mode < 0 || !_hookedExits.Add(b.GetInstanceID())) continue;
                MenuClone.OnClick(b, () => { if (_newGameOpen) _pickedMode = mode; });
            }
        }

        /// <summary>New Campaign: write the difficulty and modifiers the panels show into the campaign's folder.</summary>
        internal static void SaveNewGameChoice()
        {
            if (!_newGameOpen || _pickedMode < 0) return;
            byte? mods = null;
            var grid = MenuClone.Find(ModifiersPath)?.Find("Grid");
            if (grid != null)
            {
                byte bits = 0;
                bool all = true;
                for (int i = 0; i < ModifierRows.Length; i++)
                {
                    var toggle = grid.Find(ModifierRows[i] + "/Toggle")?.GetComponent<Toggle>();
                    if (toggle == null) all = false;
                    else if (toggle.isOn) bits |= (byte)(1 << i);
                }
                if (all) mods = bits;
            }
            DifficultySync.SaveChoice(_pickedMode, mods);
        }

        public static void ClickNewCampaign()
        {
            if (!CoopNet.IsHost || !SaveSync.RedirectVerified) return;
            var ng = MenuClone.Find(NewGamePath);
            if (ng == null)
            {
                MelonLogger.Warning("[lobby-ui] NewGameMenu/Content not found");
                return;
            }
            Hide();
            ng.gameObject.SetActive(true);
            _newGameContent = ng.gameObject;
            _newGameOpen = true;
            HookVanillaExit(ng.Find("Exit"));
            HookVanillaExit(MenuClone.Find(ModifiersPath)?.Find("Exit"));
            HookDifficultyButtons(ng);
            _pickedMode = -1;
        }

        private static void ClickContinueLatest()
        {
            if (!CoopNet.IsHost || !SaveSync.RedirectVerified) return;
            bool hasSave = false;
            try { hasSave = SaveSystem.IsThereSave(); } catch { }
            if (!hasSave) return;
            Hide();
            SaveDetours.CallOnContinue(true, viaDetour: true);
        }

        private static void ClickDeleteSave()
        {
            if (!CoopNet.IsHost || !SaveSync.RedirectVerified) return;
            if (!Confirm(_btnDelete, "Delete", "Confirm?")) return;
            int deleted = SaveSync.DeleteCoopSaves();
            MelonLogger.Msg($"[lobby-ui] deleted {deleted} co-op save file(s)");
            Refresh();
        }

        private static void ClickNewCampaignButton()
        {
            if (!CoopNet.IsHost || !SaveSync.RedirectVerified) return;
            if (CampaignSlots.Info(CampaignSlots.Selected).HasSave && !Confirm(_btnNewCampaign, "New Campaign", "Overwrite?")) return;
            ClickNewCampaign();
        }

        /// <summary>True on the second click within 3 s. The first shows <paramref name="ask"/> on the button.</summary>
        private static bool Confirm(Button b, string label, string ask)
        {
            bool second = _armed == b && Time.realtimeSinceStartup < _armedUntil;
            Disarm();
            if (second || b == null) return second;
            _armed = b;
            _armedLabel = label;
            _armedUntil = Time.realtimeSinceStartup + 3f;
            MenuClone.SetText(b.transform, ask);
            return false;
        }

        private static void Disarm()
        {
            if (_armed != null) MenuClone.SetText(_armed.transform, _armedLabel);
            _armed = null;
        }

        private static void ClickRow(int n)
        {
            if (_view != View.Save || !CoopNet.IsHost || !SaveSync.RedirectVerified || n > CampaignSlots.Count) return;
            Disarm();
            CampaignSlots.Select(n);
            Refresh();
        }

        /// <summary>The bench picked a campaign without a row click.</summary>
        public static void OnSlotChanged()
        {
            Disarm();
            if (IsOpen && _view == View.Save) Refresh();
        }

        /// <summary>Bench: "slot|scene|date|time" of every visible row, "|selected" on the highlighted one.</summary>
        public static List<string> RowTexts()
        {
            var texts = new List<string>();
            if (!IsOpen) return texts;
            static string Text(Transform t) => MenuClone.GetTmp(t)?.text ?? "";
            foreach (var r in _rows)
            {
                if (r.Root == null || !r.Root.gameObject.activeSelf) continue;
                texts.Add($"{Text(r.SlotName)}|{Text(r.SceneName)}|{Text(r.Date)}|{Text(r.PlayTime)}"
                    + (r.Highlight != null && r.Highlight.activeSelf ? "|selected" : ""));
            }
            return texts;
        }

        public static void Show()
        {
            if (!EnsureInstalled())
            {
                _openPending = true;
                return;
            }
            EnsureActionButtons();
            EnsureColors();
            _openPending = false;
            _view = View.Players;
            Disarm();
            CampaignSlots.ForgetInfo();
            _gridCache = MenuClone.Find(ButtonGridPath);
            if (_gridCache != null) _gridCache.gameObject.SetActive(false);
            if (_panel != null) _panel.SetActive(true);
            ApplyView();
            Refresh();
        }

        public static void Hide()
        {
            if (_panel != null) _panel.SetActive(false);
        }

        private static void RestoreButtonGrid()
        {
            _gridCache = null;
            var grid = MenuClone.Find(ButtonGridPath);
            if (grid != null) grid.gameObject.SetActive(true);
        }

        public static void Tick()
        {
            if (CoopSession.Disabled) return;

            if (_openPending && _inMainMenu && !SaveSync.LoadInFlight)
            {
                if (EnsureInstalled())
                    Show();
            }

            // 3: a Steam invite / +connect_lobby activates the session while we sit at the main menu.
            bool active = CoopSession.Active;
            if (active && !_wasActive && _inMainMenu && !IsOpen && !_newGameOpen) _openPending = true;
            _wasActive = active;

            // 4: the session ended underneath us (host left, net stopped): give the vanilla menu back.
            if (!active && (IsOpen || _newGameOpen))
            {
                _newGameOpen = false; _reopenAt = -1f;
                Hide();
                RestoreButtonGrid();
                return;
            }

            if (_newGameOpen && !_inMainMenu) { _newGameOpen = false; _reopenAt = -1f; }
            // 1: New Campaign cancelled with the vanilla X (Content or Modifiers). Their persistent handlers re-show
            // the Button Grid (with a deferred tween), so re-open after a short delay; Tick then keeps the grid hidden.
            if (_reopenAt > 0f && Time.realtimeSinceStartup >= _reopenAt)
            {
                _reopenAt = -1f; _newGameOpen = false;
                if (_inMainMenu) Show();
            }

            if (!IsOpen) return;
            if (SaveSync.LoadInFlight) { Hide(); _openPending = true; return; }   // re-opens if the load ends at the menu   // host pressed Start: the client's panel goes with the fade
            if (_gridCache != null && _gridCache.gameObject.activeSelf) _gridCache.gameObject.SetActive(false);

            EnsureActionButtons();
            EnsureColors();

            // ESC handling: in Save view goes Back; in Players view leaves lobby.
            try
            {
                var kb = Keyboard.current;
                if (kb != null && kb.escapeKey.wasPressedThisFrame)
                {
                    if (_view == View.Save) ShowPlayersView();
                    else CloseAndLeave();
                    return;
                }
            }
            catch { }

            float now = Time.realtimeSinceStartup;
            if (_armed != null && now >= _armedUntil) Disarm();

            if (now >= _nextRefresh)
            {
                _nextRefresh = now + 0.5f;
                Refresh();
            }
        }

        private static bool EnsureInstalled()
        {
            if (_installed && _panel != null) return true;
            var template = MenuClone.Find(TemplatePath);
            if (template == null || template.parent == null) return false;

            var existing = template.parent.Find(PanelName);
            if (existing != null)
            {
                _panel = existing.gameObject;
                CachePanelRefs(_panel.transform);
                _installed = true;
                EnsureActionButtons();
                return true;
            }

            try
            {
                var go = MenuClone.Clone(template.gameObject, template.parent, PanelName);
                if (go == null) return false;
                go.SetActive(false);
                _panel = go;

                var header = go.transform.Find("Header");
                if (header != null)
                {
                    header.gameObject.SetActive(true);
                    MenuClone.SetText(header, "Co-op");
                }

                var exit = go.transform.Find("Exit");
                if (exit != null)
                    MenuClone.OnClick(exit.GetComponent<Button>(), () =>
                    {
                        if (_view == View.Save) ShowPlayersView();
                        else CloseAndLeave();
                    });

                var scaled = go.transform.Find("Scaled");
                if (scaled != null)
                {
                    string[] icons = { "Image", "Image (1)", "Image (2)" };
                    for (int i = 0; i < icons.Length; i++)
                    {
                        var ic = scaled.Find(icons[i]);
                        if (ic != null) ic.gameObject.SetActive(false);
                    }

                    var grid = scaled.Find("Grid");
                    if (grid != null)
                    {
                        // Keep the first 4 Slot rows; destroy any extras.
                        for (int i = grid.childCount - 1; i >= 4; i--)
                            UObject.Destroy(grid.GetChild(i).gameObject);
                    }
                }

                CachePanelRefs(go.transform);
                EnsureActionButtons();
                _installed = true;
                if (!_loggedInstall)
                {
                    _loggedInstall = true;
                    MelonLogger.Msg("[lobby-ui] installed");
                }
                return true;
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[lobby-ui] install threw: " + e);
                return false;
            }
        }

        private static readonly List<GameObject> _icons = new List<GameObject>();   // Load Game column icons (save view only)

        private static void CachePanelRefs(Transform root)
        {
            _header = root.Find("Header");
            _scaled = root.Find("Scaled");
            _icons.Clear();
            foreach (var n in new[] { "Image", "Image (1)", "Image (2)" })
            {
                var ic = _scaled?.Find(n);
                if (ic != null) _icons.Add(ic.gameObject);
            }
            _rows.Clear();
            var grid = _scaled?.Find("Grid");
            if (grid != null)
            {
                int count = Math.Min(4, grid.childCount);
                for (int i = 0; i < count; i++)
                {
                    var r = grid.GetChild(i);
                    int n = i + 1;
                    r.name = "IBMP_Row_" + n;
                    var hl = r.Find("Highlight");               // vanilla shows it only on hover; we mark the picked campaign with it
                    if (hl != null) hl.gameObject.SetActive(false);
                    var btn = r.GetComponent<Button>();
                    if (btn != null)
                    {
                        btn.transition = Selectable.Transition.None;     // its tint keeps the highlight invisible unless hovered
                        if (hl != null) hl.GetComponent<CanvasRenderer>()?.SetColor(new Color(0.17f, 0.36f, 0.4f, 0.6f));   // dark blue: the text on it is white
                        btn.onClick = new Button.ButtonClickedEvent();   // replaces ours too when the panel is cached again
                        MenuClone.OnClick(btn, () => ClickRow(n));
                        btn.interactable = false;
                    }
                    _rows.Add(new RowRefs
                    {
                        Root = r,
                        Button = btn,
                        Highlight = hl != null ? hl.gameObject : null,
                        SlotName = r.Find("SlotName"),
                        SceneName = r.Find("SceneName"),
                        Date = r.Find("Date"),
                        PlayTime = r.Find("PlayTime"),
                        Arrow = RowArrow(r)
                    });
                }
            }

            var colors = _scaled?.Find(ColorsName);
            if (colors != null && _colorsRoot == null) UObject.Destroy(colors.gameObject);   // made again by EnsureColors

            var actions = _scaled?.Find("IBMP_Actions");
            if (actions != null)
            {
                _actionsRoot = actions.gameObject;
                _btnStart = actions.Find("IBMP_Btn_Start")?.GetComponent<Button>();
                _btnInvite = actions.Find("IBMP_Btn_Invite")?.GetComponent<Button>();
                _btnSaveFile = actions.Find("IBMP_Btn_SaveFile")?.GetComponent<Button>();
                _btnContinue = actions.Find("IBMP_Btn_Continue")?.GetComponent<Button>();
                _btnNewCampaign = actions.Find("IBMP_Btn_NewCampaign")?.GetComponent<Button>();
                _btnDelete = actions.Find("IBMP_Btn_Delete")?.GetComponent<Button>();
                _btnBack = actions.Find("IBMP_Btn_Back")?.GetComponent<Button>();
            }
        }

        private static void EnsureActionButtons()
        {
            if (_scaled == null || _actionsRoot != null) return;
            var srcBtn = MenuClone.Find(LoadGameBtnPath);
            if (srcBtn == null) return;

            try
            {
                var container = new GameObject("IBMP_Actions");
                var crt = container.AddComponent<RectTransform>();
                container.transform.SetParent(_scaled, false);
                crt.anchorMin = new Vector2(0.5f, 0.5f);
                crt.anchorMax = new Vector2(0.5f, 0.5f);
                crt.pivot = new Vector2(0.5f, 0.5f);
                crt.anchoredPosition = new Vector2(0f, -240f);
                crt.sizeDelta = new Vector2(1200f, 70f);

                var vlg = container.AddComponent<HorizontalLayoutGroup>();   // one row of actions under the slot rows
                vlg.spacing = 0f;
                vlg.childAlignment = TextAnchor.MiddleCenter;
                vlg.childControlWidth = false;
                vlg.childControlHeight = false;
                vlg.childForceExpandWidth = false;
                vlg.childForceExpandHeight = false;

                _actionsRoot = container;

                Button MakeBtn(string name, string label, Action onClick)
                {
                    var go = MenuClone.Clone(srcBtn.gameObject, container.transform, name);
                    if (go == null) return null;
                    go.transform.localScale = Vector3.one;
                    var rt = go.GetComponent<RectTransform>();
                    if (rt != null) rt.sizeDelta = new Vector2(290f, 70f);
                    var tmp = MenuClone.GetTmp(go.transform);
                    if (tmp != null)
                    {
                        tmp.enableAutoSizing = false;
                        tmp.fontSize = 46f;
                        tmp.text = label;
                    }
                    var b = go.GetComponent<Button>();
                    MenuClone.OnClick(b, onClick);
                    return b;
                }

                _btnStart = MakeBtn("IBMP_Btn_Start", "Start Game", ClickStart);
                _btnInvite = MakeBtn("IBMP_Btn_Invite", "Invite Friends", SteamLobby.OpenInviteOverlay);
                _btnSaveFile = MakeBtn("IBMP_Btn_SaveFile", "Save File", ShowSaveView);

                _btnContinue = MakeBtn("IBMP_Btn_Continue", "Continue", ClickContinueLatest);
                _btnNewCampaign = MakeBtn("IBMP_Btn_NewCampaign", "New Campaign", ClickNewCampaignButton);
                _btnDelete = MakeBtn("IBMP_Btn_Delete", "Delete", ClickDeleteSave);
                _btnBack = MakeBtn("IBMP_Btn_Back", "Back", ShowPlayersView);

                ApplyView();
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[lobby-ui] EnsureActionButtons threw: " + e);
            }
        }

        /// <summary>The game's column fits a level name. In the player list it takes the empty room beside the number, on one line;
        /// a very long name gets smaller letters.</summary>
        private static void NameColumn(RowRefs r, bool players)
        {
            if (r.Arrow != null && !players) r.Arrow.enabled = false;
            var rect = r.SceneName != null ? r.SceneName.GetComponent<RectTransform>() : null;
            var tmp = MenuClone.GetTmp(r.SceneName);
            if (rect == null || tmp == null) return;
            rect.anchoredPosition = new Vector2(players ? 95f : 250f, 0f);
            rect.sizeDelta = new Vector2(players ? 320f : 170f, 76f);
            tmp.textWrappingMode = players ? TextWrappingModes.NoWrap : TextWrappingModes.Normal;
            tmp.overflowMode = players ? TextOverflowModes.Ellipsis : TextOverflowModes.Overflow;
            tmp.alignment = players ? TextAlignmentOptions.Left : TextAlignmentOptions.Center;
            tmp.fontSizeMin = 15f;
            tmp.fontSizeMax = 26f;
            tmp.enableAutoSizing = players;
            if (!players) tmp.fontSize = 26f;
        }

        private static Image RowArrow(Transform row)
        {
            var old = row.Find("IBMP_Arrow");
            if (old != null) return old.GetComponent<Image>();
            var img = UiParts.Picture("IBMP_Arrow", row, 40f, 40f, Color.white);
            img.rectTransform.anchoredPosition = new Vector2(-315f, 0f);   // between the number and the name
            img.sprite = ArrowSprite();
            img.enabled = false;
            return img;
        }

        /// <summary>"Map Color" and one arrow button for each color, under the actions.</summary>
        private static void EnsureColors()
        {
            if (_scaled == null || _colorsRoot != null) return;
            var srcBtn = MenuClone.Find(LoadGameBtnPath);
            if (srcBtn == null) return;
            var root = UiParts.Node(ColorsName, _scaled, 750f, 80f, new Vector2(0f, -325f));
            _colorsRoot = root.gameObject;
            _colors.Clear();

            Transform Copy(string name, float x, float width)   // the game's button: its font, sounds and gamepad handling
            {
                var t = MenuClone.Clone(srcBtn.gameObject, root, name).transform;
                t.localScale = Vector3.one;
                var rt = t.GetComponent<RectTransform>();
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(width, 70f);
                rt.anchoredPosition = new Vector2(x, 0f);
                var tmp = MenuClone.GetTmp(t);
                if (tmp != null) { tmp.enableAutoSizing = false; tmp.fontSize = 46f; }
                return t;
            }

            const float step = 90f;
            float left = 60f - step * (PlayerColors.Palette.Length - 1) / 2f + 80f;
            var label = Copy("IBMP_ColorLabel", left - 210f, 290f);
            MenuClone.SetText(label, "Map Color");
            var labelButton = label.GetComponent<Button>();
            if (labelButton != null) { labelButton.transition = Selectable.Transition.None; labelButton.interactable = false; }   // else grey

            for (int i = 0; i < PlayerColors.Palette.Length; i++)
            {
                int color = i;
                var t = Copy("IBMP_Color_" + i, left + step * i, 70f);
                MenuClone.SetText(t, "");
                var arrow = UiParts.Picture("Arrow", t, 54f, 54f, PlayerColors.Palette[i]);
                arrow.sprite = ArrowSprite();
                var mark = UiParts.Picture("Mark", t, 54f, 5f, Color.white);
                mark.rectTransform.anchoredPosition = new Vector2(0f, -36f);
                var b = t.GetComponent<Button>();
                MenuClone.OnClick(b, () => { PlayerColors.Pick(color); Refresh(); });
                _colors.Add((b, arrow, mark.gameObject));
            }
            _colorsRoot.SetActive(_view == View.Players);
        }

        private static void ShowColors(bool isHost, bool hasPeer)
        {
            int mine = PlayerColors.Mine, mate = hasPeer ? PlayerColors.FirstTeammate : -1;
            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].Arrow == null) continue;
                int c = i > 1 ? -1 : (i == 0) == isHost ? mine : mate;
                _rows[i].Arrow.enabled = c >= 0;
                if (c >= 0) _rows[i].Arrow.color = PlayerColors.Palette[c];
            }
            for (int i = 0; i < _colors.Count; i++)
            {
                var (button, arrow, mark) = _colors[i];
                bool free = mine >= 0 && !PlayerColors.TakenByOther(i);
                if (button != null) button.interactable = free;
                var tint = PlayerColors.Palette[i];
                tint.a = free ? 1f : 0.08f;
                arrow.color = tint;
                mark.SetActive(i == mine);
            }
        }

        /// <summary>Our drawing of the map's arrow (the game's own is not loaded in the menu): white, so an Image can tint it.</summary>
        private static Sprite ArrowSprite()
        {
            if (_arrowSprite != null) return _arrowSprite;
            const int n = 32;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float off = Mathf.Abs(x - (n - 1) * 0.5f);
                    bool head = y >= 15 && off <= (n - 2 - y) * 0.8f, shaft = y >= 2 && y < 15 && off <= 5f;
                    tex.SetPixel(x, y, head || shaft ? Color.white : Color.clear);
                }
            tex.Apply();
            tex.filterMode = FilterMode.Point;
            tex.hideFlags = HideFlags.HideAndDontSave;
            _arrowSprite = Sprite.Create(tex, new Rect(0f, 0f, n, n), new Vector2(0.5f, 0.5f), n);
            _arrowSprite.hideFlags = HideFlags.HideAndDontSave;
            return _arrowSprite;
        }

        private static void ApplyView()
        {
            bool players = _view == View.Players;
            bool hostSave = !players && !CoopNet.IsClient;
            if (_header != null) { MenuClone.SetText(_header, "Co-op"); _header.gameObject.SetActive(players); }   // vanilla Load Game has no header; the icons take its place
            foreach (var ic in _icons) if (ic != null) ic.SetActive(!players);

            if (_btnStart != null) _btnStart.gameObject.SetActive(players);
            if (_btnInvite != null) _btnInvite.gameObject.SetActive(players);
            if (_btnSaveFile != null) _btnSaveFile.gameObject.SetActive(players);
            if (_colorsRoot != null) _colorsRoot.SetActive(players);
            foreach (var row in _rows) NameColumn(row, players);

            if (_btnContinue != null) _btnContinue.gameObject.SetActive(hostSave);
            if (_btnNewCampaign != null) _btnNewCampaign.gameObject.SetActive(hostSave);
            if (_btnDelete != null) _btnDelete.gameObject.SetActive(hostSave);
            if (_btnBack != null) _btnBack.gameObject.SetActive(!players);
        }

        private static void SetRow(int index, string slot, string col1, string col2, string col3, float alpha,
            bool clickable = false, bool selected = false)
        {
            if (index < 0 || index >= _rows.Count) return;
            var r = _rows[index];
            r.Root.gameObject.SetActive(true);
            if (r.Button != null && r.Button.interactable != clickable) r.Button.interactable = clickable;
            if (r.Highlight != null && r.Highlight.activeSelf != selected) r.Highlight.SetActive(selected);
            MenuClone.SetText(r.SlotName, slot);
            MenuClone.SetText(r.SceneName, col1);
            MenuClone.SetText(r.Date, col2);
            MenuClone.SetText(r.PlayTime, col3);
            MenuClone.SetAlpha(r.SlotName, alpha);
            MenuClone.SetAlpha(r.SceneName, alpha);
            MenuClone.SetAlpha(r.Date, alpha);
            MenuClone.SetAlpha(r.PlayTime, alpha);
        }

        private static void HideRow(int index)
        {
            if (index >= 0 && index < _rows.Count) _rows[index].Root.gameObject.SetActive(false);
        }

        private static void Refresh()
        {
            if (_view == View.Players) RefreshPlayers();
            else RefreshSave();
        }

        private static void RefreshPlayers()
        {
            bool isHost = CoopNet.IsHost || !CoopNet.IsClient;
            bool verified = SaveSync.RedirectVerified;
            bool hasPeer = CoopNet.HasPeer;
            string peerKnown = null;
            try { peerKnown = PlayerSync.FirstPeerName(); } catch { }
            string localName = SafeLocalName();

            if (isHost)
            {
                string row1Status = verified ? "Ready" : "Preparing save folder...";
                SetRow(0, "1", localName, "Host", row1Status, 1f);
                if (hasPeer)
                {
                    string peerName = peerKnown ?? "Player 2";
                    SetRow(1, "2", peerName, "Player", "Connected", 1f);
                }
                else
                {
                    SetRow(1, "2", "Empty", "—", "Invite", 0.7f);
                }
            }
            else
            {
                string hostName = peerKnown ?? "Host";
                SetRow(0, "1", hostName, "Host", hasPeer ? "Connected" : "Connecting...", 1f);
                SetRow(1, "2", localName, "Player", verified ? "Ready" : "Preparing save folder...", 1f);
            }

            SetRow(2, "3", "Locked", "—", "—", 0.35f);
            SetRow(3, "4", "Locked", "—", "—", 0.35f);
            ShowColors(isHost, hasPeer);

            if (_btnStart != null)
            {
                if (isHost)
                {
                    MenuClone.SetText(_btnStart.transform, "Start Game");
                    MenuClone.SetInteractable(_btnStart, verified);
                }
                else
                {
                    MenuClone.SetText(_btnStart.transform, "Waiting for host");
                    MenuClone.SetInteractable(_btnStart, false);
                }
            }
            if (_btnInvite != null)
                MenuClone.SetInteractable(_btnInvite, SteamLobby.HaveLobby);
            if (_btnSaveFile != null)
            {
                MenuClone.SetText(_btnSaveFile.transform, isHost ? $"Campaign {CampaignSlots.Selected}" : "Save File");
                MenuClone.SetInteractable(_btnSaveFile, true);
            }
        }

        private static void RefreshSave()
        {
            bool isHost = CoopNet.IsHost || !CoopNet.IsClient;
            bool verified = SaveSync.RedirectVerified;
            bool hasSave = false;

            if (!isHost)
            {
                SetRow(0, "", "Host's save\nis used", "", "", 1f);   // two lines: the column is narrow
                for (int i = 1; i < _rows.Count; i++) HideRow(i);
            }
            else if (!verified)
            {
                SetRow(0, "", "Preparing save folder...", "", "", 0.7f);
                for (int i = 1; i < _rows.Count; i++) HideRow(i);
            }
            else
            {
                int selected = CampaignSlots.Selected;
                for (int i = 0; i < _rows.Count; i++)
                {
                    int n = i + 1;
                    if (n > CampaignSlots.Count) { HideRow(i); continue; }   // its underline and '|' images go too
                    var info = CampaignSlots.Info(n);
                    string scene = "Empty", date = "—", time = "";
                    if (info.HasSave)
                    {
                        bool unread = string.IsNullOrEmpty(info.SaveDateTime);
                        scene = string.IsNullOrEmpty(info.Scene) ? "------" : info.Scene;
                        date = FormatDate(info.SaveDateTime);
                        time = unread ? "--:--:--" : FormatTime(info.PlayTimeSeconds);
                    }
                    bool picked = n == selected;
                    SetRow(i, n.ToString(), scene, date, time, picked ? 1f : 0.55f, CoopNet.IsHost, picked);
                }
                hasSave = CampaignSlots.Info(selected).HasSave;
            }

            if (_btnContinue != null)
                MenuClone.SetInteractable(_btnContinue, isHost && verified && hasSave);
            if (_btnNewCampaign != null)
                MenuClone.SetInteractable(_btnNewCampaign, isHost && verified);
            if (_btnDelete != null)
                MenuClone.SetInteractable(_btnDelete, isHost && verified && hasSave);
            if (_btnBack != null)
                MenuClone.SetInteractable(_btnBack, true);
        }

        /// <summary>Same layout as the vanilla Load Game list: "MM/dd/yyyy" over "HH:mm:ss".</summary>
        private static string FormatDate(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "--/--/---- | --:--:--";
            return DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out DateTime d)
                ? d.ToString("MM/dd/yyyy\nHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                : raw;
        }

        private static string SafeLocalName()
        {
            try
            {
                string n = PlayerSync.LocalPlayerName();
                return string.IsNullOrEmpty(n) ? "Player" : n;
            }
            catch { return "Player"; }
        }

        private static string FormatTime(float seconds)
        {
            if (seconds < 0f) seconds = 0f;
            var ts = TimeSpan.FromSeconds(seconds);
            return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
        }
    }
}
