using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Net;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// The tree that falls across the road in Prasnova ("Tree Fall") leaves no way around it: two players end up on different sides and
    /// neither can revive the other. In co-op it stays up. The event keeps its ambush and music; what belongs to the tree is taken out
    /// (the fall, the jump aside, the looks and the "I'm blocked off" line). A tree that already lies in an older save is put back up.
    /// Kill switch (set it on both sides): IBMP_NO_TREE_EDIT=1.
    /// </summary>
    internal static class TreeFall
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_TREE_EDIT") == "1";

        private const string Level = "Prasnova", TriggerKey = "e4215d9f", Dust = "DustExplosionEvent - Tree";

        private static bool _looked;               // once per level load
        private static int _removed, _nRaised;
        private static GameObject _fallen, _standing;

        internal static void OnWorldReset()
        {
            _looked = false;
            _removed = 0;
            _fallen = _standing = null;
        }

        internal static void Tick()
        {
            if (Disabled || !CoopNet.IsRunning || SceneSync.LocalScene != Level) return;
            try
            {
                if (!_looked)
                {
                    _looked = true;
                    Edit();
                }
                // Every frame: the game's restore of an older save switches it on some time after the scene is up.
                if (_fallen == null || !_fallen.activeSelf) return;
                _fallen.SetActive(false);
                if (_standing != null) _standing.SetActive(true);
                _nRaised++;
                MelonLogger.Msg("[tree] the fallen tree is back up");
            }
            catch (Exception e)
            {
                _fallen = null;
                MelonLogger.Warning("[tree] threw: " + e.Message);
            }
        }

        private static void Edit()
        {
            NPCEventTrigger trigger = null;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<NPCEventTrigger>(true))
                if (t.gameObject.scene.name == Level && TriggerSync.KeyOf(t) == TriggerKey) { trigger = t; break; }
            var events = trigger != null ? trigger.events : null;
            GameObject fallen = Target(events, "Fallen Tree"), standing = Target(events, "Standing Tree");
            if (fallen == null || standing == null)
            {
                MelonLogger.Warning("[tree] the 'Tree Fall' event is not as expected, the tree will fall");
                return;
            }
            var root = fallen.transform.parent;
            var keep = new Il2CppSystem.Collections.Generic.List<NPCEventTrigger.EventEntry>();
            for (int i = 0; i < events.Count; i++)
                if (events[i] != null && !AboutTheTree(trigger, root, events[i])) keep.Add(events[i]);
            _removed = events.Count - keep.Count;
            trigger.events = keep;
            _fallen = fallen;
            _standing = standing;
            MelonLogger.Msg($"[tree] stays up: {_removed} of {_removed + keep.Count} entries taken out of '{trigger.name}'");
        }

        private static GameObject Target(Il2CppSystem.Collections.Generic.List<NPCEventTrigger.EventEntry> events, string name)
        {
            for (int i = 0; events != null && i < events.Count; i++)
            {
                var go = events[i]?.objectToActivate;
                if (go != null && events[i].eventType == NPCEventTrigger.EventType.objectActivate && go.name == name) return go;
            }
            return null;
        }

        // Left over: the ambush, the two music tracks and the trigger switching itself off.
        private static bool AboutTheTree(NPCEventTrigger t, Transform root, NPCEventTrigger.EventEntry e)
        {
            if (e.eventType != NPCEventTrigger.EventType.objectActivate) return true;   // talk, looks, jump aside, holster, hand shake
            var go = e.objectToActivate;
            if (go == null || go == t.gameObject) return false;
            return go.transform.IsChildOf(root) || go.transform.IsChildOf(t.transform) || go.name == Dust;
        }

        internal static Dictionary<string, object> Bench() => new Dictionary<string, object>
        {
            ["disabled"] = Disabled, ["looked"] = _looked, ["removed"] = _removed, ["raised"] = _nRaised,
            ["fallen"] = _fallen != null ? _fallen.activeSelf : null, ["standing"] = _standing != null ? _standing.activeSelf : null,
        };
    }
}
