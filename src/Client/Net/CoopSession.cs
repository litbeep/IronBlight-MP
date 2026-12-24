using System;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Sync;

namespace IronBlightMP.Net
{
    /// <summary>
    /// Tracks whether the player is in a co-op session (Off / Lobby / InGame) independently of
    /// whether a network transport currently has a peer. Drives save-folder isolation lifecycle
    /// and client host-loss cleanup.
    /// </summary>
    internal static class CoopSession
    {
        public enum State { Off, Lobby, InGame }

        public static State Current { get; private set; } = State.Off;
        public static bool Active => Current != State.Off;
        public static bool DevMode;
        public static bool Disabled;

        private static bool _hadPeer;
        private static float _lostPeerAt = -1f;
        private static bool _loggedHostLossInGame;
        private static bool _hostSaidBye;          // client: the host closed the session itself, so there is nothing to wait for
        private static bool _welcomed;             // client: the host had accepted us
        private static bool _hostGone;             // client: the host is gone for good, we are on our way out
        private static bool _goneSaid;             // client: the player was told so in the level
        private static float _cutsceneAt = -1f;    // client: when one last played after the host was gone
        private static float _menuCalledAt = -1f;  // client: we sent ourselves to the menu then; -1 again once it is up
        private static float _stoppedAtMenuAt = -1f;

        private static bool _leaveAtMenu;         // client quit to the menu: leave the session once the menu is up
        private static float _menuEnteredAt = -1f; // when Tick first saw the MainMenu scene
        private static float _returnAt = -1f;      // client: host sent ReturnToLobby at this time

        /// <summary>On the way out of the session through the menu: the lobby panel stays shut.</summary>
        public static bool LeavingAtMenu => _leaveAtMenu || _hostGone;

        private static float Now => Time.realtimeSinceStartup;

        private static bool InGameplayScene()
        {
            string s = SceneSync.LocalScene;
            return !string.IsNullOrEmpty(s) && s != "MainMenu";
        }

        /// <summary>The local player pressed "Main Menu" (MenuDetours). Host: tell the clients to return to the lobby.
        /// Client: leave the session once the main menu is up.</summary>
        public static void OnLocalQuitToMenu(bool isSave)
        {
            if (Disabled || !Active || !InGameplayScene()) return;
            if (CoopNet.IsClient)
            {
                _leaveAtMenu = true;
                _returnAt = -1f;
                MelonLogger.Msg($"[session] client quit to the main menu (save={isSave}) - will leave the session at the menu");
            }
            else if (CoopNet.IsRunning)
            {
                if (!CoopNet.HasPeer) return;
                var w = new LiteNetLib.Utils.NetDataWriter();
                w.Put((byte)PacketType.ReturnToLobby);
                CoopNet.SendReliable(w);
                MelonLogger.Msg($"[session] host quit to the main menu (save={isSave}) - ReturnToLobby sent");
            }
        }

        /// <summary>Client: the host quit to its main menu; follow it back to the lobby after a short grace.</summary>
        public static void OnReturnToLobby()
        {
            if (Disabled || !Active || _leaveAtMenu) return;
            if (!InGameplayScene()) return;
            if (_returnAt < 0f) _returnAt = Now;
            MelonLogger.Msg("[session] host returned to the lobby - following");
        }

        /// <summary>Client: the host closed the session (its goodbye, or the transport says the other side closed).</summary>
        public static void OnHostLeft()
        {
            if (Disabled || !CoopNet.IsClient || CoopNet.IsLoopback || _hostSaidBye) return;
            _hostSaidBye = true;
            MelonLogger.Msg("[session] the host closed the session");
        }

        /// <summary>Client: a new connection starts; what the last host did no longer counts.</summary>
        public static void OnConnecting()
        {
            _hostSaidBye = _hostGone = _goneSaid = _hadPeer = _welcomed = _loggedHostLossInGame = false;
            _lostPeerAt = _returnAt = _menuCalledAt = _cutsceneAt = -1f;
        }

        private static bool InCutscene()
        {
            try { var m = CutsceneManager.instance; return m != null && m.IsCutscenePlaying; } catch { return false; }
        }

        private static string GoneText(bool atMenu) =>
            !_welcomed ? "Could not join the host"
            : !_hostSaidBye ? "Lost the connection to the host"
            : atMenu ? "The host closed the lobby" : "The host closed the game";

        /// <summary>Client, every tick once the host is gone for good. In a level: back to the menu first (Tick, _returnAt).
        /// True = the session is over.</summary>
        private static bool HostGone(bool atMenu, bool menuSettled)
        {
            if (!atMenu)
            {
                if (Hooks.MenuDetours.Disabled)
                {
                    if (!_loggedHostLossInGame) MelonLogger.Warning("[session] host gone during gameplay - staying in the level (IBMP_NO_LOBBY_RETURN)");
                    _loggedHostLossInGame = true;
                }
                else if (InGameplayScene() && !_leaveAtMenu && _returnAt < 0f && (_menuCalledAt < 0f || Now - _menuCalledAt > 15f)) _returnAt = Now;
                return false;
            }
            if (_leaveAtMenu || !menuSettled || SaveSync.SceneLoadRunning) return false;   // a level that is coming up: from there
            if (!_goneSaid) CoopMessages.Push(GoneText(true));
            LeaveLobby(force: true);
            return true;
        }

        public static void OpenLobbyAsHost()
        {
            if (Disabled) return;
            if (!CoopNet.IsRunning)
            {
                try
                {
                    CoopNet.StartSteamHost();
                    SteamLobby.CreateHostLobby(4);
                }
                catch (Exception e)
                {
                    MelonLogger.Warning("[session] Steam host start failed: " + e.Message);
                    Current = State.Off;
                    CoopMessages.Push("Steam is not available");
                    return;
                }
            }
            if (Current == State.Off)
            {
                Current = State.Lobby;
                ResetTimers();
                SaveSync.OnSessionStart();
            }
        }

        /// <param name="force">Also in the middle of a load: the host it waits for is gone.</param>
        public static void LeaveLobby(bool force = false)
        {
            if (!force && SaveSync.LoadInFlight) return;
            SteamLobby.LeaveLobby();
            CoopNet.Stop();
            if (Current != State.Off)
            {
                SaveSync.OnSessionEnd();
                Current = State.Off;
            }
            ResetTimers();
            // No DisplaySaveSlotsToTexts here: it OPENS the vanilla Load Game panel; that button refreshes the slots itself.
        }

        public static void MarkActiveFromDevMode()
        {
            if (Current == State.Off)
            {
                Current = State.Lobby;
                ResetTimers();
                SaveSync.OnSessionStart();
            }
        }

        public static void Tick()
        {
            if (Disabled) return;

            // Covers Steam invites and +connect_lobby activating CoopNet outside OpenLobbyAsHost.
            if (CoopNet.IsRunning && Current == State.Off)
            {
                Current = State.Lobby;
                ResetTimers();
                SaveSync.OnSessionStart();
            }

            if (!Active) return;

            string scene = SceneSync.LocalScene;
            bool atMenu = scene == "MainMenu";
            if (!string.IsNullOrEmpty(scene))
                Current = atMenu ? State.Lobby : State.InGame;
            _hostGone = false;
            if (atMenu) _menuCalledAt = _cutsceneAt = -1f;
            if (CoopNet.IsClient)
            {
                _welcomed |= CoopNet.MyPlayerId > 0;
                if (CoopNet.HasPeer && !_hostSaidBye) { _hadPeer = true; _lostPeerAt = -1f; }
                else if (_hostSaidBye || _hadPeer || CoopNet.ClientTransportLost)   // a Steam connect can fail before any tick saw HasPeer
                {
                    if (_lostPeerAt < 0f) _lostPeerAt = Now;
                    _hostGone = _hostSaidBye || Now - _lostPeerAt > 5f;
                }
            }

            // Client following the host back to the lobby (grace lets the host's quit-save blob and our profile capture finish).
            if (_returnAt >= 0f)
            {
                if (atMenu || string.IsNullOrEmpty(scene)) { if (atMenu) _returnAt = -1f; }
                else
                {
                    float waited = Now - _returnAt;
                    bool settled = !SaveSync.LoadInFlight && !SaveSync.CaptureBusy;
                    if (_hostGone && InCutscene()) _cutsceneAt = Now;
                    bool hold = _cutsceneAt >= 0f && Now - _cutsceneAt < 6f && waited < 180f;   // an ending may finish, and then goes to the menu by itself
                    if (!hold && ((waited >= 1.5f && settled) || (waited >= 8f && !SaveSync.SceneLoadRunning)))
                    {
                        _returnAt = -1f;
                        CoopMessages.Push(_hostGone ? GoneText(false) : "The host returned to the lobby");
                        MelonLogger.Msg("[session] returning to the main menu (" + (_hostGone ? "host gone)" : "host went back to the lobby)"));
                        _goneSaid = _hostGone;
                        _menuCalledAt = Now;
                        Hooks.MenuDetours.CallOnMainMenu(false, asPlayer: false);
                    }
                }
            }

            // Leave only once the menu has been up a moment and no save is running.
            if (!atMenu) _menuEnteredAt = -1f;
            else if (_menuEnteredAt < 0f) _menuEnteredAt = Now;
            bool saving = false;
            if (LeavingAtMenu) try { saving = SaveSystem.isSaving; } catch { }
            bool menuSettled = atMenu && Now - _menuEnteredAt >= 1f && !saving;

            if (_leaveAtMenu && menuSettled)
            {
                MelonLogger.Msg("[session] client at the main menu - leaving the co-op session");
                CoopMessages.Push("You left the co-op session");
                LeaveLobby();
                return;
            }
            if (_hostGone && HostGone(atMenu, menuSettled)) return;

            if (!CoopNet.IsRunning && !DevMode && atMenu)
            {
                if (_stoppedAtMenuAt < 0f) _stoppedAtMenuAt = Now;
                else if (Now - _stoppedAtMenuAt > 1f)
                {
                    SaveSync.OnSessionEnd();
                    Current = State.Off;
                    ResetTimers();
                }
            }
            else
            {
                _stoppedAtMenuAt = -1f;
            }
        }

        private static void ResetTimers()
        {
            _hadPeer = false;
            _lostPeerAt = -1f;
            _loggedHostLossInGame = false;
            _stoppedAtMenuAt = -1f;
            _leaveAtMenu = false;
            _menuEnteredAt = -1f;
            _returnAt = -1f;
            _hostSaidBye = _hostGone = _goneSaid = _welcomed = false;
            _menuCalledAt = _cutsceneAt = -1f;
        }
    }
}
