using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using MelonLoader.NativeUtils;
using UnityEngine;

namespace IronBlightMP.Hooks
{
    internal static unsafe class NoiseDetours
    {
        internal enum Scope { None, StandIn, Debris }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void CreateDel(IntPtr self, IntPtr pos, float radius, float mult, byte instantAlert, byte mustHaveLos, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void EnterDel(IntPtr self, IntPtr other, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr RoutineDel(IntPtr self, IntPtr pos, float radius, float mult, byte instantAlert, float delay, byte mustHaveLos, IntPtr mi);

        private static readonly CreateDel _create = Create;
        private static readonly EnterDel _trigger = OnTriggerEnter;
        private static readonly EnterDel _collision = OnCollisionEnter;
        private static CreateDel _origCreate;
        private static EnterDel _origTrigger, _origCollision;
        private static RoutineDel _routine;
        private static NativeHook<CreateDel> _createHook;
        private static NativeHook<EnterDel> _triggerHook, _collisionHook;
        private static bool _createDone, _triggerDone, _collisionDone, _routineDone;
        private static int _errors;

        private static readonly Dictionary<int, float> _rustledAt = new Dictionary<int, float>();   // trigger id -> own player's or an enemy's last rustle
        [ThreadStatic] private static Scope _scope;

        // The bench records noise with the sync off too (control runs).
        private static readonly bool BenchOn = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IBMP_AITEST_PORT"));

        // Same build and game on both machines, so a hook that fails here fails there too: both then keep the game's own noise.
        internal static bool Ready => _origCreate != null && _origTrigger != null && _origCollision != null && _routine != null;

        internal static void TryInstall()
        {
            if (NoiseSync.Disabled && !BenchOn || Player.instance == null) return;
            if (!_createDone) _createDone = Install(typeof(Distraction), nameof(Distraction.CreateDistraction),
                new[] { typeof(Vector3), typeof(float), typeof(float), typeof(bool), typeof(bool) }, _create, ref _origCreate, ref _createHook);
            if (!_triggerDone) _triggerDone = Install(typeof(MultiTagSFXTrigger), "OnTriggerEnter", new[] { typeof(Collider) }, _trigger, ref _origTrigger, ref _triggerHook);
            if (!_collisionDone) _collisionDone = Install(typeof(CollisionSFX), "OnCollisionEnter", new[] { typeof(Collision) }, _collision, ref _origCollision, ref _collisionHook);
            if (!_routineDone) _routineDone = FindRoutine();
        }

        // Both return false while the class is not live yet: try again next frame.
        private static bool Resolve(Type type, string name, Type[] args, out IntPtr ptr)
        {
            ptr = IntPtr.Zero;
            string label = type.Name + "." + name;
            var method = AccessTools.Method(type, name, args);
            if (method == null)
            {
                MelonLogger.Error($"[native] {label}: method is null (signature changed by a game update?)");
                return true;
            }
            ptr = NativeHooks.ResolveNative(method, label);
            return ptr != IntPtr.Zero;
        }

        private static bool Install<T>(Type type, string name, Type[] args, T detour, ref T orig, ref NativeHook<T> hook) where T : Delegate
        {
            string label = type.Name + "." + name;
            try
            {
                if (!Resolve(type, name, args, out var ptr)) return false;
                if (ptr == IntPtr.Zero) return true;
                orig = NativeHooks.Attach(ptr, detour, out hook);
                MelonLogger.Msg($"[native] {label} native detour ATTACHED (orig={orig != null}).");
            }
            catch (Exception e) { MelonLogger.Error($"[native] {label} install failed: " + e); }
            return true;
        }

        private static bool FindRoutine()
        {
            try
            {
                if (!Resolve(typeof(Distraction), nameof(Distraction.DistractionRoutine),
                    new[] { typeof(Vector3), typeof(float), typeof(float), typeof(bool), typeof(float), typeof(bool) }, out var ptr)) return false;
                if (ptr != IntPtr.Zero) _routine = Marshal.GetDelegateForFunctionPointer<RoutineDel>(ptr);
            }
            catch (Exception e) { MelonLogger.Error("[native] Distraction.DistractionRoutine not found: " + e); }
            return true;
        }

        private static void Create(IntPtr self, IntPtr pos, float radius, float mult, byte instantAlert, byte mustHaveLos, IntPtr mi)
        {
            try
            {
                if (pos != IntPtr.Zero && NoiseSync.OnNoise(*(Vector3*)pos, radius, mult, mustHaveLos != 0, _scope)) return;
            }
            catch (Exception e) { LogError(nameof(Create), e); }
            _origCreate(self, pos, radius, mult, instantAlert, mustHaveLos, mi);
        }

        // A stand-in rustles a bush too, but the bush's cooldown belongs to this machine's own player and enemies: a stand-in
        // neither uses it up (nobody would be heard with both players in one bush) nor ends it early when its own rustle is over.
        private static void OnTriggerEnter(IntPtr self, IntPtr other, IntPtr mi)
        {
            var previous = _scope;
            MultiTagSFXTrigger bush = null;
            bool standIn = false;
            _scope = Scope.None;
            try
            {
                if (self != IntPtr.Zero && other != IntPtr.Zero)
                {
                    bush = new MultiTagSFXTrigger(self);
                    standIn = AvatarUtil.IsRemoteAvatarPart(new Collider(other).transform);
                    if (standIn) _scope = Scope.StandIn;
                    if (bush.isBusy) bush = null;   // the original refuses this entry
                    else if (standIn ? NoiseSync.OwnNoiseOnly && Rustling(bush) : CoolingDown(bush)) { _scope = previous; return; }
                }
            }
            catch (Exception e) { bush = null; LogError("trigger scope", e); }
            try { _origTrigger(self, other, mi); }
            finally { _scope = previous; }
            try
            {
                if (bush == null || !bush.isBusy) return;
                if (!standIn) _rustledAt[bush.GetInstanceID()] = Time.time;
                else if (NoiseSync.OwnNoiseOnly) bush.isBusy = false;
            }
            catch (Exception e) { LogError("bush cooldown", e); }
        }

        private static bool Rustling(MultiTagSFXTrigger bush) => bush.objectToToggle != null && bush.objectToToggle.activeSelf;

        private static bool CoolingDown(MultiTagSFXTrigger bush) =>
            _rustledAt.TryGetValue(bush.GetInstanceID(), out float at) && Time.time - at < bush.activeDuration;

        private static void OnCollisionEnter(IntPtr self, IntPtr other, IntPtr mi)
        {
            var previous = _scope;
            try
            {
                _scope = Scope.Debris;
                _origCollision(self, other, mi);
            }
            finally { _scope = previous; }
        }

        private static void LogError(string method, Exception e)
        {
            if (_errors++ < 5) MelonLogger.Error($"[noise] {method} shim threw: " + e);
        }

        internal static bool StartRoutine(Vector3 pos, float radius, float mult)
        {
            var distraction = Distraction.instance;
            if (distraction == null || _routine == null) return false;
            // The maker already passed its own player gate.
            IntPtr ptr = _routine(distraction.Pointer, (IntPtr)(&pos), radius, mult, 0, 0.25f, 0, IntPtr.Zero);
            return ptr != IntPtr.Zero && distraction.StartCoroutine(new Il2CppSystem.Collections.IEnumerator(ptr)) != null;
        }

        internal static bool BenchMake(Vector3 pos, float radius)
        {
            var distraction = Distraction.instance;
            if (distraction == null || _origCreate == null) return false;
            Create(distraction.Pointer, (IntPtr)(&pos), radius, 1f, 0, 0, IntPtr.Zero);
            return true;
        }
    }
}
