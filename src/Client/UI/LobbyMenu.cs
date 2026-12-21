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
    /// Players view (slots 1-4) and Save File view (co-op save slots + New Campaign / Continue / Delete).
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
            public Transform SlotName, SceneName, Date, PlayTime;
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
        private static float _deleteArmedUntil = -1f;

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
            _deleteArmedUntil = -1f;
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
            _deleteArmedUntil = -1f;
            ApplyView();
            Refresh();
        }

        public static void ShowPlayersView()
        {
            if (!EnsureInstalled()) return;
            _view = View.Players;
            _deleteArmedUntil = -1f;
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
                SaveDetours.CallOnContinue(false, viaDetour: true);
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
            if (CoopNet.HasPeer)
                SaveSync.HostPullPeerWhenInGame();
        }

        private static void ClickContinueLatest()
        {
            if (!CoopNet.IsHost || !SaveSync.RedirectVerified) return;
            bool hasSave = false;
            try { hasSave = SaveSystem.IsThereSave(); } catch { }
            if (!hasSave) return;
            Hide();
            SaveDetours.CallOnContinue(false, viaDetour: true);
        }

        private static void ClickDeleteSave()
        {
            if (!CoopNet.IsHost || !SaveSync.RedirectVerified) return;
            float now = Time.realtimeSinceStartup;
            if (_deleteArmedUntil < now)
            {
                _deleteArmedUntil = now + 3f;
                if (_btnDelete != null) MenuClone.SetText(_btnDelete.transform, "Confirm?");
                return;
            }
            _deleteArmedUntil = -1f;
            int deleted = SaveSync.DeleteCoopSaves();
            MelonLogger.Msg($"[lobby-ui] deleted {deleted} co-op save file(s)");
            if (_btnDelete != null) MenuClone.SetText(_btnDelete.transform, "Delete");
            Refresh();
        }

        public static void Show()
        {
            if (!EnsureInstalled())
            {
                _openPending = true;
                return;
            }
            EnsureActionButtons();
            _openPending = false;
            _view = View.Players;
            _deleteArmedUntil = -1f;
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
            if (_deleteArmedUntil > 0f && now >= _deleteArmedUntil)
            {
                _deleteArmedUntil = -1f;
                if (_btnDelete != null) MenuClone.SetText(_btnDelete.transform, "Delete");
            }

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
                    var hl = r.Find("Highlight");               // vanilla shows it only on hover; our rows are display-only
                    if (hl != null) hl.gameObject.SetActive(false);
                    var btn = r.GetComponent<Button>();
                    if (btn != null)
                    {
                        btn.onClick = new Button.ButtonClickedEvent();
                        btn.interactable = false;
                    }
                    _rows.Add(new RowRefs
                    {
                        Root = r,
                        SlotName = r.Find("SlotName"),
                        SceneName = r.Find("SceneName"),
                        Date = r.Find("Date"),
                        PlayTime = r.Find("PlayTime")
                    });
                }
            }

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
                _btnNewCampaign = MakeBtn("IBMP_Btn_NewCampaign", "New Campaign", ClickNewCampaign);
                _btnDelete = MakeBtn("IBMP_Btn_Delete", "Delete", ClickDeleteSave);
                _btnBack = MakeBtn("IBMP_Btn_Back", "Back", ShowPlayersView);

                ApplyView();
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[lobby-ui] EnsureActionButtons threw: " + e);
            }
        }

        private static void ApplyView()
        {
            bool players = _view == View.Players;
            if (_header != null) { MenuClone.SetText(_header, "Co-op"); _header.gameObject.SetActive(players); }   // vanilla Load Game has no header; the icons take its place
            foreach (var ic in _icons) if (ic != null) ic.SetActive(!players);

            if (_btnStart != null) _btnStart.gameObject.SetActive(players);
            if (_btnInvite != null) _btnInvite.gameObject.SetActive(players);
            if (_btnSaveFile != null) _btnSaveFile.gameObject.SetActive(players);

            if (_btnContinue != null) _btnContinue.gameObject.SetActive(!players);
            if (_btnNewCampaign != null) _btnNewCampaign.gameObject.SetActive(!players);
            if (_btnDelete != null) _btnDelete.gameObject.SetActive(!players);
            if (_btnBack != null) _btnBack.gameObject.SetActive(!players);
        }

        private static void SetRow(int index, string slot, string col1, string col2, string col3, float alpha)
        {
            if (index < 0 || index >= _rows.Count) return;
            var r = _rows[index];
            r.Root.gameObject.SetActive(true);
            MenuClone.SetText(r.SlotName, slot);
            MenuClone.SetText(r.SceneName, col1);
            MenuClone.SetText(r.Date, col2);
            MenuClone.SetText(r.PlayTime, col3);
            MenuClone.SetAlpha(r.SlotName, alpha);
            MenuClone.SetAlpha(r.SceneName, alpha);
            MenuClone.SetAlpha(r.Date, alpha);
            MenuClone.SetAlpha(r.PlayTime, alpha);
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
                MenuClone.SetInteractable(_btnSaveFile, true);
        }

        private static void RefreshSave()
        {
            bool isHost = CoopNet.IsHost || !CoopNet.IsClient;
            bool verified = SaveSync.RedirectVerified;
            bool hasSave = false;
            try { hasSave = SaveSystem.IsThereSave(); } catch { }

            int shown = 0;
            try
            {
                var infos = SaveSystem.GetAllSaveSlotInfos();
                if (infos != null)
                {
                    for (int i = 0; i < infos.Count && shown < _rows.Count; i++)
                    {
                        var info = infos[i];
                        if (info == null) continue;
                        string slot = (info.slotIndex + 1).ToString();
                        if (!info.isValid)
                        {
                            SetRow(shown++, slot, "------", "--/--/---- | --:--:--", "--:--:--", 1f);   // vanilla empty-slot placeholders
                            continue;
                        }
                        string scene = string.IsNullOrEmpty(info.sceneName) ? "------" : info.sceneName;
                        string date = FormatDate(info.saveDateTime);
                        string time = FormatTime(info.playTimeSeconds);
                        SetRow(shown++, slot, scene, date, time, 1f);
                    }
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[lobby-ui] GetAllSaveSlotInfos threw: " + e.Message);
            }

            if (shown == 0)
            {
                string status = verified ? "" : "Preparing save folder...";
                SetRow(0, "1", "No co-op save yet", "—", status, 0.7f);
                shown = 1;
            }
            for (int i = shown; i < _rows.Count; i++)
                SetRow(i, "", "", "", "", 0f);

            if (_btnContinue != null)
                MenuClone.SetInteractable(_btnContinue, isHost && verified && hasSave);
            if (_btnNewCampaign != null)
                MenuClone.SetInteractable(_btnNewCampaign, isHost && verified);
            if (_btnDelete != null)
            {
                if (_deleteArmedUntil < 0f)
                    MenuClone.SetText(_btnDelete.transform, "Delete");
                MenuClone.SetInteractable(_btnDelete, isHost && verified && hasSave);
            }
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
