using System;
using System.Collections.Generic;
using System.Linq;
using Il2Cpp;
using UnityEngine;
using IronBlightMP.Sync;

namespace IronBlightMP.Debugging
{
    /// <summary>Scripted event trigger bench: list NPCEventTriggers with what each entry switches, and walk the player into one.</summary>
    internal static unsafe partial class AiTest
    {
        private static string PathOf(Transform t)
        {
            string s = t.name;
            for (var p = t.parent; p != null; p = p.parent) s = p.name + "/" + s;
            return s;
        }

        // Component type counts below an object; plain geometry is left out, colliders and spawners are what matter.
        private static string Parts(GameObject go)
        {
            var n = new SortedDictionary<string, int>();
            foreach (var c in go.GetComponentsInChildren<Component>(true))
            {
                if (c == null) continue;
                string k = c.GetIl2CppType().Name;
                if (k == "Transform" || k == "MeshFilter" || k == "LODGroup") continue;
                n.TryGetValue(k, out int x); n[k] = x + 1;
            }
            return string.Join(" ", n.Select(e => e.Key + "=" + e.Value));
        }

        // triggers [full=1] [name=<part>]: full adds the target's components and the area-streaming triggers that own it.
        private static Dictionary<string, object> CmdTriggers(Args args)
        {
            bool full = args.Bool("full", false);
            string want = args.Str("name");
            var owners = new Dictionary<int, List<string>>();
            if (full)
                foreach (var toa in SceneAll<TriggerObjectActivator>())
                    foreach (var list in new[] { toa.objectsToActivate, toa.objectsToDeactivate })
                        for (int i = 0; list != null && i < list.Count; i++)
                        {
                            if (list[i] == null) continue;
                            int id = list[i].GetInstanceID();
                            if (!owners.TryGetValue(id, out var l)) owners[id] = l = new List<string>();
                            l.Add(toa.name + (toa.triggerOnce ? "(once)" : ""));
                        }
            var rows = new List<object>();
            foreach (var t in SceneAll<NPCEventTrigger>())
            {
                if (want != null && t.name.IndexOf(want, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var ev = new List<object>();
                for (int i = 0; t.events != null && i < t.events.Count; i++)
                {
                    var e = t.events[i];
                    if (e == null) continue;
                    var d = new Dictionary<string, object> { ["i"] = i, ["type"] = e.eventType.ToString(), ["wait"] = e.waitAfterSFX };
                    if (!string.IsNullOrEmpty(e.eventSFX)) d["sfx"] = e.eventSFX;
                    var go = e.objectToActivate;
                    if (e.eventType == NPCEventTrigger.EventType.objectActivate && go != null)
                    {
                        d["target"] = PathOf(go.transform); d["to"] = e.isActivate; d["on"] = go.activeSelf; d["inHierarchy"] = go.activeInHierarchy;
                        if (full)
                        {
                            d["saved"] = go.GetComponent<ObjectStateSave>() != null;
                            d["parts"] = Parts(go);
                            if (owners.TryGetValue(go.GetInstanceID(), out var l)) d["streamedBy"] = string.Join(" | ", l.Distinct().Take(6));
                        }
                    }
                    if (e.eventType == NPCEventTrigger.EventType.destructible && e.destructibleEventDatas != null)
                    {
                        var l = new List<string>();
                        for (int j = 0; j < e.destructibleEventDatas.Count; j++)
                        {
                            var x = e.destructibleEventDatas[j]; var o = x?.damageableObject;
                            l.Add(o == null ? "null" : $"{PathOf(o.transform)} hp={o.health} on={o.gameObject.activeInHierarchy} delay={x.dieDelay} item={o.isSpawnItem} npc={o.npc != null}");
                        }
                        d["destroys"] = l;
                    }
                    if (e.eventType == NPCEventTrigger.EventType.doorBreakState && e.door != null)
                        d["door"] = $"{PathOf(e.door.transform)} break={e.isBreakDoor} open={e.door.isDoorOpen} broken={e.door.isBroken} breakOnClose={e.door.isBreakOnClose}";
                    ev.Add(d);
                }
                rows.Add(new Dictionary<string, object>
                {
                    ["key"] = TriggerSync.KeyOf(t), ["name"] = t.name, ["pos"] = EV(t.transform.position), ["done"] = t.hasTriggered, ["multi"] = t.triggerMultipleTimes,
                    ["hard"] = t.hardSpawnCheck, ["active"] = t.gameObject.activeInHierarchy, ["events"] = ev,
                });
            }
            return new Dictionary<string, object> { ["triggers"] = rows };
        }

        // The local player's own collider enters it, through the game's OnTriggerEnter (tag and already-triggered checks included).
        private static Dictionary<string, object> CmdTriggerEnter(Args args)
        {
            string key = args.ReqStr("key");
            var cc = Player.instance?.GetComponent<CharacterController>() ?? throw new InvalidOperationException("no local player");
            foreach (var t in SceneAll<NPCEventTrigger>())
            {
                if (TriggerSync.KeyOf(t) != key) continue;
                if (args.Bool("wake", false))
                    for (var p = t.transform; p != null; p = p.parent) if (!p.gameObject.activeSelf) p.gameObject.SetActive(true);
                bool before = t.hasTriggered;
                t.OnTriggerEnter(cc);
                return new Dictionary<string, object> { ["name"] = t.name, ["doneBefore"] = before, ["done"] = t.hasTriggered, ["active"] = t.gameObject.activeInHierarchy };
            }
            throw new ArgumentException($"no trigger with key '{key}'");
        }
    }
}
