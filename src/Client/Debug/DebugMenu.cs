using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.InputSystem;
using Il2Cpp;
using Il2CppInterop.Runtime;
using MelonLoader;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Debugging
{
    /// <summary>
    /// In-game IMGUI Debug Menu toggled via F1 (or ~).
    /// Built using pure GUI.* primitives and direct mouse event handling
    /// to ensure 100% click responsiveness under IL2CPP.
    /// </summary>
    internal static class DebugMenu
    {
        public static bool IsOpen { get; private set; }
        public static bool GodMode { get; set; }
        public static bool InfiniteStamina { get; set; }
        public static bool SuperSpeed { get; set; }

        private static Rect _windowRect = new Rect(50, 20, 830, 660);
        private static int _currentTab = 0;
        private static string _statusMessage = "Ready. Press F1 or ~ to toggle debug menu.";

        internal static string LastStatus => _statusMessage;
        internal static void SetSpawnAmmo(int ammo) => _spawnAmmo = Math.Max(0, ammo);
        internal static List<string> GetSpawnCatalog()
        {
            if (!_catalogBuilt) BuildSpawnCatalog();
            return new List<string>(_spawnCatalog);
        }

        private static bool _isDragging;
        private static Vector2 _dragOffset;

        // 5-slot location bookmarks
        private struct Bookmark
        {
            public bool Set;
            public Vector3 Position;
            public string SceneName;
        }
        private static readonly Bookmark[] Bookmarks = new Bookmark[5];

        private static readonly string[] TabNames = new string[]
        {
            "Player / Cheats",
            "Weapons / Ammo",
            "Tools / Keys",
            "Enemies / AI",
            "Teleport / Scenes",
            "Network / Co-op",
            "Spawn Items"
        };

        // GUI textures & styles
        private static GUIStyle _windowStyle;
        private static GUIStyle _headerStyle;
        private static GUIStyle _sectionStyle;
        private static GUIStyle _labelStyle;
        private static GUIStyle _buttonStyle;
        private static GUIStyle _hoverButtonStyle;
        private static GUIStyle _activeButtonStyle;
        private static GUIStyle _toggleOnStyle;
        private static GUIStyle _statusStyle;
        private static GUIStyle _boxStyle;

        private static Texture2D _bgTex;
        private static Texture2D _headerTex;
        private static Texture2D _contentBoxTex;
        private static Texture2D _btnTex;
        private static Texture2D _btnHoverTex;
        private static Texture2D _activeBtnTex;
        private static Texture2D _toggleOnTex;
        private static Texture2D _statusTex;

        public static void SetStatus(string msg)
        {
            _statusMessage = $"[{DateTime.Now:HH:mm:ss}] {msg}";
            MelonLogger.Msg($"[dbg-menu] {msg}");
        }

        public static void Toggle()
        {
            SetOpen(!IsOpen);
        }

        internal static void SetOpen(bool open)
        {
            if (IsOpen == open) return;
            IsOpen = open;

            var cam = PlayerCamera.instance;
            var pm = PlayerMovement.instance;

            if (IsOpen)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                if (cam != null) { cam.isActive = false; cam.enabled = false; }
                if (pm != null) { pm.canMove = false; pm.enabled = false; }
                SetStatus("Debug menu opened.");
            }
            else
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
                if (cam != null) { cam.isActive = true; cam.enabled = true; }
                if (pm != null) { pm.canMove = !DebugHotkeys.IsNoclip; pm.enabled = true; }
                SetStatus("Debug menu closed.");
            }
        }

        /// <summary>Gates the whole debug menu (toggle + rendering + cheat ticks). Set by ModEntry from
        /// the "debug" config option (IBMP_DEBUG env or cfg "debug=1"); off by default so shipped players
        /// can't open a dev tool that reads live game state and enables cheats.</summary>
        public static bool Enabled;

        // ---- once-per-frame snapshot of live IL2CPP reads (see RefreshCache) --------------------------
        private static bool _cPlayer, _cDead, _cInv;
        private static Vector3 _cPos;
        private static float _cHealth, _cMaxHealth, _cSickness;
        private static readonly Dictionary<string, int> _ammoCount = new Dictionary<string, int>();
        private static readonly Dictionary<string, int> _ammoMax = new Dictionary<string, int>();
        private static readonly Dictionary<string, bool> _owned = new Dictionary<string, bool>();

        // Snapshot every live IL2CPP value the menu DISPLAYS, once per frame while open. OnGUI runs
        // 2×/frame (Layout+Repaint) and IMGUI can re-enter, so doing the getters here instead keeps OnGUI
        // free of IL2CPP invocations — the thing that intermittently trips the runtime_invoke CLR crash on
        // Unity 6000.3. Click handlers still read live values (rare, user-initiated → safe).
        private static void RefreshCache()
        {
            var p = Player.instance;
            _cPlayer = p != null;
            if (_cPlayer)
            {
                try { _cPos = p.transform.position; } catch { }
                try { _cHealth = p.health; } catch { }
                try { _cMaxHealth = p.baseHealth; } catch { }
                try { _cDead = p.IsDead; } catch { }
                try { _cSickness = p.currentSicknessPercent; } catch { }
            }
            var inv = PlayerInventory.instance;
            _cInv = inv != null;
            if (_cInv)
            {
                try
                {
                    _ammoCount["pistol"] = inv.pistolAmmoCount; _ammoMax["pistol"] = inv.pistolAmmoMax;
                    _ammoCount["shotgun"] = inv.shotgunAmmoCount; _ammoMax["shotgun"] = inv.shotgunAmmoMax;
                    _ammoCount["smg"] = inv.smgAmmoCount; _ammoMax["smg"] = inv.smgAmmoMax;
                    _ammoCount["rifle"] = inv.rifleAmmoCount; _ammoMax["rifle"] = inv.rifleAmmoMax;
                    _ammoCount["revolver"] = inv.revolverAmmoCount; _ammoMax["revolver"] = inv.revolverAmmoMax;
                    _ammoCount["ar"] = inv.assaultRifleAmmoCount; _ammoMax["ar"] = inv.assaultRifleAmmoMax;
                }
                catch { }
                try
                {
                    var items = inv.items;
                    _owned["pistol"] = items != null && inv.pistol != null && items.Contains(inv.pistol);
                    _owned["revolver"] = items != null && inv.revolver != null && items.Contains(inv.revolver);
                    _owned["doubleBarrel"] = items != null && inv.doubleBarrel != null && items.Contains(inv.doubleBarrel);
                    _owned["pumpAction"] = items != null && inv.pumpAction != null && items.Contains(inv.pumpAction);
                    _owned["smg"] = items != null && inv.smg != null && items.Contains(inv.smg);
                    _owned["pp91"] = items != null && inv.pp91 != null && items.Contains(inv.pp91);
                    _owned["sr3m"] = items != null && inv.sr3m != null && items.Contains(inv.sr3m);
                    _owned["boltAction"] = items != null && inv.boltAction != null && items.Contains(inv.boltAction);
                    _owned["pipe"] = items != null && inv.pipe != null && items.Contains(inv.pipe);
                    _owned["spade"] = items != null && inv.spade != null && items.Contains(inv.spade);
                    _owned["club"] = items != null && inv.club != null && items.Contains(inv.club);
                }
                catch { }
            }
        }

        public static void Tick()
        {
            CheckPendingSpawn();
            if (!Enabled) return;
            var msMsg = ManualSave.Tick();
            if (msMsg != null) SetStatus(msMsg);
            var kb = Keyboard.current;
            if (kb == null) return;

            // F1 or Tilde toggles the menu
            if (kb[Key.F1].wasPressedThisFrame || kb[Key.Backquote].wasPressedThisFrame)
            {
                Toggle();
            }

            // ESC closes the menu if open
            if (IsOpen && kb[Key.Escape].wasPressedThisFrame)
            {
                SetOpen(false);
            }

            if (IsOpen)
            {
                RefreshCache();   // snapshot live state once/frame so OnGUI reads only managed values
                // Ensure cursor stays unlocked while menu is active
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }

            // Continuous cheat ticks
            if (GodMode && Player.instance != null && !DownedState.IsDowned)
            {
                if (Player.instance.health < Player.instance.baseHealth)
                {
                    Player.instance.health = Player.instance.baseHealth;
                }
            }

            if (InfiniteStamina && PlayerMovement.instance != null)
            {
                var pm = PlayerMovement.instance;
                pm.sprintMultCurrent = pm.sprintMultMax;
            }

            if (SuperSpeed && PlayerMovement.instance != null)
            {
                var pm = PlayerMovement.instance;
                pm.forwardCurrSpeed = 16f;
            }
        }

        private static void InitStyles()
        {
            if (_windowStyle != null) return;

            _bgTex = MakeTex(2, 2, new Color(0.08f, 0.10f, 0.13f, 0.96f));
            _headerTex = MakeTex(2, 2, new Color(0.14f, 0.18f, 0.24f, 1f));
            _contentBoxTex = MakeTex(2, 2, new Color(0.11f, 0.14f, 0.18f, 0.90f));
            _btnTex = MakeTex(2, 2, new Color(0.16f, 0.20f, 0.27f, 1f));
            _btnHoverTex = MakeTex(2, 2, new Color(0.24f, 0.30f, 0.40f, 1f));
            _activeBtnTex = MakeTex(2, 2, new Color(0.22f, 0.45f, 0.80f, 1f));
            _toggleOnTex = MakeTex(2, 2, new Color(0.18f, 0.55f, 0.28f, 1f));
            _statusTex = MakeTex(2, 2, new Color(0.06f, 0.08f, 0.10f, 1f));

            _windowStyle = new GUIStyle
            {
                normal = { background = _bgTex }
            };

            _headerStyle = new GUIStyle
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { background = _headerTex, textColor = new Color(0.9f, 0.95f, 1f) },
                padding = new RectOffset(10, 10, 0, 0)
            };

            _sectionStyle = new GUIStyle
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = new Color(0.55f, 0.82f, 1f) }
            };

            _labelStyle = new GUIStyle
            {
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft,
                normal = { textColor = new Color(0.9f, 0.9f, 0.9f) }
            };

            _buttonStyle = new GUIStyle
            {
                fontSize = 12,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = _btnTex, textColor = new Color(0.9f, 0.9f, 0.9f) }
            };

            _hoverButtonStyle = new GUIStyle
            {
                fontSize = 12,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = _btnHoverTex, textColor = Color.white }
            };

            _activeButtonStyle = new GUIStyle
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = _activeBtnTex, textColor = Color.white }
            };

            _toggleOnStyle = new GUIStyle
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = _toggleOnTex, textColor = Color.white }
            };

            _statusStyle = new GUIStyle
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft,
                normal = { background = _statusTex, textColor = new Color(0.6f, 0.9f, 0.6f) },
                padding = new RectOffset(8, 8, 0, 0)
            };

            _boxStyle = new GUIStyle
            {
                normal = { background = _contentBoxTex }
            };
        }

        private static Texture2D MakeTex(int width, int height, Color col)
        {
            Color[] pix = new Color[width * height];
            for (int i = 0; i < pix.Length; i++) pix[i] = col;
            Texture2D result = new Texture2D(width, height, TextureFormat.RGBA32, false);
            result.SetPixels(pix);
            result.Apply();
            return result;
        }

        /// <summary>
        /// Direct mouse click button detection that bypasses Unity IMGUI's internal hotControl state machine.
        /// Guaranteed to trigger reliably on MouseDown.
        /// </summary>
        private static bool CustomButton(Rect rect, string text, GUIStyle normalStyle, GUIStyle activeStyle = null, bool isActive = false)
        {
            Event e = Event.current;
            bool hovered = rect.Contains(e.mousePosition);
            GUIStyle style = isActive && activeStyle != null ? activeStyle : (hovered ? _hoverButtonStyle : normalStyle);

            GUI.Box(rect, GUIContent.none, style);
            GUI.Label(rect, text, style);

            if (e.type == EventType.MouseDown && e.button == 0 && hovered)
            {
                e.Use();
                return true;
            }
            return false;
        }

        public static void OnGUI()
        {
            if (!Enabled || !IsOpen) return;

            InitStyles();

            // Enforce cursor visibility
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;

            Event e = Event.current;
            Rect titleBarRect = new Rect(_windowRect.x, _windowRect.y, _windowRect.width, 34);
            Rect closeBtnRect = new Rect(_windowRect.x + _windowRect.width - 92, _windowRect.y + 4, 88, 26);

            // 1. Handle window dragging
            if (e.type == EventType.MouseDown && e.button == 0 && titleBarRect.Contains(e.mousePosition) && !closeBtnRect.Contains(e.mousePosition))
            {
                _isDragging = true;
                _dragOffset = e.mousePosition - new Vector2(_windowRect.x, _windowRect.y);
                e.Use();
            }
            else if (e.type == EventType.MouseUp)
            {
                _isDragging = false;
            }
            else if (e.type == EventType.MouseDrag && _isDragging)
            {
                _windowRect.x = e.mousePosition.x - _dragOffset.x;
                _windowRect.y = e.mousePosition.y - _dragOffset.y;
                e.Use();
            }

            // Clamp window to screen bounds
            _windowRect.x = Mathf.Clamp(_windowRect.x, 0, Screen.width - _windowRect.width);
            _windowRect.y = Mathf.Clamp(_windowRect.y, 0, Screen.height - _windowRect.height);

            // 2. Draw Main Window Background
            GUI.Box(_windowRect, GUIContent.none, _windowStyle);

            // 3. Draw Title / Header Bar (all live values from the once/frame cache)
            string sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            string posStr = _cPlayer ? $"({_cPos.x:F1}, {_cPos.y:F1}, {_cPos.z:F1})" : "None";
            string netRole = CoopNet.IsHost ? "HOST" : CoopNet.IsClient ? "CLIENT" : "OFF/LOOP";
            GUI.Label(new Rect(_windowRect.x, _windowRect.y, _windowRect.width, 34),
                $" IronBlight-MP Debug Menu | Scene: <b>{sceneName}</b> | Pos: <b>{posStr}</b> | Net: <b>{netRole}</b>", _headerStyle);

            // Close button in top-right
            if (CustomButton(closeBtnRect, "✕ Close (F1)", _buttonStyle))
            {
                SetOpen(false);
                return;
            }

            // 4. Draw Tab Navigation Buttons
            float tabWidth = (_windowRect.width - 16) / TabNames.Length;
            for (int i = 0; i < TabNames.Length; i++)
            {
                Rect tabRect = new Rect(_windowRect.x + 8 + i * tabWidth, _windowRect.y + 40, tabWidth - 3, 30);
                bool isCurrent = (i == _currentTab);
                if (CustomButton(tabRect, TabNames[i], _buttonStyle, _activeButtonStyle, isCurrent))
                {
                    _currentTab = i;
                    SetStatus($"Switched to '{TabNames[i]}' tab.");
                }
            }

            // 5. Content Area Box
            Rect contentBox = new Rect(_windowRect.x + 8, _windowRect.y + 76, _windowRect.width - 16, _windowRect.height - 116);
            GUI.Box(contentBox, GUIContent.none, _boxStyle);

            // 6. Draw Active Tab Content
            float cx = contentBox.x + 12;
            float cy = contentBox.y + 10;
            float cw = contentBox.width - 24;

            switch (_currentTab)
            {
                case 0: DrawPlayerTab(cx, cy, cw); break;
                case 1: DrawWeaponsTab(cx, cy, cw); break;
                case 2: DrawToolsTab(cx, cy, cw); break;
                case 3: DrawEnemiesTab(cx, cy, cw); break;
                case 4: DrawTeleportTab(cx, cy, cw); break;
                case 5: DrawNetworkTab(cx, cy, cw); break;
                case 6: DrawSpawnTab(cx, cy, cw); break;
            }

            // 7. Draw Bottom Status Bar
            Rect statusRect = new Rect(_windowRect.x + 8, _windowRect.y + _windowRect.height - 32, _windowRect.width - 16, 24);
            GUI.Label(statusRect, $" {_statusMessage}", _statusStyle);
        }

        #region Tab 0: Player & Cheats
        private static void DrawPlayerTab(float x, float y, float w)
        {
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            var inv = PlayerInventory.instance;

            // Vitality Section
            GUI.Label(new Rect(x, y, w, 22), "Player Status & Vitality", _sectionStyle);
            y += 24;

            if (_cPlayer)
            {
                GUI.Label(new Rect(x, y, w, 22),
                    $"Health: <b>{_cHealth:F1} / {_cMaxHealth:F1}</b> | Dead: <b>{_cDead}</b> | Downed: <b>{DownedState.IsDowned}</b> | Sickness: <b>{_cSickness:F0}%</b>", _labelStyle);
            }
            else
            {
                GUI.Label(new Rect(x, y, w, 22), "<i>Player.instance is null (not in gameplay scene).</i>", _labelStyle);
            }
            y += 30;

            // Movement & Cheat Toggles
            GUI.Label(new Rect(x, y, w, 22), "Cheats & Movement Toggles", _sectionStyle);
            y += 26;

            float bw = (w - 12) / 3f;

            // Row 1: God Mode, Noclip, Infinite Stamina
            if (CustomButton(new Rect(x, y, bw, 34), GodMode ? "✓ God Mode (Invincible)" : "God Mode (Invincible)", _buttonStyle, _toggleOnStyle, GodMode))
            {
                GodMode = !GodMode;
                SetStatus($"God Mode {(GodMode ? "ENABLED" : "DISABLED")}.");
            }
            if (CustomButton(new Rect(x + bw + 6, y, bw, 34), DebugHotkeys.IsNoclip ? "✓ Noclip Flight (V)" : "Noclip Flight (V)", _buttonStyle, _toggleOnStyle, DebugHotkeys.IsNoclip))
            {
                DebugHotkeys.ToggleNoclip();
                SetStatus($"Noclip {(DebugHotkeys.IsNoclip ? "ENABLED" : "DISABLED")}.");
            }
            if (CustomButton(new Rect(x + (bw + 6) * 2, y, bw, 34), InfiniteStamina ? "✓ Infinite Stamina" : "Infinite Stamina", _buttonStyle, _toggleOnStyle, InfiniteStamina))
            {
                InfiniteStamina = !InfiniteStamina;
                SetStatus($"Infinite Stamina {(InfiniteStamina ? "ENABLED" : "DISABLED")}.");
            }
            y += 40;

            // Row 2: Super Speed, Full Heal, Cleanse Status
            if (CustomButton(new Rect(x, y, bw, 34), SuperSpeed ? "✓ Super Speed (2x)" : "Super Speed (2x)", _buttonStyle, _toggleOnStyle, SuperSpeed))
            {
                SuperSpeed = !SuperSpeed;
                if (!SuperSpeed && pm != null) pm.forwardCurrSpeed = pm.forwardDefaultSpeed;
                SetStatus($"Super Speed {(SuperSpeed ? "ENABLED" : "DISABLED")}.");
            }
            if (CustomButton(new Rect(x + bw + 6, y, bw, 34), "Full Heal (Max HP)", _buttonStyle))
            {
                if (p != null)
                {
                    p.health = p.baseHealth;
                    p.currentSicknessPercent = 0f;
                    p.IntoxicationAmount = 0f;
                    p.drunkPower = 0f;
                    SetStatus("Health restored to maximum. Sickness/Intoxication cleansed.");
                }
            }
            if (CustomButton(new Rect(x + (bw + 6) * 2, y, bw, 34), "Cleanse Sickness / Drunk", _buttonStyle))
            {
                if (p != null)
                {
                    p.currentSicknessPercent = 0f;
                    p.IntoxicationAmount = 0f;
                    p.drunkPower = 0f;
                    SetStatus("All negative status effects cleansed.");
                }
            }
            y += 48;

            // Co-op State Actions
            GUI.Label(new Rect(x, y, w, 22), "Co-op State Actions (Downed / Revive Testing)", _sectionStyle);
            y += 26;

            if (CustomButton(new Rect(x, y, bw, 32), "Force Down Self (F11)", _buttonStyle))
            {
                DownedState.EnterDowned();
                SetStatus("Forced self into downed state.");
            }
            if (CustomButton(new Rect(x + bw + 6, y, bw, 32), "Self Revive (F10)", _buttonStyle))
            {
                DownedState.Revive();
                SetStatus("Self revived from downed state.");
            }
            if (CustomButton(new Rect(x + (bw + 6) * 2, y, bw, 32), "Trigger Party Wipe (Game Over)", _buttonStyle))
            {
                DownedState.TriggerGameOver();
                SetStatus("Party wipe / game over triggered.");
            }
            y += 40;

            if (CustomButton(new Rect(x, y, bw, 32), "Cutscene: Play (scene mgr)", _buttonStyle))
            {
                var cm = UnityEngine.Object.FindObjectOfType<Il2Cpp.CutsceneManager>();
                if (cm == null) SetStatus("No CutsceneManager in this scene.");
                else { Hooks.CutsceneDetours.CallPlay(cm.Pointer, false, broadcast: true); SetStatus("Played cutscene idx=" + cm.cutsceneIDX); }
            }
            if (CustomButton(new Rect(x + bw + 6, y, bw, 32), "Cutscene: Stop (skip)", _buttonStyle))
            {
                var cm = UnityEngine.Object.FindObjectOfType<Il2Cpp.CutsceneManager>();
                if (cm == null) SetStatus("No CutsceneManager in this scene.");
                else { Hooks.CutsceneDetours.CallStop(cm.Pointer, true, broadcast: true); SetStatus("Stopped cutscene."); }
            }
            y += 44;

            // Save & Checkpoint Management
            GUI.Label(new Rect(x, y, w, 22), "Save & Checkpoint Management", _sectionStyle);
            y += 26;

            float halfW = (w - 6) / 2f;
            if (CustomButton(new Rect(x, y, halfW, 32), "<b>💾 Force Auto-Save</b>", _buttonStyle))
            {
                try
                {
                    SaveSystem.SaveGame(true);
                    SetStatus("Force Auto-Save executed: game state saved successfully.");
                }
                catch (Exception ex)
                {
                    SetStatus($"Force Auto-Save failed: {ex.Message}");
                }
            }
            if (CustomButton(new Rect(x + halfW + 6, y, halfW, 32), "<b>📂 Force Load Auto-Save (Latest)</b>", _buttonStyle))
            {
                try
                {
                    var mm = MainMenu.instance;
                    if (mm != null)
                    {
                        SetStatus("Force Load Auto-Save: reloading latest save slot...");
                        SetOpen(false);
                        mm.OnContinue(false);
                    }
                    else
                    {
                        SetStatus("MainMenu.instance is null — cannot reload save.");
                    }
                }
                catch (Exception ex)
                {
                    SetStatus($"Force Load Auto-Save failed: {ex.Message}");
                }
            }
            y += 38;

            ManualSave.RefreshLabel();
            string msLbl = ManualSave.Label;
            bool coopClient = !IronBlightMP.Sync.SaveSync.Disabled && IronBlightMP.Net.CoopNet.IsClient && IronBlightMP.Net.CoopNet.HasPeer;
            if (CustomButton(new Rect(x, y, halfW, 32), coopClient ? "<b>📌 Manual Save (host only)</b>" : "<b>📌 Manual Save (checkpoint)</b>", _buttonStyle))
                SetStatus(coopClient ? "Manual Save is host-only in co-op (the host's save is the shared world)." : ManualSave.BeginSave());
            if (CustomButton(new Rect(x + halfW + 6, y, halfW, 32), coopClient ? "<b>📍 Ask host to reload</b>" : "<b>📍 Manual Load</b>" + (msLbl != null ? " — " + msLbl : " — none"), _buttonStyle))
            {
                if (coopClient) { IronBlightMP.Sync.SaveSync.RequestReload(); SetStatus("Asked the host to reload the latest save (coordinated load)."); }
                else
                {
                    string r = ManualSave.Load();
                    if (r.StartsWith("Manual Load: restored")) SetOpen(false);
                    SetStatus(r);
                }
            }
            y += 38;
            GUI.Label(new Rect(x, y, w, 20), IronBlightMP.Sync.SaveSync.StatusLine() + "  [" + IronBlightMP.Sync.SaveSync.RedirectInfo() + "]", _labelStyle);
            y += 24;

            // Backpack Upgrade
            GUI.Label(new Rect(x, y, w, 22), "Backpack Upgrade", _sectionStyle);
            y += 26;

            float bpW = (w - 12) / 3f;
            if (CustomButton(new Rect(x, y, bpW, 30), "Small Backpack", _buttonStyle))
            {
                if (inv != null) { inv.SetBackpack(PlayerInventory.Backpack.small); SetStatus("Backpack set to Small."); }
            }
            if (CustomButton(new Rect(x + bpW + 6, y, bpW, 30), "Medium Backpack", _buttonStyle))
            {
                if (inv != null) { inv.SetBackpack(PlayerInventory.Backpack.medium); SetStatus("Backpack set to Medium."); }
            }
            if (CustomButton(new Rect(x + (bpW + 6) * 2, y, bpW, 30), "Large Backpack", _buttonStyle))
            {
                if (inv != null) { inv.SetBackpack(PlayerInventory.Backpack.large); SetStatus("Backpack set to Large."); }
            }
        }

        #endregion

        #region Tab 1: Weapons & Ammo
        private static void DrawWeaponsTab(float x, float y, float w)
        {
            var inv = PlayerInventory.instance;
            if (inv == null)
            {
                GUI.Label(new Rect(x, y, w, 22), "<i>PlayerInventory is null (not in gameplay scene).</i>", _labelStyle);
                return;
            }

            GUI.Label(new Rect(x, y, w, 22), "Grant & Equip Weapons", _sectionStyle);
            y += 24;

            float cw = (w - 18) / 4f;

            // Row 1: Handguns & Shotguns
            DrawWeaponCard(x, y, cw, 60, "Pistol", "pistol");
            DrawWeaponCard(x + cw + 6, y, cw, 60, "Revolver", "revolver");
            DrawWeaponCard(x + (cw + 6) * 2, y, cw, 60, "Double Barrel", "doubleBarrel");
            DrawWeaponCard(x + (cw + 6) * 3, y, cw, 60, "Pump Action", "pumpAction");
            y += 66;

            // Row 2: SMGs & Rifles
            DrawWeaponCard(x, y, cw, 60, "SMG", "smg");
            DrawWeaponCard(x + cw + 6, y, cw, 60, "PP-91 Kedr", "pp91");
            DrawWeaponCard(x + (cw + 6) * 2, y, cw, 60, "SR-3M Vikhr", "sr3m");
            DrawWeaponCard(x + (cw + 6) * 3, y, cw, 60, "Bolt Action", "boltAction");
            y += 66;

            // Row 3: Melee
            DrawWeaponCard(x, y, cw, 60, "Lead Pipe", "pipe");
            DrawWeaponCard(x + cw + 6, y, cw, 60, "Spade", "spade");
            DrawWeaponCard(x + (cw + 6) * 2, y, cw, 60, "Club", "club");

            if (CustomButton(new Rect(x + (cw + 6) * 3, y, cw, 60), "<b>★ Grant All\nWeapons ★</b>", _activeButtonStyle))
            {
                GrantAllWeapons();
            }
            y += 72;

            // Ammunition Section
            GUI.Label(new Rect(x, y, w, 22), "Ammunition Spawner & Refill", _sectionStyle);
            y += 24;

            float aw = (w - 12) / 3f;
            DrawAmmoCard(x, y, aw, 54, "Pistol Ammo", "pistol", Ammo.Type.pistol, 20);
            DrawAmmoCard(x + aw + 6, y, aw, 54, "Shotgun Shells", "shotgun", Ammo.Type.shotgun, 10);
            DrawAmmoCard(x + (aw + 6) * 2, y, aw, 54, "SMG Ammo", "smg", Ammo.Type.smg, 30);
            y += 60;

            DrawAmmoCard(x, y, aw, 54, "Rifle Ammo", "rifle", Ammo.Type.rifle, 10);
            DrawAmmoCard(x + aw + 6, y, aw, 54, "Revolver Ammo", "revolver", Ammo.Type.revolver, 10);
            DrawAmmoCard(x + (aw + 6) * 2, y, aw, 54, "Assault Rifle", "ar", Ammo.Type.assaultRifle, 30);
            y += 60;

            if (CustomButton(new Rect(x, y, w, 32), "<b>★ Refill Owned Weapons' Ammo ★</b>", _activeButtonStyle))
            {
                RefillAllAmmo();
            }
        }

        // Display reads only the cached ownership flag (no per-frame IL2CPP getter — that was the
        // 0x80131506 crash surface). The Gun object is resolved live only on a Grant/Equip click.
        private static void DrawWeaponCard(float cx, float cy, float cw, float ch, string displayName, string weaponId)
        {
            GUI.Box(new Rect(cx, cy, cw, ch), GUIContent.none, _boxStyle);
            bool owned = _owned.TryGetValue(weaponId, out bool o) && o;
            string info = owned ? displayName : $"{displayName} (—)";
            GUI.Label(new Rect(cx + 6, cy + 4, cw - 12, 18), $"<b>{info}</b>", _labelStyle);

            float half = (cw - 16) / 2f;
            if (CustomButton(new Rect(cx + 6, cy + 28, half, 26), "Grant", _buttonStyle))
            {
                GrantWeapon(ResolveGun(weaponId));
            }
            if (CustomButton(new Rect(cx + 10 + half, cy + 28, half, 26), "Equip", _buttonStyle))
            {
                EquipWeapon(ResolveGun(weaponId), weaponId);
            }
        }

        // Resolve a weapon id to its live Gun on click (never per-frame).
        internal static Gun ResolveGun(string weaponId)
        {
            var inv = PlayerInventory.instance;
            if (inv == null) return null;
            switch (weaponId)
            {
                case "pistol": return inv.pistol;
                case "revolver": return inv.revolver;
                case "doubleBarrel": return inv.doubleBarrel;
                case "pumpAction": return inv.pumpAction;
                case "smg": return inv.smg;
                case "pp91": return inv.pp91;
                case "sr3m": return inv.sr3m;
                case "boltAction": return inv.boltAction;
                case "pipe": return inv.pipe;
                case "spade": return inv.spade;
                case "club": return inv.club;
                default: return null;
            }
        }

        // ---- Native calls for value-type-arg game methods (no il2cpp_value_box crash) ----------
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int AddAmmoDel(IntPtr self, IntPtr ammo, int count, IntPtr methodInfo);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void UpdateAmmoDel(IntPtr self, byte isTurnAllOff, IntPtr methodInfo);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private unsafe delegate void SpawnDropDel(IntPtr self, Vector3* pos, IntPtr itemName, int ammoCount, IntPtr methodInfo);

        private static AddAmmoDel _addAmmoFn;
        private static UpdateAmmoDel _updateAmmoFn;
        private static SpawnDropDel _spawnDropFn;

        private static AddAmmoDel ResolveAddAmmo()
        {
            if (_addAmmoFn != null) return _addAmmoFn;
            IntPtr ptr = NativeHooks.ResolveNative(typeof(PlayerInventory), nameof(PlayerInventory.AddAmmo),
                new[] { typeof(Ammo), typeof(int) }, "PlayerInventory.AddAmmo");
            if (ptr != IntPtr.Zero) _addAmmoFn = Marshal.GetDelegateForFunctionPointer<AddAmmoDel>(ptr);
            return _addAmmoFn;
        }

        private static UpdateAmmoDel ResolveUpdateAmmo()
        {
            if (_updateAmmoFn != null) return _updateAmmoFn;
            IntPtr ptr = NativeHooks.ResolveNative(typeof(BeltUI), nameof(BeltUI.UpdateAmmo),
                new[] { typeof(bool) }, "BeltUI.UpdateAmmo");
            if (ptr != IntPtr.Zero) _updateAmmoFn = Marshal.GetDelegateForFunctionPointer<UpdateAmmoDel>(ptr);
            return _updateAmmoFn;
        }

        private static SpawnDropDel ResolveSpawnDrop()
        {
            if (_spawnDropFn != null) return _spawnDropFn;
            IntPtr ptr = NativeHooks.ResolveNative(typeof(ItemSpawnManager), nameof(ItemSpawnManager.SpawnItemInventoryDrop),
                new[] { typeof(Vector3), typeof(string), typeof(int) }, "ItemSpawnManager.SpawnItemInventoryDrop");
            if (ptr != IntPtr.Zero) _spawnDropFn = Marshal.GetDelegateForFunctionPointer<SpawnDropDel>(ptr);
            return _spawnDropFn;
        }

        private static void CallBeltUpdateAmmo(bool isTurnAllOff)
        {
            var belt = BeltUI.instance;
            if (belt == null) return;
            var fn = ResolveUpdateAmmo();
            if (fn == null) { MelonLogger.Warning("[dbg-menu] BeltUI.UpdateAmmo native pointer not resolved."); return; }
            fn(belt.Pointer, (byte)(isTurnAllOff ? 1 : 0), IntPtr.Zero);
        }

        private static readonly Dictionary<Ammo.Type, Ammo> _ammoTemplates = new Dictionary<Ammo.Type, Ammo>();

        private static Ammo FindAmmoTemplate(PlayerInventory inv, Ammo.Type type)
        {
            if (_ammoTemplates.TryGetValue(type, out var cached) && cached != null)
                return cached;

            try
            {
                var owned = inv?.GetAllAmmo();
                if (owned != null)
                    for (int i = 0; i < owned.Count; i++)
                        if (owned[i] != null) _ammoTemplates[owned[i].ammoType] = owned[i];
            }
            catch { }

            if (_ammoTemplates.TryGetValue(type, out cached) && cached != null)
                return cached;

            try
            {
                var all = Resources.FindObjectsOfTypeAll<Ammo>();
                if (all != null)
                    foreach (var a in all)
                        if (a != null && (!_ammoTemplates.TryGetValue(a.ammoType, out var cur) || cur == null))
                            _ammoTemplates[a.ammoType] = a;
            }
            catch { }

            if (_ammoTemplates.TryGetValue(type, out cached) && cached != null)
                return cached;

            try
            {
                var loaded = Resources.LoadAll<Ammo>("");
                if (loaded != null)
                    foreach (var a in loaded)
                        if (a != null && (!_ammoTemplates.TryGetValue(a.ammoType, out var cur) || cur == null))
                            _ammoTemplates[a.ammoType] = a;
            }
            catch { }

            return _ammoTemplates.TryGetValue(type, out cached) && cached != null ? cached : null;
        }

        private static bool HasAmmoBox(PlayerInventory inv, Ammo.Type type)
        {
            var items = inv?.items;
            if (items == null) return false;
            for (int i = 0; i < items.Count; i++)
            {
                var a = items[i]?.TryCast<Ammo>();
                if (a != null && a.ammoType == type) return true;
            }
            return false;
        }

        private static int GetAmmoBoxSize(PlayerInventory inv, Ammo.Type type)
        {
            if (inv == null) return 0;
            switch (type)
            {
                case Ammo.Type.pistol: return inv.pistolAmmoMax;
                case Ammo.Type.shotgun: return inv.shotgunAmmoMax;
                case Ammo.Type.smg: return inv.smgAmmoMax;
                case Ammo.Type.rifle: return inv.rifleAmmoMax;
                case Ammo.Type.revolver: return inv.revolverAmmoMax;
                case Ammo.Type.assaultRifle: return inv.assaultRifleAmmoMax;
                default: return 0;
            }
        }

        private static int GetAmmoCount(PlayerInventory inv, Ammo.Type type)
        {
            if (inv == null) return 0;
            switch (type)
            {
                case Ammo.Type.pistol: return inv.pistolAmmoCount;
                case Ammo.Type.shotgun: return inv.shotgunAmmoCount;
                case Ammo.Type.smg: return inv.smgAmmoCount;
                case Ammo.Type.rifle: return inv.rifleAmmoCount;
                case Ammo.Type.revolver: return inv.revolverAmmoCount;
                case Ammo.Type.assaultRifle: return inv.assaultRifleAmmoCount;
                default: return 0;
            }
        }

        /// <summary>Calls the game's own PlayerInventory.AddAmmo(ammo, amount) natively and updates BeltUI.</summary>
        internal static int GrantAmmo(PlayerInventory inv, Ammo.Type type, int amount, out bool backpackFull)
        {
            backpackFull = false;
            if (inv == null || amount <= 0) return 0;

            var ammo = FindAmmoTemplate(inv, type);
            if (ammo == null)
            {
                MelonLogger.Warning($"[dbg-menu] No Ammo asset found for type {type}.");
                return 0;
            }

            // PlayerInventory.AddAmmo adds the first box to inv.items BEFORE checking maxItems in
            // AddAmmoWithOverflow, so guard here to avoid overflowing a full backpack.
            if (inv.items == null) inv.items = new Il2CppSystem.Collections.Generic.List<AbstractInventoryItem>();
            if (!HasAmmoBox(inv, type) && inv.maxItems > 0 && inv.items.Count >= inv.maxItems)
            {
                backpackFull = true;
                return 0;
            }

            var addFn = ResolveAddAmmo();
            if (addFn == null)
            {
                MelonLogger.Warning("[dbg-menu] PlayerInventory.AddAmmo native pointer not resolved.");
                return 0;
            }

            int added = addFn(inv.Pointer, ammo.Pointer, amount, IntPtr.Zero);
            if (added < amount && inv.maxItems > 0 && inv.items.Count >= inv.maxItems)
                backpackFull = true;

            CallBeltUpdateAmmo(false);
            return added;
        }

        // ammoKey indexes the once/frame cache; clicks call GrantAmmo (native AddAmmo + BeltUI.UpdateAmmo).
        private static void DrawAmmoCard(float cx, float cy, float cw, float ch, string title, string ammoKey, Ammo.Type ammoType, int increment)
        {
            GUI.Box(new Rect(cx, cy, cw, ch), GUIContent.none, _boxStyle);
            int curr = _ammoCount.TryGetValue(ammoKey, out int c) ? c : 0;
            int boxSize = _ammoMax.TryGetValue(ammoKey, out int m) ? m : 0;
            GUI.Label(new Rect(cx + 6, cy + 3, cw - 12, 18), $"<b>{title}</b>: {curr} (box: {boxSize})", _labelStyle);

            float half = (cw - 16) / 2f;
            if (CustomButton(new Rect(cx + 6, cy + 24, half, 24), $"+{increment}", _buttonStyle))
            {
                var inv = PlayerInventory.instance;
                int added = GrantAmmo(inv, ammoType, increment, out bool full);
                if (added > 0 && full)
                    SetStatus($"Added +{added} {title} (backpack full {inv.items.Count}/{inv.maxItems}).");
                else if (added > 0)
                    SetStatus($"Added +{added} {title}.");
                else if (full)
                    SetStatus($"Backpack full ({inv.items.Count}/{inv.maxItems}) — cannot add {title}.");
                else
                    SetStatus($"Could not add {title} (no Ammo asset or AddAmmo unavailable).");
            }
            if (CustomButton(new Rect(cx + 10 + half, cy + 24, half, 24), "+1 Box", _buttonStyle))
            {
                var inv = PlayerInventory.instance;
                int amt = boxSize > 0 ? boxSize : increment;
                int added = GrantAmmo(inv, ammoType, amt, out bool full);
                if (added > 0 && full)
                    SetStatus($"Added +{added} {title} (backpack full {inv.items.Count}/{inv.maxItems}).");
                else if (added > 0)
                    SetStatus($"Added +1 box ({added}) {title}.");
                else if (full)
                    SetStatus($"Backpack full ({inv.items.Count}/{inv.maxItems}) — cannot add {title}.");
                else
                    SetStatus($"Could not add {title} (no Ammo asset or AddAmmo unavailable).");
            }
        }

        // ---- Spawn Items on the ground ----------------------------------------------------------
        // The catalog is enumerated ONCE from ItemSpawnManager.instance.itemPrefabPool and cached as
        // plain managed strings; OnGUI reads only those strings (never per-frame IL2CPP getters).
        private static readonly List<string> _spawnCatalog = new List<string>();
        private static bool _catalogBuilt;
        private static int _spawnPage;
        private static int _spawnAmmo = 30;

        // Async SpawnItemInventoryDrop poll (~0.15s interval, up to ~2s unscaledTime).
        private static string _pendingSpawnName;
        private static int _pendingSpawnBefore;
        private static float _pendingSpawnNextPoll;
        private static float _pendingSpawnDeadline;
        private const float SpawnPollInterval = 0.15f;
        private const float SpawnPollTimeout = 2.0f;

        private static void BuildSpawnCatalog()
        {
            _spawnCatalog.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var mgr = ItemSpawnManager.instance;
            if (mgr == null)
            {
                _catalogBuilt = false;
                SetStatus("ItemSpawnManager not ready — enter a gameplay scene.");
                return;
            }

            _catalogBuilt = true;
            try
            {
                var pool = mgr.itemPrefabPool;
                int total = pool?.Count ?? 0;
                MelonLogger.Msg($"[spawn] itemPrefabPool count = {total}");
                if (pool != null)
                {
                    for (int i = 0; i < pool.Count; i++)
                    {
                        var go = pool[i];
                        if (go == null) continue;
                        string n = go.name;
                        if (string.IsNullOrEmpty(n)) continue;
                        if (seen.Add(n)) _spawnCatalog.Add(n);
                    }
                }
            }
            catch (Exception e) { MelonLogger.Warning("[spawn] itemPrefabPool read failed: " + e.Message); }

            _spawnCatalog.Sort(StringComparer.OrdinalIgnoreCase);
            MelonLogger.Msg($"[spawn] catalog built: {_spawnCatalog.Count} prefab(s): {string.Join(", ", _spawnCatalog)}");
            SetStatus($"Item catalog: {_spawnCatalog.Count} spawnable prefab(s).");
        }

        private static void DrawSpawnTab(float x, float y, float w)
        {
            if (!_catalogBuilt) BuildSpawnCatalog();

            GUI.Label(new Rect(x, y, w, 22), "Spawn Items on the Ground (drops at your feet)", _sectionStyle);
            y += 24;

            if (CustomButton(new Rect(x, y, 150, 26), "↻ Rebuild Catalog", _buttonStyle)) BuildSpawnCatalog();
            GUI.Label(new Rect(x + 164, y + 3, 90, 20), $"Ammo: <b>{_spawnAmmo}</b>", _labelStyle);
            if (CustomButton(new Rect(x + 258, y, 30, 26), "-", _buttonStyle)) _spawnAmmo = Mathf.Max(0, _spawnAmmo - 10);
            if (CustomButton(new Rect(x + 292, y, 30, 26), "+", _buttonStyle)) _spawnAmmo += 10;
            y += 32;

            if (ItemSpawnManager.instance == null)
            {
                GUI.Label(new Rect(x, y, w, 20), "<i>ItemSpawnManager not ready — enter a gameplay scene.</i>", _labelStyle);
                return;
            }
            y += 4;

            if (_spawnCatalog.Count == 0)
            {
                GUI.Label(new Rect(x, y, w, 20), "<i>No items found — try Rebuild after loading into gameplay.</i>", _labelStyle);
                return;
            }

            // Paginated grid — GUI.BeginScrollView is unavailable in this Il2CppInterop build (unstrippable),
            // so we page through the catalog instead of scrolling.
            const float rowH = 32f;
            int cols = 3;
            float colW = (w - (cols - 1) * 6) / cols;
            float availH = _windowRect.height - (y - _windowRect.y) - 60f; // leave room for the pager row
            int rowsPerPage = Mathf.Max(1, (int)(availH / rowH));
            int perPage = rowsPerPage * cols;
            int pages = Mathf.Max(1, (_spawnCatalog.Count + perPage - 1) / perPage);
            _spawnPage = Mathf.Clamp(_spawnPage, 0, pages - 1);

            int start = _spawnPage * perPage;
            int end = Mathf.Min(start + perPage, _spawnCatalog.Count);
            for (int i = start; i < end; i++)
            {
                int idx = i - start, r = idx / cols, c = idx % cols;
                var br = new Rect(x + c * (colW + 6), y + r * rowH, colW, 28);
                if (CustomButton(br, _spawnCatalog[i], _buttonStyle)) SpawnItemOnGround(_spawnCatalog[i]);
            }

            float py = y + rowsPerPage * rowH + 4f;
            if (CustomButton(new Rect(x, py, 80, 26), "◀ Prev", _buttonStyle)) _spawnPage = Mathf.Max(0, _spawnPage - 1);
            GUI.Label(new Rect(x + 90, py + 3, w - 90, 20), $"Page {_spawnPage + 1}/{pages}  —  {_spawnCatalog.Count} items", _labelStyle);
            if (CustomButton(new Rect(x + w - 84, py, 80, 26), "Next ▶", _buttonStyle)) _spawnPage = Mathf.Min(pages - 1, _spawnPage + 1);
        }

        private static int CountInteractionObjects()
        {
            try { var a = UnityEngine.Object.FindObjectsOfType<InteractionObject>(); return a?.Length ?? -1; }
            catch { return -1; }
        }

        private static void CheckPendingSpawn()
        {
            if (_pendingSpawnName == null) return;
            float now = Time.unscaledTime;
            if (now < _pendingSpawnNextPoll) return;

            int after = CountInteractionObjects();
            if (after > _pendingSpawnBefore)
            {
                string name = _pendingSpawnName;
                int before = _pendingSpawnBefore;
                _pendingSpawnName = null;
                MelonLogger.Msg($"[spawn] '{name}' — InteractionObject count {before}->{after}");
                SetStatus($"Spawned '{name}' (pickups {before}->{after}).");
                return;
            }

            if (now >= _pendingSpawnDeadline)
            {
                string name = _pendingSpawnName;
                int before = _pendingSpawnBefore;
                _pendingSpawnName = null;
                MelonLogger.Warning($"[spawn] '{name}' timed out — InteractionObject count {before}->{after}");
                SetStatus($"Spawn '{name}' timed out (pickups {before}->{after}).");
                return;
            }

            _pendingSpawnNextPoll = now + SpawnPollInterval;
        }

        internal static unsafe bool SpawnItemOnGround(string prefabName)
        {
            var mgr = ItemSpawnManager.instance;
            var p = Player.instance;
            if (mgr == null || p == null) { SetStatus("Cannot spawn — no ItemSpawnManager / Player."); return false; }
            if (string.IsNullOrEmpty(prefabName)) { SetStatus("Cannot spawn — empty prefab name."); return false; }

            var spawnFn = ResolveSpawnDrop();
            if (spawnFn == null) { SetStatus("Cannot spawn — SpawnItemInventoryDrop native pointer not resolved."); return false; }

            // Place the item ON the ground: raycast down from above a point in front of the player
            // (the spawned pickups have no gravity, so they'd otherwise float where they appear).
            Vector3 ahead = p.transform.position + p.transform.forward * 1.2f;
            Vector3 pos = ahead;
            try
            {
                if (Physics.Raycast(ahead + Vector3.up * 1.5f, Vector3.down, out RaycastHit hit, 15f, ~0, QueryTriggerInteraction.Ignore))
                    pos = hit.point + Vector3.up * 0.05f;
            }
            catch (Exception e) { MelonLogger.Msg("[spawn] ground raycast failed, using feet pos: " + e.Message); }

            int before = CountInteractionObjects();
            IntPtr namePtr = IL2CPP.ManagedStringToIl2Cpp(prefabName);
            spawnFn(mgr.Pointer, &pos, namePtr, _spawnAmmo, IntPtr.Zero);
            MelonLogger.Msg($"[spawn] SpawnItemInventoryDrop('{prefabName}', ammo={_spawnAmmo}) at {pos}");

            float now = Time.unscaledTime;
            _pendingSpawnName = prefabName;
            _pendingSpawnBefore = before;
            _pendingSpawnNextPoll = now + SpawnPollInterval;
            _pendingSpawnDeadline = now + SpawnPollTimeout;
            SetStatus($"Spawning '{prefabName}' (ammo {_spawnAmmo})...");
            return true;
        }

        private static bool IsMelee(Gun gun) => gun != null && (gun.isMelee || gun.gunType == Ammo.Type.melee);

        private static int FullMeleeDurability(Gun gun)
        {
            if (gun == null) return 100;
            if (gun.baseAmmoCount > 0) return gun.baseAmmoCount;
            if (gun.baseAmmoCountNormal > 0) return gun.baseAmmoCountNormal;
            return 100;
        }

        // Gun.ammoCount is the rounds in the magazine for a firearm and the durability for a melee
        // weapon. The game sets it on pickup (TryAddItem writes the pickup's count); the menu bypasses
        // that, so the shared Gun asset keeps whatever raw value it had (seen: 123122277 on the SR-3M).
        // A full magazine is baseAmmoCount (GunHandler.OnEnable sizes the bullet display from it; a
        // chambered round may add one). Must run BEFORE the weapon activates: OnEnable picks the
        // normal/damaged/broken melee model from ammoCount.
        private static void PrepareLoadedAmmo(Gun gun, bool refill)
        {
            if (gun == null) return;
            bool melee = IsMelee(gun);
            int full = melee ? FullMeleeDurability(gun) : gun.baseAmmoCount;
            if (full <= 0) return;
            int cap = melee ? full : full + 1;
            if (refill || gun.ammoCount < 0 || gun.ammoCount > cap || (melee && gun.ammoCount == 0))
                gun.ammoCount = full;
        }

        // For a melee weapon that is already drawn: OnEnable chose its model before we repaired it.
        private static void RefreshActiveMeleeModel(Gun gun)
        {
            try
            {
                var gh = GunHandler.instance;
                if (gh == null || gun == null || !IsMelee(gun) || gh.currentGun == null || gh.currentGun.Pointer != gun.Pointer) return;
                float frac = gun.baseAmmoCount > 0 ? (float)gun.ammoCount / gun.baseAmmoCount : 1f;
                gh.normalMeleeModel?.SetActive(frac > 0.36f);
                gh.damagedMeleeModel?.SetActive(gun.ammoCount > 0 && frac <= 0.36f);
                gh.brokenMeleeModel?.SetActive(gun.ammoCount <= 0);
            }
            catch (Exception e) { MelonLogger.Warning($"[dbg-menu] melee model refresh failed: {e.Message}"); }
        }

        private static GameObject FindWeaponObject(Player p, string gunName)
        {
            if (p == null || string.IsNullOrEmpty(gunName) || p.weapons == null) return null;
            for (int i = 0; i < p.weapons.Count; i++)
            {
                var go = p.weapons[i];
                if (go != null && go.name == gunName) return go;
            }
            return null;
        }

        private static int EnsureQuickSlot(PlayerInventory inv, Gun gun, bool replaceIfFull)
        {
            if (inv == null || gun == null || inv.quickSlotGuns == null) return -1;
            int len = inv.quickSlotGuns.Length;
            int existing = -1;
            int empty = -1;
            for (int i = 0; i < len; i++)
            {
                var s = inv.quickSlotGuns[i];
                if (s == gun)
                {
                    if (existing < 0) existing = i;
                    else inv.quickSlotGuns[i] = null; // remove duplicate
                }
                else if (s == null && empty < 0)
                {
                    empty = i;
                }
            }
            if (existing >= 0) return existing;
            if (empty >= 0) { inv.quickSlotGuns[empty] = gun; return empty; }
            if (!replaceIfFull) return -1;

            // All quick slots full: replace the currently active weapon's slot (or slot 0 if none active).
            int replaceIdx = 0;
            var p = Player.instance;
            if (p != null)
            {
                for (int i = 0; i < len; i++)
                {
                    var s = inv.quickSlotGuns[i];
                    if (s == null) continue;
                    var go = FindWeaponObject(p, s.name);
                    if (go != null && go.activeSelf) { replaceIdx = i; break; }
                }
            }
            inv.quickSlotGuns[replaceIdx] = gun;
            return replaceIdx;
        }

        internal static bool GrantWeapon(Gun gun, bool silent = false)
        {
            var inv = PlayerInventory.instance;
            if (inv == null || gun == null) return false;

            if (inv.items == null) inv.items = new Il2CppSystem.Collections.Generic.List<AbstractInventoryItem>();
            bool alreadyOwned = inv.items.Contains(gun);
            if (alreadyOwned)
            {
                if (IsMelee(gun) && gun.ammoCount <= 0)
                {
                    PrepareLoadedAmmo(gun, refill: true);
                    RefreshActiveMeleeModel(gun);
                    EnsureQuickSlot(inv, gun, replaceIfFull: false);
                    InventoryUI.instance?.SetWeaponSlots();
                    if (!silent) SetStatus($"Repaired {gun.name} to {gun.ammoCount} durability.");
                }
                else
                {
                    PrepareLoadedAmmo(gun, refill: false); // only clears an out-of-range count
                    EnsureQuickSlot(inv, gun, replaceIfFull: false);
                    InventoryUI.instance?.SetWeaponSlots();
                    if (!silent) SetStatus($"{gun.name} is already owned.");
                }
                return true;
            }

            if (inv.maxItems > 0 && inv.items.Count >= inv.maxItems)
            {
                if (!silent) SetStatus($"Backpack full ({inv.items.Count}/{inv.maxItems}) — cannot grant {gun.name}.");
                return false;
            }

            PrepareLoadedAmmo(gun, refill: true); // full magazine, or full durability for melee

            inv.items.Add(gun);
            EnsureQuickSlot(inv, gun, replaceIfFull: false);
            InventoryUI.instance?.SetWeaponSlots();
            if (!silent)
                SetStatus($"Granted {gun.name}{(IsMelee(gun) ? $" (durability {gun.ammoCount})" : "")} to inventory.");
            return true;
        }

        private static string GetEquipBlockReason(Player p)
        {
            var blocks = new List<string>();
            try { if (p.isNoGuns) blocks.Add("isNoGuns"); } catch { }
            try { if (p.isBusy) blocks.Add("isBusy"); } catch { }
            try { if (p.isHolsterDraw) blocks.Add("isHolsterDraw"); } catch { }
            try { if (GunHandler.instance != null && GunHandler.instance.isReloading) blocks.Add("isReloading"); } catch { }
            return blocks.Count > 0 ? string.Join(", ", blocks) : null;
        }

        internal static void EquipWeapon(Gun gun, string weaponId)
        {
            var inv = PlayerInventory.instance;
            var p = Player.instance;
            if (inv == null || p == null || gun == null) return;

            var go = FindWeaponObject(p, gun.name);
            if (go == null)
            {
                MelonLogger.Warning($"[dbg-menu] Weapon '{gun.name}' not found in player.weapons.");
                SetStatus($"Weapon '{gun.name}' not found in player.weapons.");
                return;
            }

            // ActivateWeapon holsters the weapon if it is already active.
            if (go.activeSelf)
            {
                if (!GrantWeapon(gun, silent: false)) return;
                int curSlot = EnsureQuickSlot(inv, gun, replaceIfFull: true);
                InventoryUI.instance?.SetWeaponSlots();
                SetStatus($"{gun.name} is already equipped (slot {curSlot + 1}).");
                return;
            }

            // Check gates before touching inventory or quick slots so a blocked equip changes nothing.
            string preBlock = GetEquipBlockReason(p);
            if (preBlock != null)
            {
                MelonLogger.Warning($"[dbg-menu] Equip blocked for '{go.name}' ({preBlock}) — no slot changed.");
                SetStatus($"Could not equip {gun.name} ({preBlock}).");
                return;
            }

            bool owned = inv.items != null && inv.items.Contains(gun);
            if (!owned && inv.maxItems > 0 && inv.items != null && inv.items.Count >= inv.maxItems)
            {
                SetStatus($"Backpack full ({inv.items.Count}/{inv.maxItems}) — cannot equip {gun.name}.");
                return;
            }

            try
            {
                // Set the magazine / durability before activation: GunHandler.OnEnable reads it to pick
                // the melee model and the bullet display (otherwise the spade arrives "broken").
                PrepareLoadedAmmo(gun, refill: !owned);
                p.ActivateWeapon(go.name);
                if (!go.activeSelf)
                {
                    string why = GetEquipBlockReason(p) ?? "unknown gate";
                    MelonLogger.Warning($"[dbg-menu] ActivateWeapon('{go.name}') did not activate ({why}) — no slot changed.");
                    SetStatus($"Could not equip {gun.name} ({why}).");
                    return;
                }

                GrantWeapon(gun, silent: true);
                int slot = EnsureQuickSlot(inv, gun, replaceIfFull: true);
                InventoryUI.instance?.SetWeaponSlots();
                SetStatus($"Equipped {gun.name} (slot {slot + 1}).");
            }
            catch (Exception e)
            {
                SetStatus($"Failed to equip {gun.name}: {e.Message}");
            }
        }

        internal static void GrantAllWeapons()
        {
            var inv = PlayerInventory.instance;
            if (inv == null) return;

            Gun[] guns = new Gun[] { inv.pistol, inv.revolver, inv.doubleBarrel, inv.pumpAction, inv.smg, inv.pp91, inv.sr3m, inv.boltAction, inv.pipe, inv.spade, inv.club };
            int added = 0, repaired = 0, skipped = 0;
            foreach (var g in guns)
            {
                if (g == null) continue;
                bool wasOwned = inv.items != null && inv.items.Contains(g);
                bool wasBrokenMelee = wasOwned && IsMelee(g) && g.ammoCount <= 0;
                if (GrantWeapon(g, silent: true))
                {
                    if (!wasOwned) added++;
                    else if (wasBrokenMelee) repaired++;
                }
                else
                {
                    skipped++;
                }
            }
            string ammoMsg = RefillAllAmmo(quiet: true);
            string msg = $"Weapons: +{added}";
            if (repaired > 0) msg += $", repaired {repaired}";
            if (skipped > 0) msg += $", {skipped} skipped (backpack full {inv.items.Count}/{inv.maxItems})";
            SetStatus($"{msg}. {ammoMsg}");
        }

        internal static string RefillAllAmmo(bool quiet = false)
        {
            var inv = PlayerInventory.instance;
            if (inv == null) return "No PlayerInventory.";

            Gun[] guns = new Gun[] { inv.pistol, inv.revolver, inv.doubleBarrel, inv.pumpAction, inv.smg, inv.pp91, inv.sr3m, inv.boltAction };
            var ownedTypes = new List<Ammo.Type>();
            foreach (var g in guns)
            {
                if (g == null || IsMelee(g)) continue;
                if (inv.items != null && inv.items.Contains(g) && !ownedTypes.Contains(g.gunType))
                    ownedTypes.Add(g.gunType);
            }

            if (ownedTypes.Count == 0)
            {
                string noneMsg = "No owned firearms to refill.";
                if (!quiet) SetStatus(noneMsg);
                return noneMsg;
            }

            int totalAdded = 0;
            bool full = false;
            foreach (var type in ownedTypes)
            {
                int boxSize = GetAmmoBoxSize(inv, type);
                if (boxSize <= 0) continue;
                int target = boxSize * 2;
                int need = target - GetAmmoCount(inv, type);
                if (need <= 0) continue;
                totalAdded += GrantAmmo(inv, type, need, out bool hitFull);
                if (hitFull) { full = true; break; }
            }

            string msg = full
                ? $"Backpack full ({inv.items.Count}/{inv.maxItems}). Added {totalAdded} rounds; stopped."
                : $"Refilled owned firearms (+{totalAdded} rounds).";
            if (!quiet) SetStatus(msg);
            return msg;
        }
        #endregion

        #region Tab 2: Tools & Keys
        private static void DrawToolsTab(float x, float y, float w)
        {
            var pkh = PuzzleKeyHandler.instance;
            if (pkh == null)
            {
                GUI.Label(new Rect(x, y, w, 22), "<i>PuzzleKeyHandler is null (not in gameplay scene).</i>", _labelStyle);
                return;
            }

            GUI.Label(new Rect(x, y, w, 22), "Puzzle Tools & Story Keys", _sectionStyle);
            y += 24;

            float qw = (w - 12) / 3f;
            if (CustomButton(new Rect(x, y, qw, 32), "<b>★ Give Blowtorch (F8) ★</b>", _activeButtonStyle))
            {
                GivePuzzleKey(PuzzleKey.KeyType.Blowtorch, select: true);
            }
            if (CustomButton(new Rect(x + qw + 6, y, qw, 32), "<b>★ Give ALL Keys & Tools ★</b>", _activeButtonStyle))
            {
                GiveAllPuzzleKeys();
            }
            if (CustomButton(new Rect(x + (qw + 6) * 2, y, qw, 32), "Clear All Keys", _buttonStyle))
            {
                if (pkh.ownedKeyTypes != null) pkh.ownedKeyTypes.Clear();
                pkh.SetKeyStates();
                SetStatus("Cleared all owned puzzle keys.");
            }
            y += 42;

            // Essential Tools
            GUI.Label(new Rect(x, y, w, 22), "Essential Tools", _sectionStyle);
            y += 24;

            float tw = (w - 24) / 5f;
            DrawToolBtn(x, y, tw, 28, "Blowtorch", PuzzleKey.KeyType.Blowtorch);
            DrawToolBtn(x + tw + 6, y, tw, 28, "Bolt Cutter", PuzzleKey.KeyType.BoltCutter);
            DrawToolBtn(x + (tw + 6) * 2, y, tw, 28, "Crowbar", PuzzleKey.KeyType.Crowbar);
            DrawToolBtn(x + (tw + 6) * 3, y, tw, 28, "Screwdriver", PuzzleKey.KeyType.Screwdriver);
            DrawToolBtn(x + (tw + 6) * 4, y, tw, 28, "Monkey Wrench", PuzzleKey.KeyType.MonkeyWrench);
            y += 34;

            DrawToolBtn(x, y, tw, 28, "Saw", PuzzleKey.KeyType.Saw);
            DrawToolBtn(x + tw + 6, y, tw, 28, "Hammer", PuzzleKey.KeyType.Hammer);
            DrawToolBtn(x + (tw + 6) * 2, y, tw, 28, "Lockpick", PuzzleKey.KeyType.lockpick);
            DrawToolBtn(x + (tw + 6) * 3, y, tw, 28, "Car Battery", PuzzleKey.KeyType.CarBattery);
            DrawToolBtn(x + (tw + 6) * 4, y, tw, 28, "Jerry Can", PuzzleKey.KeyType.JerryCan);
            y += 40;

            // Story & Area Keys
            GUI.Label(new Rect(x, y, w, 22), "Story & Area Keys", _sectionStyle);
            y += 24;

            DrawToolBtn(x, y, tw, 28, "Midtown Key", PuzzleKey.KeyType.MidtownKey);
            DrawToolBtn(x + tw + 6, y, tw, 28, "Depot Key", PuzzleKey.KeyType.DepotKey);
            DrawToolBtn(x + (tw + 6) * 2, y, tw, 28, "Workshop Key", PuzzleKey.KeyType.WorkshopAlleyKey);
            DrawToolBtn(x + (tw + 6) * 3, y, tw, 28, "Connector Key", PuzzleKey.KeyType.ConnectorKey);
            DrawToolBtn(x + (tw + 6) * 4, y, tw, 28, "Punch Card", PuzzleKey.KeyType.PunchCard);
            y += 34;

            DrawToolBtn(x, y, tw, 28, "Key 5", PuzzleKey.KeyType.key5);
            DrawToolBtn(x + tw + 6, y, tw, 28, "Key 6", PuzzleKey.KeyType.key6);
            DrawToolBtn(x + (tw + 6) * 2, y, tw, 28, "Key 7", PuzzleKey.KeyType.key7);
            DrawToolBtn(x + (tw + 6) * 3, y, tw, 28, "Key 8", PuzzleKey.KeyType.key8);
            DrawToolBtn(x + (tw + 6) * 4, y, tw, 28, "Crank Handle", PuzzleKey.KeyType.CrankHandle);
            y += 34;

            DrawToolBtn(x, y, tw, 28, "Valve Wheel", PuzzleKey.KeyType.ValveWheel);
            DrawToolBtn(x + tw + 6, y, tw, 28, "Fuel Canister", PuzzleKey.KeyType.FuelCanister);
            DrawToolBtn(x + (tw + 6) * 2, y, tw, 28, "Elect. Wire", PuzzleKey.KeyType.ElectricalWire);
            DrawToolBtn(x + (tw + 6) * 3, y, tw, 28, "Fuse", PuzzleKey.KeyType.Fuse);
            DrawToolBtn(x + (tw + 6) * 4, y, tw, 28, "Gear", PuzzleKey.KeyType.Gear);
        }

        private static void DrawToolBtn(float bx, float by, float bw, float bh, string label, PuzzleKey.KeyType keyType)
        {
            var pkh = PuzzleKeyHandler.instance;
            bool has = pkh != null && pkh.ownedKeyTypes != null && pkh.ownedKeyTypes.Contains(keyType);
            string btnText = has ? $"✓ {label}" : label;

            if (CustomButton(new Rect(bx, by, bw, bh), btnText, _buttonStyle, _toggleOnStyle, has))
            {
                GivePuzzleKey(keyType, select: true);
            }
        }

        private static void GivePuzzleKey(PuzzleKey.KeyType keyType, bool select = false)
        {
            var pkh = PuzzleKeyHandler.instance;
            if (pkh == null) return;

            if (pkh.ownedKeyTypes == null)
                pkh.ownedKeyTypes = new Il2CppSystem.Collections.Generic.List<PuzzleKey.KeyType>();

            if (!pkh.ownedKeyTypes.Contains(keyType))
            {
                pkh.ownedKeyTypes.Add(keyType);
            }

            try
            {
                pkh.SetKeyStates();
                if (select)
                {
                    pkh.SelectPuzzleKey(keyType);
                    pkh.TogglePuzzleItemSelectorOn();
                }
                SetStatus($"Granted tool/key: {keyType}");
            }
            catch (Exception e)
            {
                SetStatus($"Granted {keyType} (UI select threw: {e.Message})");
            }
        }

        private static void GiveAllPuzzleKeys()
        {
            var pkh = PuzzleKeyHandler.instance;
            if (pkh == null) return;

            if (pkh.ownedKeyTypes == null)
                pkh.ownedKeyTypes = new Il2CppSystem.Collections.Generic.List<PuzzleKey.KeyType>();

            var allValues = (PuzzleKey.KeyType[])Enum.GetValues(typeof(PuzzleKey.KeyType));
            int added = 0;
            foreach (var k in allValues)
            {
                if (k == PuzzleKey.KeyType.None) continue;
                if (!pkh.ownedKeyTypes.Contains(k))
                {
                    pkh.ownedKeyTypes.Add(k);
                    added++;
                }
            }

            try
            {
                pkh.SetKeyStates();
                pkh.SelectPuzzleKey(PuzzleKey.KeyType.Blowtorch);
                pkh.TogglePuzzleItemSelectorOn();
            }
            catch { }

            SetStatus($"Granted all {added} missing puzzle tools & keys!");
        }
        #endregion

        #region Tab 3: Enemies & AI
        private static void DrawEnemiesTab(float x, float y, float w)
        {
            var mgr = NPCManager.instance;
            var p = Player.instance;

            if (mgr == null || p == null)
            {
                GUI.Label(new Rect(x, y, w, 22), "<i>NPCManager or Player is null (not in gameplay scene).</i>", _labelStyle);
                return;
            }

            int aliveCount = 0;
            if (mgr.npcs != null)
            {
                for (int i = 0; i < mgr.npcs.Count; i++)
                {
                    if (mgr.npcs[i] != null && !mgr.npcs[i].GetIsDead()) aliveCount++;
                }
            }
            int spawnerCount = (mgr.npcSpawnersWithInactive ?? mgr.npcSpawners)?.Count ?? 0;

            GUI.Label(new Rect(x, y, w, 22), "Enemy & AI Management", _sectionStyle);
            y += 24;

            GUI.Label(new Rect(x, y, w, 22), $"Live Enemies in Scene: <b>{aliveCount}</b> | Total Spawners: <b>{spawnerCount}</b>", _labelStyle);
            y += 30;

            // Spawn Commands
            GUI.Label(new Rect(x, y, w, 22), "Spawn & Inspect Commands", _sectionStyle);
            y += 24;

            float half = (w - 6) / 2f;
            if (CustomButton(new Rect(x, y, half, 34), "<b>Spawn Enemy at Nearest Spawner (F6)</b>", _buttonStyle))
            {
                if (CoopNet.IsHost)
                {
                    DebugHotkeys.SpawnEnemyNear(p.transform.position);
                    SetStatus("Spawned enemy at nearest spawner.");
                }
                else if (CoopNet.IsClient)
                {
                    CoopNet.RequestSpawnEnemy(p.transform.position.x, p.transform.position.y, p.transform.position.z);
                    SetStatus("Client requested enemy spawn from host.");
                }
                else
                {
                    DebugHotkeys.SpawnEnemyNear(p.transform.position);
                    SetStatus("Spawned enemy locally.");
                }
            }
            if (CustomButton(new Rect(x + half + 6, y, half, 34), "<b>Dump Nearest NPC Animator (F9)</b>", _buttonStyle))
            {
                DebugHotkeys.DumpNearestNpcAnimator();
                SetStatus("Dumped nearest NPC animator parameters to MelonLoader log.");
            }
            y += 44;

            // Clear & Pacify Commands
            GUI.Label(new Rect(x, y, w, 22), "Clear & Pacify Commands", _sectionStyle);
            y += 24;

            float third = (w - 12) / 3f;
            if (CustomButton(new Rect(x, y, third, 32), "<b>Kill Nearest (F7)</b>", _buttonStyle))
            {
                if (CoopNet.IsHost)
                {
                    DebugHotkeys.KillEnemyNear(p.transform.position);
                    SetStatus("Killed nearest live enemy.");
                }
                else if (CoopNet.IsClient)
                {
                    CoopNet.RequestKillEnemy(p.transform.position.x, p.transform.position.y, p.transform.position.z);
                    SetStatus("Client requested enemy kill from host.");
                }
            }
            if (CustomButton(new Rect(x + third + 6, y, third, 32), "<b>Kill ALL Enemies</b>", _buttonStyle))
            {
                try
                {
                    Sync.KillZoneSync.RunVanilla(mgr);
                    SetStatus("Killed all zombies in scene.");
                }
                catch (Exception e)
                {
                    SetStatus($"KillAllZombies threw: {e.Message}");
                }
            }
            if (CustomButton(new Rect(x + (third + 6) * 2, y, third, 32), "<b>Calm All Enemies</b>", _buttonStyle))
            {
                try
                {
                    mgr.CalmDown();
                    SetStatus("Calmed down all alerted enemies.");
                }
                catch (Exception e)
                {
                    SetStatus($"CalmDown threw: {e.Message}");
                }
            }
        }
        #endregion

        #region Tab 4: Teleport & Scenes
        private static void DrawTeleportTab(float x, float y, float w)
        {
            var p = Player.instance;
            string currentScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;

            GUI.Label(new Rect(x, y, w, 22), "Scene & Level Warping", _sectionStyle);
            y += 24;

            float sw = (w - 24) / 5f;
            DrawSceneWarpBtn(x, y, sw, 30, "Prasnova (City)", "Prasnova");
            DrawSceneWarpBtn(x + sw + 6, y, sw, 30, "Dormitory", "Dormitory");
            DrawSceneWarpBtn(x + (sw + 6) * 2, y, sw, 30, "Tutorial", "Tutorial");
            DrawSceneWarpBtn(x + (sw + 6) * 3, y, sw, 30, "Epilogue", "Epilogue");
            DrawSceneWarpBtn(x + (sw + 6) * 4, y, sw, 30, "MainMenu", "MainMenu");
            y += 40;

            // Co-op & Spawner Warping
            GUI.Label(new Rect(x, y, w, 22), "Quick Teleports & Save State", _sectionStyle);
            y += 24;

            float hw = (w - 6) / 2f;
            if (CustomButton(new Rect(x, y, hw, 32), "<b>Teleport to Teammate Avatar</b>", _buttonStyle))
            {
                if (p != null)
                {
                    if (PlayerSync.TryGetNearestAvatarPos(p.transform.position, out Vector3 targetPos))
                    {
                        p.transform.position = targetPos + Vector3.up * 0.1f;
                        SetStatus($"Teleported to teammate at ({targetPos.x:F1}, {targetPos.y:F1}, {targetPos.z:F1}).");
                    }
                    else
                    {
                        SetStatus("No remote teammate avatar found in scene.");
                    }
                }
            }
            if (CustomButton(new Rect(x + hw + 6, y, hw, 32), "<b>Teleport to Nearest Spawner</b>", _buttonStyle))
            {
                WarpToNearestSpawner();
            }
            y += 38;

            if (CustomButton(new Rect(x, y, hw, 30), "<b>💾 Force Auto-Save</b>", _buttonStyle))
            {
                try
                {
                    SaveSystem.SaveGame(true);
                    SetStatus("Force Auto-Save executed: game state saved successfully.");
                }
                catch (Exception ex)
                {
                    SetStatus($"Force Auto-Save failed: {ex.Message}");
                }
            }
            if (CustomButton(new Rect(x + hw + 6, y, hw, 30), "<b>📂 Force Load Auto-Save (Latest)</b>", _buttonStyle))
            {
                try
                {
                    var mm = MainMenu.instance;
                    if (mm != null)
                    {
                        SetStatus("Force Load Auto-Save: reloading latest save slot...");
                        SetOpen(false);
                        mm.OnContinue(false);
                    }
                    else
                    {
                        SetStatus("MainMenu.instance is null — cannot reload save.");
                    }
                }
                catch (Exception ex)
                {
                    SetStatus($"Force Load Auto-Save failed: {ex.Message}");
                }
            }
            y += 42;


            // Location Bookmarks
            GUI.Label(new Rect(x, y, w, 22), "Location Bookmarks (5 Slots)", _sectionStyle);
            y += 24;

            for (int i = 0; i < Bookmarks.Length; i++)
            {
                int slot = i;
                ref var bm = ref Bookmarks[slot];

                GUI.Box(new Rect(x, y, w, 32), GUIContent.none, _boxStyle);
                string desc = bm.Set ? $"Slot {slot + 1}: [{bm.SceneName}] ({bm.Position.x:F1}, {bm.Position.y:F1}, {bm.Position.z:F1})" : $"Slot {slot + 1}: <i>(Empty)</i>";
                GUI.Label(new Rect(x + 8, y + 5, w - 270, 22), desc, _labelStyle);

                if (CustomButton(new Rect(x + w - 250, y + 4, 90, 24), "Save Pos", _buttonStyle))
                {
                    if (p != null)
                    {
                        bm.Set = true;
                        bm.Position = p.transform.position;
                        bm.SceneName = currentScene;
                        SetStatus($"Saved bookmark slot {slot + 1} at ({bm.Position.x:F1}, {bm.Position.y:F1}, {bm.Position.z:F1}).");
                    }
                }

                if (bm.Set)
                {
                    if (CustomButton(new Rect(x + w - 155, y + 4, 90, 24), "Warp", _buttonStyle))
                    {
                        if (p != null)
                        {
                            if (bm.SceneName == currentScene)
                            {
                                p.transform.position = bm.Position + Vector3.up * 0.1f;
                                SetStatus($"Teleported to bookmark slot {slot + 1}.");
                            }
                            else
                            {
                                SetStatus($"Bookmark slot {slot + 1} is in scene '{bm.SceneName}' (current is '{currentScene}').");
                            }
                        }
                    }
                    if (CustomButton(new Rect(x + w - 60, y + 4, 55, 24), "Clear", _buttonStyle))
                    {
                        bm.Set = false;
                        SetStatus($"Cleared bookmark slot {slot + 1}.");
                    }
                }

                y += 36;
            }
        }

        private static void DrawSceneWarpBtn(float bx, float by, float bw, float bh, string label, string sceneName)
        {
            if (CustomButton(new Rect(bx, by, bw, bh), label, _buttonStyle))
            {
                SetStatus($"Loading level '{sceneName}'...");
                try
                {
                    var mm = MainMenu.instance;
                    if (mm != null)
                    {
                        mm.OnLoadLevel(sceneName);
                    }
                    else
                    {
                        UnityEngine.SceneManagement.SceneManager.LoadScene(sceneName);
                    }
                }
                catch (Exception e)
                {
                    SetStatus($"Failed to load level {sceneName}: {e.Message}");
                }
            }
        }

        private static void WarpToNearestSpawner()
        {
            var p = Player.instance;
            var mgr = NPCManager.instance;
            if (p == null || mgr == null) return;

            var spawners = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
            if (spawners == null || spawners.Count == 0) { SetStatus("No spawners in level."); return; }

            Vector3 pp = p.transform.position;
            NPCSpawner best = null;
            float bestDist = float.MaxValue;
            for (int i = 0; i < spawners.Count; i++)
            {
                var s = spawners[i];
                if (s == null) continue;
                float d = (s.transform.position - pp).sqrMagnitude;
                if (d < bestDist && d > 4f)
                {
                    bestDist = d;
                    best = s;
                }
            }

            if (best != null)
            {
                p.transform.position = best.transform.position + Vector3.up * 0.1f;
                SetStatus($"Teleported to spawner '{best.name}' ({Mathf.Sqrt(bestDist):F1}m away).");
            }
            else
            {
                SetStatus("No suitable spawner found.");
            }
        }
        #endregion

        #region Tab 5: Network & Co-op
        private static void DrawNetworkTab(float x, float y, float w)
        {
            GUI.Label(new Rect(x, y, w, 22), "Live Connection Diagnostics", _sectionStyle);
            y += 24;

            string role = CoopNet.IsHost ? "<color=#55ff55>HOST</color>" : CoopNet.IsClient ? "<color=#55ffff>CLIENT</color>" : "<color=#ffaa55>OFF / LOOPBACK</color>";
            GUI.Label(new Rect(x, y, w, 22), $"Running: <b>{CoopNet.IsRunning}</b> | Network Role: <b>{role}</b>", _labelStyle);
            y += 24;
            GUI.Label(new Rect(x, y, w, 22), $"Local Downed: <b>{DownedState.IsDowned}</b> | Remote Downed: <b>{ReviveSystem.RemoteDowned}</b>", _labelStyle);
            y += 34;

            // Network Actions
            GUI.Label(new Rect(x, y, w, 22), "Network Actions & Test Packets", _sectionStyle);
            y += 24;

            float third = (w - 12) / 3f;
            if (CustomButton(new Rect(x, y, third, 32), "<b>Send Revive Packet</b>", _buttonStyle))
            {
                CoopNet.SendRevive();
                SetStatus("Sent PlayerRevive packet.");
            }
            if (CustomButton(new Rect(x + third + 6, y, third, 32), "<b>Send Downed State (True)</b>", _buttonStyle))
            {
                CoopNet.SendDowned(true);
                SetStatus("Sent PlayerDowned(true) packet.");
            }
            if (CustomButton(new Rect(x + (third + 6) * 2, y, third, 32), "<b>Send Test Damage (10 HP)</b>", _buttonStyle))
            {
                CoopNet.SendPlayerDamage(10f);
                SetStatus("Sent PlayerDamage(10) packet to remote peer.");
            }
            y += 44;

            // Maintenance
            GUI.Label(new Rect(x, y, w, 22), "Mod Maintenance & State Reset", _sectionStyle);
            y += 24;

            if (CustomButton(new Rect(x, y, third, 30), "<b>Assert Background Run</b>", _buttonStyle))
            {
                Application.runInBackground = true;
                SetStatus("Application.runInBackground set to true.");
            }
            if (CustomButton(new Rect(x + third + 6, y, third, 30), "<b>Clear Remote Avatars</b>", _buttonStyle))
            {
                PlayerSync.ClearAvatars();
                SetStatus("Cleared remote player avatars.");
            }
            if (CustomButton(new Rect(x + (third + 6) * 2, y, third, 30), "<b>Clear Mirrored Enemies</b>", _buttonStyle))
            {
                EnemySync.Clear();
                SetStatus("Cleared mirrored enemy puppets.");
            }
        }
        #endregion
    }
}


