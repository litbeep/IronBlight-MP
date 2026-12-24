using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Sync;
using UnityEngine;

namespace IronBlightMP.Debugging
{
    internal static partial class AiTest
    {
        // savepoints [area=<guid> on=0|1]: every save trigger of the level (sleeping ones too), the save counter of this machine's folder and
        // SavePointSync. area = switch the parent of that one off or on, as streaming does.
        private static Dictionary<string, object> CmdSavePoints(Args args)
        {
            if (args.Has("area"))
                foreach (var t in SceneAll<TriggerObjectActivator>())
                    if (t.isSaveTrigger && t.GetComponent<ObjectStateSave>()?.GetGuid() == args.ReqStr("area")) t.transform.parent.gameObject.SetActive(args.Bool("on", true));
            var points = new List<object>();
            var me = Player.instance?.GetComponent<CharacterController>();
            foreach (var t in SceneAll<TriggerObjectActivator>())
            {
                if (!t.isSaveTrigger) continue;
                var box = t.GetComponent<Collider>();
                var oss = t.GetComponent<ObjectStateSave>();
                points.Add(new Dictionary<string, object>
                {
                    ["key"] = SavePointSync.KeyOf(t), ["name"] = t.name, ["pos"] = EV(t.transform.position), ["once"] = t.triggerOnce, ["used"] = t.hasTriggered,
                    ["on"] = t.gameObject.activeSelf, ["awake"] = t.gameObject.activeInHierarchy, ["box"] = box != null && box.enabled,
                    ["center"] = box != null ? EV(box.bounds.center) : null, ["size"] = box != null ? EV(box.bounds.size) : null,
                    ["saved"] = oss != null ? oss.GetGuid() : null, ["inside"] = me != null && box != null && box.bounds.Intersects(me.bounds),
                });
            }
            string index = null;
            try { index = System.IO.File.ReadAllText(SaveSystem.saveIndexPath); } catch { }
            return new Dictionary<string, object>
            {
                ["points"] = points, ["index"] = index, ["lastSaveAgo"] = Time.realtimeSinceStartup - SaveSync.LastSaveAt, ["sync"] = SavePointSync.Bench(),
            };
        }
    }
}
