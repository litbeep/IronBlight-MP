# Hand-off: restoring 1.01 functionality with native detours

**Branch:** `il2cpp-1.01-hardening` · **Status (2026-08-27):** native-detour rollout COMPLETE — a fully-unflagged two-instance run survives ~5 min (was seconds). All known value-type-param crashers are on native detours (see §5 update box). Remaining: a human combat soak, cutscene sync (§5.2), the projectile aim-redirect polish, and the upstream issue (§5.4).

This doc is a self-contained guide to finish making the mod work on **Iron Blight 1.01**
(Unity 6000.3.15f1). Read it top to bottom before touching code.

---

## 1. The bug (why 1.01 broke a mod that worked on 1.0)

Nothing in our code or the game's managed signatures changed. 1.01 just **recompiled**
the IL2CPP binary, and that new machine-code layout trips a latent bug in the
Il2CppInterop version MelonLoader 0.7.3 ships (`1.5.1-ci.845`).

- IL2CPP ships only native code; Cpp2IL + Il2CppInterop **reconstruct** the managed
  layer and generate Harmony trampolines from the machine code. On Unity 6000.3 that
  reconstruction is unreliable — the log warns `Class::Init signatures have been
  exhausted, using a substitute!` and there is **no struct-layout support past
  `ApplicableToUnityVersionsSince("2023.2.0")`** (nothing for Unity 6000.x).
- Concretely, patched methods **access-violate inside `il2cpp_value_box`** when the
  game invokes them: the detour boxes a value-type arg using a **bad class pointer**
  from the broken class-resolution path.

**Verified dead ends:** signatures are correct (dumped — `PlayCutscene` is still
`void(bool)`, `TakeDamage` still `void(float)`); newest Il2CppInterop release (1.5.3)
and `master` + the open Unity-6 PRs (#267/#280/#281) all still crash; no released or
in-flight toolchain build fixes it. Full detail in
`docs/research-2026-08-24.md`.

An upstream fix (adding Unity 6000.3 signatures/struct layouts to Il2CppInterop) would
fix everything with zero code from us — an issue draft is in
`scratchpad/il2cppinterop-issue.md` (post it, it's not a dup of the open PRs). But the
timeline is uncertain, so we work around it.

---

## 2. Two distinct failure modes (and their fixes)

| Mode | Symptom | Fix | Status |
|------|---------|-----|--------|
| **A. Postfix trampolines AV** — even no-arg ones (e.g. `MainMenu.Update`) | crash the moment the game calls the patched method | convert **Postfix → Prefix** (or move the "after original" work to a per-frame tick) | **Done** (~28 methods) |
| **B. Value-type-param boxing AV** — the detour boxes the arg regardless of prefix/postfix (e.g. `Player.TakeDamage(float)`) | crash whenever the method is invoked; **cannot be Harmony-patched at all** | **native detour** (this doc) | **To do** |

Also a variant of B: **calling** a value-arg il2cpp method from managed code
(`mgr.PlayCutscene(false)`) boxes the arg via `il2cpp_runtime_invoke` and AVs. Same fix:
call the method's **native pointer** directly instead of the interop wrapper.

Note: most value types box **fine** (`bool`, `int`, `Vector3` all verified working as
prefix params). The known-bad one is **`float`**, plus by-value engine structs. So Mode B
mainly bites float-carrying methods.

Keep the Mode-A prefix work — it's the right, simpler fix for the majority. Native
detours are **only** for the Mode-B holdouts.

---

## 3. What's already done on this branch

- **~28 Postfix→Prefix / polling conversions** — WorldSync (doors/switches/generators/…),
  DecalSync, EjectionSync, LootSync, CombatSync (shot detection now polls `shotCount` in
  `LocalShotTick`), EnemySync (`NPC.Update` retarget moved to `HostRetargetTick`,
  `CanSeeTarget`/`EndRangedAttack` → prefix), MainMenu.Update, Player.Start,
  PuzzleLock.TryUnlock (prefix + `WorldSync.Tick`). Single-instance idle is stable.
- **Disabled / removed (the holdouts to restore):**
  - `Player.TakeDamage(float)` patch **removed** — god mode re-homed to
    `Player_DamageHelpers.GodModeTick()`; **enemy→remote-client damage routing dropped**.
  - **Cutscene sync disabled** (`CutsceneSync.cs`, patches commented out) — the
    `PlayCutscene(false)` replay call AVs.
  - **`NPCProjectilePool.Get` aim-redirect disabled** (needs `__result`).
- **Proven native-detour spike:** `src/Client/Hooks/NativeDetourTest.cs`
  (`IBMP_NATIVE_TEST=1`). Attaches to `Player.TakeDamage(float)`, self-triggers a call,
  intercepts with the correct `amount`, runs the original (health 100→97.6), **no crash**.
- **Env-gated diagnostics** in `ModEntry.OnLateInitializeMelon` / `OnUpdate`:
  `IBMP_UNPATCH="Type.Method,…"`, `IBMP_UNPATCH=KEEP:…` / `EXCEPT_MAINMENU` / `ONLY_FOCUS`,
  `IBMP_MINIMAL`, `IBMP_NO_PATCH`. Used to bisect which patch crashes.

---

## 4. The native-detour recipe (validated)

Reference `Il2CppInterop.Common.dll` in the csproj (already added). Pattern (see
`NativeDetourTest.cs` for the working version):

```csharp
using System.Runtime.InteropServices;
using MelonLoader.NativeUtils;                 // NativeHook<T>
using Il2CppInterop.Common;                    // Il2CppInteropUtils
using Il2CppInterop.Runtime.Runtime;           // UnityVersionHandler, Il2CppMethodInfo
using HarmonyLib;                              // AccessTools

// 1. delegate matches the il2cpp instance-method ABI: (this, <args by native type>, MethodInfo*)
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
delegate void TakeDamageDel(IntPtr self, float amount, IntPtr methodInfo);

static NativeHook<TakeDamageDel> _hook;
static TakeDamageDel _detour, _orig;           // keep _detour alive (GC)

unsafe void Install() {
    var mi   = AccessTools.Method(typeof(Il2Cpp.Player), nameof(Il2Cpp.Player.TakeDamage),
                                  new[] { typeof(float) });
    var fld  = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(mi);
    var miP  = (IntPtr)fld.GetValue(null);     // ZERO until the class is live — install after
                                               // Player.instance != null (or the type is used)
    var ptr  = UnityVersionHandler.Wrap((Il2CppMethodInfo*)miP).MethodPointer;

    _detour  = Detour;
    _hook    = new NativeHook<TakeDamageDel>(ptr, Marshal.GetFunctionPointerForDelegate(_detour));
    _hook.Attach();
    _orig    = _hook.Trampoline;               // call this to run the original
}

static void Detour(IntPtr self, float amount, IntPtr mi) {
    // ... co-op logic (see §6: keep logic OUT of here, call a plain method) ...
    _orig(self, amount, mi);                    // omit to SUPPRESS the original
}
```

**Gotchas**
- The methodinfo pointer field is **0 until the class is initialized** — install lazily
  (poll `Player.instance != null`, or touch the type first). `NativeDetourTest.TryInstall`
  shows the pattern.
- **x64 calling convention:** args map positionally to RCX / then XMM for floats / R8… —
  declaring the delegate with the right *managed* types (`IntPtr`, `float`, …) makes
  P/Invoke marshal them correctly. Floats land in XMM automatically; don't fight it.
- **To CALL a value-arg method safely** (e.g. cutscene replay): resolve its native pointer
  the same way and invoke it via `Marshal.GetDelegateForFunctionPointer<T>(ptr)(…)` — this
  is a plain native call, no `il2cpp_value_box`. (Calling the *detoured* pointer runs your
  detour; calling `_orig`/an un-hooked pointer runs the original.)
- **By-value struct args** (e.g. `InputAction.CallbackContext`) are awkward to read from a
  raw `IntPtr` — fine when you only need to **suppress** the call (ignore the arg), harder
  when you need its contents. Primitives and reference types are trivial.
- Keep a **managed reference to the detour delegate** for the process lifetime or the GC
  collects it and the native call jumps into freed memory.

---

## 5. Work to do (in priority order)

> **Update 2026-08-27 — items 1 & 3 DONE; two-instance is now stable.** A fully-unflagged
> two-instance run survives ~5 min (was seconds). Reusable helper `src/Client/Net/NativeHooks.cs`
> (`ResolveNative` / `Attach<T>`). The whole crasher set is now on native detours; each former
> Harmony patch became a plain handler the shim calls (§6), installed lazily from `OnUpdate`.
> Methods converted:
> - `Player.TakeDamage(float)` — `Hooks/PlayerDamageDetour.cs`; enemy→remote-client routing restored.
> - `NPC.TakeDamage(float)`, `DamageableObject.TakeDamage(float,float,bool×5)`,
>   `PrefabHandler.GetRandomExplosionDecal(Vector3,Quaternion)`, `Surface.CreateBulletHole` (both
>   overloads), `GunHandler.SpawnWallBloodDecal(Vector3,Vector3)` — `Hooks/CombatDamageDetours.cs`.
> - `NPC.UpdateHeadlessTarget(float)`, `NPC.ZombieRanged(float×4,int)`,
>   `NPC.CanSeeTarget(Vector3,bool,bool)→bool` — `Hooks/EnemyAiDetours.cs`.
> - `InteractionObject.ToggleDoor/UnlockDoor/SetState` — `Hooks/WorldStateDetours.cs` (the game
>   re-calls these during save-restore, so they were a **deterministic** load-time crash).
> - The 24 `CallbackContext` gameplay input handlers — `CoopPauseInputBlock.TryInstall` (one shared
>   suppress shim; the **last** crasher found).
>
> **ABI gotchas:** value structs >8 bytes (Vector3 12B, Quaternion 16B, CallbackContext) are passed
> BY HIDDEN POINTER on x64 — declare the delegate param as `IntPtr` and read floats from it; il2cpp
> `bool` is 1 byte → declare as `byte`. **Bisecting caveat:** `IBMP_UNPATCH` *also* disabled
> `CoopPauseInputBlock` — a confound that masked the input handlers for many cycles; added
> `IBMP_NO_INPUTBLOCK=1` to bisect it independently. The `<unknown>` JITted Harmony DynamicMethod
> does not resolve in dumps (ip2md/dumpmd fail), so rely on deterministic (load-time) bisects and
> beware enemy-timing false negatives.
>
> **Still open:** interactive combat still wants a human soak (players shooting each other + enemies
> actively firing — idle soak was clean but didn't fully exercise it); item 2 (cutscene sync) and
> the `NPCProjectilePool.Get` avatar aim-redirect (item 3's last bullet) are still deferred; item 4
> (upstream issue) unchanged.

1. ~~**`Player.TakeDamage(float)` → native detour; restore enemy→client damage routing.**~~ **DONE.**

2. **Re-enable cutscene sync (`CutsceneSync.cs`).** Uncomment the two patches, but convert
   `PlayCutscene`/`StopCurrentCutscene` broadcasts to **prefixes** if that suffices (they
   were prefixes and only crashed on the *replay call*, not the patch — verify). In
   `ApplyRemote`, replace `mgr.PlayCutscene(false)` / `mgr.StopCurrentCutscene(true)` with
   **native-pointer calls** (§4). Test both directions in two-instance.

3. ~~**Sweep the two-instance combat path.**~~ **DONE** (see the update box above). Remaining
   sub-item: restore the `NPCProjectilePool.Get(GameObject, Vector3, Quaternion) → NPCProjectile`
   avatar aim-redirect via a native detour that reads the returned projectile (polish only — an
   enemy firing at a remote avatar aims at the host's position; not a crash).

4. **Post the upstream issue** (`scratchpad/il2cppinterop-issue.md`) so a real fix can land
   and make all of this optional.

---

## 6. Suggested architecture (cheap insurance)

Keep the co-op **logic** in normal methods and let the detour body be a thin shim that
calls it. Then if an upstream fix arrives, you can revert a method to a Harmony patch (or
leave the detour — it keeps working) by touching only the shim, never the logic. Consider a
small `Net/NativeHooks.cs` helper that: resolves a native pointer from a `MethodBase`,
installs a `NativeHook<T>`, and stores the trampoline — so each new hook is ~10 lines, not
40. (Generics over `[UnmanagedFunctionPointer]` delegates are awkward; a per-signature
helper or hand-rolled delegates is fine.)

**Native detours survive an upstream fix** — they bypass the managed boxing path entirely
(MelonLoader `NativeHook` = MinHook/Dobby). At worst a future Il2CppInterop API rename
touches the ~2 pointer-resolution lines. Nothing here is throwaway.

---

## 7. Build / test loop

- Close the game, then `dotnet build src/Client/IronBlightMP.Client.csproj` (post-build
  deploys the DLL to `C:\dev\IronBlight-loadertest\Mods`; **also copy to
  `IronBlight-loadertest2\Mods`** for two-instance — the build only auto-deploys to copy 1).
- Single-instance: `IBMP_MODE=off IBMP_AUTOLOAD=1` launch of
  `C:\dev\IronBlight-loadertest\Iron Blight.exe -screen-fullscreen 0`.
- Two-instance: `scripts/launch-coop.ps1`.
- Native-detour spike: `IBMP_NATIVE_TEST=1`.
- Crash triage: dumps in `%LOCALAPPDATA%\CrashDumps`; `dotnet-dump analyze` +
  `setthread 0; clrstack -f`. **Note:** enemy-triggered crashes fire at *variable* times —
  a single "survived" run can be a false negative; run long / repeat, and isolate with
  `IBMP_UNPATCH` to remove noise.
- Toolchain: MelonLoader 0.7.3 / Il2CppInterop 1.5.1 is the pinned, working loader. The
  Il2CppInterop clone (`fix-unity6` branch) used for the upstream spike is in scratchpad;
  it does **not** fix our crash — don't ship it.

---

## 8. Key references

- Memory: `il2cpp-detour-fragility-1_01` (root cause + native-detour recipe),
  `loader-blocker-unity6003`, `build-run-loop`, `local-coop-testing`.
- Working template: `src/Client/Hooks/NativeDetourTest.cs`.
- Upstream issue draft: `scratchpad/il2cppinterop-issue.md`.
- Il2CppInterop internals (why it crashes): `Il2CppInterop.HarmonySupport/
  Il2CppDetourMethodPatcher.cs` (the `il2cpp_value_box` emit) and
  `Il2CppInterop.Runtime/Injection/InjectorHelpers.cs` (the class-resolution hooks).
