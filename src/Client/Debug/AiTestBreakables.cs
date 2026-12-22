using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Debugging
{
    /// <summary>Breakables bench: list doors, planks and other DamageableObjects that are not enemies, and hit them.</summary>
    internal static unsafe partial class AiTest
    {
        // breakables [name=<part>] [all=1]: all adds rats/crows and objects that nothing happens to when they break.
        private static Dictionary<string, object> CmdBreakables(Args args)
        {
            string want = args.Str("name");
            bool all = args.Bool("all", false);
            var rows = new List<object>();
            foreach (var d in SceneAll<DamageableObject>())
            {
                if (d.npc != null || d.GetComponentInParent<NPC>(true) != null) continue;
                if (!all && (d.isCritter || d.objectToDestroy == null)) continue;
                if (want != null && d.name.IndexOf(want, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var target = d.objectToDestroy;
                string guid = Sync.BreakableSync.KeyOf(d);
                if (!all && d.GetComponentInParent<Bird>(true) != null) continue;
                var oss = d.GetComponentInParent<ObjectStateSave>(true);
                rows.Add(new Dictionary<string, object>
                {
                    ["key"] = Sync.WorldSync.PathKeyOf(d.transform), ["name"] = d.name, ["pos"] = EV(d.transform.position), ["center"] = d.col != null ? EV(d.col.bounds.center) : null, ["size"] = d.col != null ? EV(d.col.bounds.size) : null,
                    ["guid"] = guid, ["now"] = Sync.BreakableSync.BenchHealth(d), ["broken"] = Sync.BreakableSync.BenchHealth(d) < 0f, ["started"] = d.col != null, ["debrisDone"] = d.isDeathObjectsSpawned,
                    ["hp"] = d.health, ["base"] = d.baseHealth, ["mult"] = d.damageMult, ["armored"] = d.isArmored, ["door"] = d.isDoor,
                    ["on"] = target != null && target.activeSelf, ["awake"] = d.gameObject.activeInHierarchy,
                    ["target"] = target == null ? "-" : target == d.gameObject ? "self" : target.name,
                    ["save"] = oss == null ? "-" : $"{oss.saveObjectType} {(target != null && oss.gameObject == target ? "target" : oss.gameObject == d.gameObject ? "self" : "parent " + oss.name)}{(oss.damageableObject == d ? " mapped" : "")}",
                    ["puzzle"] = d.puzzleToDestroy != null, ["debris"] = d.objectsToSpawn != null ? d.objectsToSpawn.Count : 0, ["item"] = d.isSpawnItem,
                });
            }
            return new Dictionary<string, object> { ["breakables"] = rows };
        }

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private delegate void BreakableHitDel(IntPtr self, float damage, float penetration, byte isFirst, byte shake, byte isNonRandom, byte isMelee, byte isSilenced, IntPtr methodInfo);
        private static BreakableHitDel _breakableHit;

        private static DamageableObject FindBreakable(string key)
        {
            foreach (var d in SceneAll<DamageableObject>())
                if (Sync.BreakableSync.KeyOf(d) == key || Sync.WorldSync.PathKeyOf(d.transform) == key) return d;
            throw new ArgumentException($"no breakable with key '{key}'");
        }

        // breakhit key= [amount=10] [n=1] [random=0] [wake=1]: the game's TakeDamage as a kick or bullet calls it (n = pellets in one frame), our detour included.
        private static Dictionary<string, object> CmdBreakHit(Args args)
        {
            var d = FindBreakable(args.ReqStr("key"));
            if (_breakableHit == null)
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(DamageableObject), nameof(DamageableObject.TakeDamage),
                    new[] { typeof(float), typeof(float), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool) }, "DamageableObject.TakeDamage");
                if (ptr == IntPtr.Zero) throw new InvalidOperationException("TakeDamage native pointer unresolved");
                _breakableHit = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<BreakableHitDel>(ptr);
            }
            float before = d.health;
            int n = args.Int("n", 1);
            for (int i = 0; i < n; i++)
                _breakableHit(d.Pointer, args.Float("amount", 10f), 1f, (byte)(i == 0 ? 1 : 0), 0, (byte)(args.Bool("random", false) ? 0 : 1), 0, 0, IntPtr.Zero);
            return new Dictionary<string, object> { ["name"] = d.name, ["before"] = before, ["after"] = d.health };
        }

        // breakwake key= on=0|1: switch the first inactive parent (or the object's own area) on, or the parent off, as area streaming does.
        private static Dictionary<string, object> CmdBreakWake(Args args)
        {
            var d = FindBreakable(args.ReqStr("key"));
            bool on = args.Bool("on", true);
            if (on) { for (var p = d.transform.parent; p != null; p = p.parent) if (!p.gameObject.activeSelf) p.gameObject.SetActive(true); }
            else d.transform.parent.gameObject.SetActive(false);
            return new Dictionary<string, object> { ["name"] = d.name, ["awake"] = d.gameObject.activeInHierarchy, ["hp"] = d.health };
        }

        // doorattack id=<npc> key=: this machine's copy of that enemy swings at the door, from its animation event (NPCFootStep.OnDoorAttack).
        private static Dictionary<string, object> CmdDoorAttack(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            var d = FindBreakable(args.ReqStr("key"));
            var step = npc.GetComponentInChildren<NPCFootStep>(true) ?? throw new InvalidOperationException("no NPCFootStep");
            float before = d.health;
            npc.toAttackDoor = d;
            step.OnDoorAttack();
            return new Dictionary<string, object> { ["npc"] = npc.name, ["type"] = npc.npcVariant.ToString(), ["before"] = before, ["after"] = d.health, ["target"] = npc.toAttackDoor != null };
        }
    }
}
