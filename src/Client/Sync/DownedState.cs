using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// Co-op player death → DOWNED state (docs/coop-sync-design.md §9). Vanilla death runs Player.Die()
// which boots the player to the main menu — fatal to a co-op session. Instead we intercept Die()
// and put the player in an incapacitated "downed" state: crouched, unable to move or interact, still
// able to look around, until a teammate revives them (ReviveSystem). No menu boot.
//
// The game re-enables movement and reopens interfaces from many places, so the state is held every frame.

namespace IronBlightMP.Sync
{
    internal static class DownedState
    {
        /// <summary>True while the LOCAL player is downed (incapacitated, awaiting revive).</summary>
        public static bool IsDowned { get; private set; }

        // Health the downed player is held at — positive so IsDead stays false and nothing
        // re-triggers the death flow.
        private const float DownedHealth = 1f;

        internal static float CalledAt { get; private set; } = -999f; // unscaled time of our last call for help
        private const float CallCooldown = 2f;

        public static void EnterDowned()
        {
            var p = Player.instance;
            if (p == null) return;

            if (IsDowned) { p.health = DownedHealth; return; }

            IsDowned = true;
            p.health = DownedHealth;
            CalledAt = -999f;

            var pm = PlayerMovement.instance;
            if (pm != null) pm.canMove = false;

            MelonLogger.Msg("[downed] local player DOWNED (incapacitated — awaiting revive)");
            ReviveSystem.NotifyLocalDowned(true); // let the teammate see + revive us
            _nextResend = Time.unscaledTime + ResendSeconds;
            CloseInterfaces(p);
            _nextClose = Time.unscaledTime + CloseSeconds;

            // If the teammate is already down, the whole party is down → game over.
            if (ReviveSystem.RemoteDowned) TriggerGameOver();
        }

        public static void Revive()
        {
            var p = Player.instance;
            if (p == null || !IsDowned) return;

            IsDowned = false;
            p.health = p.baseHealth > 0f ? p.baseHealth : 100f;

            Release(p);

            MelonLogger.Msg($"[downed] local player REVIVED (health {p.health})");
            ReviveSystem.NotifyLocalDowned(false); // clear our downed state on the teammate's side
        }

        private static void Release(Player p)
        {
            var pm = PlayerMovement.instance;
            if (pm != null)
            {
                pm.isCrouch = pm.ceiled;
                pm.canMove = true;
            }
            var it = Interaction.instance;
            if (_setNoScan && it != null && !p.isElevatorInUse) it.isNoScan = false;
            _setNoScan = false;
        }

        // ---- Holding the downed state ----

        private const float CloseSeconds = 0.3f;
        private const float ResendSeconds = 2f;
        private static float _nextClose, _nextResend;
        private static bool _setNoScan;   // Interaction.isNoScan is ours to hand back
        private static readonly HashSet<string> _warned = new HashSet<string>();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void TwoBoolDel(IntPtr self, byte a, byte b, IntPtr methodInfo);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OneBoolDel(IntPtr self, byte a, IntPtr methodInfo);
        private static TwoBoolDel _toggleInventory, _toggleBelt;
        private static OneBoolDel _toggleJournal;

        private static void Guard(string what, Action action)
        {
            try { action(); }
            catch (Exception e) { if (_warned.Add(what)) MelonLogger.Warning($"[downed] {what}: {e.Message}"); }
        }

        /// <summary>Called for every interaction scan: while downed nothing can be aimed at or used.</summary>
        public static void ScanBlocked(Interaction it)
        {
            if (!IsDowned || it == null) return;
            if (!it.isNoScan) { it.isNoScan = true; _setNoScan = true; }
            it.isUsing = false;
        }

        private static void Hold()
        {
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            if (p == null || pm == null) return;

            Guard("hold", () =>
            {
                if (p.health < DownedHealth) p.health = DownedHealth;
                pm.isCrouch = true;
                pm.moveInput = Vector2.zero;
                pm.isMoving = false;
                pm.isSprinting = false;
                var bm = BicycleMovement.instance;
                if (!pm.isBikeMode && !(bm != null && bm.isHopping)) // BikeSync owns canMove there
                {
                    pm.canMove = true;   // Crouch() does nothing while canMove is false
                    pm.Crouch();
                    pm.canMove = false;
                }
                var it = Interaction.instance;
                if (it != null) it.isUsing = false;
            });

            Guard("call out", CallOut);

            float now = Time.unscaledTime;
            if (now >= _nextClose)
            {
                _nextClose = now + CloseSeconds;
                CloseInterfaces(p);
            }
            if (now >= _nextResend && !_gameOver)
            {
                _nextResend = now + ResendSeconds;
                CoopNet.SendDowned(true); // a teammate that joins or reloads learns it
            }
        }

        private static void CallOut()
        {
            if (_gameOver || Hooks.MainMenu_Update_NoPauseFreeze.PersonalPauseActive) return;
            var kb = Keyboard.current;
            if (kb == null || !kb[ReviveSystem.InteractKey].wasPressedThisFrame) return;
            if (Time.unscaledTime - CalledAt < CallCooldown) return;
            CalledAt = Time.unscaledTime;
            CoopNet.SendCallOut();
        }

        private static void CloseInterfaces(Player p)
        {
            Guard("backpack", () =>
            {
                var inv = InventoryUI.instance;
                if (inv == null || !inv.isBackpackToggled || inv.isMoving) return;
                if (_toggleInventory == null)
                {
                    var ptr = NativeHooks.ResolveNative(typeof(InventoryUI), nameof(InventoryUI.ToggleInventory),
                        new[] { typeof(bool), typeof(bool) }, "InventoryUI.ToggleInventory");
                    if (ptr == IntPtr.Zero) return;
                    _toggleInventory = Marshal.GetDelegateForFunctionPointer<TwoBoolDel>(ptr);
                }
                var it = Interaction.instance;
                bool noScan = it != null && it.isNoScan;
                if (noScan) it.isNoScan = false;   // it refuses to close while set
                _toggleInventory(inv.Pointer, 1, 0, IntPtr.Zero);
                if (noScan) { it.isNoScan = true; _setNoScan = true; }
            });
            Guard("map", () =>
            {
                var map = WorldMap.instance;
                if (map != null && map.isActive) map.ToggleMapOff();
            });
            Guard("journal", () =>
            {
                var rs = ReadableSwapper.instance;
                if (rs == null || rs.journalObject == null || !rs.journalObject.activeSelf || rs.isOnCooldown) return;
                if (_toggleJournal == null)
                {
                    var ptr = NativeHooks.ResolveNative(typeof(ReadableSwapper), nameof(ReadableSwapper.ToggleJournal),
                        new[] { typeof(bool) }, "ReadableSwapper.ToggleJournal");
                    if (ptr == IntPtr.Zero) return;
                    _toggleJournal = Marshal.GetDelegateForFunctionPointer<OneBoolDel>(ptr);
                }
                _toggleJournal(rs.Pointer, 0, IntPtr.Zero);
            });
            Guard("belt", () =>
            {
                var belt = BeltUI.instance;
                if (belt == null || !belt.isToggled) return;
                if (_toggleBelt == null)
                {
                    var ptr = NativeHooks.ResolveNative(typeof(BeltUI), nameof(BeltUI.ToggleBelt),
                        new[] { typeof(bool), typeof(bool) }, "BeltUI.ToggleBelt");
                    if (ptr == IntPtr.Zero) return;
                    _toggleBelt = Marshal.GetDelegateForFunctionPointer<TwoBoolDel>(ptr);
                }
                _toggleBelt(belt.Pointer, 1, 1, IntPtr.Zero);
            });
            Guard("weapon", () =>
            {
                var gun = ActiveGun(p);
                if (gun != null && !gun.isHolstering && !p.isHolsterDraw) p.HolsterWeapon();
            });
        }

        /// <summary>The drawn weapon's handler (the selected one if any), or null.</summary>
        internal static GunHandler ActiveGun(Player p)
        {
            GunHandler first = null;
            foreach (var h in p.GetComponentsInChildren<GunHandler>(true))
            {
                if (h == null || !h.gameObject.activeInHierarchy) continue;
                if (h.isSelected) return h;
                if (first == null) first = h;
            }
            return first;
        }

        // ---- Both-down game over: fade to black, then revert to the last autosave ----

        private static bool _gameOver;
        private static float _fadeAlpha;
        private static bool _reloadTriggered;
        private const float FadeSeconds = 1.5f;

        internal static bool GameOver => _gameOver;

        public static void TriggerGameOver()
        {
            if (_gameOver) return;
            _gameOver = true;
            MelonLogger.Msg("[downed] BOTH players down — game over, reverting to last autosave…");
        }

        /// <summary>Hold the downed state; drive the fade + trigger the reload once black. Call every frame.</summary>
        public static void Tick()
        {
            if (IsDowned) Hold();
            if (!_gameOver) return;
            _fadeAlpha = Mathf.Min(1f, _fadeAlpha + Time.unscaledDeltaTime / FadeSeconds);
            if (_fadeAlpha >= 1f && !_reloadTriggered)
            {
                _reloadTriggered = true;
                // Save sync: ONLY the host decides the outcome. A client just keeps its fade up until the
                // host's LoadBegin (reload) or GameOver (Iron Man) arrives.
                if (!SaveSync.Disabled && Net.CoopNet.IsClient)
                {
                    MelonLogger.Msg("[downed] [save-sync] both down — waiting for the HOST to decide (reload / game over)");
                    return;
                }
                if (!SaveSync.Disabled && SaveSync.IsIronMan())
                {
                    MelonLogger.Msg("[downed] [save-sync] Iron Man — both down is final: GameOver, no reload");
                    SaveSync.HostGameOver();
                    return;
                }
                try
                {
                    var menu = MainMenu.instance;
                    if (menu != null) menu.OnContinue(false); // reload the latest save
                    else MelonLogger.Warning("[downed] no MainMenu.instance — can't reload save");
                }
                catch (System.Exception e) { MelonLogger.Warning("[downed] reload threw: " + e.Message); }
            }
        }

        /// <summary>Draw the black fade overlay. Call from OnGUI.</summary>
        public static void OnGUI()
        {
            if (_fadeAlpha <= 0f) return;
            var prev = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, _fadeAlpha);
            GUI.DrawTexture(new UnityEngine.Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
            GUI.color = prev;
        }

        /// <summary>Reset all death state on a scene (re)load — the reloaded save is a clean slate.</summary>
        public static void ResetOnSceneLoad()
        {
            if (IsDowned)
            {
                CoopNet.SendDowned(false);
                // The player object survives the load, so the hold has to be undone here as well.
                var p = Player.instance;
                if (p != null) Release(p);
            }
            IsDowned = false;
            CalledAt = -999f;
            _setNoScan = false;
            _gameOver = false;
            _fadeAlpha = 0f;
            _reloadTriggered = false;
            ReviveSystem.Reset();
        }
    }

    // Intercept death: in co-op, never run vanilla Die() (which boots to the menu) — go downed.
    [HarmonyPatch(typeof(Player), nameof(Player.Die))]
    internal static class Player_Die_Downed
    {
        private static bool Prefix()
        {
            if (!Net.CoopNet.IsHost && !Net.CoopNet.IsClient) return true; // singleplayer: vanilla death
            DownedState.EnterDowned();
            return false; // skip vanilla death/menu boot
        }
    }
}
