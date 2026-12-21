using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Il2Cpp;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.Runtime;
using UnityEngine;
using UnitySceneManager = UnityEngine.SceneManagement.SceneManager;

namespace IronBlightMP.Debugging
{
    /// <summary>Sync-audit helpers (bench only): a name map for IDA, and which stateful game objects a scene really holds.</summary>
    internal static unsafe partial class AiTest
    {
        // symdump path=<file>: "M <rva> <Type.Method/args>" and "F <Type.field> <offset>" lines for Assembly-CSharp and the
        // Unity modules game code calls into. A game update moves every address: dump again, never reuse an old file.
        private static Dictionary<string, object> CmdSymDump(Args args)
        {
            string path = args.ReqStr("path");
            long mod = 0;
            foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules)
                if (m.ModuleName == "GameAssembly.dll") mod = (long)m.BaseAddress;
            int methods = 0, fields = 0, skipped = 0;
            const BindingFlags Decl = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            using (var w = new StreamWriter(path))
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string an = asm.GetName().Name;
                    if (an != "Assembly-CSharp" && an != "UnityEngine.CoreModule" && an != "UnityEngine.PhysicsModule" && an != "UnityEngine.AnimationModule") continue;
                    Type[] types;
                    try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                    foreach (var t in types)
                    {
                        if (t.ContainsGenericParameters || !typeof(Il2CppObjectBase).IsAssignableFrom(t)) continue;
                        string tn = t.DeclaringType != null ? t.DeclaringType.Name + "." + t.Name : t.Name;
                        try { System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(t.TypeHandle); } catch { skipped++; continue; }
                        foreach (var mi in t.GetMethods(Decl).Cast<MethodBase>().Concat(t.GetConstructors(Decl)))
                        {
                            try
                            {
                                if (mi.ContainsGenericParameters) continue;
                                var f = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(mi);
                                if (f == null) continue;
                                var info = (IntPtr)f.GetValue(null);
                                if (info == IntPtr.Zero) continue;
                                var ptr = UnityVersionHandler.Wrap((Il2CppMethodInfo*)info).MethodPointer;
                                if (ptr == IntPtr.Zero) continue;
                                w.WriteLine($"M {(long)ptr - mod:X} {tn}.{mi.Name}/{mi.GetParameters().Length}"); methods++;
                            }
                            catch { skipped++; }
                        }
                        if (an != "Assembly-CSharp") continue;
                        try
                        {
                            var cp = (IntPtr)typeof(Il2CppClassPointerStore<>).MakeGenericType(t).GetField("NativeClassPtr").GetValue(null);
                            if (cp == IntPtr.Zero) continue;
                            IntPtr iter = IntPtr.Zero, fi;
                            while ((fi = IL2CPP.il2cpp_class_get_fields(cp, ref iter)) != IntPtr.Zero)
                            {
                                w.WriteLine($"F {tn}.{System.Runtime.InteropServices.Marshal.PtrToStringAnsi(IL2CPP.il2cpp_field_get_name(fi))} {(int)IL2CPP.il2cpp_field_get_offset(fi)}");
                                fields++;
                            }
                        }
                        catch { skipped++; }
                    }
                }
            }
            return new Dictionary<string, object> { ["path"] = path, ["methods"] = methods, ["fields"] = fields, ["skipped"] = skipped };
        }

        private static List<T> SceneAll<T>() where T : Component
        {
            var l = new List<T>();
            foreach (var c in UnityEngine.Object.FindObjectsOfType<T>(true))
                if (c != null && !c.transform.root.name.StartsWith("IBMP_")) l.Add(c);
            return l;
        }

        private static string Names(Il2CppSystem.Collections.Generic.List<GameObject> l)
        {
            if (l == null || l.Count == 0) return "";
            var n = new List<string>();
            for (int i = 0; i < l.Count && i < 6; i++) if (l[i] != null) n.Add(l[i].name);
            return string.Join("|", n) + (l.Count > 6 ? $"|+{l.Count - 6}" : "");
        }

        // census: stateful objects in the current scene (inactive ones included), for the systems the mod has no hook on.
        private static Dictionary<string, object> CmdCensus(Args args)
        {
            var d = new Dictionary<string, object> { ["scene"] = UnitySceneManager.GetActiveScene().name };
            var ev = new List<string>();
            foreach (var t in SceneAll<NPCEventTrigger>())
            {
                var parts = new List<string>();
                if (t.events != null)
                    for (int i = 0; i < t.events.Count; i++)
                    {
                        var e = t.events[i];
                        if (e == null) continue;
                        string x = e.eventType.ToString();
                        if (e.npcs != null && e.npcs.Count > 0) x += $" npcs={e.npcs.Count}";
                        if (e.destructibleEventDatas != null && e.destructibleEventDatas.Count > 0) x += $" destr={e.destructibleEventDatas.Count}";
                        if (e.door != null) x += $" door={e.door.name}(break={e.isBreakDoor})";
                        if (e.objectToActivate != null) x += $" obj={e.objectToActivate.name}({e.isActivate})";
                        if (!string.IsNullOrEmpty(e.talkSentence)) x += " talk=" + e.talkSentence;
                        if (!string.IsNullOrEmpty(e.levelName)) x += " level=" + e.levelName;
                        if (e.isTeleport) x += " teleport";
                        parts.Add(x);
                    }
                ev.Add($"{t.name} {EV(t.transform.position)} multi={t.triggerMultipleTimes} done={t.hasTriggered} save={t.GetComponent<ObjectStateSave>() != null}: {string.Join("; ", parts)}");
            }
            d["NPCEventTrigger"] = ev;

            var toa = new List<string>();
            foreach (var t in SceneAll<TriggerObjectActivator>())
            {
                var fl = new List<string>();
                if (t.isElevator) fl.Add("elevator"); if (t.isParticleActivator) fl.Add("particle"); if (t.isMuffleThunder) fl.Add("muffle");
                if (t.isSaveTrigger) fl.Add("SAVE"); if (t.isDestroyObjectsTrigger) fl.Add("DESTROY"); if (t.isQuitTrigger) fl.Add("QUIT");
                if (t.isSaveRoom) fl.Add("saveroom"); if (t.isKillAllZombies) fl.Add("KILLALL"); if (t.isTeleport) fl.Add("TELEPORT");
                if (t.cutsceneConnectCamera != null) fl.Add("cutscene"); if (t.objectToShake != null) fl.Add("shake");
                if (t.doorToClose != null) fl.Add("closeDoor=" + t.doorToClose.name); if (t.triggerOnce) fl.Add("once");
                if (t.activateOnEnter) fl.Add("onEnter"); if (t.deactivateOnExit) fl.Add("offExit"); if (t.destroyOnExit) fl.Add("destroyOnExit");
                toa.Add($"{t.name} {EV(t.transform.position)} tag={(t.requireTag ? t.requiredTag : "-")} [{string.Join(",", fl)}] on=[{Names(t.objectsToActivate)}] off=[{Names(t.objectsToDeactivate)}]");
            }
            d["TriggerObjectActivator"] = toa;

            void Simple<T>(string label) where T : Component
            {
                var l = SceneAll<T>();
                if (l.Count > 0) d[label] = new Dictionary<string, object> { ["n"] = l.Count, ["at"] = l.Take(12).Select(c => c.name + (c.gameObject.activeInHierarchy ? "" : "(off)") + " " + EV(c.transform.position)).ToList() };
            }
            Simple<PressurePuzzleLock>("PressurePuzzleLock"); Simple<SequentialPuzzleLock>("SequentialPuzzleLock"); Simple<PasscodePuzzleLock>("PasscodePuzzleLock");
            Simple<NPCWaveSpawner>("NPCWaveSpawner"); Simple<ArmyKillAllZombies>("ArmyKillAllZombies"); Simple<BicycleMovement>("BicycleMovement");
            Simple<ThunderController>("ThunderController"); Simple<TankZombie>("TankZombie"); Simple<Bird>("Bird"); Simple<CritterWander>("CritterWander");
            Simple<MultipleEndingObjectManager>("MultipleEnding"); Simple<ItemSpawnTrigger>("ItemSpawnTrigger"); Simple<NPCSpawnTypeSetter>("NPCSpawnTypeSetter");
            Simple<NPCDoorAttackTrigger>("NPCDoorAttackTrigger"); Simple<WifeAnimator>("WifeAnimator"); Simple<Ladder>("Ladder"); Simple<PuzzleLock>("PuzzleLock");
            Simple<CutsceneManager>("CutsceneManager");

            var dm = new Dictionary<string, int>();
            foreach (var o in SceneAll<DamageableObject>())
            {
                if (o.npc != null || o.GetComponentInParent<NPC>(true) != null) continue;
                bool saved = o.GetComponentInParent<ObjectStateSave>(true) != null;
                string k = $"{(o.isDoor ? "door " : "")}{(o.isCritter ? "critter " : "")}{(o.isSpawnItem ? "spawnsItem " : "")}{(o.objectToDestroy != null ? "destroyable " : "")}{(o.puzzleToDestroy != null ? "puzzle " : "")}{(o.interactionObject != null ? "io " : "")}saved={saved} hp={o.baseHealth}";
                dm.TryGetValue(k, out int c); dm[k] = c + 1;
            }
            d["Damageable"] = dm;

            var io = new Dictionary<string, int>();
            foreach (var o in SceneAll<InteractionObject>())
            {
                string k = o.objectType + (o.isPlayerDropped ? " dropped" : "") + (o.isBreakOnClose ? " breakOnClose" : "") + (o.isPushPuzzleButton ? " pushPuzzle" : "") + (o.isDistracting ? " distracting" : "");
                io.TryGetValue(k, out int c); io[k] = c + 1;
            }
            d["InteractionObject"] = io;
            var ss = new Dictionary<string, int>();
            foreach (var o in SceneAll<ObjectStateSave>()) { string k = o.saveObjectType + (o.wasSpawnedAtRuntime ? " runtime" : ""); ss.TryGetValue(k, out int c); ss[k] = c + 1; }
            d["ObjectStateSave"] = ss;
            return d;
        }
    }
}
