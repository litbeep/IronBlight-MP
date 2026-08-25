using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Debugging
{
    /// <summary>
    /// In-game IMGUI Debug Menu toggled via F1 (or ~).
    /// Provides categorized developer utilities:
    ///   - Player & Cheats (God mode, heal, noclip, downed/revive, speed/stamina, backpack)
    ///   - Weapons & Ammo (Grant weapons, refill ammo, equip)
    ///   - Tools & Keys (Grant blowtorch, puzzle tools, all keys)
    ///   - Enemies & AI (Spawn, kill nearest, kill all, calm down, animator dump)
    ///   - Teleport & Scenes (Scene warp, 5-slot location bookmarks, teammate teleport)
    ///   - Network & Co-op (Live network status, peer info, test packets)
    /// </summary>
    internal static class DebugMenu
    {
        public static bool IsOpen { get; private set; }
        public static bool GodMode { get; set; }
        public static bool InfiniteStamina { get; set; }
        public static bool SuperSpeed { get; set; }

        private static Rect _windowRect = new Rect(60, 40, 800, 580);
        private static int _currentTab = 0;
        private static Vector2 _scrollPos = Vector2.zero;
        private static string _statusMessage = "Ready. Press F1 to toggle debug menu.";
        private static float _statusTime;

        // 5-slot location bookmarks
        private struct Bookmark
        {
            public bool Set;
            public Vector3 Position;
            public string SceneName;
            public string Label;
        }
        private static readonly Bookmark[] Bookmarks = new Bookmark[5];

        private static readonly string[] TabNames = new string[]
        {
            "Player & Cheats",
            "Weapons & Ammo",
            "Tools & Keys",
            "Enemies & AI",
            "Teleport & Scenes",
            "Network & Co-op"
        };

        // GUIStyles cached to avoid allocation in OnGUI
        private static GUIStyle _windowStyle;
        private static GUIStyle _headerStyle;
        private static GUIStyle _sectionStyle;
        private static GUIStyle _tabButtonStyle;
        private static GUIStyle _activeTabButtonStyle;
        private static GUIStyle _statusStyle;
        private static GUIStyle _buttonStyle;
        private static Texture2D _darkTex;
        private static Texture2D _headerTex;
        private static Texture2D _activeTabTex;
        private static Texture2D _buttonTex;

        public static void SetStatus(string msg)
        {
            _statusMessage = $"[{DateTime.Now:HH:mm:ss}] {msg}";
            _statusTime = Time.time;
            MelonLogger.Msg($"[dbg-menu] {msg}");
        }

        public static void Toggle()
        {
            SetOpen(!IsOpen);
        }

        public static void SetOpen(bool open)
        {
            if (IsOpen == open) return;
            IsOpen = open;

            var cam = PlayerCamera.instance;
            var pm = PlayerMovement.instance;

            if (IsOpen)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                if (cam != null) cam.isActive = false;
                if (pm != null) pm.canMove = false;
                SetStatus("Debug menu opened.");
            }
            else
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
                if (cam != null) cam.isActive = true;
                if (pm != null && !DebugHotkeys.IsNoclip) pm.canMove = true;
                SetStatus("Debug menu closed.");
            }
        }

        public static void Tick()
        {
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

            _darkTex = MakeTex(2, 2, new Color(0.10f, 0.12f, 0.15f, 0.95f));
            _headerTex = MakeTex(2, 2, new Color(0.18f, 0.22f, 0.28f, 1f));
            _activeTabTex = MakeTex(2, 2, new Color(0.25f, 0.45f, 0.75f, 1f));
            _buttonTex = MakeTex(2, 2, new Color(0.16f, 0.20f, 0.26f, 0.9f));

            _windowStyle = new GUIStyle
            {
                normal = { background = _darkTex, textColor = Color.white },
                onNormal = { background = _darkTex, textColor = Color.white },
                padding = new RectOffset(12, 12, 12, 12)
            };

            _headerStyle = new GUIStyle
            {
                fontSize = 15,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.9f, 0.95f, 1f) },
                margin = new RectOffset(0, 0, 4, 8)
            };

            _sectionStyle = new GUIStyle
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.6f, 0.85f, 1f) },
                margin = new RectOffset(0, 0, 6, 4)
            };

            _tabButtonStyle = new GUIStyle
            {
                fontSize = 12,
                fontStyle = FontStyle.Normal,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = _buttonTex, textColor = new Color(0.8f, 0.8f, 0.8f) },
                hover = { background = _headerTex, textColor = Color.white },
                margin = new RectOffset(2, 2, 2, 2),
                fixedHeight = 32
            };

            _activeTabButtonStyle = new GUIStyle
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = _activeTabTex, textColor = Color.white },
                hover = { background = _activeTabTex, textColor = Color.white },
                margin = new RectOffset(2, 2, 2, 2),
                fixedHeight = 32
            };

            _buttonStyle = new GUIStyle
            {
                fontSize = 12,
                alignment = TextAnchor.MiddleCenter,
                normal = { background = _buttonTex, textColor = new Color(0.9f, 0.9f, 0.9f) },
                hover = { background = _headerTex, textColor = Color.white },
                margin = new RectOffset(2, 2, 2, 2),
                padding = new RectOffset(6, 6, 6, 6)
            };

            _statusStyle = new GUIStyle
            {
                fontSize = 11,
                normal = { textColor = new Color(0.7f, 0.9f, 0.7f) },
                padding = new RectOffset(4, 4, 2, 2)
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


        public static void OnGUI()
        {
            if (!IsOpen) return;

            InitStyles();

            // Clamp window to screen bounds
            _windowRect.x = Mathf.Clamp(_windowRect.x, 0, Screen.width - _windowRect.width);
            _windowRect.y = Mathf.Clamp(_windowRect.y, 0, Screen.height - _windowRect.height);

            _windowRect = GUI.Window(9998, _windowRect, (GUI.WindowFunction)DrawWindowContent, "IronBlight-MP — Developer Debug Menu", _windowStyle);
        }

        private static void DrawWindowContent(int windowID)
        {
            // Header Bar with scene & position info + close button
            GUILayout.BeginHorizontal();
            string sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            var p = Player.instance;
            string posStr = p != null ? $"Pos: ({p.transform.position.x:F1}, {p.transform.position.y:F1}, {p.transform.position.z:F1})" : "No Player";
            GUILayout.Label($"Scene: <b>{sceneName}</b> | {posStr} | Net: <b>{(CoopNet.IsHost ? "HOST" : CoopNet.IsClient ? "CLIENT" : "OFF/LOOP")}</b>", _headerStyle);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("<b>✕ Close (F1)</b>", _buttonStyle, GUILayout.Width(100), GUILayout.Height(26)))
            {
                SetOpen(false);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);

            // Tab navigation bar
            GUILayout.BeginHorizontal();
            for (int i = 0; i < TabNames.Length; i++)
            {
                var style = (i == _currentTab) ? _activeTabButtonStyle : _tabButtonStyle;
                if (GUILayout.Button(TabNames[i], style))
                {
                    _currentTab = i;
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8);

            // Tab Content Area with ScrollView
            _scrollPos = GUILayout.BeginScrollView(_scrollPos, GUILayout.ExpandHeight(true));

            switch (_currentTab)
            {
                case 0: DrawPlayerTab(); break;
                case 1: DrawWeaponsTab(); break;
                case 2: DrawToolsTab(); break;
                case 3: DrawEnemiesTab(); break;
                case 4: DrawTeleportTab(); break;
                case 5: DrawNetworkTab(); break;
            }

            GUILayout.EndScrollView();

            GUILayout.Space(6);

            // Status Bar at the bottom
            GUILayout.BeginHorizontal(_headerStyle);
            GUILayout.Label(_statusMessage, _statusStyle);
            GUILayout.EndHorizontal();

            GUI.DragWindow(new Rect(0, 0, 10000, 28));
        }

        #region Tab 0: Player & Cheats
        private static void DrawPlayerTab()
        {
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            var inv = PlayerInventory.instance;

            GUILayout.Label("Player Status & Vitality", _sectionStyle);
            if (p != null)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label($"Health: <b>{p.health:F1} / {p.baseHealth:F1}</b> | Dead: <b>{p.IsDead}</b> | Downed: <b>{DownedState.IsDowned}</b> | Sickness: <b>{p.currentSicknessPercent:F0}%</b>");
                GUILayout.EndHorizontal();
            }
            else
            {
                GUILayout.Label("<i>Player.instance is null (not in gameplay scene).</i>");
            }

            GUILayout.Space(6);
            GUILayout.Label("Cheats & Movement Toggles", _sectionStyle);

            GUILayout.BeginHorizontal();
            // God Mode
            bool newGod = GUILayout.Toggle(GodMode, " <b>God Mode (Invincible)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32));
            if (newGod != GodMode)
            {
                GodMode = newGod;
                SetStatus($"God Mode {(GodMode ? "ENABLED" : "DISABLED")}.");
            }

            // Noclip
            bool noclip = DebugHotkeys.IsNoclip;
            bool newNoclip = GUILayout.Toggle(noclip, " <b>Noclip / Free Flight (V)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32));
            if (newNoclip != noclip)
            {
                DebugHotkeys.ToggleNoclip();
                SetStatus($"Noclip {(DebugHotkeys.IsNoclip ? "ENABLED" : "DISABLED")}.");
            }

            // Infinite Stamina
            bool newStam = GUILayout.Toggle(InfiniteStamina, " <b>Infinite Stamina</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32));
            if (newStam != InfiniteStamina)
            {
                InfiniteStamina = newStam;
                SetStatus($"Infinite Stamina {(InfiniteStamina ? "ENABLED" : "DISABLED")}.");
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            // Super Speed
            bool newSpeed = GUILayout.Toggle(SuperSpeed, " <b>Super Speed (Sprint x2)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32));
            if (newSpeed != SuperSpeed)
            {
                SuperSpeed = newSpeed;
                if (!SuperSpeed && pm != null) pm.forwardCurrSpeed = pm.forwardDefaultSpeed;
                SetStatus($"Super Speed {(SuperSpeed ? "ENABLED" : "DISABLED")}.");
            }

            // Full Heal
            if (GUILayout.Button("<b>Full Heal (Restore Max HP)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32)))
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

            // Cleanse Status Effects
            if (GUILayout.Button("<b>Cleanse Sickness / Drunk</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32)))
            {
                if (p != null)
                {
                    p.currentSicknessPercent = 0f;
                    p.IntoxicationAmount = 0f;
                    p.drunkPower = 0f;
                    SetStatus("All negative status effects cleansed.");
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("Co-op State Actions (Downed / Revive Testing)", _sectionStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<b>Force Down Self (F11)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(30)))
            {
                DownedState.EnterDowned();
                SetStatus("Forced self into downed state.");
            }
            if (GUILayout.Button("<b>Self Revive (F10)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(30)))
            {
                DownedState.Revive();
                SetStatus("Self revived from downed state.");
            }
            if (GUILayout.Button("<b>Trigger Party Wipe (Game Over)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(30)))
            {
                DownedState.TriggerGameOver();
                SetStatus("Party wipe / game over triggered.");
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("Backpack Upgrade", _sectionStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Small Backpack", _buttonStyle, GUILayout.Width(150), GUILayout.Height(28)))
            {
                if (inv != null) { inv.SetBackpack(PlayerInventory.Backpack.small); SetStatus("Backpack set to Small."); }
            }
            if (GUILayout.Button("Medium Backpack", _buttonStyle, GUILayout.Width(150), GUILayout.Height(28)))
            {
                if (inv != null) { inv.SetBackpack(PlayerInventory.Backpack.medium); SetStatus("Backpack set to Medium."); }
            }
            if (GUILayout.Button("Large Backpack", _buttonStyle, GUILayout.Width(150), GUILayout.Height(28)))
            {
                if (inv != null) { inv.SetBackpack(PlayerInventory.Backpack.large); SetStatus("Backpack set to Large."); }
            }
            GUILayout.EndHorizontal();
        }
        #endregion

        #region Tab 1: Weapons & Ammo
        private static void DrawWeaponsTab()
        {
            var p = Player.instance;
            var inv = PlayerInventory.instance;
            var gh = GunHandler.instance;

            GUILayout.Label("Grant & Equip Weapons", _sectionStyle);

            if (inv == null)
            {
                GUILayout.Label("<i>PlayerInventory.instance is null (not in gameplay scene).</i>");
                return;
            }

            // Row 1: Handguns & Shotguns
            GUILayout.BeginHorizontal();
            DrawWeaponCard("Pistol", inv.pistol, "pistol");
            DrawWeaponCard("Revolver", inv.revolver, "revolver");
            DrawWeaponCard("Double Barrel", inv.doubleBarrel, "doubleBarrel");
            DrawWeaponCard("Pump Action", inv.pumpAction, "pumpAction");
            GUILayout.EndHorizontal();

            // Row 2: SMGs & Rifles
            GUILayout.BeginHorizontal();
            DrawWeaponCard("SMG", inv.smg, "smg");
            DrawWeaponCard("PP-91 Kedr", inv.pp91, "pp91");
            DrawWeaponCard("SR-3M Vikhr", inv.sr3m, "sr3m");
            DrawWeaponCard("Bolt Action", inv.boltAction, "boltAction");
            GUILayout.EndHorizontal();

            // Row 3: Melee
            GUILayout.BeginHorizontal();
            DrawWeaponCard("Lead Pipe", inv.pipe, "pipe");
            DrawWeaponCard("Spade", inv.spade, "spade");
            DrawWeaponCard("Club", inv.club, "club");
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            if (GUILayout.Button("<b>★ Grant All Weapons to Inventory ★</b>", _buttonStyle, GUILayout.Height(32)))
            {
                GrantAllWeapons();
            }

            GUILayout.Space(8);
            GUILayout.Label("Ammunition Spawner & Refill", _sectionStyle);

            GUILayout.BeginHorizontal();
            DrawAmmoCard("Pistol Ammo", () => inv.pistolAmmoCount, v => inv.pistolAmmoCount = v, inv.pistolAmmoMax, 20);
            DrawAmmoCard("Shotgun Shells", () => inv.shotgunAmmoCount, v => inv.shotgunAmmoCount = v, inv.shotgunAmmoMax, 10);
            DrawAmmoCard("SMG Ammo", () => inv.smgAmmoCount, v => inv.smgAmmoCount = v, inv.smgAmmoMax, 30);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            DrawAmmoCard("Rifle Ammo", () => inv.rifleAmmoCount, v => inv.rifleAmmoCount = v, inv.rifleAmmoMax, 10);
            DrawAmmoCard("Revolver Ammo", () => inv.revolverAmmoCount, v => inv.revolverAmmoCount = v, inv.revolverAmmoMax, 10);
            DrawAmmoCard("Assault Rifle", () => inv.assaultRifleAmmoCount, v => inv.assaultRifleAmmoCount = v, inv.assaultRifleAmmoMax, 30);
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            if (GUILayout.Button("<b>★ Refill All Ammo to Maximum Capacity ★</b>", _buttonStyle, GUILayout.Height(32)))
            {
                RefillAllAmmo();
            }
        }

        private static void DrawWeaponCard(string displayName, Gun gun, string weaponId)
        {
            GUILayout.BeginVertical("box", GUILayout.Width(185));
            GUILayout.Label($"<b>{displayName}</b>");
            if (gun != null)
            {
                GUILayout.Label($"Mag: {gun.ammoCount}/{gun.baseAmmoCount} | Dmg: {gun.damage}");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Grant", _buttonStyle))
                {
                    GrantWeapon(gun);
                }
                if (GUILayout.Button("Equip", _buttonStyle))
                {
                    EquipWeapon(gun, weaponId);
                }
                GUILayout.EndHorizontal();
            }
            else
            {
                GUILayout.Label("<i>Weapon not found</i>");
            }
            GUILayout.EndVertical();
        }

        private static void DrawAmmoCard(string title, Func<int> getVal, Action<int> setVal, int maxVal, int increment)
        {
            GUILayout.BeginVertical("box", GUILayout.Width(250));
            int curr = getVal();
            GUILayout.Label($"<b>{title}</b>: {curr} / {maxVal}");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button($"+{increment}", _buttonStyle))
            {
                setVal(Mathf.Min(curr + increment, maxVal));
                SetStatus($"Added +{increment} {title} (now {getVal()}).");
            }
            if (GUILayout.Button("Fill Max", _buttonStyle))
            {
                setVal(maxVal);
                SetStatus($"Filled {title} to max ({maxVal}).");
            }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        private static void GrantWeapon(Gun gun)
        {
            var inv = PlayerInventory.instance;
            if (inv == null || gun == null) return;

            if (inv.items == null) inv.items = new Il2CppSystem.Collections.Generic.List<AbstractInventoryItem>();
            if (!inv.items.Contains(gun))
            {
                inv.items.Add(gun);
            }
            SetStatus($"Granted {gun.name} to inventory.");
        }

        private static void EquipWeapon(Gun gun, string weaponId)
        {
            GrantWeapon(gun);
            var p = Player.instance;
            if (p != null)
            {
                try
                {
                    p.ActivateWeapon(gun.itemNameID ?? weaponId ?? gun.name);
                    SetStatus($"Equipped weapon: {gun.name}");
                }
                catch (Exception e)
                {
                    SetStatus($"Failed to equip {gun.name}: {e.Message}");
                }
            }
        }

        private static void GrantAllWeapons()
        {
            var inv = PlayerInventory.instance;
            if (inv == null) return;

            Gun[] guns = new Gun[] { inv.pistol, inv.revolver, inv.doubleBarrel, inv.pumpAction, inv.smg, inv.pp91, inv.sr3m, inv.boltAction, inv.pipe, inv.spade, inv.club };
            int added = 0;
            foreach (var g in guns)
            {
                if (g != null)
                {
                    GrantWeapon(g);
                    added++;
                }
            }
            RefillAllAmmo();
            SetStatus($"Granted all {added} weapons and filled ammunition.");
        }

        private static void RefillAllAmmo()
        {
            var inv = PlayerInventory.instance;
            if (inv == null) return;

            inv.pistolAmmoCount = inv.pistolAmmoMax;
            inv.shotgunAmmoCount = inv.shotgunAmmoMax;
            inv.smgAmmoCount = inv.smgAmmoMax;
            inv.rifleAmmoCount = inv.rifleAmmoMax;
            inv.revolverAmmoCount = inv.revolverAmmoMax;
            inv.assaultRifleAmmoCount = inv.assaultRifleAmmoMax;
            SetStatus("All ammo types refilled to maximum.");
        }
        #endregion

        #region Tab 2: Tools & Keys
        private static void DrawToolsTab()
        {
            var pkh = PuzzleKeyHandler.instance;
            GUILayout.Label("Puzzle Tools & Story Keys", _sectionStyle);

            if (pkh == null)
            {
                GUILayout.Label("<i>PuzzleKeyHandler.instance is null (not in gameplay scene).</i>");
                return;
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<b>★ Give Blowtorch (F8) ★</b>", _buttonStyle, GUILayout.Width(240), GUILayout.Height(32)))
            {
                GivePuzzleKey(PuzzleKey.KeyType.Blowtorch, select: true);
            }
            if (GUILayout.Button("<b>★ Give ALL Tools & Story Keys ★</b>", _buttonStyle, GUILayout.Width(250), GUILayout.Height(32)))
            {
                GiveAllPuzzleKeys();
            }
            if (GUILayout.Button("Clear All Keys", _buttonStyle, GUILayout.Width(160), GUILayout.Height(32)))
            {
                if (pkh.ownedKeyTypes != null) pkh.ownedKeyTypes.Clear();
                pkh.SetKeyStates();
                SetStatus("Cleared all owned puzzle keys.");
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label("Essential Tools", _sectionStyle);
            GUILayout.BeginHorizontal();
            DrawToolButton("Blowtorch", PuzzleKey.KeyType.Blowtorch);
            DrawToolButton("Bolt Cutter", PuzzleKey.KeyType.BoltCutter);
            DrawToolButton("Crowbar", PuzzleKey.KeyType.Crowbar);
            DrawToolButton("Screwdriver", PuzzleKey.KeyType.Screwdriver);
            DrawToolButton("Monkey Wrench", PuzzleKey.KeyType.MonkeyWrench);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            DrawToolButton("Saw", PuzzleKey.KeyType.Saw);
            DrawToolButton("Hammer", PuzzleKey.KeyType.Hammer);
            DrawToolButton("Lockpick", PuzzleKey.KeyType.lockpick);
            DrawToolButton("Car Battery", PuzzleKey.KeyType.CarBattery);
            DrawToolButton("Jerry Can", PuzzleKey.KeyType.JerryCan);
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("Story & Area Keys", _sectionStyle);
            GUILayout.BeginHorizontal();
            DrawToolButton("Midtown Key", PuzzleKey.KeyType.MidtownKey);
            DrawToolButton("Depot Key", PuzzleKey.KeyType.DepotKey);
            DrawToolButton("Workshop Key", PuzzleKey.KeyType.WorkshopAlleyKey);
            DrawToolButton("Connector Key", PuzzleKey.KeyType.ConnectorKey);
            DrawToolButton("Punch Card", PuzzleKey.KeyType.PunchCard);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            DrawToolButton("Key 5", PuzzleKey.KeyType.key5);
            DrawToolButton("Key 6", PuzzleKey.KeyType.key6);
            DrawToolButton("Key 7", PuzzleKey.KeyType.key7);
            DrawToolButton("Key 8", PuzzleKey.KeyType.key8);
            DrawToolButton("Crank Handle", PuzzleKey.KeyType.CrankHandle);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            DrawToolButton("Valve Wheel", PuzzleKey.KeyType.ValveWheel);
            DrawToolButton("Fuel Canister", PuzzleKey.KeyType.FuelCanister);
            DrawToolButton("Elect. Wire", PuzzleKey.KeyType.ElectricalWire);
            DrawToolButton("Fuse", PuzzleKey.KeyType.Fuse);
            DrawToolButton("Gear", PuzzleKey.KeyType.Gear);
            GUILayout.EndHorizontal();
        }

        private static void DrawToolButton(string label, PuzzleKey.KeyType keyType)
        {
            var pkh = PuzzleKeyHandler.instance;
            bool has = pkh != null && pkh.ownedKeyTypes != null && pkh.ownedKeyTypes.Contains(keyType);
            string btnText = has ? $"✓ {label}" : label;

            if (GUILayout.Button(btnText, _buttonStyle, GUILayout.Width(148), GUILayout.Height(28)))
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
        private static void DrawEnemiesTab()
        {
            var mgr = NPCManager.instance;
            var p = Player.instance;

            GUILayout.Label("Enemy & AI Management", _sectionStyle);

            if (mgr == null || p == null)
            {
                GUILayout.Label("<i>NPCManager or Player is null (not in gameplay scene).</i>");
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

            GUILayout.Label($"Live Enemies in Scene: <b>{aliveCount}</b> | Total Spawners: <b>{spawnerCount}</b>");

            GUILayout.Space(6);
            GUILayout.Label("Spawn Commands", _sectionStyle);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<b>Spawn Enemy at Nearest Spawner (F6)</b>", _buttonStyle, GUILayout.Width(300), GUILayout.Height(34)))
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

            if (GUILayout.Button("<b>Dump Nearest NPC Animator (F9)</b>", _buttonStyle, GUILayout.Width(280), GUILayout.Height(34)))
            {
                DebugHotkeys.DumpNearestNpcAnimator();
                SetStatus("Dumped nearest NPC animator parameters to MelonLoader log.");
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("Clear & Pacify Commands", _sectionStyle);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<b>Kill Nearest Enemy (F7)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32)))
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

            if (GUILayout.Button("<b>Kill ALL Enemies in Scene</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32)))
            {
                try
                {
                    mgr.KillAllZombies();
                    SetStatus("Killed all zombies in scene.");
                }
                catch (Exception e)
                {
                    SetStatus($"KillAllZombies threw: {e.Message}");
                }
            }

            if (GUILayout.Button("<b>Calm All Enemies (Reset Alert)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32)))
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
            GUILayout.EndHorizontal();
        }
        #endregion

        #region Tab 4: Teleport & Scenes
        private static void DrawTeleportTab()
        {
            var p = Player.instance;
            string currentScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;

            GUILayout.Label("Scene & Level Warping", _sectionStyle);
            GUILayout.BeginHorizontal();
            DrawSceneWarpButton("Prasnova (Main City)", "Prasnova");
            DrawSceneWarpButton("Dormitory", "Dormitory");
            DrawSceneWarpButton("Tutorial", "Tutorial");
            DrawSceneWarpButton("Epilogue", "Epilogue");
            DrawSceneWarpButton("MainMenu", "MainMenu");
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label("Co-op Teammate Teleport", _sectionStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<b>Teleport to Teammate Avatar</b>", _buttonStyle, GUILayout.Width(260), GUILayout.Height(30)))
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
            if (GUILayout.Button("<b>Teleport to Nearest Spawner</b>", _buttonStyle, GUILayout.Width(240), GUILayout.Height(30)))
            {
                WarpToNearestSpawner();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label("Location Bookmarks (5 Slots)", _sectionStyle);

            for (int i = 0; i < Bookmarks.Length; i++)
            {
                int slot = i;
                ref var bm = ref Bookmarks[slot];

                GUILayout.BeginHorizontal("box");
                string desc = bm.Set ? $"Slot {slot + 1}: [{bm.SceneName}] ({bm.Position.x:F1}, {bm.Position.y:F1}, {bm.Position.z:F1})" : $"Slot {slot + 1}: <i>(Empty)</i>";
                GUILayout.Label(desc, GUILayout.Width(360));

                if (GUILayout.Button($"Save Current Pos", _buttonStyle, GUILayout.Width(130)))
                {
                    if (p != null)
                    {
                        bm.Set = true;
                        bm.Position = p.transform.position;
                        bm.SceneName = currentScene;
                        SetStatus($"Saved bookmark slot {slot + 1} at ({bm.Position.x:F1}, {bm.Position.y:F1}, {bm.Position.z:F1}).");
                    }
                }

                GUI.enabled = bm.Set;
                if (GUILayout.Button($"Warp To Slot {slot + 1}", _buttonStyle, GUILayout.Width(130)))
                {
                    if (bm.Set && p != null)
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
                if (GUILayout.Button("Clear", _buttonStyle, GUILayout.Width(60)))
                {
                    bm.Set = false;
                    SetStatus($"Cleared bookmark slot {slot + 1}.");
                }
                GUI.enabled = true;

                GUILayout.EndHorizontal();
            }
        }

        private static void DrawSceneWarpButton(string label, string sceneName)
        {
            if (GUILayout.Button(label, _buttonStyle, GUILayout.Width(148), GUILayout.Height(30)))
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
                if (d < bestDist && d > 4f) // spawner at least 2m away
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
        private static void DrawNetworkTab()
        {
            GUILayout.Label("Live Connection Diagnostics", _sectionStyle);

            string role = CoopNet.IsHost ? "<color=#55ff55>HOST</color>" : CoopNet.IsClient ? "<color=#55ffff>CLIENT</color>" : "<color=#ffaa55>OFF / LOOPBACK</color>";
            GUILayout.Label($"Running: <b>{CoopNet.IsRunning}</b> | Network Role: <b>{role}</b>");
            GUILayout.Label($"Local Downed: <b>{DownedState.IsDowned}</b> | Remote Downed: <b>{ReviveSystem.RemoteDowned}</b>");

            GUILayout.Space(8);
            GUILayout.Label("Network Actions & Test Packets", _sectionStyle);


            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<b>Send Revive Packet</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32)))
            {
                CoopNet.SendRevive();
                SetStatus("Sent PlayerRevive packet.");
            }

            if (GUILayout.Button("<b>Send Downed State (True)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32)))
            {
                CoopNet.SendDowned(true);
                SetStatus("Sent PlayerDowned(true) packet.");
            }

            if (GUILayout.Button("<b>Send Test Damage (10 HP)</b>", _buttonStyle, GUILayout.Width(220), GUILayout.Height(32)))
            {
                CoopNet.SendPlayerDamage(10f);
                SetStatus("Sent PlayerDamage(10) packet to remote peer.");
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<b>Re-assert Background Running</b>", _buttonStyle, GUILayout.Width(240), GUILayout.Height(30)))
            {
                Application.runInBackground = true;
                SetStatus("Application.runInBackground set to true.");
            }
            if (GUILayout.Button("<b>Clear Remote Avatars</b>", _buttonStyle, GUILayout.Width(200), GUILayout.Height(30)))
            {
                PlayerSync.ClearAvatars();
                SetStatus("Cleared remote player avatars.");
            }
            if (GUILayout.Button("<b>Clear Enemy Mirrors</b>", _buttonStyle, GUILayout.Width(200), GUILayout.Height(30)))
            {
                EnemySync.Clear();
                SetStatus("Cleared mirrored enemy puppets.");
            }
            GUILayout.EndHorizontal();
        }
        #endregion
    }
}
