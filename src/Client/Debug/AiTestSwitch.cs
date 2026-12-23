using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;
using IronBlightMP.Sync;

namespace IronBlightMP.Debugging
{
    /// <summary>Switch / misc-toggle bench: list them with everything a press changes, and press one like the player does.</summary>
    internal static unsafe partial class AiTest
    {
        private static bool IsSwitch(InteractionObject io) => io.objectType == InteractionObject.ObjectType.puzzleSwitch;
        private static bool IsMisc(InteractionObject io) => io.objectType == InteractionObject.ObjectType.misc;

        // One character per object: 1 active, 0 inactive, - missing.
        private static string ActiveBits(GameObject first, Il2CppSystem.Collections.Generic.List<GameObject> rest)
        {
            string s = first == null ? "-" : first.activeSelf ? "1" : "0";
            if (rest != null) for (int i = 0; i < rest.Count; i++) s += rest[i] == null ? "-" : rest[i].activeSelf ? "1" : "0";
            return s;
        }

        // What the button's own event switches: "name=1|0" per GameObject target.
        private static string EventObjects(InteractionObject io)
        {
            var calls = io.onStateChangedEvent?.m_PersistentCalls?.m_Calls;
            var l = new List<string>();
            for (int i = 0; calls != null && i < calls.Count; i++)
            {
                var go = calls[i]?.m_Target?.TryCast<GameObject>();
                if (go != null) l.Add(go.name + "=" + (go.activeSelf ? "1" : "0"));
            }
            return string.Join(", ", l);
        }

        // Open a lock with its real key through the game's own TryUnlock (aiming at it does not work on a hidden desktop).
        private static Dictionary<string, object> CmdUnlock(Args args)
        {
            string id = args.ReqStr("id");
            foreach (var pl in SceneAll<PuzzleLock>())
            {
                if (LootSync.GuidOf(pl.gameObject) != id) continue;
                if (pl.keyTypes == null || pl.keyTypes.Count == 0) throw new InvalidOperationException("that lock takes no key");
                var want = (PuzzleKey.KeyType)System.Runtime.InteropServices.Marshal.ReadInt32(pl.keyTypes[0].Pointer, 24);   // interop misreads KeyValPair, see CmdLocks
                var h = PuzzleKeyHandler.instance ?? throw new InvalidOperationException("no PuzzleKeyHandler");
                foreach (var k in h.puzzleKeys)
                    if (k != null && k.keyType == want)
                    {
                        var before = h.currentKeyType;
                        h.currentKeyType = want;   // TryUnlock ends in ToggleKeys, which looks the selected key up
                        try { return new Dictionary<string, object> { ["name"] = pl.name, ["key"] = want.ToString(), ["result"] = pl.TryUnlock(k), ["unlocked"] = pl.isUnlocked }; }
                        finally { h.currentKeyType = before; h.isToggling = false; }
                    }
                throw new InvalidOperationException("no key asset for " + want);
            }
            throw new ArgumentException($"no lock with id '{id}'");
        }

        private static Dictionary<string, object> SwitchRow(InteractionObject io)
        {
            var d = new Dictionary<string, object>
            {
                ["key"] = WorldSync.KeyOf(io), ["name"] = io.name, ["type"] = io.objectType.ToString(), ["pos"] = EV(io.transform.position),
                ["active"] = io.gameObject.activeInHierarchy,
            };
            if (IsSwitch(io))
            {
                d["state"] = io.currentState; d["max"] = io.maxStates; d["default"] = io.defaultState;
                d["power"] = (io.isGeneratorActive ? "G" : "-") + (io.isPumpGaugeActive ? "P" : "-");
                d["objs"] = ActiveBits(null, io.stateObjects);
                d["fx"] = EventObjects(io);
                if (io.rotateObject != null) d["rot"] = EV(io.rotateObject.localEulerAngles);
            }
            else
            {
                d["on"] = ActiveBits(io.miscObjectToActivate, io.otherMiscObjectsToActivate);
                d["timer"] = io.miscTween != null; d["duration"] = io.miscInteractionDuration;
                d["onOff"] = io.isOnOff; d["interruptible"] = io.isInterruptable;
            }
            return d;
        }

        private static Dictionary<string, object> CmdSwitches(Args args)
        {
            float radius = args.TryFloat("radius", out float r) ? r : 1e9f;
            string type = args.Str("type"), key = args.Str("key");
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            var rows = new List<object>();
            foreach (var io in SceneAll<InteractionObject>())
            {
                if (!IsSwitch(io) && !IsMisc(io)) continue;
                if (type != null && io.objectType.ToString() != type) continue;
                if (Vector3.Distance(io.transform.position, p.transform.position) > radius) continue;
                var row = SwitchRow(io);
                if (key != null && (string)row["key"] != key) continue;
                rows.Add(row);
            }
            var locks = new List<object>();
            foreach (var l in SceneAll<SequentialPuzzleLock>())
                locks.Add($"{l.name} unlocked={l.isUnlocked} solved={l.hasSolved} preset={l.currentPresetIndex}/{(l.presets != null ? l.presets.Count : 0)} switches={(l.switches != null ? l.switches.Count : 0)} reset={l.resetOnWrongCombination} auto={l.isAutoCheck} active={l.gameObject.activeInHierarchy}");
            return new Dictionary<string, object> { ["switches"] = rows, ["locks"] = locks };
        }

        private static Dictionary<string, object> CmdPressure(Args args)
        {
            float? pressure = args.TryFloat("p", out float p) ? p : null;
            float? hold = args.TryFloat("hold", out float h) ? h : null;
            return new Dictionary<string, object> { ["locks"] = PressureSync.Bench(pressure, hold) };
        }

        private static Dictionary<string, object> CmdPunchCard(Args args)
        {
            if (args.Bool("pickup", false))
                Net.CoopNet.SendKeyItemPickup(PunchCardSync.CardGuid, 2, (int)PuzzleKey.KeyType.PunchCard, "Punch Card");
            return new Dictionary<string, object> { ["locks"] = PunchCardSync.Bench() };
        }

        private static Dictionary<string, object> CmdPress(Args args)
        {
            string key = args.ReqStr("key");
            int n = args.Int("n", 1);
            InteractionObject io = null;
            foreach (var c in SceneAll<InteractionObject>())
                if ((IsSwitch(c) || IsMisc(c)) && WorldSync.KeyOf(c) == key) { io = c; break; }
            if (io == null) throw new ArgumentException($"no switch/misc with key '{key}'");
            if (args.Bool("wake", false))   // switch its area on, as the story step would, on this peer only
                for (var t = io.transform; t != null; t = t.parent) if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
            for (int i = 0; i < n; i++) CallInteractObject(io);
            var d = SwitchRow(io); d["pressed"] = n;
            return d;
        }
    }
}
