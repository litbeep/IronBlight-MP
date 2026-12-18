using System;
using System.IO;
using System.Runtime.InteropServices;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

namespace IronBlightMP.Debugging
{
    // Debug-menu manual checkpoint that the game's autosave rotation cannot overwrite.
    // Save: ask the game to write its own save (SaveSystem.SaveGame(false)), then once it finishes copy the
    //       newest valid slot file to <saveDir>\IBMP_DebugSaves\checkpoint.json (+ checkpoint.txt sidecar).
    // Load: copy that snapshot over every existing slot file (so it is the "latest" whichever way the game
    //       picks), then run the game's normal continue path (MainMenu.OnContinue(false)).
    // SaveGame(bool)/OnContinue(bool) have value-type params, so they are called via native pointers.
    internal static class ManualSave
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SaveGameDel(byte isTriggerSave, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OnContinueDel(IntPtr self, byte reset, IntPtr mi);

        private const string DirName = "IBMP_DebugSaves";
        private const string SnapName = "checkpoint.json";
        private const string MetaName = "checkpoint.txt";

        private static bool _pending;
        private static float _pendingSince;
        // Watches the save folder during a save: logs files the game creates/deletes (to find where and
        // whether it writes — with Iron Man / Cassette modifiers on, no savegame_N.json stayed on disk).
        private static FileSystemWatcher _watcher;
        private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _fsEvents = new();
        private static string _label;          // cached sidecar text for the UI
        private static string _labelDir;

        // Menu label suffix, e.g. "Dormitory @ 2026-12-18 09:40"; null when no snapshot exists.
        public static string Label => _label;

        private static string SnapDir()
        {
            string dir = null;
            try { dir = SaveSystem.saveDirectory; } catch { }
            if (string.IsNullOrEmpty(dir))
            {
                try { dir = Path.GetDirectoryName(SaveSystem.GetLatestValidSavePath()); } catch { }
            }
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, DirName);
        }

        public static void RefreshLabel()
        {
            try
            {
                var d = SnapDir();
                if (d == null || d == _labelDir && _label != null) return;
                _labelDir = d;
                var meta = Path.Combine(d, MetaName);
                _label = File.Exists(meta) ? File.ReadAllText(meta).Trim() : null;
            }
            catch { _label = null; }
        }

        // Returns a status message; completion of the save is reported later via Tick().
        public static string BeginSave()
        {
            try
            {
                var p = NativeHooks.ResolveNative(typeof(SaveSystem), "SaveGame", new[] { typeof(bool) }, "SaveSystem.SaveGame");
                if (p == IntPtr.Zero) return "Manual Save: SaveSystem.SaveGame not resolved yet.";
                bool cassette = false, ironMan = false;
                try { cassette = SaveSystem.GetCassetteMode(); ironMan = SaveSystem.GetIronManMode(); } catch { }
                MelonLogger.Msg($"[manual-save] modifiers: cassette={cassette} ironMan={ironMan}; calling SaveGame(isTriggerSave=false)");
                StartWatcher();
                // isTriggerSave=false = a normal (non-trigger) save; trigger saves may be gated by Cassette mode.
                Marshal.GetDelegateForFunctionPointer<SaveGameDel>(p)(0, IntPtr.Zero);
                _pending = true;
                _pendingSince = UnityEngine.Time.realtimeSinceStartup;
                return "Manual Save: game save requested, snapshotting...";
            }
            catch (Exception ex) { return "Manual Save failed: " + ex.Message; }
        }

        // Call every frame (not only while the menu is open). Returns a status message when finished.
        public static string Tick()
        {
            if (!_pending) return null;
            try
            {
                DrainFsEvents();
                bool saving = false;
                try { saving = SaveSystem.isSaving; } catch { }
                float waited = UnityEngine.Time.realtimeSinceStartup - _pendingSince;
                if (saving && waited < 10f) return null;
                if (waited < 0.25f) return null; // let a deferred write start
                // Wait (up to 5 s) until the game reports an existing valid slot file.
                string src = SaveSystem.GetLatestValidSavePath();
                bool ok = !string.IsNullOrEmpty(src) && File.Exists(src);
                if (!ok && waited < 5f) return null;
                _pending = false;
                StopWatcher();

                if (!ok)
                {
                    LogSaveDiag(src);
                    return "Manual Save failed: no valid save file found after saving (details in log).";
                }
                string dir = SnapDir();
                if (dir == null) return "Manual Save failed: no save directory.";
                Directory.CreateDirectory(dir);
                File.Copy(src, Path.Combine(dir, SnapName), true);

                string scene = "?";
                try
                {
                    var infos = SaveSystem.GetAllSaveSlotInfos();
                    for (int i = 0; infos != null && i < infos.Count; i++)
                    {
                        var s = infos[i];
                        if (s != null && s.filePath == src) { scene = s.sceneName; break; }
                    }
                }
                catch { }
                string meta = $"{scene} @ {DateTime.Now:yyyy-MM-dd HH:mm:ss} (from {Path.GetFileName(src)})";
                File.WriteAllText(Path.Combine(dir, MetaName), meta);
                _label = meta; _labelDir = dir;
                return "Manual Save OK: " + meta;
            }
            catch (Exception ex) { _pending = false; return "Manual Save failed: " + ex.Message; }
        }

        private static void StartWatcher()
        {
            try
            {
                StopWatcher();
                string d = SaveSystem.saveDirectory;
                if (string.IsNullOrEmpty(d) || !Directory.Exists(d)) return;
                _watcher = new FileSystemWatcher(d) { IncludeSubdirectories = true, EnableRaisingEvents = false };
                // Background thread: only enqueue strings; logging happens on the main thread in Tick.
                _watcher.Created += OnFsChanged;
                _watcher.Changed += OnFsChanged;
                _watcher.Deleted += OnFsChanged;
                _watcher.Renamed += OnFsRenamed;
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception e) { MelonLogger.Msg("[manual-save] watcher failed: " + e.Message); }
        }

        private static void OnFsChanged(object sender, FileSystemEventArgs e) =>
            _fsEvents.Enqueue(e.ChangeType.ToString().ToLowerInvariant() + " " + e.FullPath);
        private static void OnFsRenamed(object sender, RenamedEventArgs e) =>
            _fsEvents.Enqueue($"renamed {e.OldFullPath} -> {e.FullPath}");

        private static void StopWatcher()
        {
            DrainFsEvents();
            try { _watcher?.Dispose(); } catch { }
            _watcher = null;
        }

        private static void DrainFsEvents()
        {
            while (_fsEvents.TryDequeue(out var ev))
                if (!ev.EndsWith("Player.log")) MelonLogger.Msg("[manual-save] fs: " + ev);
        }

        // Dump what the game reports about its saves, to locate the real slot files.
        private static void LogSaveDiag(string latest)
        {
            try { MelonLogger.Msg($"[manual-save] saveDirectory='{SaveSystem.saveDirectory}' exists={Directory.Exists(SaveSystem.saveDirectory ?? "")}"); } catch (Exception e) { MelonLogger.Msg("[manual-save] saveDirectory threw: " + e.Message); }
            MelonLogger.Msg($"[manual-save] GetLatestValidSavePath='{latest}' exists={(!string.IsNullOrEmpty(latest) && File.Exists(latest))}");
            try { MelonLogger.Msg($"[manual-save] persistentDataPath='{UnityEngine.Application.persistentDataPath}' SAVE_SLOT_COUNT={SaveSystem.SAVE_SLOT_COUNT}"); } catch { }
            try
            {
                var infos = SaveSystem.GetAllSaveSlotInfos();
                MelonLogger.Msg($"[manual-save] GetAllSaveSlotInfos count={infos?.Count ?? -1}");
                for (int i = 0; infos != null && i < infos.Count; i++)
                {
                    var s = infos[i];
                    if (s == null) continue;
                    MelonLogger.Msg($"[manual-save]   slot {s.slotIndex}: valid={s.isValid} scene='{s.sceneName}' path='{s.filePath}' exists={(!string.IsNullOrEmpty(s.filePath) && File.Exists(s.filePath))}");
                }
            }
            catch (Exception e) { MelonLogger.Msg("[manual-save] GetAllSaveSlotInfos threw: " + e.Message); }
            try
            {
                string d = SaveSystem.saveDirectory;
                if (!string.IsNullOrEmpty(d) && Directory.Exists(d))
                    foreach (var f in Directory.GetFiles(d)) MelonLogger.Msg($"[manual-save]   file: {Path.GetFileName(f)} ({new FileInfo(f).Length} B, {File.GetLastWriteTime(f):HH:mm:ss})");
            }
            catch { }
        }

        public static string Load()
        {
            try
            {
                string dir = SnapDir();
                string snap = dir == null ? null : Path.Combine(dir, SnapName);
                if (snap == null || !File.Exists(snap)) return "Manual Load: no checkpoint saved yet.";
                var mm = MainMenu.instance;
                if (mm == null) return "Manual Load: MainMenu.instance is null.";
                var p = NativeHooks.ResolveNative(typeof(MainMenu), "OnContinue", new[] { typeof(bool) }, "MainMenu.OnContinue");
                if (p == IntPtr.Zero) return "Manual Load: MainMenu.OnContinue not resolved yet.";

                // Collect every slot file we'll overwrite, and BACK THEM UP first: the save folder may be
                // shared with other installs of the game (e.g. the real Steam install), so never destroy a slot.
                var targets = new System.Collections.Generic.List<string>();
                string latest = SaveSystem.GetLatestValidSavePath();
                if (!string.IsNullOrEmpty(latest) && File.Exists(latest)) targets.Add(latest);
                var infos = SaveSystem.GetAllSaveSlotInfos();
                for (int i = 0; infos != null && i < infos.Count; i++)
                {
                    string fp = infos[i]?.filePath;
                    if (string.IsNullOrEmpty(fp) || targets.Contains(fp) || !File.Exists(fp)) continue;
                    targets.Add(fp);
                }
                // Iron Man deletes the slot file once it's loaded, so there may be nothing left to overwrite:
                // then write the checkpoint into slot 0 (the game's own naming: <saveDirectory>\savegame_N.json;
                // GetSlotPath(int) is not called — int arg → il2cpp_value_box crash via interop).
                if (targets.Count == 0)
                {
                    string sd = null;
                    try { sd = SaveSystem.saveDirectory; } catch { }
                    if (!string.IsNullOrEmpty(sd)) targets.Add(Path.Combine(sd, "savegame_0.json"));
                }
                var existing = targets.FindAll(File.Exists);
                if (existing.Count > 0)
                {
                    string bak = Path.Combine(dir, "backup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
                    Directory.CreateDirectory(bak);
                    foreach (var fp in existing) File.Copy(fp, Path.Combine(bak, Path.GetFileName(fp)), true);
                    MelonLoader.MelonLogger.Msg($"[manual-save] backed up {existing.Count} slot file(s) from '{Path.GetDirectoryName(existing[0])}' to '{bak}'");
                }
                int n = 0;
                foreach (var fp in targets) { File.Copy(snap, fp, true); n++; }
                if (n == 0) return "Manual Load: no slot file to restore into (make one save first).";

                Marshal.GetDelegateForFunctionPointer<OnContinueDel>(p)(mm.Pointer, 0, IntPtr.Zero);
                return $"Manual Load: restored checkpoint into {n} slot file(s), reloading...";
            }
            catch (Exception ex) { return "Manual Load failed: " + ex.Message; }
        }
    }
}
