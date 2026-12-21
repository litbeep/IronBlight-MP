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

        private static float Now => Time.realtimeSinceStartup;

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

            if (CoopNet.IsClient)
            {
                if (CoopNet.HasPeer)
                {
                    _hadPeer = true;
                    _lostPeerAt = -1f;
                    _loggedHostLossInGame = false;
                }
                else if (_hadPeer)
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
        }
    }
}
