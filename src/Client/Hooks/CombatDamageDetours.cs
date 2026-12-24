using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Hooks
{
    // RAW NATIVE DETOURS for the two combat-path float-param methods that crash Il2CppInterop's Harmony
    // trampoline on Iron Blight 1.01 (il2cpp_value_box AV, verified via IBMP_UNPATCH isolation):
    //   * NPC.TakeDamage(float)                            — client→host enemy damage routing
    //   * DamageableObject.TakeDamage(float,float,bool×5)  — friendly-fire on remote avatars
    // Each detour is a thin shim over the plain co-op logic (§6): NPC_TakeDamage_Patch.HandleTakeDamage
    // and DamageableObject_TakeDamage_FriendlyFire_Patch.HandleTakeDamage.
    // Opt-out: IBMP_NO_DAMAGE_DETOUR=1 (shared with PlayerDamageDetour).
    internal static unsafe class CombatDamageDetours
    {
        // il2cpp instance-method ABI (x64): (this, <args by native type>, MethodInfo*). il2cpp bools are
        // 1 byte, so declare them as `byte` (default `bool` marshals as 4-byte Win32 BOOL). We only read
        // the leading float; the rest are passed straight through to the original.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void NpcTakeDamageDel(IntPtr self, float damage, IntPtr methodInfo);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void DmgTakeDamageDel(IntPtr self, float damage, float penetrationFactor,
            byte isFirst, byte isPositionalShake, byte isNonRandom, byte isMelee, byte isSilenced,
            IntPtr methodInfo);

        // GameObject GetRandomExplosionDecal(Vector3 pos, Quaternion rot) — instance, returns a ref
        // (GameObject* → IntPtr). Vector3 (12B) and Quaternion (16B) are both non-{1,2,4,8}-byte, so
        // the x64 ABI passes each BY HIDDEN POINTER; read the structs from those pointers.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr GetExplosionDecalDel(IntPtr self, IntPtr pos, IntPtr rot, IntPtr methodInfo);

        // Surface.CreateBulletHole (Vector3×3 [+Transform]) and GunHandler.SpawnWallBloodDecal (Vector3×2)
        // — all instance/void, every Vector3 passed by hidden pointer (see above).
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void BulletHole3Del(IntPtr self, IntPtr pos, IntPtr normal, IntPtr holeSize, IntPtr methodInfo);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void BulletHole4Del(IntPtr self, IntPtr pos, IntPtr normal, IntPtr holeSize, IntPtr parent, IntPtr methodInfo);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void WallBloodDel(IntPtr self, IntPtr position, IntPtr normal, IntPtr methodInfo);

        private static Vector3 ReadV3(IntPtr p)
        {
            if (p == IntPtr.Zero) return default;
            float* f = (float*)p;
            return new Vector3(f[0], f[1], f[2]);
        }

        private static NpcTakeDamageDel _npcOrig;
        private static DmgTakeDamageDel _dmgOrig;

        private static GetExplosionDecalDel _expOrig;
        private static BulletHole3Del _bh3Orig;
        private static BulletHole4Del _bh4Orig;
        private static WallBloodDel _wbOrig;

        private static bool _npcInstalled, _dmgInstalled, _expInstalled, _bh3Done, _bh4Done, _wbDone, _disabled;

        public static void TryInstall()
        {
            if (_disabled || (_npcInstalled && _dmgInstalled && _expInstalled && _bh3Done && _bh4Done && _wbDone)) return;
            if (Environment.GetEnvironmentVariable("IBMP_NO_DAMAGE_DETOUR") == "1") { _disabled = true; return; }

            if (!_npcInstalled) _npcInstalled = NativeHooks.Install(typeof(NPC), nameof(NPC.TakeDamage),
                new[] { typeof(float) }, NpcDetour, ref _npcOrig);
            if (!_dmgInstalled) _dmgInstalled = NativeHooks.Install(typeof(DamageableObject), nameof(DamageableObject.TakeDamage),
                new[] { typeof(float), typeof(float), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool) },
                DmgDetour, ref _dmgOrig);
            if (!_expInstalled) _expInstalled = NativeHooks.Install(typeof(PrefabHandler), nameof(PrefabHandler.GetRandomExplosionDecal),
                new[] { typeof(Vector3), typeof(Quaternion) }, ExpDetour, ref _expOrig);
            if (!_bh3Done) _bh3Done = NativeHooks.Install(typeof(Surface), nameof(Surface.CreateBulletHole),
                new[] { typeof(Vector3), typeof(Vector3), typeof(Vector3) }, BulletHole3Detour, ref _bh3Orig,
                label: "Surface.CreateBulletHole(3)");
            if (!_bh4Done) _bh4Done = NativeHooks.Install(typeof(Surface), nameof(Surface.CreateBulletHole),
                new[] { typeof(Vector3), typeof(Vector3), typeof(Vector3), typeof(Transform) }, BulletHole4Detour, ref _bh4Orig,
                label: "Surface.CreateBulletHole(4)");
            if (!_wbDone) _wbDone = NativeHooks.Install(typeof(GunHandler), "SpawnWallBloodDecal",
                new[] { typeof(Vector3), typeof(Vector3) }, WallBloodDetour, ref _wbOrig);
        }

        // Run the game's own TakeDamage (no friendly-fire shim). The interop method would box the floats and crash.
        internal static void TakeDamageOriginal(DamageableObject target, float damage, float penetrationFactor, bool isFirst, bool isPositionalShake, bool isNonRandom = false)
        {
            var original = _dmgOrig;
            if (original == null)
            {
                IntPtr ptr = NativeHooks.ResolveNative(
                    typeof(DamageableObject), nameof(DamageableObject.TakeDamage),
                    new Type[] { typeof(float), typeof(float), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool) },
                    "DamageableObject.TakeDamage");
                if (ptr == IntPtr.Zero) return;
                original = Marshal.GetDelegateForFunctionPointer<DmgTakeDamageDel>(ptr);
            }
            original(target.Pointer, damage, penetrationFactor, (byte)(isFirst ? 1 : 0), (byte)(isPositionalShake ? 1 : 0),
                (byte)(isNonRandom ? 1 : 0), 0, 0, IntPtr.Zero);
        }

        // Thin shims. Guard against managed exceptions leaking into native code — fail open (run the
        // original) so a stray error degrades to vanilla behavior instead of an AV.
        private static void NpcDetour(IntPtr self, float damage, IntPtr methodInfo)
        {
            bool runOriginal = true, placed = false;
            NPC npc = null;
            try
            {
                npc = new NPC(self);
                placed = npc.spawner == null;
                runOriginal = NPC_TakeDamage_Patch.HandleTakeDamage(npc, damage);
            }
            catch (Exception e) { MelonLogger.Error("[combat] NPC.HandleTakeDamage threw: " + e); }
            if (!runOriginal || _npcOrig == null) return;
            // NPC.Die ends by writing to the enemy's spawner and throws for one placed in the level (the tanks). Nothing is left to
            // do in here by then, but the exception would also cut off the shot or blow that killed it.
            // A filter, no rethrow: that would turn the game's own exception into one the game cannot catch.
            try { _npcOrig(self, damage, methodInfo); }
            catch (SEHException) when (placed && npc.IsDead) { }
        }

        private static void DmgDetour(IntPtr self, float damage, float penetrationFactor,
            byte isFirst, byte isPositionalShake, byte isNonRandom, byte isMelee, byte isSilenced, IntPtr methodInfo)
        {
            bool runOriginal = true;
            DamageableObject target = null;
            try
            {
                target = new DamageableObject(self);
                runOriginal = DamageableObject_TakeDamage_FriendlyFire_Patch.HandleTakeDamage(target, damage);
            }
            catch (Exception e) { MelonLogger.Error("[combat] DamageableObject.HandleTakeDamage threw: " + e); }
            if (runOriginal && _dmgOrig != null)
            {
                float before = float.NaN;
                try { runOriginal = BreakableSync.BeforeHit(target, damage, penetrationFactor, isPositionalShake != 0, out before); }
                catch (Exception e) { before = float.NaN; MelonLogger.Warning("[break] before hit threw: " + e.Message); }
                if (runOriginal)
                {
                    _dmgOrig(self, damage, penetrationFactor, isFirst, isPositionalShake, isNonRandom, isMelee, isSilenced, methodInfo);
                    if (!float.IsNaN(before))
                    {
                        try { BreakableSync.AfterHit(target, before, isFirst != 0, isPositionalShake != 0); }
                        catch (Exception e) { MelonLogger.Warning("[break] after hit threw: " + e.Message); }
                    }
                }
            }
            if (isMelee != 0) GibDetours.ReseedMelee();   // bench only: right before the game's burst roll
        }

        private static IntPtr ExpDetour(IntPtr self, IntPtr posPtr, IntPtr rotPtr, IntPtr methodInfo)
        {
            try
            {
                Quaternion rot = Quaternion.identity;
                if (rotPtr != IntPtr.Zero) { float* r = (float*)rotPtr; rot = new Quaternion(r[0], r[1], r[2], r[3]); }
                PrefabHandler_GetRandomExplosionDecal_Patch.HandleGetRandomExplosionDecal(ReadV3(posPtr), rot);
            }
            catch (Exception e) { MelonLogger.Error("[decal] GetRandomExplosionDecal shim threw: " + e); }
            return _expOrig != null ? _expOrig(self, posPtr, rotPtr, methodInfo) : IntPtr.Zero; // always run vanilla
        }

        private static void BulletHole3Detour(IntPtr self, IntPtr pos, IntPtr normal, IntPtr holeSize, IntPtr mi)
        {
            try { Sync.Surface_CreateBulletHole_3Param_Patch.HandleCreateBulletHole(new Surface(self), ReadV3(pos), ReadV3(normal), ReadV3(holeSize)); }
            catch (Exception e) { MelonLogger.Error("[decal] CreateBulletHole(3) shim threw: " + e); }
            if (_bh3Orig != null) _bh3Orig(self, pos, normal, holeSize, mi); // always run vanilla
        }

        private static void BulletHole4Detour(IntPtr self, IntPtr pos, IntPtr normal, IntPtr holeSize, IntPtr parent, IntPtr mi)
        {
            try { Sync.Surface_CreateBulletHole_3Param_Patch.HandleCreateBulletHole(new Surface(self), ReadV3(pos), ReadV3(normal), ReadV3(holeSize)); }
            catch (Exception e) { MelonLogger.Error("[decal] CreateBulletHole(4) shim threw: " + e); }
            if (_bh4Orig != null) _bh4Orig(self, pos, normal, holeSize, parent, mi); // always run vanilla
        }

        private static void WallBloodDetour(IntPtr self, IntPtr position, IntPtr normal, IntPtr mi)
        {
            // the decal the game places here (not a fresh roll) is what the others get
            GibDetours.Capture(() => _wbOrig?.Invoke(self, position, normal, mi));
        }
    }
}
