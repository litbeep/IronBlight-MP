using System.Collections.Generic;
using LiteNetLib.Utils;
using IronBlightMP.Net;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Each player's colour on the map, picked in the lobby. The host decides: no two players have the same one. It starts with the
    /// game's red, a joiner gets the first free other colour. A client sends the colour it wants, the host answers everybody with
    /// the whole list, so a refused wish simply shows the old colour again.
    /// </summary>
    internal static class PlayerColors
    {
        /// <summary>
        /// 0 is the game's own. Each differs clearly from every icon on the game's maps (blue objectives and items, green tools, yellow,
        /// green, blue and red keys, purple puzzles, orange doors and bikes), from the paper and from the others: measure before adding one.
        /// </summary>
        internal static readonly Color[] Palette =
        {
            new Color(1f, 0f, 0f), new Color(0f, 1f, 1f), new Color(1f, 0.3f, 0.85f), Color.white,
        };

        private static int _host;                                                        // host: our own
        private static readonly Dictionary<int, int> _clients = new Dictionary<int, int>();   // host: peer key -> colour
        private static readonly Dictionary<int, int> _known = new Dictionary<int, int>();     // client: player id -> colour
        private static readonly List<int> _peers = new List<int>();
        private static int _wish = -1;       // client: last pick, kept for the next join
        private static bool _restoring;      // client: just joined, the wish is from before

        /// <summary>Our own colour, -1 while the host has not told us.</summary>
        internal static int Mine => CoopNet.IsClient ? Known(CoopNet.MyPlayerId) : _host;

        /// <summary>A teammate's colour by PlayerSync's peer key, -1 = unknown.</summary>
        internal static int Of(int peerKey) =>
            CoopNet.IsClient ? Known(CoopNet.HostPlayerId) : _clients.TryGetValue(peerKey, out int c) ? c : -1;

        /// <summary>The other player in the lobby list: the host for a client, the first client for the host.</summary>
        internal static int FirstTeammate
        {
            get
            {
                if (CoopNet.IsClient) return Of(0);
                foreach (int c in _clients.Values) return c;
                return -1;
            }
        }

        private static int Known(int id) => _known.TryGetValue(id, out int c) ? c : -1;

        internal static bool TakenByOther(int color)
        {
            if (CoopNet.IsClient)
            {
                foreach (var kv in _known) if (kv.Key != CoopNet.MyPlayerId && kv.Value == color) return true;
                return false;
            }
            return _clients.ContainsValue(color);
        }

        /// <summary>The player clicked a colour.</summary>
        internal static void Pick(int color)
        {
            if (color < 0 || color >= Palette.Length || color == Mine || TakenByOther(color)) return;
            if (CoopNet.IsClient)
            {
                _wish = color;
                _restoring = false;
                SendWish();
                return;
            }
            _host = color;
            Broadcast();
        }

        private static void SendWish()
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerColor);
            w.Put((byte)_wish);
            CoopNet.SendReliable(w);
        }

        /// <summary>Client, after the host's Welcome: ask for the colour of the last time.</summary>
        internal static void OnWelcome()
        {
            _known.Clear();
            _restoring = _wish >= 0;
            if (_restoring) SendWish();
        }

        internal static void HostOnPeerJoined(int peerId)
        {
            if (!_clients.ContainsKey(peerId)) _clients[peerId] = FreeColor();
            Broadcast();
        }

        internal static void HostOnPeerLeft(int peerId)
        {
            if (_clients.Remove(peerId)) Broadcast();
        }

        private static int FreeColor()
        {
            for (int i = 1; i <= Palette.Length; i++)   // red last: it is the host's while the host has not picked another
            {
                int c = i % Palette.Length;
                if (c != _host && !_clients.ContainsValue(c)) return c;
            }
            return 1;   // more players than colours
        }

        private static void Broadcast()
        {
            if (!CoopNet.IsRunning || !CoopNet.IsHost) return;
            CoopNet.GetClientPeerIds(_peers);
            if (_peers.Count == 0) return;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerColor);
            w.Put((byte)(_clients.Count + 1));
            w.Put(CoopNet.HostPlayerId);
            w.Put((byte)_host);
            foreach (var kv in _clients)
            {
                w.Put(CoopNet.AssignedPlayerId(kv.Key));
                w.Put((byte)kv.Value);
            }
            CoopNet.SendReliable(w);
        }

        internal static void OnPacket(NetDataReader r, int peerId, bool isHost)
        {
            if (r.AvailableBytes < 1) return;
            int n = r.GetByte();
            if (isHost)
            {
                bool free = n < Palette.Length && n != _host;
                foreach (var kv in _clients) if (kv.Key != peerId && kv.Value == n) free = false;
                if (free) _clients[peerId] = n;
                Broadcast();   // also after a refusal: the client then sees who has it
                return;
            }
            if (r.AvailableBytes < n * 5) return;
            _known.Clear();
            for (int i = 0; i < n; i++)
            {
                int id = r.GetInt(), color = r.GetByte();
                if (color < Palette.Length) _known[id] = color;
            }
            if (Mine < 0) return;
            if (_wish == Mine) _restoring = false;
            else if (!_restoring) _wish = _wish < 0 ? -1 : Mine;               // refused: do not come back to it later
            else if (!TakenByOther(_wish)) SendWish();                         // our own dead link held it until now
        }

        internal static void OnSessionEnded()
        {
            _host = 0;
            _clients.Clear();
            _known.Clear();
            _restoring = false;
        }

        /// <summary>Bench (AiTest colors).</summary>
        internal static Dictionary<string, object> Bench() => new Dictionary<string, object>
        {
            ["mine"] = Mine, ["teammate"] = FirstTeammate, ["wish"] = _wish, ["players"] = CoopNet.IsClient ? _known.Count : _clients.Count + 1,
        };

        /// <summary>Bench: a wish the lobby would not send.</summary>
        internal static void BenchForce(int color) { _wish = color; _restoring = false; SendWish(); }
    }
}
