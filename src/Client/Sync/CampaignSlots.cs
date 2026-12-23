using System;
using System.IO;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Hooks;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>The host's co-op campaign slots: one save folder each (IBMP_Coop\host, host-2, host-3), one selected.
    /// The choice is kept in IBMP_Coop\campaign.txt. A client has no slots.</summary>
    internal static class CampaignSlots
    {
        public const int Count = 3;

        internal sealed class SlotInfo
        {
            public bool HasSave;
            public string Scene = "", SaveDateTime = "";
            public float PlayTimeSeconds;
        }

        private static int _selected;   // 0 = not read yet
        private static int _override;   // Info looks into another slot's folder
        private static readonly SlotInfo[] _infos = new SlotInfo[Count];

        private static void Log(string m) => MelonLogger.Msg("[save-sync] " + m);
        private static void Warn(string m) => MelonLogger.Warning("[save-sync] " + m);

        private static string SelectionFile(string root) => Path.Combine(root, "campaign" + SaveSync.TagSuffix + ".txt");
        private static string Folder(int n) => n == 1 ? "host" : "host-" + n;

        public static int Selected
        {
            get
            {
                if (_selected != 0) return _selected;
                string root = SaveSync.CoopRoot;
                if (root == null) return 1;   // the save folder is not known yet: ask again later
                int n = 1;
                try
                {
                    string file = SelectionFile(root);
                    if (File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), out int v) && v >= 1 && v <= Count) n = v;
                }
                catch (Exception e) { Warn("reading the selected campaign threw: " + e.Message); }
                return _selected = n;
            }
        }

        /// <summary>The host's folder under IBMP_Coop, without the save tag.</summary>
        public static string FolderName => Folder(_override != 0 ? _override : Selected);

        public static void ForgetInfo() => Array.Clear(_infos, 0, _infos.Length);

        /// <summary>Latest save of campaign <paramref name="n"/> (host only).</summary>
        public static SlotInfo Info(int n)
        {
            if (n < 1 || n > Count || CoopNet.IsClient) return new SlotInfo();
            if (_infos[n - 1] != null) return _infos[n - 1];
            var info = new SlotInfo();
            try
            {
                string root = SaveSync.CoopRoot;
                if (root == null) return info;
                // Look on disk first: asking the game about a folder creates it.
                string dir = Path.Combine(root, Folder(n) + SaveSync.TagSuffix);
                if (!Directory.Exists(dir) || Directory.GetFiles(dir, "savegame_*.json").Length == 0) return _infos[n - 1] = info;
                info.HasSave = true;
                if (!SaveSync.RedirectActive || !SaveDetours.Ready) return info;   // the game would read the real folder
                _override = n;
                try
                {
                    string latest = SaveSystem.GetLatestValidSavePath();
                    var slots = string.IsNullOrEmpty(latest) ? null : SaveSystem.GetAllSaveSlotInfos();
                    for (int i = 0; slots != null && i < slots.Count; i++)
                    {
                        var s = slots[i];
                        if (s == null || string.IsNullOrEmpty(s.filePath)
                            || !Path.GetFullPath(s.filePath).Equals(Path.GetFullPath(latest), StringComparison.OrdinalIgnoreCase)) continue;
                        info.Scene = s.sceneName ?? "";
                        info.SaveDateTime = s.saveDateTime ?? "";
                        info.PlayTimeSeconds = s.playTimeSeconds;
                        break;
                    }
                }
                finally { _override = 0; }
            }
            catch (Exception e) { Warn($"reading campaign {n} threw: " + e.Message); }
            return _infos[n - 1] = info;
        }

        /// <summary>Host, at the main menu: play campaign <paramref name="n"/>. True when it is selected afterwards.</summary>
        public static bool Select(int n)
        {
            if (n < 1 || n > Count) { Log($"campaign {n} does not exist"); return false; }
            int previous = Selected;
            if (n == previous) return true;
            if (!SaveSync.SwitchHostFolder(() => _selected = n, () => _selected = previous)) return false;
            ForgetInfo();
            try
            {
                string root = SaveSync.CoopRoot;
                Directory.CreateDirectory(root);
                File.WriteAllText(SelectionFile(root), n.ToString());
            }
            catch (Exception e) { Warn("keeping the selected campaign threw: " + e.Message); }
            Log($"campaign {n} selected");
            return true;
        }
    }
}
