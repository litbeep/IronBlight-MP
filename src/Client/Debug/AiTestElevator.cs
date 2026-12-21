using System;
using System.Collections.Generic;
using Il2Cpp;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace IronBlightMP.Debugging
{
    internal static unsafe partial class AiTest
    {
        // elevators [offsets=1]: every elevatorButton with its car, floors, doors and trigger; offsets=1 dumps field
        // offsets of Player/Interaction for the IDA mapping, plus RVAs of the elevator methods.
        private static Dictionary<string, object> CmdElevators(Args args)
        {
            var d = new Dictionary<string, object>();
            var list = new List<object>();
            var p = Player.instance;
            foreach (var io in UnityEngine.Object.FindObjectsOfType<InteractionObject>(true))
            {
                if (io == null || io.objectType != InteractionObject.ObjectType.elevatorButton) continue;
                var e = new Dictionary<string, object>
                {
                    ["name"] = io.name, ["key"] = IronBlightMP.Sync.WorldSync.KeyOf(io), ["pos"] = EV(io.transform.position),
                    ["currentFloor"] = io.currentFloor, ["activeInHierarchy"] = io.gameObject.activeInHierarchy,
                };
                var car = io.elevator;
                if (car != null)
                {
                    e["car"] = car.name; e["carPath"] = TPath(car.transform); e["carPos"] = EV(car.transform.position);
                    e["carHasSave"] = car.GetComponent<ObjectStateSave>() != null;
                    var oss = car.GetComponent<ObjectStateSave>();
                    if (oss != null) e["carSave"] = oss.GetGuid() + " dontSavePos=" + oss.dontSavePositionRotation;
                    e["buttonUnderCar"] = io.transform.IsChildOf(car.transform);
                    e["tweening"] = LeanTween.isTweening(car);
                }
                var floors = new List<object>();
                if (io.floors != null) for (int i = 0; i < io.floors.Count; i++) { var f = io.floors[i]; floors.Add(f == null ? null : f.name + " " + TPath(f) + " " + EV(f.position)); }
                e["floors"] = floors;
                var doors = new List<object>();
                if (io.elevatorDoors != null) for (int i = 0; i < io.elevatorDoors.Count; i++) { var dr = io.elevatorDoors[i]; doors.Add(dr == null ? null : dr.name + " " + EV(dr.transform.position) + " open=" + dr.isDoorOpen + " anim=" + dr.isAnimating + " underCar=" + (car != null && dr.transform.IsChildOf(car.transform))); }
                e["doors"] = doors;
                e["light"] = io.elevatorLight == null ? null : io.elevatorLight.name + " active=" + io.elevatorLight.gameObject.activeInHierarchy;
                list.Add(e);
            }
            d["buttons"] = list;
            var trigs = new List<object>();
            foreach (var t in UnityEngine.Object.FindObjectsOfType<ElevatorChildTrigger>(true))
            {
                var c = t.GetComponent<Collider>();
                trigs.Add(new Dictionary<string, object>
                {
                    ["name"] = t.name, ["path"] = TPath(t.transform),
                    ["collider"] = c == null ? null : c.GetIl2CppType().Name + " trigger=" + c.isTrigger + " center=" + EV(c.bounds.center) + " size=" + EV(c.bounds.size),
                    ["enabled"] = t.enabled, ["active"] = t.gameObject.activeInHierarchy,
                });
            }
            d["triggers"] = trigs;
            if (p != null)
            {
                d["playerPos"] = EV(p.transform.position);
                d["playerParent"] = p.transform.parent == null ? null : TPath(p.transform.parent);
                d["playerElevator"] = p.elevator == null ? null : TPath(p.elevator) + " " + EV(p.elevator.position);
                d["playerTop"] = p.elevatorTopPositionForPlayer == null ? null : TPath(p.elevatorTopPositionForPlayer) + " " + EV(p.elevatorTopPositionForPlayer.position);
                d["playerBottom"] = p.elevatorBottomPositionForPlayer == null ? null : TPath(p.elevatorBottomPositionForPlayer) + " " + EV(p.elevatorBottomPositionForPlayer.position);
                d["isInElevator"] = p.isInElevator; d["isElevatorInUse"] = p.isElevatorInUse; d["isElevatorShake"] = p.isElevatorShake;
            }
            if (args.Bool("offsets", false))
            {
                d["off Player"] = Offsets(Il2CppClassPointerStore<Player>.NativeClassPtr, 161, 768);
                d["off Interaction"] = Offsets(Il2CppClassPointerStore<Interaction>.NativeClassPtr, 344, 344);
                d["off InteractionObject"] = Offsets(Il2CppClassPointerStore<InteractionObject>.NativeClassPtr, 404, 640);
                long mod = 0;
                foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules) if (m.ModuleName == "GameAssembly.dll") mod = (long)m.BaseAddress;
                foreach (var t in new[] { typeof(ElevatorChildTrigger), typeof(InteractionObject._WaitForDoorsAndUseElevator_d__129), typeof(Player._ElevatorShakeRoutine_d__203) })
                    foreach (var mi in t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
                    {
                        if (mi.IsSpecialName) continue;
                        IntPtr ptr = Net.NativeHooks.ResolveNative(mi, t.Name + "." + mi.Name);
                        if (ptr != IntPtr.Zero) d["rva " + t.Name + "." + mi.Name] = ((long)ptr - mod).ToString("X");
                    }
                foreach (var n in new[] { "ElevatorShake", "UseElevator", "StartElevator", "GetCurrentFloorIndex" })
                    foreach (var t in new[] { typeof(Player), typeof(InteractionObject) })
                        foreach (var mi in t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
                            if (mi.Name == n) { IntPtr ptr = Net.NativeHooks.ResolveNative(mi, t.Name + "." + n); if (ptr != IntPtr.Zero) d["rva " + t.Name + "." + n] = ((long)ptr - mod).ToString("X"); }
            }
            return d;
        }

        private static Dictionary<string, object> CmdElevator(Args args)
        {
            if (args.Has("power")) IronBlightMP.Sync.ElevatorSync.BenchPower(args.Bool("power", true));
            if (args.Bool("press", false)) IronBlightMP.Sync.ElevatorSync.BenchPress();
            if (args.Has("call")) IronBlightMP.Sync.ElevatorSync.BenchCall((int)args.Float("call", 0f));
            return IronBlightMP.Sync.ElevatorSync.Bench();
        }

        private static Dictionary<string, object> Offsets(IntPtr klass, int lo, int hi)
        {
            var r = new Dictionary<string, object>();
            IntPtr iter = IntPtr.Zero, f;
            while ((f = IL2CPP.il2cpp_class_get_fields(klass, ref iter)) != IntPtr.Zero)
            {
                int off = (int)IL2CPP.il2cpp_field_get_offset(f);
                if (off >= lo - 8 && off <= hi + 8) r[System.Runtime.InteropServices.Marshal.PtrToStringAnsi(IL2CPP.il2cpp_field_get_name(f)) ?? "?"] = off;
            }
            return r;
        }

        private static string EV(Vector3 v) => $"({v.x:F2},{v.y:F2},{v.z:F2})";
        private static string TPath(Transform t) { var s = t.name; for (var q = t.parent; q != null; q = q.parent) s = q.name + "/" + s; return s; }
    }
}
