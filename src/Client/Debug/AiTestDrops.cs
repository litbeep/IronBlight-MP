using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using UnityEngine;

namespace IronBlightMP.Debugging
{
    /// <summary>Dropped items and enemy loot bench: list both, drop an item the way the inventory does.</summary>
    internal static unsafe partial class AiTest
    {
        private static Dictionary<string, object> DropRow(GameObject go)
        {
            if (go == null) return null;
            var io = go.GetComponent<InteractionObject>() ?? go.GetComponentInChildren<InteractionObject>(true);
            var oss = go.GetComponent<ObjectStateSave>() ?? go.GetComponentInChildren<ObjectStateSave>(true);
            return new Dictionary<string, object>
            {
                ["name"] = go.name, ["on"] = go.activeSelf, ["awake"] = go.activeInHierarchy, ["pos"] = EV(go.transform.position),
                ["parent"] = go.transform.parent != null ? go.transform.parent.name : null, ["scene"] = go.scene.name,
                ["guid"] = oss == null ? "none" : oss.GetGuid(), ["ossOwn"] = oss != null && oss.gameObject == go,
                ["runtime"] = oss != null && oss.wasSpawnedAtRuntime, ["prefab"] = oss != null ? oss.prefabName : null,
                ["type"] = io != null ? io.objectType.ToString() : null, ["item"] = io != null && io.item != null ? io.item.itemName : null,
                ["ammo"] = io != null ? io.ammoCount : -1, ["layer"] = go.layer, ["iid"] = go.GetInstanceID(),
            };
        }

        // drops [id=<npc>] [dead=1] [rate=0..1] [prefabs=1]: the loot each enemy carries (one of the list is switched on when it dies), and every runtime item.
        private static Dictionary<string, object> CmdDrops(Args args)
        {
            string only = args.Str("id", null);
            bool deadOnly = args.Bool("dead", false);
            var npcs = new List<object>();
            foreach (var n in SceneAll<NPC>())
            {
                if (only != null && NpcId(n) != only) continue;
                bool dead = SafeIsDead(n);
                if (args.Has("rate")) n.dropRate = args.Float("rate", 0f);
                if (deadOnly && !dead) continue;
                var list = new List<object>();
                for (int i = 0; n.itemDropList != null && i < n.itemDropList.Count; i++) list.Add(DropRow(n.itemDropList[i]));
                var morphine = EnemyLoot.MorphineOf(n);
                if (list.Count == 0 && morphine == null) continue;
                npcs.Add(new Dictionary<string, object>
                {
                    ["id"] = NpcId(n), ["name"] = n.name, ["variant"] = n.npcVariant.ToString(), ["dead"] = dead, ["rate"] = n.dropRate,
                    ["pos"] = EV(n.transform.position), ["list"] = list, ["morphine"] = DropRow(morphine),
                });
            }
            var items = new List<object>();
            foreach (var o in SceneAll<ObjectStateSave>())
                if (o.wasSpawnedAtRuntime) items.Add(DropRow(o.gameObject));
            if (args.Bool("prefabs", false))
            {
                var kinds = new Dictionary<string, object>();
                foreach (var s in SceneAll<NPCSpawner>())
                {
                    var n = s.npcPrefab != null ? s.npcPrefab.GetComponentInChildren<NPC>(true) : null;
                    if (n == null || kinds.ContainsKey(s.npcPrefab.name)) continue;
                    var names = new List<string>();
                    for (int i = 0; n.itemDropList != null && i < n.itemDropList.Count; i++) names.Add(n.itemDropList[i] != null ? n.itemDropList[i].name + (LootZoneSync.FindPrefab(n.itemDropList[i].name) != null ? "" : " (not in pool)") : "null");
                    var m = n.soldierMophineDrop;
                    string morphine = "-";
                    if (m != null)
                    {
                        string pool = LootZoneSync.FindPrefab(m.name) != null ? "" : " (not in pool)";
                        var parent = m.transform.parent;
                        morphine = $"{m.name}{pool} oss={m.GetComponent<ObjectStateSave>() != null} parent={(parent != null ? parent.name : "-")} layer={m.layer}";
                    }
                    kinds[s.npcPrefab.name] = $"rate={n.dropRate} drops=[{string.Join(", ", names)}] morphine={morphine}";
                }
                return new Dictionary<string, object>
                {
                    ["kinds"] = kinds, ["sync"] = DropSync.Bench(), ["loot"] = EnemyLoot.Bench(), ["low"] = PlayerSync.AnyTeammateLow(),
                };
            }
            return new Dictionary<string, object>
            {
                ["difficulty"] = SaveSystem.currentDifficulty.ToString(), ["npcs"] = npcs, ["items"] = items, ["sync"] = DropSync.Bench(),
                ["loot"] = EnemyLoot.Bench(), ["low"] = PlayerSync.AnyTeammateLow(),
            };
        }

        private static Dictionary<string, object> CmdPickupPacket(Args args)
        {
            string guid = args.ReqStr("guid");
            int round = args.Int("round", -1);
            CoopNet.SendItemPickup(guid, round: round);
            return new Dictionary<string, object> { ["guid"] = guid, ["round"] = round == -1 ? SaveSync.WorldRound : round };
        }

        // myhp v=N: this player's health as is, no damage path. bagforget item=<name>: take it out of the bag without a drop.
        private static Dictionary<string, object> CmdMyHp(Args args)
        {
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            if (args.Has("v")) p.health = args.Float("v", p.health);
            return new Dictionary<string, object> { ["health"] = p.health, ["base"] = p.baseHealth };
        }

        // droppkt guid=<id> item=<prefab>: announce a drop with this id without making the item here.
        private static Dictionary<string, object> CmdDropPacket(Args args)
        {
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            DropSync.BenchSend(args.ReqStr("guid"), args.ReqStr("item"), p.transform.position);
            return new Dictionary<string, object> { ["guid"] = args.ReqStr("guid") };
        }

        private static Dictionary<string, object> CmdBagForget(Args args)
        {
            string name = args.ReqStr("item");
            var items = PlayerInventory.instance.items;
            int n = 0;
            for (int i = items.Count - 1; i >= 0; i--)
                if (items[i] != null && items[i].itemName == name) { items.RemoveAt(i); n++; }
            return new Dictionary<string, object> { ["removed"] = n };
        }
        // dropitem item=<prefab> [ammo=N] [at=x,y,z]: ItemSpawnManager.SpawnItemInventoryDrop, where every inventory drop ends up.
        private delegate void SpawnDropBenchDel(IntPtr self, Vector3* pos, IntPtr name, int ammo, IntPtr mi);
        private static SpawnDropBenchDel _spawnDropBench;
        private static Dictionary<string, object> CmdDropItem(Args args)
        {
            var mgr = ItemSpawnManager.instance ?? throw new InvalidOperationException("no ItemSpawnManager");
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            if (_spawnDropBench == null)
            {
                var ptr = NativeHooks.ResolveNative(typeof(ItemSpawnManager), nameof(ItemSpawnManager.SpawnItemInventoryDrop),
                    new[] { typeof(Vector3), typeof(string), typeof(int) }, "ItemSpawnManager.SpawnItemInventoryDrop");
                if (ptr == IntPtr.Zero) throw new InvalidOperationException("SpawnItemInventoryDrop native ptr unavailable");
                _spawnDropBench = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<SpawnDropBenchDel>(ptr);
            }
            string item = args.ReqStr("item");
            Vector3 pos = args.Has("at") ? args.ReqVec3("at") : p.transform.position + p.transform.forward * 1.2f;
            _spawnDropBench(mgr.Pointer, &pos, Il2CppInterop.Runtime.IL2CPP.ManagedStringToIl2Cpp(item), args.Int("ammo", 0), IntPtr.Zero);
            return new Dictionary<string, object> { ["item"] = item, ["pos"] = EV(pos) };
        }
    }
}
