using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Il2Cpp;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Host-authoritative difficulty and game-modifier sync.
    /// The host reads its (redirected) gameMode.json / gameModifiers.json plus live Player.instance flags
    /// and sends them reliably on HandshakeAck, before every LoadBegin, and on change (1 Hz poll).
    /// Clients mirror the files into their verified co-op redirect folder and enforce the Player flags
    /// every frame via plain field writes (never calling value-arg game setters).
    /// </summary>
    internal static class DifficultySync
    {
        private const byte PacketVersion = 1;
        private const float PollIntervalSec = 1f;
        private const float ToastCooldownSec = 10f;

        private static readonly string[] ModKeys =
        {
            "isCassetteMode",
            "isRealisticReloadMode",
            "isNoRunningWhileReloadingMode",
            "isSicknessMode",
            "isIronManMode",
            "isIronSights",
        };

        private static readonly JsonWriterOptions PrettyOpts = new JsonWriterOptions { Indented = true };

        private struct SnapshotData : IEquatable<SnapshotData>
        {
            public sbyte GameMode;     // -1 unknown
            public byte ModBits;       // 6 file modifiers
            public bool HasMods;
            public bool HasPlayer;
            public ushort PlayerBits;  // 9 Player fields

            public bool Equals(SnapshotData o) =>
                GameMode == o.GameMode &&
                ModBits == o.ModBits &&
                HasMods == o.HasMods &&
                HasPlayer == o.HasPlayer &&
                PlayerBits == o.PlayerBits;
        }

        // Host state
        private static bool _hasSent;
        private static SnapshotData _lastSent;
        private static float _nextHostPoll;

        // Client state
        private static bool _hasHost;
        private static sbyte _hostGameMode = -1;
        private static byte _hostModBits;
        private static bool _hostHasMods;
        private static bool _hostHasPlayer;
        private static ushort _hostPlayerBits;
        private static bool _warnedVersion;
        private static bool _lastRedirectVerified;
        private static float _nextFileCheck;

        // Per-Player enforcement tracking
        private static IntPtr _enforcedPlayerPtr;
        private static bool _playerSynced;
        private static float _lastToastAt = -100f;

        // Fail-open log-once tracking
        private static readonly HashSet<string> _loggedErrors = new HashSet<string>();

        private static bool? _disabled;
        public static bool Disabled => _disabled ??= Environment.GetEnvironmentVariable("IBMP_NO_DIFFICULTY_SYNC") == "1";

        public static bool Enforcing =>
            !Disabled && CoopNet.IsRunning && CoopNet.IsClient && CoopNet.HasPeer && _hasHost && _hostHasPlayer;

        private static void LogErrorOnce(string site, Exception e)
        {
            if (_loggedErrors.Add(site))
                MelonLogger.Warning($"[difficulty] {site} failed (failing open): {e.Message}");
        }

        // ---- Player / Modifier bit helpers -------------------------------------------------------------------------

        public static ushort ReadPlayerBits(Player p)
        {
            if (p == null) return 0;
            ushort b = 0;
            if (p.isEasyMode) b |= 1 << 0;
            if (p.isStandartMode) b |= 1 << 1;
            if (p.isHardcoreMode) b |= 1 << 2;
            if (p.isRealisticReloadMode) b |= 1 << 3;
            if (p.isNoRunningWhileReloadingMode) b |= 1 << 4;
            if (p.isIronManMode) b |= 1 << 5;
            if (p.isSicknessMode) b |= 1 << 6;
            if (p.isCassetteMode) b |= 1 << 7;
            if (p.isIronSights) b |= 1 << 8;
            return b;
        }

        public static void WritePlayerBits(Player p, ushort bits)
        {
            if (p == null) return;
            p.isEasyMode = (bits & (1 << 0)) != 0;
            p.isStandartMode = (bits & (1 << 1)) != 0;
            p.isHardcoreMode = (bits & (1 << 2)) != 0;
            p.isRealisticReloadMode = (bits & (1 << 3)) != 0;
            p.isNoRunningWhileReloadingMode = (bits & (1 << 4)) != 0;
            p.isIronManMode = (bits & (1 << 5)) != 0;
            p.isSicknessMode = (bits & (1 << 6)) != 0;
            p.isCassetteMode = (bits & (1 << 7)) != 0;
            p.isIronSights = (bits & (1 << 8)) != 0;
        }

        private static sbyte DeriveGameModeFromPlayer(ushort playerBits)
        {
            if ((playerBits & (1 << 0)) != 0) return 0; // Easy
            if ((playerBits & (1 << 2)) != 0) return 3; // Hardcore
            if ((playerBits & (1 << 1)) != 0) return 1; // Standard
            return 2; // Hard (none of easy/standart/hardcore set)
        }

        // ---- Host snapshot & send ----------------------------------------------------------------------------------

        private static sbyte ReadGameModeFile(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return -1;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("gameMode", out var prop) &&
                    prop.ValueKind == JsonValueKind.Number &&
                    prop.TryGetInt32(out int v) && v >= 0 && v <= 127)
                {
                    return (sbyte)v;
                }
            }
            catch (Exception e) { LogErrorOnce("read gameMode.json", e); }
            return -1;
        }

        private static bool ReadModifiersFile(string path, out byte bits)
        {
            bits = 0;
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                byte b = 0;
                for (int i = 0; i < ModKeys.Length; i++)
                {
                    if (doc.RootElement.TryGetProperty(ModKeys[i], out var prop) && prop.ValueKind == JsonValueKind.True)
                        b |= (byte)(1 << i);
                }
                bits = b;
                return true;
            }
            catch (Exception e) { LogErrorOnce("read gameModifiers.json", e); }
            return false;
        }

        private static SnapshotData Snapshot()
        {
            var s = new SnapshotData { GameMode = -1 };
            try { s.GameMode = ReadGameModeFile(SaveSystem.gameModeSavePath); }
            catch (Exception e) { LogErrorOnce("gameModeSavePath", e); }

            try
            {
                s.HasMods = ReadModifiersFile(SaveSystem.modifiersSavePath, out byte mb);
                s.ModBits = mb;
            }
            catch (Exception e) { LogErrorOnce("modifiersSavePath", e); }

            var p = Player.instance;
            if (p != null)
            {
                s.HasPlayer = true;
                s.PlayerBits = ReadPlayerBits(p);
            }
            return s;
        }

        public static void HostSend()
        {
            try
            {
                if (Disabled || !CoopNet.IsRunning || !CoopNet.IsHost || !CoopNet.HasPeer) return;
                var s = Snapshot();
                SendSnapshot(s);
            }
            catch (Exception e) { LogErrorOnce("HostSend", e); }
        }

        private static void SendSnapshot(SnapshotData s)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.Difficulty);
            w.Put(PacketVersion);
            w.Put(s.GameMode);
            w.Put(s.ModBits);
            w.Put(s.HasMods);
            w.Put(s.HasPlayer);
            w.Put(s.PlayerBits);
            CoopNet.SendReliable(w);

            bool changed = !_hasSent || !_lastSent.Equals(s);
            _lastSent = s;
            _hasSent = true;
            if (changed)
                MelonLogger.Msg($"[difficulty] sent: mode={s.GameMode} mods=0x{s.ModBits:X2} hasMods={s.HasMods} hasPlayer={s.HasPlayer} player=0x{s.PlayerBits:X3}");
        }

        // ---- Receive (client) --------------------------------------------------------------------------------------

        public static void OnPacket(NetDataReader r, bool isHost)
        {
            try
            {
                if (Disabled || isHost) return;
                byte ver = r.GetByte();
                if (ver != PacketVersion)
                {
                    if (!_warnedVersion)
                    {
                        _warnedVersion = true;
                        MelonLogger.Warning($"[difficulty] unsupported packet version {ver} (expected {PacketVersion})");
                    }
                    return;
                }

                sbyte gameMode = r.GetSByte();
                byte modBits = r.GetByte();
                bool hasMods = r.GetBool();
                bool hasPlayer = r.GetBool();
                ushort playerBits = r.GetUShort();

                bool changed = !_hasHost ||
                               _hostGameMode != gameMode ||
                               _hostModBits != modBits ||
                               _hostHasMods != hasMods ||
                               _hostHasPlayer != hasPlayer ||
                               _hostPlayerBits != playerBits;
                // the host changed its flags: applying them is not the player fighting the host (no toast)
                if (!_hasHost || _hostHasPlayer != hasPlayer || _hostPlayerBits != playerBits) _playerSynced = false;

                _hasHost = true;
                _hostGameMode = gameMode;
                _hostModBits = modBits;
                _hostHasMods = hasMods;
                _hostHasPlayer = hasPlayer;
                _hostPlayerBits = playerBits;

                if (hasPlayer)
                {
                    byte gibDiff = (byte)(((playerBits & (1 << 0)) != 0 ? 1 : 0) | ((playerBits & (1 << 2)) != 0 ? 2 : 0));
                    GibSync.HostDifficulty = gibDiff;
                }

                if (changed)
                    MelonLogger.Msg($"[difficulty] host: mode={gameMode} mods=0x{modBits:X2} hasMods={hasMods} hasPlayer={hasPlayer} player=0x{playerBits:X3}");

                if (SaveSync.RedirectActive && SaveSync.RedirectVerified)
                    EnsureFiles();
            }
            catch (Exception e) { LogErrorOnce("OnPacket", e); }
        }

        // ---- File mirroring (client) -------------------------------------------------------------------------------

        public static void EnsureFiles()
        {
            try
            {
                if (Disabled || !CoopNet.IsClient || !_hasHost) return;
                if (!SaveSync.RedirectActive || !SaveSync.RedirectVerified) return;

                sbyte gm = _hostGameMode >= 0
                    ? _hostGameMode
                    : (_hostHasPlayer ? DeriveGameModeFromPlayer(_hostPlayerBits) : (sbyte)-1);

                if (gm >= 0)
                {
                    string gmPath = SaveSystem.gameModeSavePath;
                    if (!string.IsNullOrEmpty(gmPath))
                    {
                        sbyte cur = ReadGameModeFile(gmPath);
                        if (cur != gm)
                        {
                            WriteGameModeFile(gmPath, gm);
                            MelonLogger.Msg($"[difficulty] wrote gameMode.json: {gm} (was {cur})");
                        }
                    }
                }

                if (_hostHasMods)
                {
                    string modPath = SaveSystem.modifiersSavePath;
                    if (!string.IsNullOrEmpty(modPath))
                    {
                        bool exists = ReadModifiersFile(modPath, out byte cur);
                        if (!exists || cur != _hostModBits)
                        {
                            WriteModifiersFile(modPath, _hostModBits);
                            MelonLogger.Msg($"[difficulty] wrote gameModifiers.json: 0x{_hostModBits:X2} (was {(exists ? "0x" + cur.ToString("X2") : "missing")})");
                        }
                    }
                }
            }
            catch (Exception e) { LogErrorOnce("EnsureFiles", e); }
        }

        /// <summary>Host, New Campaign: the difficulty and modifiers picked in the menu, into the co-op folder.</summary>
        internal static void SaveChoice(int gameMode, byte? modBits)
        {
            try
            {
                if (!SaveSync.RedirectActive || !SaveSync.RedirectVerified) return;
                WriteGameModeFile(SaveSystem.gameModeSavePath, gameMode);
                if (modBits.HasValue) WriteModifiersFile(SaveSystem.modifiersSavePath, modBits.Value);
                MelonLogger.Msg($"[difficulty] new campaign: mode={gameMode} mods={(modBits.HasValue ? "0x" + modBits.Value.ToString("X2") : "as saved by the game")}");
            }
            catch (Exception e) { LogErrorOnce("SaveChoice", e); }
        }

        private static void WriteGameModeFile(string path, int gameMode)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, PrettyOpts))
            {
                w.WriteStartObject();
                w.WriteNumber("gameMode", gameMode);
                w.WriteEndObject();
            }
            File.WriteAllText(path, System.Text.Encoding.UTF8.GetString(ms.ToArray()).Replace("  ", "    "));
        }

        private static void WriteModifiersFile(string path, byte modBits)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, PrettyOpts))
            {
                w.WriteStartObject();
                for (int i = 0; i < ModKeys.Length; i++)
                    w.WriteBoolean(ModKeys[i], (modBits & (1 << i)) != 0);
                w.WriteEndObject();
            }
            File.WriteAllText(path, System.Text.Encoding.UTF8.GetString(ms.ToArray()).Replace("  ", "    "));
        }

        // ---- Tick --------------------------------------------------------------------------------------------------

        public static void Tick()
        {
            try
            {
                if (Disabled || !CoopNet.IsRunning) return;
                float now = Time.realtimeSinceStartup;

                if (CoopNet.IsHost)
                {
                    if (!CoopNet.HasPeer || now < _nextHostPoll) return;
                    _nextHostPoll = now + PollIntervalSec;
                    var s = Snapshot();
                    if (!_hasSent || !_lastSent.Equals(s))
                        SendSnapshot(s);
                    return;
                }

                if (!CoopNet.IsClient || !_hasHost) return;

                bool verified = SaveSync.RedirectActive && SaveSync.RedirectVerified;
                if (verified && (!_lastRedirectVerified || now >= _nextFileCheck))
                {
                    _nextFileCheck = now + PollIntervalSec;
                    EnsureFiles();
                }
                _lastRedirectVerified = verified;

                if (!Enforcing) return;

                var p = Player.instance;
                if (p == null) return;

                IntPtr ptr = p.Pointer;
                if (ptr != _enforcedPlayerPtr)
                {
                    _enforcedPlayerPtr = ptr;
                    _playerSynced = false;
                }

                ushort cur = ReadPlayerBits(p);
                if (cur == _hostPlayerBits)
                {
                    _playerSynced = true;
                    return;
                }

                WritePlayerBits(p, _hostPlayerBits);
                if (!_playerSynced)
                {
                    _playerSynced = true;
                    MelonLogger.Msg($"[difficulty] applied host flags 0x{_hostPlayerBits:X3} to Player (was 0x{cur:X3})");
                }
                else
                {
                    MelonLogger.Msg($"[difficulty] corrected Player flags 0x{cur:X3} -> 0x{_hostPlayerBits:X3}");
                    if (now - _lastToastAt >= ToastCooldownSec)
                    {
                        _lastToastAt = now;
                        CoopMessages.Push("Difficulty is set by the host");
                    }
                }
            }
            catch (Exception e) { LogErrorOnce("Tick", e); }
        }

        // ---- Session reset & bench ---------------------------------------------------------------------------------

        public static void Clear()
        {
            try
            {
                bool hadState = _hasHost || _hasSent;
                _hasSent = false;
                _lastSent = default;
                _nextHostPoll = 0f;

                _hasHost = false;
                _hostGameMode = -1;
                _hostModBits = 0;
                _hostHasMods = false;
                _hostHasPlayer = false;
                _hostPlayerBits = 0;
                _lastRedirectVerified = false;
                _nextFileCheck = 0f;

                _enforcedPlayerPtr = IntPtr.Zero;
                _playerSynced = false;
                _lastToastAt = -100f;

                if (hadState)
                    MelonLogger.Msg("[difficulty] cleared");
            }
            catch (Exception e) { LogErrorOnce("Clear", e); }
        }

        public static string Describe()
        {
            try
            {
                if (Disabled) return "disabled";
                string role = !CoopNet.IsRunning ? "idle" : CoopNet.IsHost ? "host" : "client";
                if (CoopNet.IsHost)
                {
                    var s = _hasSent ? _lastSent : Snapshot();
                    return $"role={role} sent={_hasSent} mode={s.GameMode} mods=0x{s.ModBits:X2} hasMods={s.HasMods} hasPlayer={s.HasPlayer} player=0x{s.PlayerBits:X3}";
                }
                sbyte gmDisk = -1;
                byte modDisk = 0;
                bool hasModDisk = false;
                try { gmDisk = ReadGameModeFile(SaveSystem.gameModeSavePath); } catch { }
                try { hasModDisk = ReadModifiersFile(SaveSystem.modifiersSavePath, out modDisk); } catch { }
                return $"role={role} enforcing={Enforcing} hasHost={_hasHost} hostMode={_hostGameMode} hostMods=0x{_hostModBits:X2} hasMods={_hostHasMods} hasPlayer={_hostHasPlayer} hostPlayer=0x{_hostPlayerBits:X3} diskMode={gmDisk} diskMods={(hasModDisk ? "0x" + modDisk.ToString("X2") : "missing")}";
            }
            catch (Exception e) { return "error: " + e.Message; }
        }
    }
}
