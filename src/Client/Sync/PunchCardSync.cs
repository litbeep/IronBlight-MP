using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Net;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// The punch card machine (Prasnova): the host's digits, card and reset button are the truth. The host runs every press and sends
    /// the whole state when it changes and every 5 s; a client plays the difference, or takes it over silently after a load.
    /// "5 digits in" with the reset button on means the card was taken, with it off that the card is still lying there.
    /// Kill switch (set it on both sides, each machine is then local): IBMP_NO_PUNCHCARD_SYNC=1.
    /// </summary>
    internal static class PunchCardSync
    {
        internal const string CardGuid = "365d780c";
        private const int Length = 5, CountShift = 20;
        private const float SweepDelay = 1f;   // longer than the pickup and absorb animations
        private const int CorrectBit = 1 << 23, ResetBit = 1 << 24, GraphicBit = 1 << 25;
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_PUNCHCARD_SYNC") == "1";

        internal static bool Shared => !Disabled && SaveSync.CampaignMatch;
        private static bool Linked => Shared && CoopNet.HasPeer && !WorldSync.OutOfScene;
        private static bool Hosting => Linked && CoopNet.IsHost;

        private sealed class Tracked
        {
            public PasscodePuzzleLock Puzzle;
            public string Key;
            public readonly InteractionObject[] Digits = new InteractionObject[10];
            public InteractionObject Reset;
            public int? LastSent;
            public float NextSend;
            public bool HasReceived;
            public int PreviousCount;
            public bool PreviousReset;
            public float DisarmAt, SweepAt;
            public int Sent, Received;
        }

        private static readonly List<Tracked> Locks = new List<Tracked>();
        private static readonly HashSet<string> LoggedErrors = new HashSet<string>();
        private static bool _needsSearch = true;

        internal static void LogErrorOnce(string site, Exception e)
        {
            if (LoggedErrors.Add(site)) MelonLogger.Warning($"[punchcard] {site} failed: {e.Message}");
        }

        internal static void OnWorldReset()
        {
            Locks.Clear();
            _needsSearch = true;
        }

        internal static void OnSessionEnded()
        {
            foreach (var item in Locks)
            {
                item.HasReceived = false;
                item.LastSent = null;
                if (item.SweepAt > 0f) Sweep(item);   // the taker may be the one who left
                item.PreviousCount = 0;
                item.PreviousReset = false;
            }
        }

        private static bool InLocalScene(Component component) =>
            component != null && component.gameObject.scene.name == SceneSync.LocalScene;

        internal static bool IsCard(InteractionObject io) =>
            io != null && io.objectType == InteractionObject.ObjectType.puzzleKey
            && io.puzzleKeyType == PuzzleKey.KeyType.PunchCard;

        private static void EnsureTracked()
        {
            if (!_needsSearch || string.IsNullOrEmpty(SceneSync.LocalScene) || SceneSync.LoadingLocally) return;
            Locks.Clear();
            foreach (var puzzle in UnityEngine.Object.FindObjectsOfType<PasscodePuzzleLock>(true))
            {
                if (!InLocalScene(puzzle)) continue;
                string key = WorldSync.GuidOfPuzzle(puzzle);
                if (string.IsNullOrEmpty(key)) key = WorldSync.PathKeyOf(puzzle.transform);
                var item = new Tracked { Puzzle = puzzle, Key = key };
                foreach (var io in puzzle.GetComponentsInChildren<InteractionObject>(true))
                {
                    if (io.objectType != InteractionObject.ObjectType.puzzleSwitch) continue;
                    var calls = io.onStateChangedEvent?.m_PersistentCalls?.m_Calls;
                    for (int i = 0; calls != null && i < calls.Count; i++)
                    {
                        var call = calls[i];
                        if (call?.m_Target?.TryCast<PasscodePuzzleLock>() != puzzle) continue;
                        if (call.m_MethodName == nameof(PasscodePuzzleLock.ResetMachine)) item.Reset = io;
                        if (call.m_MethodName != nameof(PasscodePuzzleLock.InputDigit) || call.m_Arguments == null) continue;
                        int digit = call.m_Arguments.m_IntArgument;
                        if (digit >= 0 && digit < item.Digits.Length) item.Digits[digit] = io;
                    }
                }
                Locks.Add(item);
            }
            _needsSearch = false;
        }

        private static Tracked FindButton(InteractionObject io)
        {
            if (io == null || io.objectType != InteractionObject.ObjectType.puzzleSwitch) return null;
            EnsureTracked();
            foreach (var item in Locks)
            {
                if (item.Puzzle == null) continue;
                if (item.Reset == io) return item;
                foreach (var button in item.Digits)
                    if (button == io) return item;
            }
            return null;
        }

        internal static bool IsButton(InteractionObject io)
        {
            try { return FindButton(io) != null; }
            catch (Exception e) { LogErrorOnce(nameof(IsButton), e); return false; }
        }

        private static int Count(PasscodePuzzleLock puzzle) => puzzle.enteredDigits?.Count ?? 0;
        private static bool ResetActive(PasscodePuzzleLock puzzle) => puzzle.resetInteractable.activeSelf;
        private static bool GraphicActive(PasscodePuzzleLock puzzle) => puzzle.punchCardGraphic.activeSelf;

        private static int Pack(PasscodePuzzleLock puzzle, Player player)
        {
            int count = Count(puzzle);
            int state = count << CountShift;
            for (int i = 0; i < count; i++) state |= puzzle.enteredDigits[i] << (4 * i);
            if (player.isPasscodeCorrect) state |= CorrectBit;
            if (ResetActive(puzzle)) state |= ResetBit;
            if (GraphicActive(puzzle)) state |= GraphicBit;
            return state;
        }

        private static int Digit(int state, int index) => (state >> (4 * index)) & 15;

        internal static void Tick()
        {
            try
            {
                if (Disabled) return;
                if (!Linked)
                {
                    OnSessionEnded();
                    return;
                }
                EnsureTracked();
                float now = Time.realtimeSinceStartup;
                foreach (var item in Locks)
                {
                    if (item.Puzzle == null) continue;
                    if (Hosting) UpdateHost(item, now);
                    else Observe(item, now, local: true);
                }
            }
            catch (Exception e) { LogErrorOnce(nameof(Tick), e); }
        }

        private static void UpdateHost(Tracked item, float now)
        {
            var puzzle = item.Puzzle;
            int count = Count(puzzle);
            if (count > 0 && count < Length && ResetActive(puzzle))
            {
                puzzle.resetInteractable.SetActive(false);
                puzzle.punchCardGraphic.SetActive(true);
            }
            Observe(item, now, local: true);

            var player = Player.instance;
            if (player == null) return;
            int state = Pack(puzzle, player);
            if (item.LastSent == state && now < item.NextSend) return;
            CoopNet.SendObjectState(item.Key, (byte)WorldSync.Kind.PunchCard, state);
            item.LastSent = state;
            item.NextSend = now + 5f;
            item.Sent++;
        }

        internal static void HostPress(InteractionObject io)
        {
            try
            {
                if (!Hosting) return;
                var item = FindButton(io);
                if (item == null) return;

                float now = Time.realtimeSinceStartup;
                UpdateHost(item, now);
                // Button off = a late second press, the next card is already out. "Taken" always arrives before the taker's press.
                if (io == item.Reset && (Count(item.Puzzle) != Length || !ResetActive(item.Puzzle))) return;
                WorldSync.RunPunchCardButton(io);
                UpdateHost(item, now);
            }
            catch (Exception e) { LogErrorOnce(nameof(HostPress), e); }
        }

        /// <summary>Host: a client took the card (its reset button came on).</summary>
        internal static void OnCardTaken()
        {
            try
            {
                if (!Hosting) return;
                EnsureTracked();
                var puzzle = PasscodePuzzleLock.instance;
                foreach (var item in Locks)
                {
                    if (item.Puzzle == null || item.Puzzle != puzzle || Count(puzzle) != Length || ResetActive(puzzle)) continue;
                    puzzle.resetInteractable.SetActive(true);
                    UpdateHost(item, Time.realtimeSinceStartup);
                    return;
                }
            }
            catch (Exception e) { LogErrorOnce(nameof(OnCardTaken), e); }
        }

        /// <summary>A pickup message that arrives when the next card is already out must not hide that one: all cards look alike.</summary>
        internal static bool MayHideCard()
        {
            try
            {
                if (!Linked) return true;
                EnsureTracked();
                foreach (var item in Locks)
                    if (item.Puzzle != null && Count(item.Puzzle) == Length && !ResetActive(item.Puzzle)) return false;
            }
            catch (Exception e) { LogErrorOnce(nameof(MayHideCard), e); }
            return true;
        }

        private static void Sweep(Tracked item)
        {
            item.DisarmAt = item.SweepAt = 0f;
            try { ScanCards(hide: true); }
            catch (Exception e) { LogErrorOnce(nameof(Sweep), e); }
        }

        // Somebody has it: nobody else may pick it up while it still flies away.
        private static void DisarmCards()
        {
            foreach (var io in UnityEngine.Object.FindObjectsOfType<InteractionObject>())
                if (InLocalScene(io) && IsCard(io))
                    foreach (var collider in io.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
        }

        private static int ScanCards(bool hide)
        {
            int count = 0;
            foreach (var io in UnityEngine.Object.FindObjectsOfType<InteractionObject>())
            {
                if (!InLocalScene(io) || !io.gameObject.activeInHierarchy || !IsCard(io)) continue;
                count++;
                if (hide) io.gameObject.SetActive(false);
            }
            return count;
        }

        // local: whatever changed since the last look happened on this machine, not through a state from the host.
        private static void Observe(Tracked item, float now, bool local)
        {
            int count = Count(item.Puzzle);
            bool reset = ResetActive(item.Puzzle);
            if (count < Length)
            {
                if (item.PreviousCount == Length) Sweep(item);
            }
            else if (reset && (item.PreviousCount != Length || !item.PreviousReset))
            {
                // The game turns the button on for the player who takes the card. No pickup message tells the host if the bag
                // already held a card: the game does not add a second one.
                if (local && CoopNet.IsClient && item.HasReceived)
                    CoopNet.SendObjectState(item.Key, (byte)WorldSync.Kind.PunchTaken, 0);
                DisarmCards();
                item.DisarmAt = now + 0.25f;   // again: the card appears 0.15 s after the 5th digit
                item.SweepAt = now + SweepDelay;
            }
            else if (!reset)
                item.DisarmAt = item.SweepAt = 0f;

            if (item.DisarmAt > 0f && now >= item.DisarmAt)
            {
                item.DisarmAt = 0f;
                DisarmCards();
            }
            if (item.SweepAt > 0f && now >= item.SweepAt) Sweep(item);
            item.PreviousCount = count;
            item.PreviousReset = reset;
        }

        internal static void ApplyRemote(string key, int state, bool replay)
        {
            bool suppressed = WorldSync.Suppress;
            try
            {
                if (!Linked || !CoopNet.IsClient || (!replay && SaveSync.Loading)) return;
                var player = Player.instance;
                if (player == null) return;
                int count = (state >> CountShift) & 7;
                if (count > Length) return;
                for (int i = 0; i < count; i++)
                    if (Digit(state, i) > 9) return;

                EnsureTracked();
                foreach (var item in Locks)
                {
                    if (item.Puzzle == null || item.Key != key) continue;
                    WorldSync.Suppress = true;
                    Apply(item, player, state, count, replay);
                    item.HasReceived = true;
                    item.Received++;
                    return;
                }
            }
            catch (Exception e) { LogErrorOnce(nameof(ApplyRemote), e); }
            finally { WorldSync.Suppress = suppressed; }
        }

        private static void Apply(Tracked item, Player player, int state, int count, bool replay)
        {
            var puzzle = item.Puzzle;
            int before = Count(puzzle), prefix = 0;
            while (prefix < before && prefix < count && puzzle.enteredDigits[prefix] == Digit(state, prefix))
                prefix++;

            bool reset = (state & ResetBit) != 0;
            float now = Time.realtimeSinceStartup;
            Observe(item, now, local: true);
            if (prefix != before || before != count)
            {
                if (!item.HasReceived || replay || !PlayDigits(item, state, before, count, prefix))
                    Align(puzzle, state, count, reset);
            }
            puzzle.punchCardGraphic.SetActive((state & GraphicBit) != 0);
            puzzle.resetInteractable.SetActive(reset);
            player.isPasscodeCorrect = (state & CorrectBit) != 0;
            Observe(item, now, local: false);
        }

        private static bool PlayDigits(Tracked item, int state, int before, int count, int prefix)
        {
            bool needsReset = before > count;
            if (needsReset ? item.Reset == null : prefix != before) return false;
            int start = needsReset ? 0 : before;
            for (int i = start; i < count; i++)
                if (item.Digits[Digit(state, i)] == null) return false;

            if (needsReset)
            {
                item.Puzzle.resetInteractable.SetActive(true);
                if (!WorldSync.RunPunchCardButton(item.Reset) || Count(item.Puzzle) != 0) return false;
            }
            for (int i = start; i < count; i++)
                if (!WorldSync.RunPunchCardButton(item.Digits[Digit(state, i)]) || Count(item.Puzzle) != i + 1) return false;
            return true;
        }

        private static void Align(PasscodePuzzleLock puzzle, int state, int count, bool reset)
        {
            ScanCards(hide: true);
            var digits = puzzle.enteredDigits;
            digits.Clear();
            for (int i = 0; i < count; i++) digits.Add(Digit(state, i));
            LeanTween.cancel(puzzle.slidingObject);
            puzzle.slidingObject.transform.localPosition = Vector3.Lerp(puzzle.restPosition, puzzle.solvedPosition, count / (float)Length);
            if (count == Length && !reset) puzzle._OnCardComplete_b__28_0();
        }

        internal static void AddEntries(List<ChangeLog.Entry> entries)
        {
            try
            {
                if (!Shared || !CoopNet.IsHost) return;
                var player = Player.instance;
                if (player == null) return;
                EnsureTracked();
                foreach (var item in Locks)
                {
                    if (item.Puzzle == null) continue;
                    entries.Add(new ChangeLog.Entry
                    {
                        Type = ChangeLog.TypeWorld, Key = item.Key, Kind = (byte)WorldSync.Kind.PunchCard,
                        State = Pack(item.Puzzle, player)
                    });
                }
            }
            catch (Exception e) { LogErrorOnce(nameof(AddEntries), e); }
        }

        internal static List<object> Bench()
        {
            var rows = new List<object>();
            try
            {
                EnsureTracked();
                int cards = Locks.Count == 0 ? 0 : ScanCards(hide: false), armed = 0;
                foreach (var io in UnityEngine.Object.FindObjectsOfType<InteractionObject>())
                {
                    var collider = InLocalScene(io) && IsCard(io) ? io.GetComponent<Collider>() : null;
                    if (collider != null && collider.enabled) armed++;
                }
                var player = Player.instance;
                foreach (var item in Locks)
                {
                    var puzzle = item.Puzzle;
                    if (puzzle == null) continue;
                    int count = Count(puzzle);
                    var digits = new char[count];
                    for (int i = 0; i < count; i++) digits[i] = (char)('0' + puzzle.enteredDigits[i]);
                    rows.Add(new Dictionary<string, object>
                    {
                        ["key"] = item.Key, ["digits"] = new string(digits), ["count"] = count,
                        ["correct"] = player != null && player.isPasscodeCorrect, ["reset"] = ResetActive(puzzle),
                        ["graphic"] = GraphicActive(puzzle), ["cards"] = cards, ["armed"] = armed, ["sent"] = item.Sent, ["received"] = item.Received
                    });
                }
            }
            catch (Exception e) { LogErrorOnce(nameof(Bench), e); }
            return rows;
        }
    }
}
