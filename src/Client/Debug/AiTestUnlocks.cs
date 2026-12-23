using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Sync;

namespace IronBlightMP.Debugging
{
    internal static unsafe partial class AiTest
    {
        private static Dictionary<string, object> CmdUnlocks()
        {
            var result = UnlockSync.BenchState();
            var copies = new List<Dictionary<string, object>>();
            foreach (var io in SceneAll<InteractionObject>())
            {
                if (!UnlockSync.TryDescribe(io, out byte kind, out int value)) continue;
                var go = io.gameObject;
                copies.Add(new Dictionary<string, object>
                {
                    ["id"] = LootSync.GuidOf(go), ["name"] = UnlockSync.ItemName(io, kind, value),
                    ["kind"] = (int)kind, ["value"] = UnlockSync.EnumName(kind, value),
                    ["active"] = go.activeInHierarchy, ["self"] = go.activeSelf,
                    ["layer"] = go.layer, ["pos"] = EV(go.transform.position),
                });
            }
            result["copies"] = copies;
            return result;
        }

        private static Dictionary<string, object> CmdEndingCures(Args args)
        {
            var (ending, file) = Hooks.CureDetours.BenchRead();
            List<string> Names(Il2CppSystem.Collections.Generic.List<InteractionObject.CureType> l)
            {
                var n = new List<string>();
                for (int i = 0; i < l.Count; i++) n.Add(l[i].ToString());
                n.Sort(StringComparer.Ordinal);
                return n;
            }
            var shown = new List<string>();
            foreach (var m in SceneAll<MultipleEndingObjectManager>())
            {
                void Add(string label, Il2CppSystem.Collections.Generic.List<UnityEngine.GameObject> l)
                { for (int i = 0; l != null && i < l.Count; i++) if (l[i] != null && l[i].activeSelf) shown.Add(label + "/" + l[i].name); }
                Add("cure", m.cureObjects); Add("halfCure", m.halfCureObjects); Add("mercy", m.mercyObjects); Add("cant", m.cantObjects);
                Add("zombified", m.zombifiedObjects); Add("speedrun", m.speedrunObjects); Add("tooLate", m.tooLateObjects);
            }
            return new Dictionary<string, object> { ["ending"] = Names(ending), ["file"] = Names(file), ["shown"] = shown };
        }

        private static Dictionary<string, object> CmdPlaytime(Args args)
        {
            if (args.TryFloat("v", out float v)) SaveSystem.totalPlayTimeSeconds = v;
            return PlaytimeSync.Bench();
        }

        /// <summary>Switch the parent of a world copy on or off on this machine, as area streaming does.</summary>
        private static Dictionary<string, object> CmdUnlockWake(Args args)
        {
            var parent = FindIo(args.ReqStr("id")).transform.parent;
            if (parent == null) throw new InvalidOperationException("that copy has no parent");
            parent.gameObject.SetActive(args.ReqBool("on"));
            return new Dictionary<string, object> { ["parent"] = parent.name, ["on"] = parent.gameObject.activeSelf };
        }

        private static Dictionary<string, object> CmdUnlockGive(Args args)
        {
            if (!byte.TryParse(args.ReqStr("kind"), out byte kind))
                throw new ArgumentException("expected kind=1|2");
            bool added = UnlockSync.BenchGive(kind, args.ReqStr("value"));
            var result = UnlockSync.BenchState();
            result["added"] = added;
            return result;
        }
    }
}
