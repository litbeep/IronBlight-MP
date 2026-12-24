using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Hooks;
using IronBlightMP.Net;

// Co-op SAVE / LOAD sync (docs/coop-sync-design.md section 7). The HOST's save file is the single source of
// truth for the WORLD; each machine keeps its OWN player state on top. Pieces:
//   * client save redirect   - slot files + saveindex.json live in <saveDir>\IBMP_Coop\<hostKey>\ while linked
//   * host save mirroring    - every host SaveGame is hashed + sent to the client in 32 KB chunks
//   * client player profile  - the client's own player keys (player.json), laid over the host's world on load
//   * coordinated load       - LoadBegin / LoadReady / LoadRelease barrier with a shared fade + input freeze
//   * join                   - on connect the host pushes its save and pulls the client into its world
//   * both-down              - HOST decides: reload (coordinated) or GameOver in Iron Man
//   * new campaign           - a load round without a save: both machines run the game's own New Game at the same time
//   * campaign identity      - each New Campaign gets an id stamped into the host's saves; a client only reuses its own
//                              player profiles from the SAME campaign, and live sync pauses while the peers differ
// Every step logs with a [save-sync] prefix. Kill-switch: IBMP_NO_SAVE_SYNC=1.
namespace IronBlightMP.Sync
{
    /// <summary>Which save keys are PLAYER state (the client keeps its own) vs WORLD (host's wins).
    /// Everything not listed here is world. Edit here to move a key between the two.</summary>
    internal static class SaveKeys
    {
        public static readonly HashSet<string> PlayerExact = new HashSet<string>
        {
            "health", "damageTaken", "damageDealt", "deathCount", "allowSmgAmmo", "intoxicationAmount",
            "currentSicknessPercent", "collectedKeys", "position", "rotation", "isInElevator", "itemNames", "playerAttachments",
            "playerActiveAttachments", "backpackType", "quickSlotGunNames", "ownedPuzzleKeys", "ownedReadables",
            "obtainedCureNames",
        };
        // every *AmmoCountInGun / *AmmoCount field
        public static readonly string[] PlayerSuffixes = { "AmmoCountInGun", "AmmoCount" };
        // Only laid over the host's save when the client's profile was taken in the SAME scene.
        public static readonly HashSet<string> PositionKeys = new HashSet<string> { "position", "rotation", "isInElevator" };

        public static bool IsPlayerKey(string k)
        {
            if (PlayerExact.Contains(k)) return true;
            foreach (var s in PlayerSuffixes) if (k.EndsWith(s, StringComparison.Ordinal)) return true;
            return false;
        }
    }

    internal static class SaveSync
    {
        public static bool Disabled => _disabled ??= Environment.GetEnvironmentVariable("IBMP_NO_SAVE_SYNC") == "1";
        private static bool? _disabled;

        private const int ChunkSize = 32 * 1024;
        private const float LoadTimeout = 45f;     // overall per-round safety net
        private const float SceneTimeout = 180f;   // client: limit for its own scene load (the host stops waiting earlier)
        private const float NewGameTimeout = 120f; // round of a New Campaign: often the first level load of the run, 45-65 s on a slow PC
        private const float SettleSeconds = 1f;    // after scene init, before saying Ready
        private const float RestoreSeconds = 1f;   // game time from the save restore to the objects it switches on (SaveSystem.DelayedSetActive)
        private const float RestoreWait = 10f;     // game time after scene init: no restore seen, go on without it
        private const float BlobWaitSeconds = 10f;

        private static float Now => Time.realtimeSinceStartup;
        private static void Log(string m) => MelonLogger.Msg("[save-sync] " + m);
        private static void Warn(string m) => MelonLogger.Warning("[save-sync] " + m);

        // ================= the game's own restore =================
        private static int _restoredPlayer; private static float _restoredAt, _sceneUpAt;   // game time, like the game's own waits
        private static float _sceneInitAt;   // the same moment as _sceneUpAt, in real time

        /// <summary>End of SaveSystem.LoadGame (InventoryRestoreHook).</summary>
        internal static void OnWorldRestored(Player player)
        {
            if (player == null) return;
            _restoredPlayer = player.GetInstanceID(); _restoredAt = Time.time;
        }

        /// <summary>The loaded scene is ready to play in. The game switches every saved object on again a second after its restore:
        /// whatever anybody takes before that comes back, for the taker too.</summary>
        private static bool WorldUp(float sceneAt)
        {
            var p = Player.instance;
            if (sceneAt <= 0f || Now - sceneAt < SettleSeconds || p == null) return false;
            float lastFrame = Time.time - Time.deltaTime;   // coroutines run after our tick: the game's must have run a frame ago
            if (p.GetInstanceID() == _restoredPlayer) return lastFrame > _restoredAt + RestoreSeconds;
            if (lastFrame < _sceneUpAt + RestoreWait) return false;
            Warn($"no save restore seen in {RestoreWait:0} s - going on without it");
            return true;
        }

        // ================= shared state =================
        private static bool _localLoading;      // this machine is inside a coordinated load (overlay up)
        private static bool _frozen;            // input freeze after OnContinue until release
        private static float _overlay;          // 0..1 black overlay alpha
        private static PlayerMovement _fPm;
        private static PlayerCamera _fCam;
        private static string _gameOverText;
        private static float _gameOverAt;

        /// <summary>True while a coordinated load is in flight on this machine (or the host round is open).
        /// SceneSync does not "follow" the teammate meanwhile.</summary>
        public static bool Loading => _localLoading || _hActive;
        /// <summary>THIS machine's world is being replaced (false on a host while a client catches up).</summary>
        internal static bool LocalLoading => _localLoading;
        /// <summary>Client: a coordinated scene load is running and must not be cut short (ends by SceneTimeout).</summary>
        internal static bool SceneLoadRunning => _cStage == CStage.WaitScene;
        /// <summary>The load round of the world we stand in. A client can still act in the old one between LoadBegin and the new scene.</summary>
        internal static int WorldRound => CoopNet.IsHost ? _hId : _cStage is CStage.Capture or CStage.WaitBlob || (_cStage == CStage.WaitScene && _cSceneAt == 0f) ? _cOldId : _cId;
        internal static bool IsStaleClientWorld(int world) => CoopNet.IsHost && world < _hReloadId;
        /// <summary>Host: the round that last replaced our world. A catch-up raises the round but keeps the world.</summary>
        internal static int HostWorld => _hReloadId;
        /// <summary>Client: the host stands in a newer world than we do (our part of its reload failed or is still to come).
        /// Do not compare for equal rounds: after a failed catch-up ours stays lower for good, in the same world.</summary>
        internal static bool IsBehindHostWorld(int hostWorld) => WorldRound < hostWorld;
        internal static bool DebugFailStage;   // bench: the next client load fails before it leaves the old world

        /// <summary>A client profile capture (SaveGame + copy) is in flight.</summary>
        public static bool CaptureBusy => _capStage != 0;

        /// <summary>This machine starts a New Campaign and is still loading or waits for the teammate.</summary>
        internal static bool HoldsLevelStart => _localLoading && (CoopNet.IsHost ? _hActive && _hNewGame : _cStage != CStage.Idle && _cNewCampaign != null);

        /// <summary>A coordinated load is between LoadBegin and release on THIS machine (scene may still be loading
        /// or waiting for the teammate). The cutscene detour holds level intros back meanwhile.</summary>
        public static bool LoadInFlight => !Disabled && CoopNet.IsRunning && (_localLoading || (_hActive && _hLocalLoading));

        public static bool IsIronMan() { try { return SaveSystem.GetIronManMode(); } catch { return false; } }
        private static bool IsSaving() { try { return SaveSystem.isSaving; } catch { return false; } }
        private static bool InGameplay() => !string.IsNullOrEmpty(SceneSync.LocalScene) && SceneSync.LocalScene != "MainMenu";

        // ================= save redirect (host & client) =================
        private static string _origDir;
        private static bool _handshaken;        // client: Welcome received
        private static bool _redirectOk;        // verified: all save paths resolve under RedirectDir
        private static bool _verifyPending;
        private static string _lastRedirectDir;
        private static int _redirectLogs;
        private static Dictionary<string, (long Len, DateTime Mtime)> _vanillaSnap;

        public static bool RedirectActive => !Disabled && CoopSession.Active;
        public static bool RedirectVerified => _redirectOk;
        public static string CoopFolder => RedirectDir;

        private static string EnsureOrigDir()
        {
            if (_origDir != null) return _origDir;
            try
            {
                string d = SaveDetours.OriginalSaveDirectory();
                if (string.IsNullOrEmpty(d) && !RedirectActive)
                    d = SaveSystem.saveDirectory;
                if (!string.IsNullOrEmpty(d))
                    _origDir = Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch { }
            return _origDir;
        }

        internal static string CoopRoot
        {
            get
            {
                string orig = EnsureOrigDir();
                return orig == null ? null : Path.Combine(orig, "IBMP_Coop");
            }
        }

        private static bool IsUnderCoopRoot(string path)
        {
            string root = CoopRoot;
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(path)) return false;
            try
            {
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public static string RedirectDir
        {
            get
            {
                string orig = EnsureOrigDir();
                if (orig == null) return null;
                string sub;
                if (CoopNet.IsClient)
                {
                    if (CoopNet.RemoteKey != null)
                    {
                        string key = CoopNet.RemoteKey;
                        foreach (char c in Path.GetInvalidFileNameChars()) key = key.Replace(c, '_');
                        sub = key;
                    }
                    else
                    {
                        sub = "pending";
                    }
                }
                else
                {
                    sub = CampaignSlots.FolderName;
                }
                return Path.Combine(orig, "IBMP_Coop", sub + TagSuffix);
            }
        }

        /// <summary>Dev: a second bench running beside a normal game must not share IBMP_Coop\host (all copies of the
        /// game share one LocalLow save root). IBMP_SAVE_TAG=&lt;tag&gt; -> "_&lt;tag&gt;" on our folders and files there.</summary>
        internal static string TagSuffix
        {
            get
            {
                string tag = Environment.GetEnvironmentVariable("IBMP_SAVE_TAG");
                if (string.IsNullOrWhiteSpace(tag)) return "";
                foreach (char c in Path.GetInvalidFileNameChars()) tag = tag.Replace(c, '_');
                return "_" + tag.Trim();
            }
        }

        /// <summary>Called from the path-getter detours: move save directory and save files of the real save folder
        /// into the co-op mod folder. Anything outside the real save folder is untouched.</summary>
        public static string Redirect(string path)
        {
            if (string.IsNullOrEmpty(path) || !RedirectActive) return path;
            try
            {
                string orig = EnsureOrigDir();
                string rd = RedirectDir;
                if (orig == null || rd == null) return path;
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, orig, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(rd);
                    if (_redirectLogs++ < 10) Log($"redirect dir '{path}' -> '{rd}'");
                    return rd;
                }
                string dir = Path.GetDirectoryName(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(dir, orig, StringComparison.OrdinalIgnoreCase)) return path;
                Directory.CreateDirectory(rd);
                string res = Path.Combine(rd, Path.GetFileName(full));
                if (_redirectLogs++ < 10) Log($"redirect '{path}' -> '{res}'");
                return res;
            }
            catch { return path; }
        }

        private static void EnsureCoopFolder(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !IsUnderCoopRoot(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                string orig = EnsureOrigDir();
                if (string.IsNullOrEmpty(orig) || !Directory.Exists(orig)) return;

                string[] existing = Directory.GetFiles(dir);
                if (existing.Length == 0)
                {
                    foreach (string src in Directory.GetFiles(orig))
                    {
                        string name = Path.GetFileName(src);
                        if (name.IndexOf("tutorial", StringComparison.OrdinalIgnoreCase) >= 0
                            || name.Equals("settings.json", StringComparison.OrdinalIgnoreCase))   // keep the player's options
                        {
                            string dst = Path.Combine(dir, name);
                            if (IsUnderCoopRoot(dst) && !File.Exists(dst))
                                File.Copy(src, dst, overwrite: false);
                        }
                    }
                }

                if (CoopSession.DevMode && !CoopNet.IsClient && CampaignSlots.Selected == 1   // campaigns 2 and 3 can stay empty
                    && Directory.GetFiles(dir, "savegame_*.json").Length == 0)
                {
                    int copied = 0;
                    foreach (string src in Directory.GetFiles(orig))
                    {
                        string name = Path.GetFileName(src);
                        if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;   // Unity's Player.log
                        string dst = Path.Combine(dir, name);
                        if (IsUnderCoopRoot(dst) && !File.Exists(dst))
                        {
                            File.Copy(src, dst, overwrite: false);
                            copied++;
                        }
                    }
                    Log($"dev seed: copied {copied} files");
                }
            }
            catch (Exception e) { Warn("EnsureCoopFolder threw: " + e.Message); }
        }

        private static Dictionary<string, (long Len, DateTime Mtime)> SnapshotVanilla()
        {
            var snap = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string orig = EnsureOrigDir();
                if (string.IsNullOrEmpty(orig) || !Directory.Exists(orig)) return snap;
                foreach (string f in Directory.GetFiles(orig))
                {
                    if (f.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;   // Unity's Player.log, rewritten every run
                    var fi = new FileInfo(f);
                    snap[fi.Name] = (fi.Length, fi.LastWriteTimeUtc);
                }
            }
            catch (Exception e) { Warn("vanilla snapshot threw: " + e.Message); }
            return snap;
        }

        private static bool IsUnder(string path, string dir)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(dir)) return false;
            try
            {
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static void VerifyRedirect()
        {
            _redirectOk = false;
            CampaignSlots.ForgetInfo();
            try
            {
                string rd = RedirectDir;
                if (string.IsNullOrEmpty(rd)) { Warn("redirect verify: RedirectDir is null"); return; }
                Directory.CreateDirectory(rd);
                _lastRedirectDir = rd;

                bool Check(string label, string value)
                {
                    bool o = IsUnder(value, rd);
                    Log($"redirect verify: {label}='{value}' ({(o ? "ok" : "NOT redirected")})");
                    return o;
                }

                bool ok = true;
                ok &= Check("saveDirectory", SaveSystem.saveDirectory);
                ok &= Check("saveIndexPath", SaveSystem.saveIndexPath);
                ok &= Check("modifiersSavePath", SaveSystem.modifiersSavePath);
                ok &= Check("gameModeSavePath", SaveSystem.gameModeSavePath);
                ok &= Check("tutorialSavePath", SaveSystem.tutorialSavePath);
                ok &= Check("FogOfWarManager.DefaultSavePath", FogOfWarManager.DefaultSavePath);   // map fog files ('FOW<scene>')

                var infos = SaveSystem.GetAllSaveSlotInfos();
                for (int i = 0; infos != null && i < infos.Count; i++)
                {
                    string fp = infos[i]?.filePath;
                    ok &= Check($"slot {infos[i]?.slotIndex}", fp);
                }
                string latest = SaveSystem.GetLatestValidSavePath();
                Log($"redirect verify: GetLatestValidSavePath='{latest}'");
                _redirectOk = ok;
                if (!ok) Warn("save redirect NOT verified - co-op saves blocked (real slots must not be touched)");
            }
            catch (Exception e) { Warn("redirect verify threw: " + e.Message); }
        }

        public static int DeleteCoopSaves()
        {
            if (!RedirectActive) return 0;
            string rd = RedirectDir;
            if (string.IsNullOrEmpty(rd) || !IsUnderCoopRoot(rd) || !Directory.Exists(rd)) return 0;
            int count = 0;
            ForgetMirror();
            try
            {
                var targets = new List<string>(Directory.GetFiles(rd, "savegame_*.json"));
                targets.AddRange(Directory.GetFiles(rd, "savegame_*.json.bak"));
                targets.AddRange(Directory.GetFiles(rd, "FOW*"));   // map fog belongs to the campaign too
                string idx = Path.Combine(rd, "saveindex.json");
                if (File.Exists(idx)) targets.Add(idx);
                if (File.Exists(idx + ".bak")) targets.Add(idx + ".bak");
                foreach (string f in targets)
                {
                    if (!IsUnderCoopRoot(f)) continue;
                    File.Delete(f);
                    count++;
                    Log($"deleted co-op save file '{f}'");
                }
            }
            catch (Exception e) { Warn("DeleteCoopSaves threw: " + e.Message); }
            CampaignSlots.ForgetInfo();
            return count;
        }

        /// <summary>SaveSystem.DeleteSave while redirected (SaveDetours): the files the game would delete, in the co-op
        /// folder only. The map fog is not among them: the game looks for it in the real save folder.</summary>
        internal static void DeleteGameSaves()
        {
            string rd = RedirectDir;
            if (string.IsNullOrEmpty(rd) || !IsUnderCoopRoot(rd)) { Warn("DeleteSave: no co-op folder, nothing deleted"); return; }
            int count = 0;
            void Delete(Func<string> get, string suffix = "")
            {
                try
                {
                    string path = get();
                    if (string.IsNullOrEmpty(path)) return;
                    path += suffix;
                    if (!IsUnder(path, rd) || !File.Exists(path)) return;
                    File.Delete(path);
                    count++;
                }
                catch (Exception e) { Warn("DeleteSave: " + e.Message); }
            }
            Delete(() => SaveSystem.tutorialSavePath);
            Delete(() => SaveSystem.modifiersSavePath, ".bak");
            int slots = 0;
            try { slots = SaveSystem.SAVE_SLOT_COUNT; }
            catch (Exception e) { Warn("DeleteSave: " + e.Message); }
            for (int i = 0; i < slots; i++)
            {
                Delete(() => SaveDetours.SlotPath(i));
                Delete(() => SaveDetours.SlotPath(i), ".bak");
            }
            Delete(() => SaveSystem.saveIndexPath);
            CampaignSlots.ForgetInfo();
            Log($"DeleteSave: deleted {count} co-op save file(s) in '{rd}'");
        }

        /// <summary>Host, at the main menu: <paramref name="apply"/> changes which folder <see cref="RedirectDir"/> names.
        /// False when refused, or when the new folder does not verify (then <paramref name="undo"/> ran).</summary>
        internal static bool SwitchHostFolder(Action apply, Action undo)
        {
            string no = !RedirectActive ? "no co-op session"
                : !CoopNet.IsHost ? "only the host can"
                : !SaveDetours.Ready ? "save hooks not ready"
                : SceneSync.LocalScene != "MainMenu" ? "not at the main menu"
                : Loading || SceneSync.LoadingLocally ? "a load is running"
                : IsSaving() ? "the game is saving" : null;
            if (no != null) { Log("campaign switch refused: " + no); return false; }
            try { StampPendingSave(); }   // a quit save not stamped yet belongs to the old folder
            catch (Exception e) { Warn("stamping the last save threw: " + e.Message); }
            ForgetMirror();
            apply();
            EnsureCoopFolder(RedirectDir);
            VerifyRedirect();
            bool ok = _redirectOk;
            if (!ok)
            {
                Warn("campaign switch: the folder did not verify - switching back");
                undo();
                EnsureCoopFolder(RedirectDir);
                VerifyRedirect();
            }
            _verifyPending = false;
            return ok;
        }

        // ================= lifecycle hooks =================
        public static void OnSessionStart()
        {
            if (Disabled) return;
            _redirectOk = false;
            _verifyPending = true;
            _redirectLogs = 0;
            // The vanilla folder is only known once the saveDirectory trampoline exists; in dev modes the session
            // starts before the hooks, so the snapshot is then taken right before the first verification.
            _vanillaSnap = EnsureOrigDir() != null ? SnapshotVanilla() : null;
            string rd = RedirectDir;
            _lastRedirectDir = rd;
            Log($"co-op session started — co-op folder '{rd}'");
            if (rd != null && SaveDetours.Ready)
            {
                EnsureCoopFolder(rd);
                VerifyRedirect();
                _verifyPending = false;
            }
        }

        public static void OnSessionEnd()
        {
            if (Disabled) return;
            try
            {
                if (_vanillaSnap != null)
                {
                    var cur = SnapshotVanilla();
                    var diffs = new List<string>();
                    foreach (var kv in _vanillaSnap)
                    {
                        if (!cur.TryGetValue(kv.Key, out var c)) diffs.Add($"removed:{kv.Key}");
                        else if (c.Len != kv.Value.Len || c.Mtime != kv.Value.Mtime) diffs.Add($"modified:{kv.Key}");
                    }
                    foreach (var kv in cur)
                        if (!_vanillaSnap.ContainsKey(kv.Key)) diffs.Add($"added:{kv.Key}");
                    if (diffs.Count > 0)
                        MelonLogger.Error("[save-sync] VANILLA SAVE FOLDER CHANGED during co-op: " + string.Join(", ", diffs));
                    else
                        Log("vanilla save folder untouched");
                    _vanillaSnap = null;
                }
            }
            catch (Exception e) { Warn("vanilla snapshot compare threw: " + e.Message); }
            _redirectOk = false;
            _verifyPending = false;
            _lastRedirectDir = null;
        }

        /// <summary>Client got the host's Welcome: redirect saves, load our profile for this host.</summary>
        public static void OnWelcome()
        {
            if (Disabled || !CoopNet.IsClient) return;
            _handshaken = true;
            _remoteCampaign = null;   // the host sends its id right after our Ack
            Log($"linked to host '{CoopNet.RemoteKey}' - save folder redirected to '{RedirectDir}'");
            LoadProfileFromDisk();
            LiveBag.OnWelcome();
            _verifyPending = true;
            SendCampaign();
        }

        public static void OnNetStopped()
        {
            if (Disabled) return;
            if (_handshaken) Log("disconnected - clearing client link state");
            _handshaken = false;
            if (CoopNet.IsClient) { _redirectOk = false; _verifyPending = true; }
            ForgetWorldIfMidLoad("net stopped", false);   // before _cStage / _cContinued are reset
            try { StampPendingSave(); }   // stopped or quit right after a save, before HostTick stamped it
            catch (Exception e) { Warn("stamping the last save threw: " + e.Message); }
            _hActive = false; _joinPending = false; _mirrorPending = false;
            _cStage = CStage.Idle; _capStage = 0; _capWantSha = null; _swallowed = false; _deferred = false;
            _cNext = null; _cLate = false; _hLate = false;
            if (CoopNet.IsHost) _hWorldId = null;
            _remoteCampaign = null; _lastMatch = true; _cContinued = false; _gateDropped.Clear();   // _clientCampaign stays: that world is still what we stand in
            if (_localLoading) EndLoading("net stopped");
        }

        // ================= campaign identity =================
        // A New Campaign gets a random id ("ibmpCampaign" in every host save). "" = a legacy save without one, null = unknown.
        private static string _hostCampaignV, _clientCampaignV, _remoteCampaignV;
        /// <summary>Bumped whenever the host, client or remote campaign changes value: queues stamped with an older epoch are stale.</summary>
        public static int CampaignEpoch;
        private static void SetCamp(ref string f, string v, string what)
        {
            if (f == v) return;
            f = v; CampaignEpoch++;
            Log($"campaign epoch {CampaignEpoch}: {what} -> {CShort(v)}");
            // Invalidate the old epoch's queued shared inventory state before accepting packets for the new epoch.
            try { JournalSync.OnCampaignEpoch(CampaignEpoch); } catch (Exception e) { Warn("journal epoch reset threw: " + e.Message); }
            try { UnlockSync.OnCampaignEpoch(CampaignEpoch); } catch (Exception e) { Warn("unlock epoch reset threw: " + e.Message); }
            try { KeyItemSync.OnCampaignEpoch(CampaignEpoch); } catch (Exception e) { Warn("keypool epoch reset threw: " + e.Message); }
        }
        private static string _hostCampaign { get => _hostCampaignV; set => SetCamp(ref _hostCampaignV, value, "host campaign"); }       // host: campaign of the world being played
        private static string _clientCampaign { get => _clientCampaignV; set => SetCamp(ref _clientCampaignV, value, "client campaign"); }   // client: campaign of the world we stand in (committed once a load's scene is up)
        private static string _cCampaign;        // client: campaign of the current load round's blob (pending until committed)
        internal static string ClientCampaign => _clientCampaign;
        private static string _remoteCampaign { get => _remoteCampaignV; set => SetCamp(ref _remoteCampaignV, value, "teammate campaign"); }   // the teammate's campaign (null until received, or "?" = no campaign world)
        private static bool _lastMatch = true, _cContinued;
        private static readonly HashSet<string> _gateDropped = new HashSet<string>();
        private static readonly Dictionary<string, string> _blobCamp = new Dictionary<string, string>();   // blob sha -> campaign

        private static string CShort(string c) => c == null ? "?" : c.Length == 0 ? "legacy" : c.Substring(0, Math.Min(8, c.Length));

        /// <summary>The campaign id stamped into a save ("" = none, a legacy save).</summary>
        private static string ReadCampaign(byte[] data)
        {
            try { return JsonNode.Parse(data)?["ibmpCampaign"]?.GetValue<string>() ?? ""; }
            catch { return ""; }
        }

        /// <summary>False while both peers are in a session but not in the same campaign's world (or one side's campaign is
        /// unknown): world, doll, journal and key-item sync pause. True when alone, with save sync off, or in dev loopback
        /// (one process, no separate peer state).</summary>
        public static bool CampaignMatch
        {
            get
            {
                if (Disabled || !CoopNet.IsRunning || CoopNet.IsLoopback || !CoopNet.HasPeer) return true;
                string own = CoopNet.IsHost ? _hostCampaign : _clientCampaign;
                if (_remoteCampaign == "*") return true;   // teammate runs without save sync: nothing to compare
                return own != null && _remoteCampaign != null && own == _remoteCampaign;
            }
        }

        /// <summary>Tell the teammate which campaign world we are in ("?" when none).</summary>
        public static void SendCampaign()
        {
            if (Disabled || !CoopNet.IsRunning || CoopNet.IsLoopback) return;
            string own = CoopNet.IsHost ? _hostCampaign : _clientCampaign;
            CoopNet.SendCampaignInfo(own);
            Log($"sent our campaign {CShort(own)} ({(CoopNet.IsHost ? "host" : "client")})");
        }

        public static void OnCampaignInfo(string c)
        {
            if (Disabled) return;
            _remoteCampaign = c;
            if (c == "*") Log("teammate runs without save sync: campaign gate disabled");
            string own = CoopNet.IsHost ? _hostCampaign : _clientCampaign;
            Log($"teammate's campaign {CShort(c)}, ours {CShort(own)} -> {(CampaignMatch ? "same" : "DIFFERENT")}");
            WatchMatch();
            SceneSync.Recheck();
        }

        private static void WatchMatch()
        {
            bool m = CampaignMatch;
            if (m == _lastMatch) return;
            _lastMatch = m;
            if (m) _gateDropped.Clear();
            string own = CoopNet.IsHost ? _hostCampaign : _clientCampaign;
            Log($"campaign gate {(m ? "OPEN" : "CLOSED")} (ours {CShort(own)}, teammate {CShort(_remoteCampaign)}) - {(m ? "live sync resumed" : "doll/world/journal/key sync paused")}");
            SceneSync.Recheck();
        }

        /// <summary>A gated packet arrived while the campaigns differ: dropped (logged once per type per closed gate).</summary>
        public static void NoteGateDrop(string type)
        {
            if (_gateDropped.Add(type)) Log($"dropping {type} packets: teammate is in another campaign's world (ours {CShort(CoopNet.IsHost ? _hostCampaign : _clientCampaign)}, theirs {CShort(_remoteCampaign)})");
        }

        /// <summary>MainMenu.OnNewGame prefix: the host starts a New Campaign - a fresh id, and the old world's mirror state goes.</summary>
        internal static void OnNewGame()
        {
            try { if (CoopNet.IsRunning) LootZoneSync.OnNewCampaign(); }
            catch (Exception e) { Warn("loot zone campaign reset threw: " + e.Message); }
            if (CoopNet.IsRunning) DropSync.OnNewCampaign();
            if (Disabled || !CoopNet.IsRunning || !CoopNet.IsHost || !RedirectActive) return;
            DeleteCoopFog();
            UI.LobbyMenu.SaveNewGameChoice();
            SaveSystem.totalPlayTimeSeconds = 0f;   // the game goes on counting from the campaign played before
            _hostCampaign = Guid.NewGuid().ToString("N");
            ForgetMirror(); _hLate = false;
            _hWorldId = Guid.NewGuid().ToString("N");
            ChangeLog.Clear(); VisualHistory.Clear();
            Log($"new campaign {CShort(_hostCampaign)} ({_hostCampaign}): old mirror state dropped, the next save carries the id");
            SendCampaign();
            WatchMatch();
            if (CoopNet.HasPeer && _remoteCampaign != "*") HostBeginNewGame();   // "*": the teammate runs without save sync and would never answer
        }

        /// <summary>New Campaign: the old map fog goes. The game deletes it in the real save folder, not in ours.</summary>
        private static void DeleteCoopFog()
        {
            try
            {
                string rd = RedirectDir;
                if (string.IsNullOrEmpty(rd) || !IsUnderCoopRoot(rd) || !Directory.Exists(rd)) return;
                foreach (string f in Directory.GetFiles(rd, "FOW*")) File.Delete(f);
            }
            catch (Exception e) { Warn("deleting the old map fog threw: " + e.Message); }
        }

        // ================= host: blob mirroring =================
        private static byte[] _hostBlob; private static string _hostHash, _hostScene; private static float _hostBlobAt;
        private static string _lastSentHash;
        private static string _hWorldId;   // random per world load: a client's live bag only counts in the same one
        private static bool _mirrorPending; private static float _mirrorSince;
        private static DateTime _mirrorSinceUtc;
        /// <summary>UTC time the latest SaveGame call started (SaveDetours): a file older than this is not that save's output.</summary>
        internal static DateTime LastSaveStartUtc = DateTime.MinValue;
        private static int _xferId;

        /// <summary>The mirrored save is no longer the world we will play.</summary>
        private static void ForgetMirror()
        {
            _hostBlob = null; _hostHash = null; _hostScene = null; _lastSentHash = null; _packed = null; _packedHash = null; _mirrorPending = false;
        }

        /// <summary>Host: a SaveGame just ran (detour) - mirror the finished file once the game is done writing.</summary>
        public static void HostOnSaveGame(bool isTrigger)
        {
            if (Disabled || !CoopNet.IsHost) return;
            string index = ReadSaveIndex();
            if (index != null && index == _indexBefore)
            {   // e.g. a trigger save in cassette mode: an earlier save may still wait for its own stamp
                Log($"host SaveGame(trigger={isTrigger}) wrote nothing");
                _lastSaveAt = _savedBefore;   // else the replay log loses what happened since the last written save
                return;
            }
            _mirrorPending = true; _mirrorSince = Now; _mirrorSinceUtc = LastSaveStartUtc;
            _tapesAtSave = -1;
            try { if (!KeyItemSync.IsDisabled && Player.instance != null) _tapesAtSave = Player.instance.cassetteCount; } catch { }
            _zonesAtSave = null;
            try { _zonesAtSave = LootZoneSync.KeysForSave(); }
            catch (Exception e) { Warn("capture loot zones threw: " + e.Message); }
            Log($"host SaveGame(trigger={isTrigger}) -> will mirror the file once written");
        }

        // Every save that is really written moves nextSlotIndex on.
        private static string _indexBefore;
        private static string ReadSaveIndex()
        {
            try { string p = SaveSystem.saveIndexPath; return File.Exists(p) ? File.ReadAllText(p) : null; }
            catch { return null; }
        }

        private static int _tapesAtSave = -1;
        private static List<string> _zonesAtSave;
        private static readonly System.Text.RegularExpressions.Regex TapeKeyRx =
            new System.Text.RegularExpressions.Regex("\"ibmpCassetteCount\"\\s*:\\s*-?\\d+");

        private static readonly System.Text.RegularExpressions.Regex CampaignKeyRx =
            new System.Text.RegularExpressions.Regex("\"ibmpCampaign\"\\s*:\\s*\"[0-9A-Za-z]*\"");

        // Consume quoted strings whole and balance any nested arrays.
        private static readonly System.Text.RegularExpressions.Regex LootZonesKeyRx =
            new System.Text.RegularExpressions.Regex(
                @"(?<!\\)""ibmpLootZones""\s*:\s*\[(?>(?:""(?:\\.|[^""\\])*""|[^\[\]""]+|(?<nested>\[)|(?<-nested>\]))*)(?(nested)(?!))\]");

        /// <summary>Stamp co-op keys into the save text, keeping the game's formatting.</summary>
        private static byte[] StampSave(byte[] data, int n, string campaign, List<string> zones)
        {
            try
            {
                string text = System.Text.Encoding.UTF8.GetString(data);
                string add = "";
                if (n >= 0)
                {
                    string key = "\"ibmpCassetteCount\": " + n;
                    if (TapeKeyRx.IsMatch(text)) text = TapeKeyRx.Replace(text, key, 1);
                    else add += "\n    " + key + ",";
                }
                if (!string.IsNullOrEmpty(campaign))
                {
                    string key = "\"ibmpCampaign\": \"" + campaign + "\"";
                    if (CampaignKeyRx.IsMatch(text)) text = CampaignKeyRx.Replace(text, key, 1);
                    else add += "\n    " + key + ",";
                }
                if (zones != null)
                {
                    string key = "\"ibmpLootZones\": " + System.Text.Json.JsonSerializer.Serialize(zones);
                    if (LootZonesKeyRx.IsMatch(text)) text = LootZonesKeyRx.Replace(text, key.Replace("$", "$$"), 1);
                    else add += "\n    " + key + ",";
                }
                if (add.Length > 0)
                {
                    int i = text.IndexOf('{');
                    if (i < 0) { Warn("stamp save: no '{' in the save"); return null; }
                    text = text.Insert(i + 1, add);
                }
                return new System.Text.UTF8Encoding(false).GetBytes(text);
            }
            catch (Exception e) { Warn("stamp save threw: " + e.Message); return null; }
        }

        private static List<string> ReadLootZones(byte[] data)
        {
            try
            {
                if (JsonNode.Parse(data)?["ibmpLootZones"] is not JsonArray zones) return null;
                var keys = new List<string>();
                foreach (var zone in zones)
                {
                    if (zone is JsonValue value && value.TryGetValue<string>(out string key))
                    {
                        keys.Add(key);
                        if (keys.Count == 1024) break;
                    }
                }
                return keys;
            }
            catch (Exception e) { Warn("read loot zones threw: " + e.Message); return null; }
        }

        private static int ReadTapes(byte[] data)
        {
            try
            {
                int v = JsonNode.Parse(data)?["ibmpCassetteCount"]?.GetValue<int>() ?? -1;
                return v < 0 ? -1 : Math.Min(v, 99);
            }
            catch { return -1; }
        }

        private static byte[] ReadLatestSave(out string path)
        {
            path = null;
            try
            {
                path = SaveSystem.GetLatestValidSavePath();
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                return File.ReadAllBytes(path);
            }
            catch (Exception e) { Warn("read latest save threw: " + e.Message); return null; }
        }

        private static string Sha(byte[] d) => Convert.ToHexString(SHA256.HashData(d)).ToLowerInvariant();

        private static string SceneOf(byte[] data)
        {
            try { return JsonNode.Parse(data)?["sceneName"]?.GetValue<string>(); } catch { return null; }
        }

        // A client in a catch-up round (or one still loading after the host stopped waiting) loads the OLDER blob,
        // so the log is trimmed only after its replay went out.
        private static float _trimAt = -1f;

        private static void TrimLog()
        {
            if (_trimAt < 0f) return;
            ChangeLog.TrimBefore(_trimAt);
            _trimAt = -1f;
        }

        private static bool SetHostBlob(byte[] data, string src)
        {
            if (src == "load") { ChangeLog.Clear(); VisualHistory.Clear(); _trimAt = -1f; }   // host loaded a save: the world was reset
            else if (src == "autosave")
            {
                _trimAt = LastSaveAt;   // changes before that SaveGame are in the blob
                if (!_hLate && !(_hActive && (_hCatchUp || _hNewGame) && !_hClientReady)) TrimLog();
            }
            string h = Sha(data);
            if (h == _hostHash) return false;
            _hostBlob = data; _hostHash = h; _hostScene = SceneOf(data); _hostBlobAt = Now;
            Log($"host save ({src}): {data.Length} B sha={h.Substring(0, 12)} scene='{_hostScene}'");
            return true;
        }

        private static void SendBlobIfNeeded(bool force = false)
        {
            if (_hostBlob == null || !CoopNet.HasPeer) return;
            if (!force && _lastSentHash == _hostHash) return;
            _lastSentHash = _hostHash;
            int id = ++_xferId;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (_packedHash != _hostHash) { _packed = Pack(_hostBlob); _packedHash = _hostHash; }
            int total = _packed.Length;
            int chunks = (total + ChunkSize - 1) / ChunkSize;
            var w = new NetDataWriter();
            w.Put((byte)PacketType.SaveBlobBegin); w.Put(id); w.Put(total); w.Put(_hostHash); w.Put(_hostScene ?? ""); w.Put(_hostBlob.Length);
            CoopNet.SendReliable(w);
            for (int i = 0; i < chunks; i++)
            {
                int off = i * ChunkSize, len = Math.Min(ChunkSize, total - off);
                var c = new NetDataWriter();
                c.Put((byte)PacketType.SaveBlobChunk); c.Put(id); c.Put(i); var slice = new byte[len]; Buffer.BlockCopy(_packed, off, slice, 0, len); c.PutBytesWithLength(slice);
                CoopNet.SendReliable(c);
            }
            Log($"sent save blob #{id}: {_hostBlob.Length} B packed to {total} B in {chunks} chunk(s), {sw.ElapsedMilliseconds} ms, sha={_hostHash.Substring(0, 12)}");
        }

        // A late save is several MB of JSON, and Steam sends about 250 KB/s: unpacked it held up every other reliable message for up to 20 s.
        private static byte[] _packed; private static string _packedHash;

        private static byte[] Pack(byte[] data)
        {
            using var ms = new MemoryStream();
            using (var z = new DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal)) z.Write(data, 0, data.Length);
            return ms.ToArray();
        }

        /// <summary>Exactly <paramref name="size"/> bytes, null when the data is damaged or shorter.</summary>
        private static byte[] Unpack(byte[] packed, int size)
        {
            try
            {
                var data = new byte[size];
                using var z = new DeflateStream(new MemoryStream(packed), CompressionMode.Decompress);
                for (int got = 0, n; got < size; got += n)
                    if ((n = z.Read(data, got, size - got)) <= 0) return null;
                return data;
            }
            catch (Exception e) { Warn("unpack save threw: " + e.Message); return null; }
        }

        // ================= host: coordinated load rounds =================
        private static int _hId, _hReloadId;
        private static bool _hActive, _hLocalLoading, _hAwaitScene, _hHostReady, _hClientReady, _hExpectClient;
        private static float _hSince, _hSceneAt;
        private static bool _hCatchUp;   // the open round is a catch-up (rejoin): replay the change log after LoadReady
        private static bool _hLate;      // released on timeout while the client was still loading: its LoadReady is still due
        private static string _hRoundScene;   // the level the host stood in (catch-up) or loaded (reload) for this round; null once it loaded another
        private static bool _hNewGame;   // the open round is a New Campaign: nobody loads a save
        private static bool _joinPending, _joinSavedOnce; private static float _joinSince, _pulledAt = -999f;

        /// <summary>MainMenu.OnContinue detour. Returns false to swallow the call (client in co-op).</summary>
        public static bool OnContinueIntercept()
        {
            if (Disabled || !CoopNet.IsRunning) return true;

            if (CoopNet.IsClient)
            {
                if (!_handshaken || !CoopNet.HasPeer)
                {
                    // Configured as a client but the handshake isn't done yet (e.g. autoload fires before the
                    // connection): a vanilla load would read - and under Iron Man DELETE - the player's REAL slot.
                    // Hold the Continue for a while; Tick() turns it into a LoadRequest once linked.
                    if (CoopNet.RemoteKey == null) return true;
                    if (!_deferred) { _deferred = true; _deferAt = Now; Log("client OnContinue before the host link is up - deferring (max 20 s)"); }
                    return false;
                }
                bool gameplay = InGameplay();
                byte reason = (byte)(gameplay ? 1 : 0);
                _swallowed = true; _swallowAt = Now;
                Log($"client OnContinue swallowed -> LoadRequest(reason={reason}: {(gameplay ? "reload" : "catch-up")})");
                CoopMessages.Push("Waiting for the host to load...");
                SendLoadRequest(reason);
                return false;
            }

            if (CoopNet.IsHost) HostBeginLoad();
            return true;
        }

        private static void HostBeginLoad()
        {
            var data = ReadLatestSave(out string path);
            if (data == null) { Log("host OnContinue: no valid save file - plain load, nothing to sync"); return; }
            _hWorldId = Guid.NewGuid().ToString("N");
            data = StampPendingSave() ?? data;
            SetHostBlob(data, "load");
            LootZoneSync.StageFromSave(ReadLootZones(data));
            DropSync.StageReset();
            if (RedirectActive) KeyItemSync.SetPendingTapes(ReadTapes(data));
            _hostCampaign = ReadCampaign(data);
            Log($"host loads campaign {CShort(_hostCampaign)} from '{Path.GetFileName(path)}'");
            SendCampaign();
            WatchMatch();
            bool peer = CoopNet.HasPeer;
            _hId++; _hSince = Now; _hActive = true; _hLocalLoading = true; _hAwaitScene = true; _hSceneAt = 0f; _hCatchUp = false; _hNewGame = false;
            _hReloadId = _hId;
            _hLate = false; _hRoundScene = _hostScene;
            _hHostReady = false; _hExpectClient = peer; _hClientReady = !peer;
            if (peer) _pulledAt = Now;
            CutsceneSync.OnLoadStarted();
            BeginLocalLoading();
            try { KeyItemSync.OnLoadStarted(catchUp: false); } catch (Exception e) { Warn("keypool load start threw: " + e.Message); }
            Log($"host LoadBegin #{_hId}: '{_hostScene}' sha={_hostHash.Substring(0, 12)} file='{Path.GetFileName(path)}' peer={peer}");
            if (peer)
            {
                SendBlobIfNeeded();   // reliable + ordered: arrives before LoadBegin
                SendLoadBegin(_hId, _hostHash, _hostScene ?? "", false);
            }
            _frozen = true;
        }

        /// <summary>New Campaign with a teammate: a load round without a save. Both machines run the game's New Game now, so the level is
        /// fresh on both, as after a level change, and the round holds both until the slower one is there.</summary>
        private static void HostBeginNewGame()
        {
            var menu = MainMenu.instance;
            if (menu == null) return;
            string scene = menu.isStartFromCH1 ? "Dormitory" : menu.isPlaytestCity ? "Prasnova" : "Tutorial";   // as OnNewGame picks it
            _hId++; _hSince = Now; _hActive = true; _hLocalLoading = true; _hAwaitScene = true; _hSceneAt = 0f; _hCatchUp = false; _hNewGame = true;
            _hReloadId = _hId;
            _hLate = false; _hRoundScene = scene;
            _hHostReady = false; _hExpectClient = true; _hClientReady = false;
            _joinPending = false; _pulledAt = Now;
            CutsceneSync.OnLoadStarted();
            BeginLocalLoading();
            try { KeyItemSync.OnLoadStarted(catchUp: false); } catch (Exception e) { Warn("keypool load start threw: " + e.Message); }
            Log($"host LoadBegin #{_hId}: new campaign {CShort(_hostCampaign)} in '{scene}'");
            SendLoadBegin(_hId, "", scene, false, _hostCampaign);
            _frozen = true;
        }

        private static void HostStartCatchUp()
        {
            if (_hostBlob == null) return;
            TrimLog();
            _pulledAt = Now;
            _hWorldId ??= Guid.NewGuid().ToString("N");
            _hId++; _hSince = Now; _hActive = true; _hLocalLoading = false; _hAwaitScene = false; _hCatchUp = true; _hNewGame = false;
            UnlockSync.OnLoadStarted(reloadsWorld: false);
            _hHostReady = true; _hExpectClient = true; _hClientReady = false;
            _hLate = false; _hRoundScene = SceneSync.LocalScene;
            SendBlobIfNeeded(force: true);
            SendLoadBegin(_hId, _hostHash, _hostScene ?? "", true);
            Log($"host LoadBegin #{_hId} (catch-up, host stays in '{SceneSync.LocalScene}'): client pulled to '{_hostScene}' sha={_hostHash.Substring(0, 12)}");
        }

        /// <summary>Host: a client connected and handshook - push our save and pull it into our world.</summary>
        public static void HostOnPeerJoined()
        {
            if (Disabled || !CoopNet.IsHost) return;
            _remoteCampaign = null;   // the client sends its id right after its Ack
            _lastSentHash = null;     // a restarted game has none of the saves we sent before
            _joinPending = true; _joinSince = Now; _joinSavedOnce = false; _hLate = false;
            Log("client joined - will push the host save once the host is in a game");
        }

        private static void JoinTick()
        {
            if (!CoopNet.HasPeer) return;
            if (_hActive || _localLoading) return;
            if (SceneSync.LoadingLocally) return;   // LocalScene is still the level being left: the client would be sent there
            string ls = SceneSync.LocalScene;
            if (string.IsNullOrEmpty(ls)) { if (Now - _joinSince > 90f) _joinPending = false; return; }
            if (ls == "MainMenu")
            {
                Log("host is at the main menu - the client will be pulled in when the host loads a game");
                _joinPending = false; return;
            }
            if (Player.instance == null) return;
            if (_mirrorPending) return;
            if ((_hostBlob == null || _hostScene != ls) && !_joinSavedOnce)
            {
                if (!WorldUp(_sceneInitAt)) return;   // the game restores the newest save 0.5 s after the scene: one made before that is loaded over the half-built level
                _joinSavedOnce = true;
                Log($"host world is '{ls}' but last save is '{_hostScene}' - taking a fresh SaveGame(false) first");
                if (SaveDetours.CallSaveGame(false)) return;
            }
            if (_hostBlob == null) { Log("no host save available - client keeps its own world"); _joinPending = false; return; }
            if (_hostScene != ls) Warn($"scene mismatch (host '{ls}', save '{_hostScene}') - pushing the save anyway");
            _joinPending = false; _joinSavedOnce = false;
            HostStartCatchUp();
        }

        public static void OnLoadRequest(byte reason)
        {
            if (Disabled || !CoopNet.IsHost) return;
            Log($"LoadRequest from client (reason={reason})");
            if (reason == 0)
            {
                if (Now - _pulledAt < 10f) { Log("catch-up request ignored: client was just pulled in"); return; }
                _joinPending = true; _joinSince = Now; _joinSavedOnce = false; return;   // JoinTick waits out any open round
            }
            if (_hActive || _localLoading) { SendLoadDeny("host is busy loading"); return; }
            var data = ReadLatestSave(out _);
            if (data == null) { SendLoadDeny("host has no save file to load"); return; }
            Log("honouring client reload request: host OnContinue");
            SaveDetours.CallOnContinue(true, viaDetour: true);   // -> HostBeginLoad -> LoadBegin
        }

        public static void OnLoadReady(int id, int peerId)
        {
            if (Disabled || !CoopNet.IsHost) return;
            if (!_hActive && id == _hId && _hLate) { OnLateReady(id, peerId); return; }
            if (!_hActive || id != _hId) { Log($"stale LoadReady #{id} ignored (round #{_hId} active={_hActive})"); return; }
            _hClientReady = true;
            Log($"LoadReady #{id} from client");
            if (_hCatchUp) KeyItemSync.OnPeerRestored(peerId);
            if (_hCatchUp) SendWorldTo(peerId);
            TrimLog();
            HostTryRelease();
        }

        /// <summary>What changed in the host's world since the save the client loaded.</summary>
        private static void SendWorldTo(int peerId)
        {
            LootZoneSync.SendAll(peerId);
            DropSync.SendAll(peerId);
            ChangeLog.SendReplay(peerId);
            VisualHistory.SendReplay(peerId);
            DebrisSnapshot.Send(peerId);
        }

        /// <summary>The client finished a load the host had stopped waiting for.</summary>
        private static void OnLateReady(int id, int peerId)
        {
            _hLate = false;
            bool inGame = InGameplay();
            if (SceneSync.LoadingLocally || (inGame && SceneSync.LocalScene != _hRoundScene))
            {
                Log($"late LoadReady #{id}: the host changed level meanwhile (now '{SceneSync.LocalScene}') - pulling the client in again");
                _joinPending = true; _joinSince = Now; _joinSavedOnce = false;
                return;
            }
            if (inGame)
            {   // a late reload round too: the log was cleared at the host's load, so it holds what the client missed
                if (_hCatchUp) KeyItemSync.OnPeerRestored(peerId);
                SendWorldTo(peerId);
            }
            TrimLog();
            SendLoadRelease(id);
            ElevatorSync.OnLoadReleased();
            WorldSync.ForgetSent(); SceneSync.Recheck();
            Log($"late LoadReady #{id} from client: {(inGame ? "sent what it missed and released it" : "released it, the host is not in a game")}");
        }

        private static void HostTryRelease()
        {
            if (_hActive && _hHostReady && (_hClientReady || !_hExpectClient)) HostRelease(null);
        }

        private static void HostRelease(string timeoutReason)
        {
            if (!_hActive) return;
            bool late = timeoutReason != null && _hExpectClient && !_hClientReady && CoopNet.HasPeer;
            if (!late) TrimLog();
            if (timeoutReason != null) Warn($"round #{_hId} released on {timeoutReason} (hostReady={_hHostReady} clientReady={_hClientReady})");
            _hActive = false;
            _hLate = late;
            if (CoopNet.HasPeer) SendLoadRelease(_hId);
            Log($"LoadRelease #{_hId} sent");
            ElevatorSync.OnLoadReleased();
            if (_hLocalLoading) { _hLocalLoading = false; EndLoading("release"); }
            else { WorldSync.ForgetSent(); SceneSync.Recheck(); }   // catch-up: the host reloaded nothing, so no grace window (it would drop the host's own changes)
        }

        // ================= client: receive blob =================
        private class Rx { public int Id, Total, Got, Size; public string Hash, Scene; public byte[] Buf; public HashSet<int> Seen = new HashSet<int>(); }
        private static Rx _rx;
        private static readonly Dictionary<string, byte[]> _blobs = new Dictionary<string, byte[]>();
        private static readonly List<string> _blobOrder = new List<string>();
        private static string _clientHash; private static int _clientBlobLen; private static float _clientBlobAt;

        public static void OnBlobBegin(int id, int total, string hash, string scene, int size)
        {
            if (Disabled) return;
            _rx = new Rx { Id = id, Total = total, Hash = hash, Scene = scene, Size = size, Buf = new byte[total] };
            Log($"receiving save blob #{id}: {total} B ({size} B unpacked) sha={hash.Substring(0, Math.Min(12, hash.Length))} scene='{scene}'");
        }

        public static void OnBlobChunk(int id, int index, byte[] data)
        {
            if (Disabled || _rx == null || _rx.Id != id) return;
            int off = index * ChunkSize;
            if (off < 0 || off + data.Length > _rx.Total || !_rx.Seen.Add(index)) return;
            Buffer.BlockCopy(data, 0, _rx.Buf, off, data.Length);
            _rx.Got += data.Length;
            if (_rx.Got < _rx.Total) return;

            var rx = _rx; _rx = null;
            rx.Buf = Unpack(rx.Buf, rx.Size);
            if (rx.Buf == null) { Warn($"blob #{rx.Id} could not be unpacked - discarded"); return; }
            string h = Sha(rx.Buf);
            if (h != rx.Hash) { Warn($"blob #{rx.Id} hash MISMATCH (got {h.Substring(0, 12)}, want {rx.Hash.Substring(0, 12)}) - discarded"); return; }
            _blobs[h] = rx.Buf; _blobOrder.Remove(h); _blobOrder.Add(h);
            string bc = ReadCampaign(rx.Buf); _blobCamp[h] = bc;
            // A stalled client gets several host saves at once: keep those of the running and the waiting round.
            var old = _blobOrder.Where(b => !(_cStage != CStage.Idle && b == _cHash) && b != _cNext?.Hash).ToList();
            for (int i = 0; i < old.Count - 3; i++) { _blobs.Remove(old[i]); _blobCamp.Remove(old[i]); _blobOrder.Remove(old[i]); }
            _clientHash = h; _clientBlobLen = rx.Size; _clientBlobAt = Now;
            Log($"blob #{rx.Id} complete + sha256 verified ({rx.Size} B, scene '{rx.Scene}')");
            try
            {
                if (RedirectActive) { Directory.CreateDirectory(RedirectDir); File.WriteAllBytes(Path.Combine(RedirectDir, "host.json"), rx.Buf); }
            }
            catch (Exception e) { Warn("could not keep host.json copy: " + e.Message); }
            // Every host save gets an own-player profile captured NOW, keyed by the blob's sha: a later reload of
            // this save restores the client to where it was when the host saved (not where it is at reload time).
            // Only when the world we stand in is that save's campaign: otherwise the state we would capture is another campaign's.
            if (!HasProfile(h))
            {
                _capWantSha = h; _capWantSince = Now; _capRetryAt = 0f;
                if (!CaptureCampaignOk(h)) Log($"blob {Short(h)} is campaign {CShort(bc)} but we stand in {CShort(_clientCampaign)}: no profile capture until we are in it");
            }
        }

        /// <summary>The state captured now would belong to host save <paramref name="sha"/>'s campaign (we stand in it).</summary>
        private static bool CaptureCampaignOk(string sha) =>
            _clientCampaign != null && sha != null && _blobCamp.TryGetValue(sha, out var c) && c == _clientCampaign;

        // ================= client: coordinated load =================
        private enum CStage { Idle, Capture, WaitBlob, WaitScene, WaitRelease }
        private static CStage _cStage;
        private static int _cId, _cOldId; private static string _cHash, _cScene; private static float _cBlobSince, _cSceneAt;
        private static float _cWaited;   // time of this stage that really ticked
        private static bool _cLate;      // the host stopped waiting for this round
        private static (int Id, string Hash, string Scene, bool CatchUp, string World, string NewCampaign, bool Late)? _cNext;   // arrived during a scene load
        private static string _cWorld; private static bool _cCatchUp;   // the host's world id / kind of this round
        private static string _cNewCampaign;   // this round starts that campaign with the game's New Game; null = it loads a save
        private static bool _cCapStarted, _cAwaitScene; private static float _cCapWaitSince;
        private static bool _swallowed; private static float _swallowAt;
        private static bool _deferred; private static float _deferAt;

        /// <param name="newCampaign">Not empty: no save to load, start this campaign.</param>
        public static void OnLoadBegin(int id, string hash, string scene, bool catchUp, string world, string newCampaign)
        {
            if (Disabled || !CoopNet.IsClient) return;
            Log($"LoadBegin #{id}: scene='{scene}' sha={hash.Substring(0, Math.Min(12, hash.Length))} catchUp={catchUp}{(newCampaign.Length > 0 ? " new campaign " + CShort(newCampaign) : "")}");
            _swallowed = false;
            if (!_handshaken || !_redirectOk)
            {
                Warn("LoadBegin ignored: save redirect not verified (would touch the real slots)");
                SendLoadReady(id);
                return;
            }
            if (_cStage == CStage.WaitScene)
            {   // the running load must commit first: its scene would otherwise be taken for this round's
                _cNext = (id, hash, scene, catchUp, world, newCampaign, false);
                Log($"round #{id} waits until the scene load of #{_cId} is done");
                return;
            }
            _cNext = null; _cLate = false; _cWaited = 0f;
            LootZoneSync.DropStaged();
            DropSync.DropStaged();
            _cOldId = WorldRound;
            _cWorld = world; _cCatchUp = catchUp;
            _cNewCampaign = newCampaign.Length > 0 ? newCampaign : null;
            _cId = id; _cHash = _cNewCampaign == null ? hash : null; _cScene = scene; _cStage = CStage.Capture; _cCapStarted = false;
            _cAwaitScene = false; _cSceneAt = 0f; _cCapWaitSince = 0f; _cContinued = false;
            _cCampaign = _cNewCampaign ?? (_blobCamp.TryGetValue(hash, out var lc) ? lc : null);
            Log($"round #{id}: campaign {CShort(_cCampaign)}, we stand in {CShort(_clientCampaign)}");
            CutsceneSync.OnLoadStarted();
            ChangeLog.DropPendingReplay();
            BeginLocalLoading();
            try { KeyItemSync.OnLoadStarted(catchUp); } catch (Exception e) { Warn("keypool load start threw: " + e.Message); }
        }

        /// <summary>Start the round that arrived while the last scene load was still running.</summary>
        private static void StartNextLoad()
        {
            if (_cNext is not { } next) return;
            _cNext = null;
            _cStage = CStage.WaitRelease;   // that load is over: do not hold this one back again
            OnLoadBegin(next.Id, next.Hash, next.Scene, next.CatchUp, next.World, next.NewCampaign);
            if (_cId != next.Id) { _cStage = CStage.Idle; EndLoading("next round not started"); return; }
            _cLate = next.Late;
        }

        public static void OnLoadRelease(int id)
        {
            if (Disabled || !CoopNet.IsClient) return;
            if (_cNext is { } next && next.Id == id)
            {
                next.Late = true; _cNext = next;
                Log($"LoadRelease #{id}: the host stopped waiting for the round we have not started yet");
                return;
            }
            if (id != _cId || _cStage == CStage.Idle) { Log($"LoadRelease #{id} (no matching local round) ignored"); return; }
            if (_cStage != CStage.WaitRelease)
            {
                _cLate = true;
                Log($"LoadRelease #{id}: the host stopped waiting (we are still in {_cStage}) - finishing our load");
                return;
            }
            Log($"LoadRelease #{id} - unfreezing");
            ElevatorSync.OnLoadReleased();
            _cStage = CStage.Idle;
            EndLoading("release");
        }

        public static void OnLoadDeny(string why)
        {
            if (Disabled || !CoopNet.IsClient) return;
            Warn("host denied the load request: " + why);
            CoopMessages.Push("Host: " + why);
            _swallowed = false;   // no vanilla fallback: a local Continue could touch the player's real slots
        }

        public static void RequestReload()
        {
            if (Disabled || !CoopNet.IsClient || !_handshaken) return;
            _swallowed = true; _swallowAt = Now;
            Log("client asked the host to reload (debug menu)");
            SendLoadRequest(1);
        }

        private static void ClientTick()
        {
            if (_deferred)
            {
                if (_handshaken && CoopNet.HasPeer)
                {
                    _deferred = false; _swallowed = true; _swallowAt = Now;
                    Log("deferred client OnContinue -> LoadRequest(catch-up)");
                    SendLoadRequest((byte)(InGameplay() ? 1 : 0));
                }
                else if (Now - _deferAt > 20f)
                {
                    _deferred = false;
                    Warn("host link never came up - running the deferred vanilla Continue");
                    SaveDetours.CallOnContinue(true, viaDetour: false);
                }
            }
            if (_capStage != 0) TickCapture();
            if (_capAt > 0f && Now >= _capAt && !_localLoading)
            {   // initial profile ONLY when none exists for the campaign we stand in (normal path: one capture per host save)
                _capAt = 0f;
                if (_clientCampaign != null && !HasCampaignProfile(_clientCampaign) && CanCapture()) BeginCapture("post-load", _cHash ?? "initial");
            }
            if (_capWantSha != null && _capStage == 0 && !_localLoading && Now >= _capRetryAt)
            {
                if (HasProfile(_capWantSha)) _capWantSha = null;
                else if (Now - _capWantSince > 90f) { Warn($"profile for host save {Short(_capWantSha)} could not be captured (90 s) - giving up"); _capWantSha = null; }
                else if (CanCapture() && CaptureCampaignOk(_capWantSha)) BeginCapture("blob", _capWantSha);
                else _capRetryAt = Now + 1f;
            }

            if (_swallowed && Now - _swallowAt > 20f)
            {
                _swallowed = false; Warn("no answer from the host to our load request (20 s)");
            }
            if (_cStage == CStage.Idle) return;
            _cWaited += Mathf.Min(Time.unscaledDeltaTime, 1f);   // a stalled main thread does not use up the limit
            if (_cWaited > (_cStage == CStage.WaitScene ? SceneTimeout : _cNewCampaign != null ? NewGameTimeout : LoadTimeout)) { Warn("client load timed out"); ClientAbort("timeout", true); return; }

            switch (_cStage)
            {
                case CStage.Capture:
                    // Profile tied to THIS host save. Never re-capture "now" when an earlier one exists: the client
                    // has walked/cutscened since the host saved, and that spot is NOT what the save restores.
                    if (_capStage != 0) return;                       // a blob-time capture is in flight: let it finish
                    if (_cNewCampaign != null) { ClientStartNewGame(); break; }
                    if (_cCampaign == null && _blobCamp.TryGetValue(_cHash, out var cc)) _cCampaign = cc;
                    if (HasProfile(_cHash)) { _cStage = CStage.WaitBlob; _cBlobSince = Now; break; }
                    if (_capWantSha == _cHash && _blobs.ContainsKey(_cHash) && CaptureCampaignOk(_cHash))
                    {   // the blob arrived with this LoadBegin and its capture hasn't run yet: do it now (nothing older exists)
                        if (_cCapWaitSince == 0f) _cCapWaitSince = Now;
                        if (CanCapture()) { BeginCapture("blob", _cHash); return; }
                        if (Now - _cCapWaitSince < 6f) return;
                    }
                    if (HasCampaignProfile(_cCampaign)) { _cStage = CStage.WaitBlob; _cBlobSince = Now; break; }   // most recent profile of this campaign
                    if (!_cCapStarted)
                    {
                        _cCapStarted = true;
                        if (CanCapture() && CaptureCampaignOk(_cHash)) { BeginCapture("load-last-resort", _cHash); return; }
                        Log($"no own-player profile for campaign {CShort(_cCampaign)} and it is not capturable (we stand in {CShort(_clientCampaign)}) - the host's player state is used");
                    }
                    _cStage = CStage.WaitBlob; _cBlobSince = Now;
                    break;
                case CStage.WaitBlob:
                {
                    if (_blobs.TryGetValue(_cHash, out var data))
                    {
                        bool fail = DebugFailStage; DebugFailStage = false;
                        if (fail || !MergeAndStage(data, _cHash)) { ClientAbort("merge failed", true); return; }
                        _cStage = CStage.WaitScene; _cAwaitScene = true; _cSceneAt = 0f; _cWaited = 0f;
                        _frozen = true;
                        Log($"calling OnContinue(true) on the merged co-op save");
                        DifficultySync.EnsureFiles();
                        if (!SaveDetours.CallOnContinue(true, viaDetour: false)) ClientAbort("OnContinue failed", true);
                        else _cContinued = true;
                    }
                    else if (Now - _cBlobSince > BlobWaitSeconds)
                        ClientAbort($"host blob sha={_cHash.Substring(0, Math.Min(12, _cHash.Length))} never arrived", true);
                    break;
                }
                case CStage.WaitScene:
                    if (WorldUp(_cSceneAt))
                    {
                        _clientCampaign = _cCampaign;   // the world we now stand in
                        LiveBag.OnWorldCommitted(_cWorld);
                        Log($"scene '{SceneSync.LocalScene}' up - now in campaign {CShort(_clientCampaign)}");
                        SendCampaign();
                        WatchMatch();
                        if (_cNext != null) { StartNextLoad(); break; }
                        Log($"sending LoadReady #{_cId}");
                        SendLoadReady(_cId);
                        _cStage = CStage.WaitRelease; _cWaited = 0f;
                    }
                    break;
            }
        }

        /// <summary>The host started a New Campaign: the same start here. OnNewGame deletes the save staged for the old campaign.</summary>
        private static void ClientStartNewGame()
        {
            bool fail = DebugFailStage; DebugFailStage = false;
            var menu = MainMenu.instance;
            if (fail || menu == null) { ClientAbort("could not start the new campaign", true); return; }
            try
            {
                SwapCampaignFog(_cNewCampaign);
                DifficultySync.EnsureFiles();
                SaveSystem.totalPlayTimeSeconds = 0f;   // as OnNewGame does on the host
                menu.isStartFromCH1 = _cScene == "Dormitory";
                menu.isPlaytestCity = _cScene == "Prasnova";
                _cStage = CStage.WaitScene; _cAwaitScene = true; _cSceneAt = 0f; _cWaited = 0f;
                _frozen = true; _cContinued = true;
                Log($"starting campaign {CShort(_cNewCampaign)} in '{_cScene}'");
                menu.OnNewGame();
            }
            catch (Exception e) { Warn("New Game threw: " + e); ClientAbort("New Game failed", true); }
        }

        /// <summary>A load abandoned after OnContinue ran but before the scene was committed (WaitScene): the world may be
        /// half-loaded, so which campaign we are in is unknown until the next good load. Past that (WaitRelease) the committed identity stays.</summary>
        private static void ForgetWorldIfMidLoad(string why, bool notify = true)
        {
            if (!_cContinued || _cStage != CStage.WaitScene) return;
            _cContinued = false; _clientCampaign = null;
            LiveBag.OnWorldLost();
            Log($"{why} after OnContinue: campaign of our world unknown - no profile captures until the next good load");
            if (!notify) return;   // no peer to tell; the next Welcome sends it again
            SendCampaign();
            WatchMatch();
        }

        private static void ClientAbort(string why, bool sendReady)
        {
            Warn($"client load aborted: {why}");
            LootZoneSync.DropStaged();
            DropSync.DropStaged();
            bool sameWorld = !_cContinued;
            ForgetWorldIfMidLoad("abort");
            if (sendReady && !_cLate) SendLoadReady(_cId);   // a host that stopped waiting would take it for a finished load
            if (sameWorld) _cId = _cOldId;   // we never left the old world
            _cStage = CStage.Idle;
            EndLoading("abort");
            StartNextLoad();
        }

        /// <summary>Scene finished initialising (ModEntry.OnSceneWasInitialized): start the settle timer for an in-flight load.</summary>
        public static void OnSceneInitialized(string scene)
        {
            if (Disabled) return;
            _sceneUpAt = Time.time; _sceneInitAt = Now;
            // Level restores read the inventory from MainMenu.slotToLoad; -1 = the latest save (OnContinue(true) sets it
            // too). Left at 0 every level change would restore the stale slot 0.
            try { if (CoopNet.IsRunning && MainMenu.instance != null) MainMenu.instance.slotToLoad = -1; }
            catch (Exception e) { Warn("slotToLoad reset threw: " + e.Message); }
            if (CoopNet.IsClient && _cStage == CStage.WaitScene && _cAwaitScene && !(scene == "MainMenu" && _cScene != "MainMenu"))
            { _cSceneAt = Now; Log($"client scene init '{scene}' (settling {SettleSeconds}s)"); }
            if (CoopNet.IsHost && _hActive && _hLocalLoading && _hAwaitScene && !(scene == "MainMenu" && _hostScene != "MainMenu"))
            { _hSceneAt = Now; Log($"host scene init '{scene}' (settling {SettleSeconds}s)"); }
            else if (CoopNet.IsHost) _hRoundScene = null;   // a level change; also when the host is back in that level by the time a late client is done
        }

        // ================= level-exit save =================
        /// <summary>Time (realtimeSinceStartup) of the last SaveGame call, set by SaveDetours.SaveGameDetour.</summary>
        internal static float LastSaveAt
        {
            get => _lastSaveAt;
            set
            {
                _savedBefore = _lastSaveAt;
                _lastSaveAt = value;
                try { if (StampPendingSave() != null) _mirrorPending = true; }   // two saves at once: the earlier one gets its own stamp first, and is still mirrored if this one writes nothing
                catch (Exception e) { Warn("stamping the previous save threw: " + e.Message); }
                _indexBefore = CoopNet.IsHost ? ReadSaveIndex() : null;
                try { LootZoneSync.BeforeHostSave(); }
                catch (Exception e) { Warn("collecting loot zones before save threw: " + e.Message); }
                try { UnlockSync.FinishHidesBeforeHostSave(); }
                catch (Exception e) { Warn("finishing unlock hides before save threw: " + e.Message); }
                try { if (CoopNet.IsHost) PickupAbsorb.Clear(); }
                catch (Exception e) { Warn("finishing pickups before save threw: " + e.Message); }
                ChangeLog.CaptureSwitchesAtSave(value);
            }
        }
        private static float _lastSaveAt = -100f, _savedBefore = -100f;

        /// <summary>MainMenu.OnLoadLevel prefix (main thread): the local player is leaving for <paramref name="target"/>.
        /// Vanilla saves at the exit only on one peer (the other follows via SceneSync), so save here too, otherwise
        /// the next level restores a stale inventory. Skipped during coordinated loads, same-scene reloads, a dead or
        /// downed player, an unfinished save, and when vanilla just saved.</summary>
        public static void OnLevelExit(string target)
        {
            UnlockSync.OnLevelExit();
            try { LootZoneSync.OnLevelExit(); }
            catch (Exception e) { Warn("loot zone level exit threw: " + e.Message); }
            if (Disabled || !CoopNet.IsRunning || Loading) return;
            string from = SceneSync.LocalScene;
            if (string.IsNullOrEmpty(from) || from == "MainMenu" || string.IsNullOrEmpty(target) || target == "MainMenu" || from == target) return;
            try { KeyItemSync.OnLevelExit(); } catch (Exception e) { Warn("keypool level exit threw: " + e.Message); }
            var p = Player.instance;
            if (p == null || DownedState.IsDowned || p.health <= 0f || IsSaving()) return;
            if (Now - LastSaveAt < 3f) { Log($"level-exit save skipped ({from} -> {target}): saved {Now - LastSaveAt:0.0}s ago"); return; }
            Log($"level-exit save ({from} -> {target})");
            SaveDetours.CallSaveGame(false);
        }

        // ================= merge =================
        private static JsonObject _profile;
        private static string _profileScene; private static DateTime _profileAt;

        private static string ProfilePath => Path.Combine(RedirectDir, "player.json");

        private static void LoadProfileFromDisk()
        {
            try
            {
                if (File.Exists(ProfilePath))
                {
                    _profile = JsonNode.Parse(File.ReadAllText(ProfilePath))?.AsObject();
                    _profileScene = _profile?["_scene"]?.GetValue<string>();
                    Log($"loaded own-player profile for this host (scene '{_profileScene}', {_profile?.Count} keys)");
                }
                else Log("no own-player profile for this host yet");
            }
            catch (Exception e) { Warn("profile load failed: " + e.Message); _profile = null; }
        }

        private static JsonNode Clone(JsonNode n) => n == null ? null : JsonNode.Parse(n.ToJsonString());

        private static string Short(string h) => h == null ? "-" : h.Substring(0, Math.Min(12, h.Length));
        private static string ProfilesDir => Path.Combine(RedirectDir, "profiles");
        private static string ProfileFile(string sha) => Path.Combine(ProfilesDir, Short(sha) + ".json");
        private static bool HasProfile(string sha) { try { return sha != null && File.Exists(ProfileFile(sha)); } catch { return false; } }
        /// <summary>The campaign a stored profile was captured in ("" = legacy: no _campaign key).</summary>
        private static string ProfCampaign(JsonObject p) { try { return p?["_campaign"]?.GetValue<string>() ?? ""; } catch { return ""; } }

        private static readonly HashSet<string> _badProfiles = new HashSet<string>();
        /// <summary>Parse one profile file; an unreadable one is warned about once and skipped (null), never hiding the others.</summary>
        private static JsonObject TryReadProfile(string path)
        {
            try { return JsonNode.Parse(File.ReadAllText(path))?.AsObject(); }
            catch (Exception e)
            {
                if (_badProfiles.Add(path)) Warn($"unreadable profile {Path.GetFileName(path)} skipped: {e.Message}");
                return null;
            }
        }

        /// <summary>A stored profile (a profiles/ file or the legacy player.json) exists for <paramref name="campaign"/>.</summary>
        private static bool HasCampaignProfile(string campaign)
        {
            if (campaign == null) return false;
            try
            {
                if (_profile != null && ProfCampaign(_profile) == campaign) return true;
                if (!Directory.Exists(ProfilesDir)) return false;
                foreach (var f in Directory.GetFiles(ProfilesDir, "*.json"))
                {
                    var p = TryReadProfile(f);
                    if (p != null && ProfCampaign(p) == campaign) return true;
                }
            }
            catch (Exception e) { Warn("profile scan failed: " + e.Message); }
            return false;
        }

        /// <summary>The profile that belongs to host save <paramref name="sha"/> (same campaign only); else the most recent
        /// profile of the same campaign; else the legacy player.json if it is the same campaign; else none (a clean start
        /// on the host's fresh player state). Logs which was chosen and why.</summary>
        private static JsonObject ChooseProfile(string sha, string campaign, out string scene, out bool exact)
        {
            scene = null;
            exact = false;
            try
            {
                string f = null, how = null; JsonObject prof = null;
                if (HasProfile(sha))
                {
                    var own = TryReadProfile(ProfileFile(sha));
                    if (own == null) { }
                    else if (ProfCampaign(own) == campaign)
                    {
                        f = ProfileFile(sha); prof = own; how = "this save's own";
                        exact = !own.ContainsKey("_sha") || (own["_sha"] is JsonValue stamp
                            && stamp.TryGetValue<string>(out string capturedSha)
                            && string.Equals(capturedSha, sha, StringComparison.Ordinal));
                    }
                    else Log($"profile {Short(sha)} is campaign {CShort(ProfCampaign(own))}, the save is {CShort(campaign)} - not used");
                }
                if (f == null && Directory.Exists(ProfilesDir))
                {
                    DateTime best = DateTime.MinValue;
                    foreach (var c in Directory.GetFiles(ProfilesDir, "*.json"))
                    {
                        var t = File.GetLastWriteTimeUtc(c);
                        if (t <= best) continue;
                        var cand = TryReadProfile(c);
                        if (cand == null || ProfCampaign(cand) != campaign) continue;
                        best = t; f = c; prof = cand;
                    }
                    if (f != null) how = $"FALLBACK: most recent of campaign {CShort(campaign)}, none for this save";
                }
                if (f != null) Log($"profile used for host save {Short(sha)}: {Path.GetFileNameWithoutExtension(f)} ({how}, captured {prof?["_at"]})");
                else if (_profile != null && ProfCampaign(_profile) == campaign) { prof = _profile; Log($"profile used for host save {Short(sha)}: legacy player.json (campaign {CShort(campaign)}, no per-save profiles)"); }
                else Log($"profile used for host save {Short(sha)}: NONE - new/other campaign {CShort(campaign)}: no profile of it, starting clean on the host's player state");
                scene = prof?["_scene"]?.GetValue<string>();
                return prof;
            }
            catch (Exception e) { Warn("choose profile threw: " + e.Message); return null; }
        }

        private static bool MergeAndStage(byte[] hostBlob, string sha)
        {
            try
            {
                var host = JsonNode.Parse(hostBlob).AsObject();
                string hostScene = host["sceneName"]?.GetValue<string>();
                int applied = 0; bool ownPos = false;
                _cCampaign = ReadCampaign(hostBlob);
                var profile = ChooseProfile(sha, _cCampaign, out string profScene, out bool exactProfile);
                bool sharedUnlocks = !UnlockSync.IsDisabled;
                if (profile != null)
                {
                    ownPos = profScene != null && profScene == hostScene;
                    foreach (var kv in profile)
                    {
                        if (kv.Key.StartsWith("_") || !SaveKeys.IsPlayerKey(kv.Key)) continue;
                        if (SaveKeys.PositionKeys.Contains(kv.Key) && !ownPos) continue;
                        if (sharedUnlocks && (kv.Key == "playerAttachments" || kv.Key == "obtainedCureNames")) continue;
                        host[kv.Key] = Clone(kv.Value);
                        applied++;
                    }
                    // isInElevator travels with the position; an older profile without it must not inherit the host's flag
                    if (ownPos && !profile.ContainsKey("isInElevator")) host["isInElevator"] = false;
                }
                if (_cCatchUp && LiveBag.Active) ApplyLiveBag(host, sha, exactProfile ? profile : null);
                if (sharedUnlocks)
                {
                    if (exactProfile && profile != null && !profile.ContainsKey("_unlocks"))
                    {
                        MergeLegacyUnlocks(host, profile, "playerAttachments");
                        MergeLegacyUnlocks(host, profile, "obtainedCureNames");
                    }
                    if (host["playerActiveAttachments"] is JsonArray active)
                    {
                        var owned = UnlockNames(host["playerAttachments"] as JsonArray);
                        for (int i = active.Count - 1; i >= 0; i--)
                            if (!TryUnlockName(active[i], out string name) || !owned.Contains(name)) active.RemoveAt(i);
                    }
                }
                Log($"merge: host world '{hostScene}' + own profile ({(profile == null ? "none" : applied + " player keys")}), position from {(ownPos ? "client's own" : "host")}");
                byte[] merged = System.Text.Encoding.UTF8.GetBytes(host.ToJsonString());
                if (!WriteMergedSlot(merged)) return false;
                SwapCampaignFog(_cCampaign);   // only now: until the slot is written we may stay in the old world and save there
                LootZoneSync.StageFromSave(ReadLootZones(hostBlob));
                DropSync.StageReset();
                return true;
            }
            catch (Exception e) { Warn("merge threw: " + e); return false; }
        }

        /// <summary>Catch-up: the host's world has run on since its save, so the client's bag as it is now (or as it
        /// left) wins over the profile's. <paramref name="own"/> is this save's own profile, null if another was used.</summary>
        private static void ApplyLiveBag(JsonObject host, string sha, JsonObject own)
        {
            if (!LiveBag.TryGet(_cWorld, out var bag))
            {
                Log($"live bag not used: {(LiveBag.HasCopy ? "it is from another world of this host" : "no file")}");
                return;
            }
            foreach (var kv in bag) host[kv.Key] = Clone(kv.Value);
            Log($"live bag applied: {(bag["itemNames"] as JsonArray)?.Count} item(s){(LiveBag.Stripped ? ", keys left with the host" : "")}");
            // Captured while away: that file holds the wandering bag, which a later reload of this save must not bring back.
            if (own == null || !own.ContainsKey("_away")) return;
            try
            {
                foreach (var kv in bag) own[kv.Key] = Clone(kv.Value);
                own.Remove("_away");
                File.WriteAllText(ProfileFile(sha), own.ToJsonString());
                Log($"profile {Short(sha)} was captured while away: the live bag replaces its bag");
            }
            catch (Exception e) { Warn("updating the away profile threw: " + e.Message); }
        }

        private static bool TryUnlockName(JsonNode node, out string name)
        {
            name = null;
            return node is JsonValue value && value.TryGetValue(out name) && !string.IsNullOrEmpty(name);
        }

        private static HashSet<string> UnlockNames(JsonArray array)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (array != null)
                foreach (var node in array)
                    if (TryUnlockName(node, out string name)) names.Add(name);
            return names;
        }

        private static void MergeLegacyUnlocks(JsonObject host, JsonObject profile, string key)
        {
            if (profile[key] is not JsonArray own || own.Count == 0) return;
            var merged = host[key] as JsonArray ?? new JsonArray();
            var names = UnlockNames(merged);
            foreach (var node in own)
                if (TryUnlockName(node, out string name) && names.Add(name)) merged.Add(name);
            if (merged.Parent == null) host[key] = merged;
        }

        private static bool WriteMergedSlot(byte[] merged)
        {
            string dir = RedirectDir;
            Directory.CreateDirectory(dir);
            foreach (var f in Directory.GetFiles(dir, "savegame_*")) { try { File.Delete(f); } catch { } }
            string slot = Path.Combine(dir, "savegame_0.json");
            File.WriteAllBytes(slot + ".tmp", merged);
            File.Move(slot + ".tmp", slot, true);
            File.WriteAllText(Path.Combine(dir, "saveindex.json"), "{\"nextSlotIndex\":1}");
            string latest = null;
            try { latest = SaveSystem.GetLatestValidSavePath(); } catch { }
            bool ok = latest != null && Path.GetFullPath(latest).Equals(Path.GetFullPath(slot), StringComparison.OrdinalIgnoreCase);
            Log($"merged co-op save written: {merged.Length} B -> '{slot}'; game's latest save = '{latest}' ({(ok ? "match" : "MISMATCH")})");
            if (!ok) Warn("the game would not load our staged slot - aborting this load before OnContinue");
            return ok;
        }

        // ================= client: map fog per campaign =================
        // All campaigns of one host share the client's folder, and the fog files are named by scene only.
        private const int StashedFogs = 3;

        /// <summary>A campaign id as a folder name. It comes from the network.</summary>
        private static string FogName(string campaign)
        {
            var name = new string((campaign ?? "").Where(c => char.IsAscii(c) && char.IsLetterOrDigit(c)).Take(64).ToArray());
            return name.Length == 0 ? "legacy" : name;
        }

        private static void SwapCampaignFog(string campaign)
        {
            try
            {
                string dir = RedirectDir;
                if (string.IsNullOrEmpty(dir) || !IsUnderCoopRoot(dir)) return;
                string marker = Path.Combine(dir, "fogcampaign.txt");
                string next = FogName(campaign);
                string owner = File.Exists(marker) ? FogName(File.ReadAllText(marker).Trim())
                    : FogName(_clientCampaign ?? (_profile != null ? ProfCampaign(_profile) : campaign));
                if (owner != next)
                {
                    string stash = Path.Combine(dir, "fog");
                    string mine = Path.Combine(stash, owner);
                    string back = Path.Combine(stash, next);
                    int away = MoveFog(dir, mine);
                    int restored = MoveFog(back, dir);
                    if (away > 0) Directory.SetLastWriteTimeUtc(mine, DateTime.UtcNow);
                    if (Directory.Exists(back) && !Directory.EnumerateFileSystemEntries(back).Any()) Directory.Delete(back);
                    Log($"map fog: campaign {CShort(campaign)} - stashed {away} file(s), brought back {restored}");
                    PruneFog(stash, mine);
                }
                File.WriteAllText(marker, next);
            }
            catch (Exception e) { Warn("swapping the map fog threw: " + e.Message); }
        }

        private static int MoveFog(string from, string to)
        {
            if (!Directory.Exists(from)) return 0;
            int count = 0;
            foreach (string f in Directory.GetFiles(from, "FOW*"))
            {
                try
                {
                    Directory.CreateDirectory(to);
                    File.Move(f, Path.Combine(to, Path.GetFileName(f)), true);
                    count++;
                }
                catch (Exception e) { Warn($"moving map fog '{Path.GetFileName(f)}' threw: {e.Message}"); }
            }
            return count;
        }

        /// <summary>Keep the newest stashes; <paramref name="keep"/> (just stashed) is always one of them.</summary>
        private static void PruneFog(string stash, string keep)
        {
            if (!Directory.Exists(stash)) return;
            var old = Directory.GetDirectories(stash)
                .OrderByDescending(d => string.Equals(d, keep, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(Directory.GetLastWriteTimeUtc)
                .Skip(StashedFogs);
            foreach (string d in old)
            {
                try { Directory.Delete(d, true); }
                catch (Exception e) { Warn("pruning stashed map fog threw: " + e.Message); }
            }
        }

        // ================= client: own-player profile capture =================
        private static int _capStage; private static float _capStart, _capAt, _capRetryAt, _capWantSince; private static DateTime _capStartUtc;
        private static string _capSha, _capWantSha, _capCampaign;

        private static bool CanCapture() =>
            RedirectActive && _redirectOk && Player.instance != null && LiveBag.BagRestored && !DownedState.IsDowned && InGameplay() && !IsSaving();

        /// <summary>Host can run SaveGame(false) right now (tape-recorder save for a teammate).</summary>
        public static bool CanHostSave() =>
            !Disabled && CoopNet.IsHost && Player.instance != null && !DownedState.IsDowned && InGameplay() && !IsSaving() && !Loading;

        private static ElevatorSync.ProfileFix _capFix;

        private static void BeginCapture(string why, string sha)
        {
            _capFix = ElevatorSync.BeginProfileCapture();   // a rider is saved outside the car
            _capStage = 1; _capStart = Now; _capStartUtc = DateTime.UtcNow; _capSha = sha; _capCampaign = _clientCampaign;
            Log($"capturing own-player profile ({why}) for host save {Short(sha)} (campaign {CShort(_capCampaign)}): SaveGame(false) into the redirected folder");
            if (!SaveDetours.CallSaveGame(false, viaDetour: false)) { _capStage = 0; _capRetryAt = Now + 3f; }
        }

        /// <summary>Keep <paramref name="keep"/> profiles per campaign, for the most recently used campaigns.</summary>
        private static void PruneProfiles(int keep)
        {
            try
            {
                var files = new List<string>(Directory.GetFiles(ProfilesDir, "*.json"));
                files.Sort((a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
                var kept = new Dictionary<string, int>();   // campaign -> profiles seen
                foreach (var f in files)
                {
                    var p = TryReadProfile(f);
                    string campaign = p == null ? "?" : ProfCampaign(p);   // unreadable files are a group of their own
                    bool known = kept.TryGetValue(campaign, out int n);
                    if ((known || kept.Count < ProfiledCampaigns) && n < keep) { kept[campaign] = n + 1; continue; }
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }
        private const int ProfiledCampaigns = 5;

        private static void TickCapture()
        {
            if (_clientCampaign != _capCampaign)
            {   // a load changed the world under the capture: the file would be the other campaign's state
                Warn($"capture discarded: the world changed from campaign {CShort(_capCampaign)} to {CShort(_clientCampaign)} meanwhile");
                _capStage = 0; _capRetryAt = Now + 3f; return;
            }
            float waited = Now - _capStart;
            if (waited < 0.3f || (IsSaving() && waited < 8f)) return;
            try
            {
                string path = SaveSystem.GetLatestValidSavePath();
                if (string.IsNullOrEmpty(path)) { if (waited < 6f) return; Warn("capture: the game reports no save file - keeping the old profile"); _capStage = 0; _capRetryAt = Now + 3f; return; }
                bool inRedirect = path.StartsWith(RedirectDir, StringComparison.OrdinalIgnoreCase);
                if (!inRedirect) { Warn($"capture: latest save '{path}' is NOT in the redirect folder - refusing"); _capStage = 0; _capRetryAt = Now + 3f; return; }
                if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < _capStartUtc.AddSeconds(-1))
                {
                    if (waited < 6f) return;
                    Warn("capture: no fresh save file appeared - keeping the old profile");
                    _capStage = 0; _capRetryAt = Now + 3f; return;
                }
                var src = JsonNode.Parse(File.ReadAllBytes(path)).AsObject();
                var prof = new JsonObject();
                foreach (var kv in src) if (SaveKeys.IsPlayerKey(kv.Key)) prof[kv.Key] = Clone(kv.Value);
                ElevatorSync.ApplyProfileFix(prof, _capFix); _capFix = default;
                string scene = src["sceneName"]?.GetValue<string>();
                prof["_scene"] = scene;
                prof["_at"] = DateTime.Now.ToString("s");
                prof["_campaign"] = _capCampaign ?? "";
                _profile = prof; _profileScene = scene; _profileAt = DateTime.Now;
                prof["_sha"] = _capSha;
                prof["_unlocks"] = 1;
                if (LiveBag.Away) prof["_away"] = 1;
                string json = prof.ToJsonString();
                File.WriteAllText(ProfilePath, json);   // "latest" copy (legacy fallback / OnWelcome)
                Directory.CreateDirectory(ProfilesDir);
                File.WriteAllText(ProfileFile(_capSha), json);
                PruneProfiles(10);
                if (_capWantSha == _capSha) _capWantSha = null;
                Log($"own-player profile captured ({prof.Count(kv => !kv.Key.StartsWith("_"))} keys, scene '{scene}', campaign {CShort(_capCampaign)}, health={prof["health"]}) -> profiles/{Short(_capSha)}.json");
            }
            catch (Exception e) { Warn("profile capture threw: " + e.Message); _capRetryAt = Now + 3f; }
            _capStage = 0;
        }

        // ================= packets out =================
        private static void SendLoadBegin(int id, string hash, string scene, bool catchUp, string newCampaign = "")
        {
            DifficultySync.HostSend();
            if (!catchUp) PlaytimeSync.ForgetEnding(); // the host's own load start, right after this, sets and sends the new one
            PlaytimeSync.HostSend();
            var w = new NetDataWriter(); w.Put((byte)PacketType.LoadBegin); w.Put(id); w.Put(hash); w.Put(scene); w.Put(catchUp); w.Put(_hWorldId ?? ""); w.Put(newCampaign);
            CoopNet.SendReliable(w);
        }
        private static void SendLoadRequest(byte reason)
        {
            var w = new NetDataWriter(); w.Put((byte)PacketType.LoadRequest); w.Put(reason); CoopNet.SendReliable(w);
        }
        private static void SendLoadReady(int id)
        {
            var w = new NetDataWriter(); w.Put((byte)PacketType.LoadReady); w.Put(id); CoopNet.SendReliable(w);
        }
        private static void SendLoadRelease(int id)
        {
            var w = new NetDataWriter(); w.Put((byte)PacketType.LoadRelease); w.Put(id); CoopNet.SendReliable(w);
        }
        private static void SendLoadDeny(string why)
        {
            Log("denying load request: " + why);
            var w = new NetDataWriter(); w.Put((byte)PacketType.LoadDeny); w.Put(why); CoopNet.SendReliable(w);
        }

        // ================= overlay / freeze =================
        private static void BeginLocalLoading()
        {
            _localLoading = true;
            _overlay = 1f;
            TriggerSync.ForgetHeld();
            UnlockSync.OnLoadStarted(reloadsWorld: true);
        }

        private static void EndLoading(string why)
        {
            bool was = _localLoading;
            _localLoading = false; _frozen = false;
            HoldTime();
            Unfreeze();
            if (!was) return;
            Log($"load finished ({why}) - unfrozen, fading in");
            WorldSync.NotifySceneLoaded();   // fresh post-load grace window for world/enemy sync
            SceneSync.Recheck();
            if (CoopNet.IsClient && _clientCampaign != null && !HasCampaignProfile(_clientCampaign)) _capAt = Now + 3f;   // only to create this campaign's first profile
            CutsceneSync.OnLoadEnded(CoopNet.IsHost);   // play the level intro(s) held back during the load
            TriggerSync.FireHeld();
            if (CoopNet.IsHost) KeyItemSync.OnHostLoadEnded();
        }

        /// <summary>Our own part of the open round is done, the teammate's is not.</summary>
        private static bool SelfReady => CoopNet.IsHost ? _hHostReady : _cStage == CStage.WaitRelease;

        /// <summary>A New Campaign, this machine ready, the teammate still loading: game time stands still. The level's first moments
        /// (the prologue types its location text, enemies walk) would otherwise run behind the black screen. What runs on real time: TriggerSync.HoldEnter.</summary>
        private static void HoldTime()
        {
            bool hold = HoldsLevelStart && SelfReady;
            if (hold) { if (Time.timeScale != 0f) Time.timeScale = 0f; }
            else if (_timeHeld) Time.timeScale = 1f;
            _timeHeld = hold;
        }
        private static bool _timeHeld;

        private static void ApplyFreeze()
        {
            try
            {
                var p = Player.instance;
                if (p == null) return;
                var pm = p.GetComponentInChildren<PlayerMovement>(true);
                if (pm != null && pm.enabled) { pm.enabled = false; _fPm = pm; }
                var cam = PlayerCamera.instance;
                if (cam != null && cam.enabled) { cam.enabled = false; _fCam = cam; }
            }
            catch { }
        }

        private static void Unfreeze()
        {
            try { if (_fPm != null) _fPm.enabled = true; } catch { }
            try { if (_fCam != null) _fCam.enabled = true; } catch { }
            _fPm = null; _fCam = null;
        }

        public static void OnGUI()
        {
            if (Disabled) return;
            if (Event.current != null && Event.current.type != EventType.Repaint) return;
            if (_overlay > 0.01f)
            {
                var prev = GUI.color;
                GUI.color = new Color(0f, 0f, 0f, _overlay);
                GUI.DrawTexture(new UnityEngine.Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
                GUI.color = prev;
                if (_overlay > 0.95f && _localLoading)
                {
                    var st = new GUIStyle { alignment = TextAnchor.LowerCenter, fontSize = 14 };
                    st.normal.textColor = new Color(0.65f, 0.65f, 0.65f, 1f);
                    GUI.Label(new UnityEngine.Rect(0, Screen.height - 60, Screen.width, 40), SelfReady ? "Waiting for your teammate..." : "Loading...", st);
                }
            }
            if (_gameOverText != null)
            {
                var st = new GUIStyle { alignment = TextAnchor.MiddleCenter, fontSize = 28 };
                st.normal.textColor = new Color(0.8f, 0.15f, 0.15f, 1f);
                GUI.Label(new UnityEngine.Rect(0, 0, Screen.width, Screen.height), _gameOverText, st);
            }
        }

        // ================= game over (Iron Man) =================
        /// <summary>HOST: both players down in Iron Man mode - final. Tell the client, then both leave to the menu.</summary>
        public static void HostGameOver()
        {
            if (CoopNet.IsHost && CoopNet.HasPeer)
            {
                var w = new NetDataWriter(); w.Put((byte)PacketType.GameOver); w.Put("both down (Iron Man)");
                CoopNet.SendReliable(w);
            }
            GameOverLocal("both down (Iron Man)");
        }

        public static void OnGameOver(string why)
        {
            if (Disabled || !CoopNet.IsClient) return;
            Log("GameOver from host: " + why);
            DownedState.TriggerGameOver();   // make sure the fade is up
            GameOverLocal(why);
        }

        private static void GameOverLocal(string why)
        {
            Log($"GAME OVER ({why}) - no reload; returning to the main menu in 4 s. The mod's copies are NOT used to undo this.");
            _gameOverText = "GAME OVER";
            _gameOverAt = Now + 4f;
        }

        private static void GameOverTick()
        {
            if (_gameOverText == null || Now < _gameOverAt) return;
            _gameOverAt = float.MaxValue;
            try
            {
                if (SaveDetours.CallOnMainMenu(false)) Log("GAME OVER: MainMenu.OnMainMenu(false) called");
                else Warn("GAME OVER: could not call MainMenu.OnMainMenu - TODO leave to menu manually");
            }
            catch (Exception e) { Warn("GAME OVER menu call threw: " + e.Message); }
            _gameOverText = null;
        }

        // ================= tick =================
        public static void Tick()
        {
            if (Disabled) return;
            float dt = Time.unscaledDeltaTime;
            if (_localLoading) _overlay = 1f;
            else if (_overlay > 0f) _overlay = Mathf.Max(0f, _overlay - dt / 0.7f);
            if (_frozen) ApplyFreeze();
            GameOverTick();
            if (RedirectActive)
            {
                string curRd = RedirectDir;
                if (curRd != null && !string.Equals(curRd, _lastRedirectDir, StringComparison.OrdinalIgnoreCase))
                    _verifyPending = true;
                if (_verifyPending && SaveDetours.Ready)
                {
                    if (_vanillaSnap == null && EnsureOrigDir() != null) _vanillaSnap = SnapshotVanilla();
                    if (curRd != null) EnsureCoopFolder(curRd);
                    VerifyRedirect();
                    _verifyPending = false;
                }
            }
            if (!CoopNet.IsRunning) return;
            WatchMatch();

            if (CoopNet.IsHost) HostTick();
            else if (CoopNet.IsClient) ClientTick();
            HoldTime();
        }

        private static bool IsFreshSave(string path) =>
            File.GetLastWriteTimeUtc(path) >= _mirrorSinceUtc.AddMilliseconds(-50);

        private static byte[] StampHostSave(byte[] data, string savePath)
        {
            string stampId = string.IsNullOrEmpty(_hostCampaign) ? null : _hostCampaign;
            if (!RedirectActive || data == null || (_tapesAtSave < 0 && stampId == null && _zonesAtSave == null))
                return data;

            var stamped = StampSave(data, _tapesAtSave, stampId, _zonesAtSave);
            if (stamped == null) return data;
            try
            {
                string tmp = savePath + ".tmp";
                File.WriteAllBytes(tmp, stamped);
                File.Move(tmp, savePath, true);
                Log($"stamped ibmpCassetteCount={_tapesAtSave} ibmpCampaign={CShort(stampId)} ibmpLootZones={_zonesAtSave?.Count} into '{Path.GetFileName(savePath)}'");
            }
            catch (Exception e) { Warn($"write stamped save threw: {e.Message} - the blob still carries the stamp, but a later Continue of '{Path.GetFileName(savePath)}' would read it as a legacy save"); }
            return stamped;
        }

        /// <summary>Host: the newest save still waits for HostTick's stamp. Do it now (SaveGame writes its file before it returns).
        /// Returns the stamped bytes, null when nothing waits.</summary>
        private static byte[] StampPendingSave()
        {
            if (!_mirrorPending || !CoopNet.IsHost) return null;
            var data = ReadLatestSave(out string path);
            if (data == null || !IsFreshSave(path)) return null;
            data = StampHostSave(data, path);
            _mirrorPending = false; _tapesAtSave = -1; _zonesAtSave = null;
            return data;
        }

        private static void HostTick()
        {
            float now = Now;
            if (_mirrorPending && now - _mirrorSince > 0.3f && (!IsSaving() || now - _mirrorSince > 10f))
            {
                _mirrorPending = false;
                var data = ReadLatestSave(out string savePath);
                if (data != null && !IsFreshSave(savePath))
                {   // a skipped trigger save: the newest file is an older save (possibly another campaign's) - never mirror it
                    Log($"no fresh save written - not mirrored ('{Path.GetFileName(savePath)}' is from {File.GetLastWriteTimeUtc(savePath):HH:mm:ss.fff}, save started {_mirrorSinceUtc:HH:mm:ss.fff})");
                    data = null;
                }
                if (data != null && _hostCampaign == null)
                {   // a game we did not see start (no New Campaign / Continue seen): take its id from the save
                    _hostCampaign = ReadCampaign(data);
                    Log($"host campaign taken from the save: {CShort(_hostCampaign)}");
                    SendCampaign();
                    WatchMatch();
                }
                data = StampHostSave(data, savePath);
                _tapesAtSave = -1;
                _zonesAtSave = null;
                if (data != null && SetHostBlob(data, "autosave") && CoopNet.HasPeer) SendBlobIfNeeded();
            }
            if (_hLate && !CoopNet.HasPeer) { _hLate = false; TrimLog(); }
            if (_joinPending) JoinTick();
            SelfTestTick();
            if (_hActive)
            {
                if (_hExpectClient && !_hClientReady && !CoopNet.HasPeer)
                {
                    _hExpectClient = false;
                    Log($"the client of round #{_hId} is gone - not waiting for it");
                    HostTryRelease();
                }
                if (_hActive && _hAwaitScene && WorldUp(_hSceneAt))
                {
                    _hAwaitScene = false; _hHostReady = true;
                    Log($"host ready for round #{_hId}");
                    if (_hNewGame) SaveDetours.CallSaveGame(false);   // the first reload or rejoin needs one, and nobody has moved yet
                    HostTryRelease();
                }
                if (_hActive && now - _hSince > (_hNewGame ? NewGameTimeout : LoadTimeout)) HostRelease("timeout");
            }
        }

        // Dev-only test driver (IBMP_SAVE_SELFTEST=1): after the first completed round with a client, the host takes
        // a SaveGame(false), then reloads it - exercising mirroring + a coordinated RELOAD without clicking F1.
        private static int _stStage; private static float _stAt;
        private static void SelfTestTick()
        {
            if (Environment.GetEnvironmentVariable("IBMP_SAVE_SELFTEST") != "1") return;
            if (_hActive || _localLoading || !CoopNet.HasPeer || Player.instance == null || !InGameplay()) { if (_stStage == 0) _stAt = Now; return; }
            if (_stStage == 0 && Now - _stAt > 25f) { _stStage = 1; _stAt = Now; Log("SELFTEST: host SaveGame(false)"); SaveDetours.CallSaveGame(false); }
            else if (_stStage == 1 && Now - _stAt > 6f) { _stStage = 2; Log("SELFTEST: host OnContinue (reload round)"); SaveDetours.CallOnContinue(true, viaDetour: true); }
        }

        // ================= debug menu =================
        public static string StatusLine()
        {
            if (Disabled) return "Co-op save sync: disabled (IBMP_NO_SAVE_SYNC)";
            if (CoopNet.IsClient)
            {
                string h = _clientHash == null ? "-" : _clientHash.Substring(0, 8);
                return $"Co-op save (client): blob {h} {_clientBlobLen / 1024} KB @{(_clientHash == null ? "-" : (Now - _clientBlobAt).ToString("0") + "s ago")}"
                     + $" | redirect {(RedirectActive ? (_redirectOk ? "OK" : "UNVERIFIED") : "off")}"
                     + $" | profile {(_profile != null ? "yes (" + _profileScene + ")" : "no")} | {(_localLoading ? "LOADING " + _cStage : "idle")}";
            }
            string hh = _hostHash == null ? "-" : _hostHash.Substring(0, 8);
            return $"Co-op save (host): blob {hh} {(_hostBlob?.Length ?? 0) / 1024} KB @{(_hostHash == null ? "-" : (Now - _hostBlobAt).ToString("0") + "s ago")}"
                 + $" | peer {(CoopNet.HasPeer ? "yes" : "no")} | round #{_hId}{(_hActive ? " ACTIVE" : "")}";
        }
        public static string RedirectInfo() => RedirectActive ? RedirectDir : "(real save folder)";
    }

    /// <summary>Host starts a New Campaign (MainMenu.OnNewGame, no params: reference-only Harmony Prefix, fails open).</summary>
    [HarmonyPatch(typeof(MainMenu), nameof(MainMenu.OnNewGame))]
    internal static class MainMenu_OnNewGame_Campaign
    {
        private static void Prefix()
        {
            try { SaveSync.OnNewGame(); }
            catch (Exception e) { MelonLogger.Warning("[save-sync] OnNewGame prefix threw: " + e.Message); }
        }
    }
}
