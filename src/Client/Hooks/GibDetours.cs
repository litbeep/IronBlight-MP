using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using MelonLoader.NativeUtils;
using UnityEngine.Rendering.Universal;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Hooks
{
    // Native detours that record what the game's own burst and blood code spawns (Sync/GibSync.cs sends it):
    //   ExplosionPushForce.Start            a gib object just appeared
    //   ParticleCollisionCallback.Start     a blood effect just appeared
    //   ParticleCollisionCallback.OnParticleCollision, MeshCollisionSpawner.SpawnPrefabAt, (wall blood, via
    //   CombatDamageDetours) -> DecalProjector.OnEnable inside them hands over the decal they placed
    //   GunHandler.TryShoot (Harmony)       a client rolls the gib chance with the host's difficulty
    //   GunHandler.MeleeLand                bench only: a seed that makes the 10% melee head burst happen
    // All fail open; pointer and no-argument signatures only.
    internal static class GibDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void NoArgDel(IntPtr self, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void OneArgDel(IntPtr self, IntPtr a, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void TwoArgDel(IntPtr self, IntPtr a, IntPtr b, IntPtr mi);

        private static readonly List<object> _keep = new List<object>();   // hooks and delegates must stay alive
        private static NoArgDel _pushOrig, _fxOrig, _projOrig;
        private static OneArgDel _particleOrig, _meleeOrig;
        private static TwoArgDel _chunkOrig;
        private static bool _done;
        private static int _capturing;
        private static readonly List<IntPtr> _placed = new List<IntPtr>();
        public static int ForceMeleeSeed;   // bench: 0 = off

        public static void TryInstall()
        {
            if (_done || Player.instance == null) return;
            _done = true;
            if (Environment.GetEnvironmentVariable("IBMP_NO_DAMAGE_DETOUR") == "1") return;
            Hook<NoArgDel>(typeof(ExplosionPushForce), "Start", PushDetour, o => _pushOrig = o);
            Hook<NoArgDel>(typeof(ParticleCollisionCallback), "Start", FxDetour, o => _fxOrig = o);
            Hook<NoArgDel>(typeof(DecalProjector), "OnEnable", ProjectorDetour, o => _projOrig = o);
            Hook<OneArgDel>(typeof(ParticleCollisionCallback), "OnParticleCollision", ParticleDetour, o => _particleOrig = o);
            Hook<TwoArgDel>(typeof(MeshCollisionSpawner), "SpawnPrefabAt", ChunkDetour, o => _chunkOrig = o);
            Hook<OneArgDel>(typeof(GunHandler), "MeleeLand", MeleeDetour, o => _meleeOrig = o);
        }

        private static void Hook<T>(Type type, string name, T detour, Action<T> setOrig) where T : Delegate
        {
            string label = type.Name + "." + name;
            try
            {
                var m = AccessTools.Method(type, name);
                if (m == null) { MelonLogger.Error($"[native] {label}: method is null (signature changed by a game update?)"); return; }
                IntPtr ptr = NativeHooks.ResolveNative(m, label);
                if (ptr == IntPtr.Zero) return;
                setOrig(NativeHooks.Attach(ptr, detour, out NativeHook<T> hook));
                _keep.Add(hook); _keep.Add(detour);
                MelonLogger.Msg($"[native] {label} native detour ATTACHED.");
            }
            catch (Exception e) { MelonLogger.Error($"[native] {label} install failed: " + e); }
        }

        private static void Fail(string what, Exception e) => MelonLogger.Error($"[gib] {what} shim threw: " + e);

        private static void PushDetour(IntPtr self, IntPtr mi)
        {
            try { GibSync.OnLocalGib(new ExplosionPushForce(self).gameObject); } catch (Exception e) { Fail("push", e); }
            _pushOrig?.Invoke(self, mi);
        }

        private static void FxDetour(IntPtr self, IntPtr mi)
        {
            _fxOrig?.Invoke(self, mi);
            try { GibSync.OnLocalFx(new ParticleCollisionCallback(self)); } catch (Exception e) { Fail("fx", e); }
        }

        private static void ProjectorDetour(IntPtr self, IntPtr mi)
        {
            _projOrig?.Invoke(self, mi);
            if (_capturing > 0) _placed.Add(self);
        }

        /// <summary>Run one of the game's blood spawners and report the decals it placed (after it finished scaling them).</summary>
        public static void Capture(Action original)
        {
            int from = _placed.Count;
            _capturing++;
            try { original(); }
            finally
            {
                _capturing--;
                try { for (int i = from; i < _placed.Count; i++) GibSync.OnLocalDecal(new DecalProjector(_placed[i]).transform); }
                catch (Exception e) { Fail("decal", e); }
                _placed.RemoveRange(from, _placed.Count - from);
            }
        }

        private static void ParticleDetour(IntPtr self, IntPtr other, IntPtr mi) => Capture(() => _particleOrig?.Invoke(self, other, mi));
        private static void ChunkDetour(IntPtr self, IntPtr pos, IntPtr normal, IntPtr mi) => Capture(() => _chunkOrig?.Invoke(self, pos, normal, mi));

        // TryShoot already carries a Harmony prefix (CombatSync); a second native detour on it recursed
        // until the stack overflowed, so the swap runs from that prefix and is undone in LateUpdate.
        private static Player _swapped; private static bool _easy, _hard;

        public static void SwapDifficulty()
        {
            try
            {
                if (DifficultySync.Enforcing || _swapped != null || !CoopNet.IsClient || EnemySync.Alone || Player.instance == null) return;
                var p = Player.instance;
                _easy = p.isEasyMode; _hard = p.isHardcoreMode; _swapped = p;
                p.isEasyMode = (GibSync.HostDifficulty & 1) != 0; p.isHardcoreMode = (GibSync.HostDifficulty & 2) != 0;
            }
            catch (Exception e) { Fail("shoot", e); }
        }

        public static void RestoreDifficulty()
        {
            if (_swapped == null) return;
            try { _swapped.isEasyMode = _easy; _swapped.isHardcoreMode = _hard; }
            catch (Exception e) { Fail("shoot restore", e); }
            _swapped = null;
        }

        private static bool _inMelee;

        private static void MeleeDetour(IntPtr self, IntPtr target, IntPtr mi)
        {
            _inMelee = true;
            if (ForceMeleeSeed != 0) try { var d = target == IntPtr.Zero ? null : new DamageableObject(target); MelonLogger.Msg($"[gib] bench: melee land {(d == null ? "(hit has no damageable)" : d.name + " head=" + d.isHead)}"); } catch (Exception e) { Fail("melee log", e); }
            try { _meleeOrig?.Invoke(self, target, mi); }
            finally { _inMelee = false; }
        }

        /// <summary>Bench: the game rolls its melee head burst right after the hit's TakeDamage, which takes an
        /// unknown number of rolls itself, so the chosen seed is planted after it.</summary>
        public static void ReseedMelee()
        {
            if (_inMelee && ForceMeleeSeed != 0) { UnityEngine.Random.InitState(ForceMeleeSeed); MelonLogger.Msg("[gib] bench: melee reseed"); }
        }
    }
}
