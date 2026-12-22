using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Sync;
using UnityEngine;

namespace IronBlightMP.Debugging
{
    /// <summary>Random loot zone bench (ItemSpawnTrigger): list zones and the items they made, walk the player into one.</summary>
    internal static unsafe partial class AiTest
    {
        // lootzones [pool=1]: every zone in the scene and every runtime-spawned item; pool = the prefabs a zone can roll.
        private static Dictionary<string, object> CmdLootZones(Args args)
        {
            var zones = new List<object>();
            int on = 0;
            var me = Player.instance?.GetComponent<CharacterController>();
            foreach (var z in SceneAll<ItemSpawnTrigger>())
            {
                if (z.gameObject.activeSelf) on++;
                var box = z.GetComponent<Collider>();
                zones.Add(new Dictionary<string, object>
                {
                    ["name"] = z.name, ["on"] = z.gameObject.activeSelf, ["awake"] = z.gameObject.activeInHierarchy, ["pos"] = EV(z.transform.position),
                    ["scene"] = z.gameObject.scene.name, ["points"] = z.spawnPoints != null ? z.spawnPoints.Count : 0,
                    ["inside"] = me != null && box != null && box.bounds.Intersects(me.bounds),
                });
            }
            var items = new List<object>();
            var untagged = new List<string>();
            const string cloneSuffix = "(Clone)";
            foreach (var o in SceneAll<ObjectStateSave>())
            {
                string guid = o.GetGuid();
                string name = o.name;
                if (o.wasSpawnedAtRuntime)
                    items.Add(new Dictionary<string, object>
                    {
                        ["guid"] = guid, ["name"] = name, ["prefab"] = o.prefabName, ["type"] = (int)o.saveObjectType, ["on"] = o.gameObject.activeSelf,
                        ["awake"] = o.gameObject.activeInHierarchy, ["pos"] = EV(o.transform.position), ["scene"] = o.gameObject.scene.name,
                    });
                if (o.gameObject.activeInHierarchy && o.transform.parent == null && (int)o.saveObjectType == 2 &&
                    string.IsNullOrEmpty(guid) && name.EndsWith(cloneSuffix, StringComparison.Ordinal) &&
                    LootZoneSync.FindPrefab(name.Substring(0, name.Length - cloneSuffix.Length)) != null)
                    untagged.Add(name);
            }
            var d = new Dictionary<string, object>
            {
                ["n"] = zones.Count, ["on"] = on, ["zones"] = zones, ["items"] = items,
                ["sync"] = LootZoneSync.Bench(), ["untagged"] = untagged,
            };
            if (args.Bool("pool", false))
            {
                var pool = new List<string>();
                var list = ItemSpawnManager.instance?.itemPrefabPool;
                for (int i = 0; list != null && i < list.Count; i++)
                {
                    var go = list[i];
                    if (go == null) { pool.Add("null"); continue; }
                    var o = go.GetComponent<ObjectStateSave>();
                    var io = go.GetComponentInChildren<InteractionObject>(true);
                    pool.Add($"{go.name} on={go.activeSelf} oss={(o == null ? "none" : $"{(int)o.saveObjectType} runtime={o.wasSpawnedAtRuntime} guid='{o.GetGuid()}' noPos={o.dontSavePositionRotation}")} io={(io == null ? "none" : $"{io.objectType} ammo={io.ammoCount} own={io.gameObject == go}")}");
                }
                d["pool"] = pool;
            }
            return d;
        }

        private static Dictionary<string, object> CmdLootZoneEnter(Args args)
        {
            string name = args.ReqStr("name");
            foreach (var z in SceneAll<ItemSpawnTrigger>())
            {
                if (z.name != name) continue;
                bool before = z.gameObject.activeSelf;
                if (!z.gameObject.activeInHierarchy)
                    return new Dictionary<string, object> { ["name"] = name, ["onBefore"] = before, ["on"] = before, ["skipped"] = true };
                var cc = Player.instance?.GetComponent<CharacterController>() ?? throw new InvalidOperationException("no local player");
                float previous = LootZoneSync.BenchHealth;
                LootZoneSync.BenchHealth = args.Float("health", previous);
                var prefab = args.Has("item") ? LootZoneSync.FindPrefab(args.Str("item")) : null;
                var point = z.spawnPoints != null && z.spawnPoints.Count > 0 ? z.spawnPoints[0] : null;
                try
                {
                    z.OnTriggerEnter(cc);
                    // The game often rolls nothing: item= adds one at the first point, as if it had been rolled.
                    if (prefab != null && point != null && !z.gameObject.activeSelf) UnityEngine.Object.Instantiate(prefab, point.position, point.rotation);
                }
                finally
                {
                    LootZoneSync.BenchHealth = previous;
                    LootZoneSync.RestoreHealth();
                }
                return new Dictionary<string, object> { ["name"] = name, ["onBefore"] = before, ["on"] = z.gameObject.activeSelf };
            }
            throw new ArgumentException($"no loot zone '{name}'");
        }

        private static Dictionary<string, object> CmdLootZoneSet(Args args)
        {
            bool all = args.Bool("all", false);
            string name = all ? null : args.ReqStr("name");
            bool on = args.ReqBool("on");
            int count = 0;
            foreach (var z in SceneAll<ItemSpawnTrigger>())
            {
                if (!all && z.name != name) continue;
                z.gameObject.SetActive(on);
                count++;
            }
            if (!all && count == 0) throw new ArgumentException($"no loot zone '{name}'");
            return new Dictionary<string, object> { ["n"] = count, ["on"] = on };
        }

        private static Dictionary<string, object> CmdLootZoneRoll(Args args)
        {
            LootZoneSync.BenchHealth = args.ReqFloat("health");
            return new Dictionary<string, object> { ["health"] = LootZoneSync.BenchHealth };
        }

        // newcampaign: the host starts a New Campaign from wherever it is and pulls the client in, as the lobby button does.
        private static Dictionary<string, object> CmdNewCampaign(Args args)
        {
            var menu = MainMenu.instance ?? throw new InvalidOperationException("no MainMenu");
            SaveSync.HostPullPeerWhenInGame();
            menu.OnNewGame();
            return new Dictionary<string, object> { ["called"] = true };
        }
    }
}
