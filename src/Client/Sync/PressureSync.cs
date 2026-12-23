using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Hooks;
using IronBlightMP.Net;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// The pressure puzzle (Prasnova, water pump): the host's gauge and hold timer decide when it resets or is solved.
    /// The host sends its values while the pump runs, every reset and solve, and its state every 5 s so that a client always
    /// catches up. The client draws the same gauge but never resets or solves on its own.
    /// Kill switch (set it on both sides): IBMP_NO_PRESSURE_SYNC=1.
    /// </summary>
    internal static class PressureSync
    {
        internal static bool IsDisabled { get; } = Environment.GetEnvironmentVariable("IBMP_NO_PRESSURE_SYNC") == "1";

        private enum Op { Idle, Run, ResetOver, ResetUnder, Solved }
        private const int SampleMask = (1 << 14) - 1;

        private sealed class Tracked
        {
            public PressurePuzzleLock Puzzle;
            public string Key;
            public bool LastSolved;
            public Op? LastSent;
            public float NextSend;
            public int Sent, Received, Blocked;
        }

        private static readonly List<Tracked> Locks = new List<Tracked>();
        private static readonly HashSet<string> LoggedErrors = new HashSet<string>();
        private static bool _needsSearch = true, _received, _applying;

        internal static void LogErrorOnce(string site, Exception e)
        {
            if (LoggedErrors.Add(site)) MelonLogger.Warning($"[pressure] {site} failed: {e.Message}");
        }

        internal static void OnWorldReset()
        {
            Locks.Clear();
            _needsSearch = true;
            _received = false;
        }

        internal static void OnSessionEnded() => _received = false;

        private static bool InLocalScene(Component component) =>
            component != null && component.gameObject.scene.name == SceneSync.LocalScene;

        private static void EnsureTracked()
        {
            if (!_needsSearch || string.IsNullOrEmpty(SceneSync.LocalScene) || SceneSync.LoadingLocally) return;
            Locks.Clear();
            foreach (var puzzle in UnityEngine.Object.FindObjectsOfType<PressurePuzzleLock>(true))
            {
                if (!InLocalScene(puzzle)) continue;
                string key = WorldSync.GuidOfPuzzle(puzzle);
                if (string.IsNullOrEmpty(key)) key = WorldSync.PathKeyOf(puzzle.transform);
                Locks.Add(new Tracked { Puzzle = puzzle, Key = key });
            }
            _needsSearch = false;
        }

        internal static bool IsValve(InteractionObject io)
        {
            try
            {
                EnsureTracked();
                foreach (var item in Locks)
                    if (item.Puzzle != null && item.Puzzle.pressureValve == io) return true;
            }
            catch (Exception e) { LogErrorOnce("Find valve", e); }
            return false;
        }

        // A turn that arrives after the reset hid the valve. Queued, it would block the generator and pump presses behind it for good.
        internal static bool IsIdleValve(InteractionObject io)
        {
            try { return io != null && !io.gameObject.activeInHierarchy && IsValve(io); }
            catch (Exception e) { LogErrorOnce("Check valve", e); return false; }
        }

        private static bool Hosting => !IsDisabled && CoopNet.IsHost && CoopNet.HasPeer && !WorldSync.OutOfScene;

        // Only once the host was heard: a host without this sync leaves the client on the game's own rules.
        internal static bool Guarded(PressurePuzzleLock puzzle) =>
            !IsDisabled && _received && PressureDetours.Ready && CoopNet.IsClient && CoopNet.HasPeer && !WorldSync.OutOfScene
            && !SaveSync.Loading && InLocalScene(puzzle);

        internal static bool BlockReset(PressurePuzzleLock puzzle)
        {
            if (_applying || !Guarded(puzzle)) return false;
            foreach (var item in Locks)
                if (item.Puzzle == puzzle) { item.Blocked++; break; }
            return true;
        }

        private static int Sample(float value, float max) =>
            max > 0f ? Mathf.RoundToInt(Mathf.Clamp01(value / max) * SampleMask) : 0;

        private static int Pack(PressurePuzzleLock puzzle, Op op) =>
            ((int)op << 28) | (Sample(puzzle.currentPressure, puzzle.maxPressure) << 14)
            | Sample(puzzle.holdTimer, puzzle.requiredHoldTime);

        private static void Send(Tracked item, Op op, float now)
        {
            CoopNet.SendObjectState(item.Key, (byte)WorldSync.Kind.Pressure, Pack(item.Puzzle, op));
            item.Sent++;
            if ((op == Op.Run && item.LastSent != Op.Run) || op == Op.ResetOver || op == Op.ResetUnder
                || (op == Op.Solved && !item.LastSolved))
                MelonLogger.Msg($"[pressure] sent {op} on {item.Key}");
            item.LastSent = op;
            item.LastSolved = op == Op.Solved;
            item.NextSend = now + (op == Op.Run ? 0.25f : 5f);
        }

        internal static void Tick()
        {
            try
            {
                EnsureTracked();
                if (!Hosting) return;
                float now = Time.realtimeSinceStartup;
                foreach (var item in Locks)
                {
                    var puzzle = item.Puzzle;
                    if (puzzle == null) continue;
                    Op op = puzzle.hasSolved ? Op.Solved : puzzle.isPressuring ? Op.Run : Op.Idle;
                    if (now >= item.NextSend || (op != Op.Idle && op != item.LastSent)) Send(item, op, now);
                }
            }
            catch (Exception e) { LogErrorOnce(nameof(Tick), e); }
        }

        internal static void OnReset(PressurePuzzleLock puzzle, bool over)
        {
            if (!Hosting || WorldSync.Suppress || !InLocalScene(puzzle)) return;
            EnsureTracked();
            foreach (var item in Locks)
            {
                if (item.Puzzle != puzzle) continue;
                Send(item, over ? Op.ResetOver : Op.ResetUnder, Time.realtimeSinceStartup);
                return;
            }
        }

        internal static void ApplyRemote(string key, int state, bool replay)
        {
            if (IsDisabled || !CoopNet.IsClient || !CoopNet.HasPeer || WorldSync.OutOfScene) return;
            if (!replay && SaveSync.Loading) return;
            var op = (Op)((uint)state >> 28);
            if (op > Op.Solved) return;
            // The save restore after a load would undo a solve but keep hasSolved. The host repeats it every 5 s.
            if (op == Op.Solved && !replay && !ChangeLog.WorldSettled) return;

            bool suppressed = WorldSync.Suppress, applying = _applying;
            WorldSync.Suppress = _applying = true;
            try
            {
                EnsureTracked();
                foreach (var item in Locks)
                {
                    if (item.Key != key || item.Puzzle == null) continue;
                    _received = true;
                    item.Received++;
                    Apply(item, op, state, replay);
                    return;
                }
            }
            catch (Exception e) { LogErrorOnce(nameof(ApplyRemote), e); }
            finally { WorldSync.Suppress = suppressed; _applying = applying; }
        }

        private static void Apply(Tracked item, Op op, int state, bool replay)
        {
            var puzzle = item.Puzzle;
            if (puzzle.hasSolved) return;
            switch (op)
            {
                case Op.Run:
                    if (!puzzle.gameObject.activeInHierarchy) return;
                    if (!puzzle.isPressuring || puzzle.isResetting)
                    {
                        puzzle.StartPressurize();
                        MelonLogger.Msg($"[pressure] started {item.Key}");
                    }
                    puzzle.currentPressure = ((state >> 14) & SampleMask) * (puzzle.maxPressure / SampleMask);
                    puzzle.holdTimer = (state & SampleMask) * (puzzle.requiredHoldTime / SampleMask);
                    break;
                case Op.Idle:
                case Op.ResetOver:
                case Op.ResetUnder:
                    if (puzzle.isPressuring && PressureDetours.CallReset(puzzle, op != Op.Idle, op == Op.ResetOver))
                        MelonLogger.Msg($"[pressure] applied {op} on {item.Key}");
                    break;
                case Op.Solved:
                    if (!replay && !puzzle.isUnlocked)
                    {
                        puzzle.holdTimer = puzzle.requiredHoldTime;
                        puzzle.SolvePuzzle();
                    }
                    else
                    {
                        if (!puzzle.isUnlocked) puzzle.UnlockByLoadGame();
                        else ApplyUnlockOffCalls(puzzle);
                        puzzle.hasSolved = true;
                        if (puzzle.loweringObject != null)
                            puzzle.loweringObject.localPosition = puzzle.loweredLocalPosition;
                    }
                    MelonLogger.Msg($"[pressure] solved {item.Key}");
                    break;
            }
        }

        // Already unlocked by the save, then the replayed pump press switched things on again (pump sound). Only the "off" calls:
        // the "on" ones would arm the ambush a second time.
        private static void ApplyUnlockOffCalls(PressurePuzzleLock puzzle)
        {
            var calls = puzzle.onUnlock?.m_PersistentCalls?.m_Calls;
            for (int i = 0; calls != null && i < calls.Count; i++)
            {
                var call = calls[i];
                if (call?.m_MethodName != nameof(GameObject.SetActive) || call.m_Arguments?.m_BoolArgument != false) continue;
                var target = call.m_Target?.TryCast<GameObject>();
                if (target != null) target.SetActive(false);
            }
        }

        private static InteractionObject FindPump(PressurePuzzleLock puzzle)
        {
            foreach (var io in UnityEngine.Object.FindObjectsOfType<InteractionObject>(true))
            {
                if (!InLocalScene(io) || io.objectType != InteractionObject.ObjectType.puzzleSwitch) continue;
                var calls = io.onStateChangedEvent?.m_PersistentCalls?.m_Calls;
                for (int i = 0; calls != null && i < calls.Count; i++)
                {
                    var call = calls[i];
                    if (call?.m_MethodName == nameof(PressurePuzzleLock.StartPressurize)
                        && call.m_Target?.TryCast<PressurePuzzleLock>() == puzzle) return io;
                }
            }
            return null;
        }

        internal static void AddEntries(List<ChangeLog.Entry> list)
        {
            if (IsDisabled || !CoopNet.IsHost) return;
            try
            {
                EnsureTracked();
                foreach (var item in Locks)
                {
                    var puzzle = item.Puzzle;
                    if (puzzle == null || (!puzzle.hasSolved && !puzzle.isPressuring)) continue;
                    if (puzzle.isPressuring)
                    {
                        var pump = FindPump(puzzle);
                        string key = WorldSync.KeyOf(pump);
                        if (!string.IsNullOrEmpty(key))
                            list.Add(new ChangeLog.Entry
                            {
                                Type = ChangeLog.TypeWorld, Key = key, Kind = (byte)WorldSync.Kind.PuzzleSwitch,
                                State = pump.maxStates <= 1 ? WorldSync.PlainStep : pump.currentState
                            });
                    }
                    list.Add(new ChangeLog.Entry
                    {
                        Type = ChangeLog.TypeWorld, Key = item.Key, Kind = (byte)WorldSync.Kind.Pressure,
                        State = Pack(puzzle, puzzle.hasSolved ? Op.Solved : Op.Run)
                    });
                }
            }
            catch (Exception e) { LogErrorOnce(nameof(AddEntries), e); }
        }

        internal static List<object> Bench(float? pressure, float? hold)
        {
            EnsureTracked();
            var rows = new List<object>();
            foreach (var item in Locks)
            {
                var puzzle = item.Puzzle;
                if (puzzle == null) continue;
                if (pressure.HasValue) puzzle.currentPressure = pressure.Value;
                if (hold.HasValue) puzzle.holdTimer = hold.Value;
                rows.Add(new Dictionary<string, object>
                {
                    ["key"] = item.Key, ["pressure"] = puzzle.currentPressure, ["start"] = puzzle.startPressure,
                    ["max"] = puzzle.maxPressure, ["min"] = puzzle.minSafePressure, ["rate"] = puzzle.pressureIncreaseRate,
                    ["decrease"] = puzzle.pressureDecreaseAmount, ["hold"] = puzzle.holdTimer, ["required"] = puzzle.requiredHoldTime,
                    ["pressuring"] = puzzle.isPressuring, ["resetting"] = puzzle.isResetting, ["solved"] = puzzle.hasSolved,
                    ["unlocked"] = puzzle.isUnlocked, ["guarded"] = Guarded(puzzle), ["sent"] = item.Sent,
                    ["received"] = item.Received, ["blocked"] = item.Blocked,
                });
            }
            return rows;
        }
    }
}
