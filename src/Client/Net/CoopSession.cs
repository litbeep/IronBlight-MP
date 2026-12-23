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
        private static float _stoppedAtMenuAt = -1f;

        private static bool _leaveAtMenu;         // client quit to the menu: leave the session once the menu is up
        private static float _menuEnteredAt = -1f; // when Tick first saw the MainMenu scene
        private static float _returnAt = -1f;      // client: host sent ReturnToLobby at this time

        public static bool LeavingAtMenu => _leaveAtMenu;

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

        public static void LeaveLobby()
        {
            if (SaveSync.LoadInFlight) return;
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

            // Client following the host back to the lobby (grace lets the host's quit-save blob and our profile capture finish).
            if (_returnAt >= 0f)
            {
                if (atMenu || string.IsNullOrEmpty(scene)) { if (atMenu) _returnAt = -1f; }
                else
                {
                    float waited = Now - _returnAt;
                    bool settled = !SaveSync.LoadInFlight && !SaveSync.CaptureBusy;
                    if ((waited >= 1.5f && settled) || (waited >= 8f && !SaveSync.SceneLoadRunning))
                    {
                        _returnAt = -1f;
                        CoopMessages.Push("The host returned to the lobby");
                        MelonLogger.Msg("[session] returning to the main menu (host went back to the lobby)");
                        Hooks.MenuDetours.CallOnMainMenu(false, asPlayer: false);
                    }
                }
            }

            // Client quit to the menu: leave once the menu has been up a moment and no save is running.
            if (_leaveAtMenu)
            {
                if (atMenu)
                {
                    if (_menuEnteredAt < 0f) _menuEnteredAt = Now;
                    bool saving = false;
                    try { saving = SaveSystem.isSaving; } catch { }
                    if (Now - _menuEnteredAt >= 1f && !saving)
                    {
                        MelonLogger.Msg("[session] client at the main menu - leaving the co-op session");
                        CoopMessages.Push("You left the co-op session");
                        LeaveLobby();
                        return;
                    }
                }
            }
            if (!atMenu) _menuEnteredAt = -1f;

            if (CoopNet.IsClient)
            {
                if (CoopNet.HasPeer)
                {
                    _hadPeer = true;
                    _lostPeerAt = -1f;
                    _loggedHostLossInGame = false;
                }
                else if (_hadPeer || CoopNet.ClientTransportLost)   // a Steam connect can fail before any tick saw HasPeer
                {
                    if (_lostPeerAt < 0f) _lostPeerAt = Now;
                    else if (Now - _lostPeerAt > 5f)
                    {
                        if (atMenu)
                        {
                            CoopMessages.Push("The host left the session");
                            LeaveLobby();
                            return;
                        }
                        else if (!_loggedHostLossInGame)
                        {
                            _loggedHostLossInGame = true;
                            MelonLogger.Warning("[session] host disconnected during gameplay — keeping co-op session active");
                        }
                    }
                }
            }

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
        }
    }
}
