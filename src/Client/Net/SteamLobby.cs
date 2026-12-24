using System;
using Il2CppSteamworks;
using Il2CppSteamworks.Data;
using MelonLoader;

namespace IronBlightMP.Net
{
    /// <summary>
    /// Steam invite / "Join Game" layer on top of the working <see cref="SteamTransport"/>. The host
    /// opens a friends-only, joinable Steam lobby so the Steam overlay/friends-list shows "Invite" and
    /// "Join Game"; when a friend clicks Join, Steam fires <c>OnGameLobbyJoinRequested</c> with the host's
    /// SteamId, which we hand straight to <see cref="CoopNet.ConnectSteam"/>. The lobby is only a
    /// discovery vehicle — all co-op data still flows over the P2P relay transport.
    ///
    /// NOTE: every callback/async path here is runtime-unverified until tested with two accounts. Unlike
    /// the transport's ConnectionInfo (non-blittable, which broke managed delegate marshalling), the
    /// Lobby/SteamId/Friend structs are blittable value types, so the managed event subscriptions are
    /// EXPECTED to marshal — but confirm live. Every hook is wrapped so a failure degrades gracefully.
    /// </summary>
    internal static class SteamLobby
    {
        private static bool _inited;
        private static Lobby _lobby;
        private static bool _haveLobby;
        private static Lobby _joined;       // client: the host's lobby we are a member of
        private static bool _haveJoined;

        public static bool HaveLobby => _haveLobby;

        /// <summary>Leave our own lobby and the one we joined. Steam makes a member who stays behind the owner of the host's
        /// old lobby, and friends who join that one end up with somebody who does not host.</summary>
        public static void LeaveLobby()
        {
            if (_haveLobby) Leave(_lobby);
            if (_haveJoined) Leave(_joined);
            _haveLobby = _haveJoined = false;
        }

        private static void Leave(Lobby lobby)
        {
            try { lobby.Leave(); MelonLogger.Msg($"[lobby] left lobby {lobby.Id.Value}"); }
            catch (Exception e) { MelonLogger.Warning("[lobby] leaving the lobby failed: " + e.Message); }
        }

        public static int MemberCount
        {
            get
            {
                if (!_haveLobby) return 0;
                try { return _lobby.MemberCount; } catch { return 0; }
            }
        }

        /// <summary>Register invite hooks + handle cold-start joins. Safe to call in any mode; enables
        /// receiving a "Join Game" invite even when this process didn't start as a Steam client.</summary>
        public static void Init()
        {
            if (_inited) return;
            _inited = true;
            try
            {
                // Assign via System.Action locals: Il2CppInterop implicitly converts to the Il2CppSystem
                // .Action event type (same pattern the transport used). Blittable struct args → marshals.
                System.Action<Lobby> onEntered = OnLobbyEntered;
                System.Action<Lobby, SteamId> onJoin = OnJoinGameRequested;
                SteamMatchmaking.OnLobbyEntered += onEntered;
                SteamFriends.OnGameLobbyJoinRequested += onJoin;
                MelonLogger.Msg("[lobby] invite hooks registered");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[lobby] hook registration failed (invites disabled): " + e);
            }

            TryColdStartJoin();
        }

        /// <summary>Host: open a friends-only joinable lobby so friends can Invite/Join. Call after
        /// <see cref="CoopNet.StartSteamHost"/>. The lobby is configured in <see cref="OnLobbyEntered"/>
        /// (the creator auto-enters its own lobby) — awaiting the Il2Cpp Task from managed code is
        /// unreliable, so we fire-and-forget and react to the entered event instead.</summary>
        public static void CreateHostLobby(int maxMembers = 4)
        {
            try
            {
                MelonLogger.Msg("[lobby] creating host lobby…");
                SteamMatchmaking.CreateLobbyAsync(maxMembers);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[lobby] CreateLobbyAsync failed: " + e);
            }
        }

        private static void OnLobbyEntered(Lobby lobby)
        {
            try
            {
                if (CoopNet.IsHost)
                {
                    _lobby = lobby;
                    _haveLobby = true;
                    lobby.SetFriendsOnly();
                    lobby.SetJoinable(true);
                    MelonLogger.Msg($"[lobby] host lobby ready id={lobby.Id.Value} — friends can Invite/Join from Steam");
                    // Optional test convenience: pop the friend-picker immediately.
                    if (Environment.GetEnvironmentVariable("IBMP_INVITE") == "1") OpenInviteOverlay();
                }
                else
                {
                    // We joined someone else's lobby → connect to its owner over the relay.
                    ulong hostId = lobby.Owner.Id.Value;
                    if (hostId == SteamClient.SteamId.Value)   // our own, up only after we had closed it again
                    {
                        Leave(lobby);
                        return;
                    }
                    if (_haveJoined && _joined.Id.Value != lobby.Id.Value) Leave(_joined);
                    _joined = lobby; _haveJoined = true;
                    MelonLogger.Msg($"[lobby] entered lobby id={lobby.Id.Value}, owner={hostId} — connecting over relay");
                    if (!CoopNet.IsRunning) CoopNet.ConnectSteam(hostId);
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[lobby] OnLobbyEntered: " + e);
            }
        }

        private static void OnJoinGameRequested(Lobby lobby, SteamId hostId)
        {
            try
            {
                MelonLogger.Msg($"[lobby] 'Join Game' requested — host={hostId.Value}");
                // Best-effort lobby membership (for presence); the actual co-op link is the direct relay
                // connect to the host SteamId, which is all we strictly need.
                try { SteamMatchmaking.JoinLobbyAsync(lobby.Id); } catch { }
                JoinHost(hostId.Value);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[lobby] OnJoinGameRequested: " + e);
            }
        }

        /// <summary>Connect to a host by SteamId, leaving our own default host session first if needed —
        /// you can't be in two co-op sessions at once, so accepting an invite drops the one we're hosting.
        /// ConnectSteam then flips us to a client (_steamHost=false).</summary>
        private static void JoinHost(ulong hostSteamId)
        {
            if (CoopNet.IsRunning)
            {
                MelonLogger.Msg("[lobby] leaving our own session to join the host");
                CoopNet.Stop();
            }
            if (_haveLobby) { Leave(_lobby); _haveLobby = false; }   // a lobby joined before goes in OnLobbyEntered: it can be this one
            CoopNet.ConnectSteam(hostSteamId);
        }

        /// <summary>True if Steam launched us with a "+connect_lobby/+connect" arg (a cold-start join),
        /// meaning we should default to joining rather than opening our own host lobby.</summary>
        public static bool WantsColdStartJoin()
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                    if (args[i] == "+connect_lobby" || args[i] == "+connect") return true;
            }
            catch { }
            return false;
        }

        /// <summary>Host convenience: pop the Steam friend-picker overlay to send an invite.</summary>
        public static void OpenInviteOverlay()
        {
            if (!_haveLobby)
            {
                MelonLogger.Warning("[lobby] no lobby yet — call CreateHostLobby first");
                return;
            }
            try { SteamFriends.OpenGameInviteOverlay(_lobby.Id); }
            catch (Exception e) { MelonLogger.Warning("[lobby] OpenGameInviteOverlay: " + e); }
        }

        /// <summary>Steam relaunches the game with "+connect_lobby &lt;id&gt;" (or "+connect &lt;steamid&gt;")
        /// when a friend clicks Join while the game was closed. Parse the launch args and act.</summary>
        private static void TryColdStartJoin()
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out ulong lobbyId))
                    {
                        MelonLogger.Msg($"[lobby] cold-start join: +connect_lobby {lobbyId}");
                        var sid = new SteamId(); sid.Value = lobbyId;
                        SteamMatchmaking.JoinLobbyAsync(sid);   // → OnLobbyEntered → connect to owner
                        return;
                    }
                    if (args[i] == "+connect" && ulong.TryParse(args[i + 1], out ulong hostId))
                    {
                        MelonLogger.Msg($"[lobby] cold-start join: +connect {hostId}");
                        JoinHost(hostId);
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[lobby] cold-start parse: " + e);
            }
        }
    }
}
