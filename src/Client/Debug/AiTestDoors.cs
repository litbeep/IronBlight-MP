using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;
using IronBlightMP.Sync;

namespace IronBlightMP.Debugging
{
    // Bench commands for doors and puzzle locks, sleeping (streamed out) copies included.
    internal static partial class AiTest
    {
        private static string SleepRoot(Transform t)
        {
            string off = null;
            for (var p = t; p != null; p = p.parent) if (!p.gameObject.activeSelf) off = p.name;
            return off;
        }

        // Objects the area-streaming triggers switch, by instance id.
        private static HashSet<int> StreamedObjects()
        {
            var ids = new HashSet<int>();
            foreach (var toa in SceneAll<TriggerObjectActivator>())
                foreach (var list in new[] { toa.objectsToActivate, toa.objectsToDeactivate })
                    for (int i = 0; list != null && i < list.Count; i++) if (list[i] != null) ids.Add(list[i].GetInstanceID());
            return ids;
        }

        private static string StreamedBy(Transform t, HashSet<int> ids)
        {
            for (var p = t; p != null; p = p.parent) if (ids.Contains(p.gameObject.GetInstanceID())) return p.name;
            return null;
        }

        // Where the parts of an animated lock are now (sum over its transforms), to compare two copies.
        private static float Pose(Animator a)
        {
            float sum = 0f;
            foreach (var t in a.GetComponentsInChildren<Transform>(true)) { var p = t.localPosition; var q = t.localEulerAngles; sum += p.x + p.y + p.z + Mathf.Sin(q.x * Mathf.Deg2Rad) + Mathf.Sin(q.y * Mathf.Deg2Rad) + Mathf.Sin(q.z * Mathf.Deg2Rad); }
            return Mathf.Round(sum * 1000f) / 1000f;
        }

        // doors [name=<part>]: every door of this scene.
        private static Dictionary<string, object> CmdDoors(Args args)
        {
            string name = args.Str("name");
            var streamed = StreamedObjects();
            var list = new List<object>();
            foreach (var io in SceneAll<InteractionObject>())
            {
                if (io.objectType != InteractionObject.ObjectType.Door) continue;
                if (name != null && io.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) continue;
                list.Add(new Dictionary<string, object>
                {
                    ["key"] = WorldSync.KeyOf(io), ["name"] = io.name, ["pos"] = EV(io.transform.position),
                    ["awake"] = io.gameObject.activeInHierarchy, ["self"] = io.gameObject.activeSelf, ["off"] = SleepRoot(io.transform), ["streamed"] = StreamedBy(io.transform, streamed),
                    ["started"] = io.originalPos != Vector3.zero, ["enabled"] = io.enabled, ["open"] = io.isDoorOpen, ["openAtStart"] = io.isOpenAtStart, ["onlyOpen"] = io.isOnlyOpen,
                    ["locked"] = io.isLocked, ["sealed"] = io.isSealed, ["anim"] = io.isAnimating, ["elevator"] = io.isElevatorDoor,
                    ["yaw"] = io.targetObject != null ? F(io.targetObject.eulerAngles.y) : null,
                    ["yaw2"] = io.secondDoor != null ? F(io.secondDoor.eulerAngles.y) : null,
                    ["openObj"] = io.doorOpenObject != null ? io.doorOpenObject.activeSelf : null,
                    ["closedObj"] = io.doorClosedObject != null ? io.doorClosedObject.activeSelf : null,
                });
            }
            // Save guids that lead to two different objects or locks here: a lookup by guid could then pick the wrong one.
            var first = new Dictionary<string, int>(); var twice = new List<object>();
            foreach (var oss in SceneAll<ObjectStateSave>())
            {
                if (string.IsNullOrEmpty(oss.GetGuid())) continue;   // spawned at runtime
                var io = oss.interactionObject ?? oss.GetComponent<InteractionObject>();
                foreach (var (tag, id) in new[] { ("io:", io != null ? io.GetInstanceID() : 0), ("lock:", oss.puzzleLock != null ? oss.puzzleLock.GetInstanceID() : 0) })
                    if (id != 0 && !first.TryAdd(tag + oss.GetGuid(), id) && first[tag + oss.GetGuid()] != id) twice.Add(tag + oss.GetGuid() + " " + oss.name);
            }
            return new Dictionary<string, object> { ["doors"] = list, ["sharedGuids"] = twice };
        }

        // doorlocks: every puzzle lock of this scene, with what opening it switches.
        private static Dictionary<string, object> CmdDoorLocks(Args args)
        {
            var streamed = StreamedObjects();
            var list = new List<object>();
            foreach (var pl in SceneAll<PuzzleLock>())
            {
                var oss = pl.GetComponent<ObjectStateSave>() ?? pl.GetComponentInParent<ObjectStateSave>(true) ?? pl.GetComponentInChildren<ObjectStateSave>(true);
                var calls = new List<object>();
                var pc = pl.onUnlock?.m_PersistentCalls?.m_Calls;
                for (int i = 0; pc != null && i < pc.Count; i++)
                {
                    var c = pc[i];
                    var go = c?.m_Target?.TryCast<GameObject>() ?? c?.m_Target?.TryCast<Component>()?.gameObject;
                    calls.Add($"{(go != null ? go.name : "null")}{(go != null && !go.activeInHierarchy ? "(off)" : "")}:{c?.m_Target?.GetIl2CppType().Name}.{c?.m_MethodName}({c?.m_Arguments?.m_BoolArgument})={(go != null && go.activeSelf ? 1 : 0)}");
                }
                list.Add(new Dictionary<string, object>
                {
                    ["key"] = oss != null ? oss.GetGuid() : null, ["path"] = WorldSync.PathKeyOf(pl.transform), ["mapped"] = oss != null && oss.puzzleLock != null && oss.puzzleLock.GetInstanceID() == pl.GetInstanceID(),
                    ["name"] = pl.name, ["kind"] = pl.GetIl2CppType().Name, ["pos"] = EV(pl.transform.position), ["awake"] = pl.gameObject.activeInHierarchy, ["self"] = pl.gameObject.activeSelf,
                    ["off"] = SleepRoot(pl.transform), ["streamed"] = StreamedBy(pl.transform, streamed), ["unlocked"] = pl.isUnlocked, ["layer"] = pl.gameObject.layer, ["keys"] = pl.keyTypes != null ? pl.keyTypes.Count : 0,
                    ["door"] = pl.door != null ? WorldSync.KeyOf(pl.door) : null, ["doorLocked"] = pl.door != null ? pl.door.isLocked : null,
                    ["animator"] = pl.animator != null, ["keepAnim"] = pl.animator != null ? pl.animator.keepAnimatorStateOnDisable : null, ["animOn"] = pl.animator != null ? pl.animator.enabled : null,
                    ["pose"] = pl.animator != null ? Pose(pl.animator) : null, ["ownSave"] = pl.GetComponent<ObjectStateSave>() != null, ["calls"] = calls,
                });
            }
            return new Dictionary<string, object> { ["locks"] = list };
        }

        // areawake key=<guid|path key> on=0|1: switch the area around that door or lock off or on, as streaming does.
        private static Dictionary<string, object> CmdAreaWake(Args args)
        {
            string key = args.ReqStr("key");
            Transform t = null;
            foreach (var io in SceneAll<InteractionObject>()) if (WorldSync.PathKeyOf(io.transform) == key || WorldSync.KeyOf(io) == key) { t = io.transform; break; }
            if (t == null) foreach (var pl in SceneAll<PuzzleLock>()) if (WorldSync.PathKeyOf(pl.transform) == key || LootSync.GuidOf(pl.gameObject) == key) { t = pl.transform; break; }
            if (t == null) throw new ArgumentException($"nothing with key '{key}'");
            var area = t.parent != null ? t.parent : t;   // a root object can only be switched off itself
            if (args.ReqBool("on")) { for (var p = area; p != null; p = p.parent) if (!p.gameObject.activeSelf) p.gameObject.SetActive(true); }
            else area.gameObject.SetActive(false);
            return new Dictionary<string, object> { ["name"] = t.name, ["parent"] = area.name, ["awake"] = t.gameObject.activeInHierarchy };
        }
    }
}
