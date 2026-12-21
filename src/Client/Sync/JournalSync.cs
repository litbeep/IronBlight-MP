using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Shared journal pages. A page pickup runs ReadableSwapper.AddReadable(Readable), which has no duplicate check
    /// and opens the journal. A Harmony PREFIX on it (reference-only signature) reports a local pickup to the peers
    /// (JournalPickup) and, in co-op, skips a page the player already owns. Receivers add the page straight to
    /// ReadableSwapper.ownedReadables (never AddReadable: no pop-up, no sound), show a notice, and hide the world
    /// copy when they are in the same scene. JournalSet (the full owned-name list) catches up late joiners and
    /// reloads: client -> host, host replies / broadcasts. Pages are never removed in-game, so a union is correct.
    /// Names (asset names, as the save stores them) are applied only when the swapper and Player exist and
    /// 4 s have passed since the last rebase (LoadGame refills the list during a load).
    /// Kill switch: IBMP_NO_JOURNAL_SYNC=1.
    /// </summary>
    internal static class JournalSync
    {
        private static readonly bool Disabled =
            Environment.GetEnvironmentVariable("IBMP_NO_JOURNAL_SYNC") == "1";
        internal static bool IsDisabled => Disabled;

        private const float TickInterval = 0.25f;
        private const float SettleSeconds = 4f;
        private const int MaxNames = 512;

        private sealed class Pending
        {
            public int Src;                 // pickup: the peer's route key
            public List<string> Names;
            public bool IsSet;
            public int ReplyPeer = -1;      // host: send our set back to this peer afterwards
            public int Epoch;               // SaveSync.CampaignEpoch at enqueue time
        }

        private static readonly List<Pending> _pending = new List<Pending>();
        private static readonly HashSet<string> _worldDone = new HashSet<string>();
        private static readonly HashSet<string> _warned = new HashSet<string>();

        private static bool _wasConnected, _sendSet;
        private static bool _resendOnEpoch;

        /// <summary>SaveSync: our or the teammate's campaign just changed. Runs synchronously (inside the packet or tick that
        /// changed it), so queued pages of the old epoch go BEFORE anything of the new epoch is accepted.</summary>
        internal static void OnCampaignEpoch(int epoch)
        {
            if (Disabled) return;
            if (_pending.Count > 0) MelonLogger.Msg($"[journal] campaign epoch -> {epoch}: dropped {_pending.Count} queued page change(s)");
            _pending.Clear();
            _resendOnEpoch = true;   // resend our pages once linked in the new epoch
        }
        private static float _nextTick, _settleAt;
        private static IntPtr _lastSwapper, _lastPlayer;
        private static string _lastScene;

        private static void Reset()
        {
            if (_pending.Count == 0 && !_wasConnected && !_sendSet && _lastSwapper == IntPtr.Zero) return;
            _pending.Clear(); _worldDone.Clear();
            _wasConnected = false; _sendSet = false;
            _lastSwapper = IntPtr.Zero; _lastPlayer = IntPtr.Zero; _lastScene = null;
            _settleAt = 0f;
        }

        public static void Tick()
        {
            if (Disabled) return;
            if (!CoopNet.IsRunning) { Reset(); return; }
            float t = UnityEngine.Time.unscaledTime;
            if (t < _nextTick) return;
            _nextTick = t + TickInterval;
            try
            {
                bool connected = CoopNet.HasPeer && SaveSync.CampaignMatch;   // a teammate in another campaign's world is not a peer for pages
                if (connected != _wasConnected)
                {
                    _wasConnected = connected;
                    MelonLogger.Msg($"[journal] {(connected ? "same-campaign teammate linked: will send our pages" : "no same-campaign teammate: page sync paused")}");
                    if (connected) _sendSet = true;
                    else if (_pending.Count > 0)
                    {
                        MelonLogger.Msg($"[journal] dropped {_pending.Count} queued page change(s): teammate gone or in another campaign");
                        _pending.Clear();
                    }
                }
                if (_resendOnEpoch && connected) { _resendOnEpoch = false; _sendSet = true; }

                var sw = ReadableSwapper.instance;
                var player = Player.instance;
                if (sw == null || player == null) return;

                string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                if (sw.Pointer != _lastSwapper || player.Pointer != _lastPlayer || scene != _lastScene)
                {
                    if (scene != _lastScene) _worldDone.Clear();
                    _lastSwapper = sw.Pointer; _lastPlayer = player.Pointer; _lastScene = scene;
                    _settleAt = t + SettleSeconds;
                    _sendSet = true;
                }
                if (t < _settleAt) return;

                if (_pending.Count > 0 && connected) ApplyPending(sw);
                if (_sendSet && connected)
                {
                    _sendSet = false;
                    CoopNet.SendJournalSet(OwnedNames(sw));
                }
            }
            catch (Exception e) { MelonLogger.Warning("[journal] tick error: " + e.Message); }
        }

        // ---- local pickup (Harmony prefix) ----

        /// <summary>AddReadable prefix. Returns false to skip a duplicate page.</summary>
        internal static bool OnLocalAdd(ReadableSwapper sw, Readable readable)
        {
            if (Disabled || !CoopNet.IsRunning || sw == null || readable == null) return true;
            string name = readable.name;
            if (string.IsNullOrEmpty(name)) return true;
            if (IsOwned(sw, name))
            {
                CoopMessages.Push("Already in your journal: " + Label(readable));
                MelonLogger.Msg($"[journal] '{name}' already owned: duplicate pickup skipped");
                return false;
            }

            if (!SaveSync.CampaignMatch)
            {
                MelonLogger.Msg($"[journal] pickup '{name}' in another campaign's world: not shared");
                return true;
            }

            string guid = "";
            try
            {
                var go = Interaction.instance != null ? Interaction.instance.interactGO : null;
                if (go != null)
                {
                    var io = go.GetComponent<InteractionObject>() ?? go.GetComponentInParent<InteractionObject>();
                    var r = io != null ? io.readable : null;
                    if (r != null && (r.Pointer == readable.Pointer || r.name == name))
                        guid = LootSync.GuidOf(io.gameObject) ?? "";
                }
            }
            catch (Exception e) { MelonLogger.Warning("[journal] aim lookup threw: " + e.Message); }

            _worldDone.Add(guid);
            CoopNet.SendJournalPickup(guid, name);
            _sendSet = true;
            MelonLogger.Msg($"[journal] local pickup '{name}' guid={(guid.Length > 0 ? guid : "-")} -> broadcast");
            return true;
        }

        // ---- remote ----

        /// <summary>A peer picked up a journal page.</summary>
        public static void ApplyRemote(int srcKey, string guid, string name)
        {
            if (Disabled || string.IsNullOrEmpty(name)) return;
            _pending.Add(new Pending { Src = srcKey, Names = new List<string> { name }, Epoch = SaveSync.CampaignEpoch });

            if (string.IsNullOrEmpty(guid) || !SceneSync.SameScene || !_worldDone.Add(guid)) return;
            try
            {
                var io = FindByGuid(guid);
                if (io == null || !io.gameObject.activeInHierarchy
                    || io.gameObject.scene.name != SceneSync.LocalScene) return;
                var go = io.gameObject;
                PickupAbsorb.Begin(go, srcKey, () =>
                {
                    try
                    {
                        go.SetActive(false);
                        MelonLogger.Msg($"[journal] removed '{go.name}' ({guid}) - teammate took it");
                    }
                    catch (Exception e) { MelonLogger.Warning("[journal] remove threw: " + e.Message); }
                });
            }
            catch (Exception e) { MelonLogger.Warning("[journal] world hide threw: " + e.Message); }
        }

        /// <summary>A peer's full owned-page list arrived (host: from a client; client: from the host).</summary>
        public static void OnSet(int peerId, List<string> names, bool fromHost)
        {
            if (Disabled || names == null) return;
            _pending.Add(new Pending { IsSet = true, Names = names, ReplyPeer = fromHost ? -1 : peerId, Epoch = SaveSync.CampaignEpoch });
        }

        private static void ApplyPending(ReadableSwapper sw)
        {
            var batch = new List<Pending>(_pending);
            _pending.Clear();
            bool hostGained = false;
            int stale = 0;
            foreach (var p in batch)
            {
                if (p.Epoch != SaveSync.CampaignEpoch) { stale++; continue; }
                int added = 0;
                string lastLabel = null;
                foreach (var n in p.Names)
                {
                    if (AddOwned(sw, n, out string label)) { added++; lastLabel = label; }
                }
                if (added > 0)
                {
                    hostGained |= CoopNet.IsHost;
                    if (!p.IsSet)
                        CoopMessages.Push($"{PlayerSync.PeerName(p.Src, "Your teammate")} found a journal entry: {lastLabel}");
                    else if (added == 1) CoopMessages.Push("Journal: " + lastLabel);
                    else CoopMessages.Push($"Journal: {added} entries from your team");
                    RefreshJournal(sw);
                }
                if (p.IsSet && CoopNet.IsHost && p.ReplyPeer >= 0 && added == 0 && SaveSync.CampaignMatch)
                    CoopNet.SendJournalSet(OwnedNames(sw), p.ReplyPeer);
            }
            if (stale > 0) MelonLogger.Msg($"[journal] dropped {stale} queued page change(s) from an earlier campaign epoch");
            if (hostGained) _sendSet = true;   // broadcast the grown set (covers the replies we skipped)
        }

        /// <summary>Add a page by asset name; false if unknown or already owned.</summary>
        private static bool AddOwned(ReadableSwapper sw, string name, out string label)
        {
            label = null;
            var owned = sw.ownedReadables;
            var all = sw.allReadables;
            if (owned == null || all == null || string.IsNullOrEmpty(name)) return false;
            if (IsOwned(sw, name)) return false;
            Readable found = null;
            int n = all.Count;
            for (int i = 0; i < n; i++)
            {
                var r = all[i];
                if (r != null && r.name == name) { found = r; break; }
            }
            if (found == null)
            {
                if (_warned.Add(name)) MelonLogger.Warning($"[journal] unknown page '{name}' (version mismatch?); dropped");
                return false;
            }
            owned.Add(found);
            // A journal that was empty keeps readableIndex -1 (AddReadable/LoadReadables are what set it); opening it
            // would index ownedReadables[-1]. Point it at the first page; otherwise leave the reader's page alone.
            if (sw.readableIndex < 0) sw.readableIndex = 0;
            label = Label(found);
            MelonLogger.Msg($"[journal] added '{name}' ({label})");
            return true;
        }

        private static void RefreshJournal(ReadableSwapper sw)
        {
            try
            {
                if (sw.journalObject != null && sw.journalObject.activeInHierarchy)
                {
                    sw.UpdatePageButtons();
                    sw.UpdatePageNumber();
                }
            }
            catch (Exception e) { MelonLogger.Warning("[journal] refresh threw: " + e.Message); }
        }

        private static bool IsOwned(ReadableSwapper sw, string name)
        {
            var owned = sw.ownedReadables;
            if (owned == null) return false;
            int n = owned.Count;
            for (int i = 0; i < n; i++)
            {
                var r = owned[i];
                if (r != null && r.name == name) return true;
            }
            return false;
        }

        private static List<string> OwnedNames(ReadableSwapper sw)
        {
            var l = new List<string>();
            var owned = sw.ownedReadables;
            if (owned == null) return l;
            int n = Math.Min(owned.Count, MaxNames);
            for (int i = 0; i < n; i++)
            {
                var r = owned[i];
                if (r != null && !string.IsNullOrEmpty(r.name)) l.Add(r.name);
            }
            return l;
        }

        private static string Label(Readable r)
        {
            string s = null;
            // englishLabel is a localization ID (READ_LORE_11_HEADER): resolve it, else fall back to the asset name.
            try { s = KeyItemSync.Localize(r.englishLabel?.Trim()); } catch { }
            return !string.IsNullOrEmpty(s) ? s : r.name;
        }

        private static InteractionObject FindByGuid(string guid)
        {
            foreach (var oss in UnityEngine.Object.FindObjectsOfType<ObjectStateSave>())
            {
                if (oss == null || oss.GetGuid() != guid) continue;
                var io = oss.GetComponent<InteractionObject>() ?? oss.GetComponentInChildren<InteractionObject>(true);
                if (io != null) return io;
            }
            return null;
        }

        /// <summary>Bench (AiTest journal): owned pages in order, index, open state, queued names.</summary>
        internal static Dictionary<string, object> BenchJournal()
        {
            var sw = ReadableSwapper.instance;
            int pending = 0;
            foreach (var p in _pending) pending += p.Names.Count;
            var d = new Dictionary<string, object> { ["pending"] = pending, ["ready"] = sw != null && UnityEngine.Time.unscaledTime >= _settleAt };
            if (sw == null) { d["error"] = "no ReadableSwapper"; return d; }
            var names = OwnedNames(sw);
            d["owned"] = names;
            d["count"] = names.Count;
            d["readableIndex"] = sw.readableIndex;
            d["journalOpen"] = sw.journalObject != null && sw.journalObject.activeInHierarchy;
            return d;
        }
    }

    [HarmonyPatch(typeof(ReadableSwapper), nameof(ReadableSwapper.AddReadable))]
    internal static class ReadableSwapper_AddReadable_Journal
    {
        private static bool Prefix(ReadableSwapper __instance, Readable readable)
        {
            try { return JournalSync.OnLocalAdd(__instance, readable); }
            catch (Exception e)
            {
                MelonLogger.Warning("[journal] AddReadable prefix threw: " + e.Message);
                return true;   // fail open
            }
        }
    }
}
