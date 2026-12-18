# Milestone history & hard-won lessons

> Moved here from the old project notes on 2026-12-18.
> Section numbers below (§N) refer to the layout of the old project notes; see `docs/project-background.md` for the other old sections.
> Distilled, per-subsystem gotchas live in `docs/sync-gotchas.md`; this file is the chronological record.

## Milestones (old §11)

0. **Environment probe** — ✅ done (§6). Findings in `docs/research-2026-08-24.md`.
1. **Loader + hello-world mod** — ✅ **DONE (2026-08-25).** MelonLoader v0.7.3 boots on
   6000.3.15f1; `src/Client` (`IronBlightMP`) loads, logs, and reads `Il2Cpp.Player.instance`.
   Dev setup: game copy at `E:\IronBlight-loadertest` (was `C:\dev\…` until 2026-12) (real install untouched);
   `dotnet build` auto-deploys the DLL to `<game>\Mods` (post-build target); relaunch to load.
   **Close the game before building** — a running instance locks the deployed DLL and the
   copy step fails.
2. **Static dump** — ✅ done. Latest Cpp2IL parses metadata v39; game dumped &
   mapped in `docs/game-code-map.md`. Steam confirmed exposed to managed code
   (Facepunch.Steamworks). Next: decompile `Assembly-CSharp.dll` in ILSpy for method
   bodies of the priority seams.
3. **Project scaffold** — ⏳ started: `src/Client` exists (net6 MelonMod). Still to add:
   `src/Server` split, transport interface + `Packet` + main-thread queue (mirror Reborn).
4. **Harmony sanity** — ✅ **DONE (2026-08-25).** `src/Client/Hooks/SanityHooks.cs`
   patches `Player.Start`, `Player.TakeDamage(float)`, and `GunHandler.TryShoot` (all on
   the co-op path); log confirms "3 game method(s) patched". Postfix bodies read args +
   instance fields, proving read access to live game state.
5. **Netcode skeleton** — ⏳ pipeline proven (2026-08-25). `src/Client/Net/` (LiteNetLib
   2.1.4, deployed to `UserLibs/`): `NetProtocol` (packet ids + key), `NetNode` (host/client
   endpoint, key-gated accept, packet dispatch, main-thread `Poll`), `CoopNet` (orchestrator).
   An in-process **loopback self-test** completes a full Welcome→Ack handshake — validates
   the whole pipeline without needing two instances or Steam.
   **First real sync DONE (2026-08-25):** `src/Client/Sync/CombatSync.cs` hooks
   `GunHandler.TryShoot` → sends a `PlayerShot` packet → the host node applies it. Verified
   in gameplay: 11 shots fired = 11 received (shotgun/aimed-rifle/SMG-burst all correct),
   ~7–17ms loopback RTT, no errors. Proves hook→serialize→send→receive→apply with real
   game events.
   **Real two-instance connectivity DONE (2026-08-25):** env-var mode select
   (`IBMP_MODE=host|client|loopback|off`, `IBMP_HOST`, `IBMP_PORT`) picks a role per
   process; `CoopNet.StartHost()`/`Connect()` added. Verified a full cross-process
   handshake between two separate game instances (host in `loadertest`, client in
   `loadertest2`) over localhost, ~200ms. Two key findings: (1) **Steam does NOT block two
   instances** of Iron Blight on one machine — local co-op testing is viable; (2)
   **`Application.runInBackground = true` is required** (Unity throttles unfocused windows,
   stalling LiteNetLib polling) — set in `ModEntry`, re-asserted on scene loads.
   Still to do: the remote-player avatar ("doll") + position/animation sync (the visible
   payoff), then the §5 backlog; later, Steam P2P transport for zero-config joins.
6. **Zero-config join** — Steam P2P relay (or UPnP+IP) connect between two accounts.
7. **Remote player avatar + position sync** — ✅ **DONE (2026-08-25).** `src/Client/Sync/
   PlayerSync.cs`: broadcasts local `Player.instance` transform (~20 Hz, `Sequenced`),
   receiver spawns a network-driven **capsule "doll"** (URP-Unlit red; own collider removed)
   and interpolates it. `PacketType.PlayerTransform`; host `SendToAll`, client `SendToServer`;
   avatars cleared/respawned on scene load. `IBMP_AUTOLOAD=1` auto-`MainMenu.OnContinue(false)`
   into the latest save for fast two-instance testing. Verified: two instances load into
   `Prasnova`, each sees the other's capsule track movement (position sync visually confirmed
   via the doll + its shadow).
   **Focus-pause + ground alignment DONE (2026-08-25):** (1) `Hooks/CoopPauseHooks.cs` patches
   `MainMenu.OnApplicationFocus` to suppress the vanilla pause-on-blur (skip original only when
   `hasFocus==false`); combined with `Application.runInBackground=true`, an unfocused instance now
   keeps simulating AND rendering — the shared world no longer freezes when a player alt-tabs
   (also makes two-instance testing far easier). (2) Avatar is now a **ground-aligned humanoid
   placeholder** (body capsule + head sphere, URP-Unlit, per-peer hue) instead of a floating
   capsule — we sync FEET position (via `CharacterController` center/height) since `Player`'s
   transform sits at the controller centre.
   **Superseded finding — the *player* has no reusable body, but *enemies* do:** Iron Blight is
   first-person, so `Player` has no third-person body (`oldBody` is a gutted stub; `Death Anim` is
   coupled to the death sequence). We first assumed this meant a **custom AssetBundle** was required.
   It isn't — **enemy NPC prefabs are fully rigged and clonable** (see the milestone-7 rigged-model
   update below). Discovery tool: `Sync/PlayerModelProbe.cs` (`IBMP_PROBE=1`). Game uses the **new
   Input System** (legacy `UnityEngine.Input` throws).
   **Rigged soldier model + walk/run animation DONE (2026-08-25):** `PlayerSync.CreateDoll` now
   clones the game's own `NPC_Soldier_Pistol` prefab (found via `Resources.FindObjectsOfTypeAll`
   after a startup `Resources.LoadAll("")`) — a real textured, animated third-person soldier instead
   of the capsule. A `stance` byte (crouch/sprint/moving bits) rides `PacketType.PlayerTransform`;
   locomotion is driven by the native controller's single `MoveSpeed` float (blend tree: 0 idle /
   ~1.8 walk / ~3.5 run). **Four hard-won lessons (see memory `remote-player-model`):** (1) the prefab
   **bundles two variant rigs as siblings** — a `Mutant_3` body (ctrl `Ranged Mutant`) and the
   `Soldier_Pistol_Rigged` body (its own animator, ctrl `Soldier_Pistol`); `GetComponentInChildren<Animator>`
   grabs the mutant first, so select the *soldier* animator by name and `Destroy` the other variant or
   you render a mutant stacked on the soldier; (2) the rigs are **Generic (`avatar==null`)** animating
   `mixamorig:*` bones by name — do NOT null the avatar and do NOT swap in the first-person `Player`
   controller (humanoid-muscle clips → frozen bind pose); keep the clone's native controller+avatar;
   (3) the soldier body child **ships DISABLED**, so activating only the clone root leaves the Animator
   inactive-in-hierarchy → `parameterCount==0` and every `SetFloat` is a silent no-op — walk the
   Animator's **ancestor chain** and `SetActive(true)` each link, THEN `Rebind()` + `Update(0f)`;
   (4) strip AI (`NPC`/`NavMeshAgent`/…) **while the clone is still inactive** so their Awake never
   fires. The controller also exposes `IsDead`/`IsAttack`/`IsStagger`/`DeathAnim` for later.
   Still to do: crouch/aim poses (no matching states in this controller yet), weapon/FX on the avatar.
   See §5 backlog for the rest.
8. **Interactive world state (doors/locks/switches/puzzle-locks)** — ✅ **DONE (2026-08-25).**
   `src/Client/Sync/WorldSync.cs` + `PacketType.ObjectState(7)` `{guid, kind, state}`. Harmony-
   patch the LOW-LEVEL `InteractionObject` state methods (`ToggleDoor`, `UnlockDoor`, `SetState`,
   `Activate/DeactivateGenerator`, `ActivatePump`, `SetTargetAsTransform`, `MiscInteraction`,
   `NextPuzzleSwitchState`) + `PuzzleLock.TryUnlock`, and force the same result on the peer keyed
   by the object's **`ObjectStateSave` GUID**. Verified: normal doors and the blowtorch-cut sealed
   bar sync cleanly both ways. **Three hard-won lessons (see memory):** (1) patch low-level state
   methods, NOT the high-level tool-gated `InteractObject`/`UseCurrentKey` (replaying those on a
   client without the tool is a no-op); (2) the game re-calls state methods during save-restore and
   on auto-close timers — a **post-scene-load grace window** + **per-object dedupe** are required or
   it echoes bogus/looping state forever; (3) `ToggleDoor` is animated and flips `isDoorOpen` only
   at the END — read the target state in a **Prefix** (forceClose ⇒ closed, else toggle), not the
   stale post-value in a Postfix, or the door syncs one interaction behind (inverted). Tool-gated
   locks apply via `PuzzleLock.UnlockByLoadGame()` (unlocks + fires onUnlock without the tool).
   Known gap: none critical; item-usage props all route through `PuzzleLock` so far.
9. **Friendly-fire combat & environmental decal sync** — ✅ **DONE (2026-08-26).**
   `src/Client/Sync/CombatSync.cs`, `DecalSync.cs` + `PacketType.PlayerDamage(5)`, `SurfaceDecal(20)`,
   `WallBloodDecal(21)`, `ExplosionDecal(22)`. Players can hurt and be hurt by each other, and all
   environmental decals (bullet holes on concrete/wood/metal/dirt, wall/floor blood splatters, and
   explosions) are synchronized bidirectionally across peers.
   **Four hard-won lessons & architectural discoveries:**
   (1) **Avatar hitboxes MUST be on `Layer 6 ('NPC')`**: `GunHandler.TryShoot` masks out irrelevant
   layers; enemies live on Layer 6 (`NPC`). The avatar doll's `Body` (CapsuleCollider) and `Head`
   (SphereCollider) nodes must be set to `Layer 6` with `Surface.Type.flesh` and `DamageableObject`.
   (2) **Friendly fire damage interception**: Harmony Prefix on `DamageableObject.TakeDamage`
   identifies avatar dolls via an `_avatarDamageables` native pointer registry, triggers blood spray
   particles + audio locally, and sends `PacketType.PlayerDamage` to the victim's `Player.instance.TakeDamage(amount)`
   while returning `false` to suppress vanilla NPC destruction on the avatar.
   (3) **Multi-directional blood projection**: Vanilla `SpawnWallBloodDecal` only checks a single
   vector. When flesh is struck, `DecalSync.SpawnBloodSplatterDecals` casts rays in 5 directions
   (bullet trajectory, horizontal spread, and down to the floor) to project blood splatters on all
   adjacent walls/floors within 4 meters and broadcasts exact `{pos, normal}` to peers.
   (4) **Z-fighting mitigation**: Coplanar decal placement causes flickering textures. Applying
   normal-axis micro-offsets (`pos + normal * (0.006f + Random.Range(0.001f, 0.008f))`) lifts each
   decal off the geometry and gives overlapping splatters distinct depth micro-layers.
   **Two more lessons (2026-08-26 follow-up):** (5) **NPC blood never routed through the patched
   method.** `GunHandler.SpawnWallBloodDecal` (the only blood-decal method) is **never called on NPC
   hits** — the game spawns NPC blood another way — so our Harmony patch on it was dead and only
   friendly-fire blood synced. Fix: detect a living target in `CombatSync`'s shot postfix
   (`dmg != null` OR `Surface.Type.flesh`) and broadcast blood splatters there, with a `spawnLocal`
   flag so NPC hits **broadcast-only** (the game already drew the local blood) while avatar hits still
   spawn locally. (6) **Cold-client blood couldn't resolve a prefab.** `PrefabHandler.instance` AND
   `GunHandler.instance` are both **null until the local player first draws/fires a weapon**, so an
   idle player getting shot rendered no blood until they fired. Fix: `DecalSync.ResolveBloodTemplate()`
   caches a blood prefab and, when the singletons aren't alive yet, falls back to a **`Resources`
   scan** (name contains "blood" + reads as a decal or has a `DecalProjector`) — works before any
   local weapon activity.
10. **Flashlight sync + look-pitch** — ✅ **DONE (2026-08-26).** `src/Client/Sync/FlashlightSync.cs`
    + `PacketType.FlashlightState(25)` `{on, intensity, sourceKey}`. `Il2Cpp.Flashlight` is a
    camera-bound **singleton** (`Flashlight.instance`) with `flashlight` (spot beam), `flashPointLight`
    + `itemLight` (wide spot fills), `TurnOn/OffLight`, `StartFlicker`/`StopFlicker`, `FlickerRoutine`.
    Remote peers have none, so we recreate a spot + fill light on the doll, **cloned from the owner's
    own Flashlight** (range/angle/colour/`cookie`/shadows) so beam + soft shadows match vanilla exactly.
    Instead of patching the on/off/flicker methods we **SAMPLE `flashlight.enabled`/`intensity` each
    frame** — one path catches on/off AND the coroutine flicker; edges go reliable, intensity streams
    unreliably at 30 Hz, a 1 s reliable heartbeat heals a lost final edge. Also added **look-pitch** to
    `PacketType.PlayerTransform` (appended float, back-compat guarded): the doll body stays upright while
    `FlashlightSync.OrientBeam` tilts the beam. **Pitch is read from the flashlight's ACTUAL forward,
    not the camera** — the game heavily damps the flashlight (it barely tilts at full look-up), so
    camera pitch is far too extreme. **Beam-asset finding (probe `IBMP_FLASHLIGHT_PROBE=1`):** the
    flashlight is **lights + a cookie (`light_03`) only — zero geometry**; the game draws no visible
    in-air beam, and URP (no HDRP volumetrics) ships none. A custom additive fake-beam cone was
    prototyped and **cut** — didn't fit the no-HUD horror aesthetic. Local-testing tooling added:
    `scripts/launch-coop.ps1` (host-left / client-right window tiling; targets the `UnityWndClass`
    window, not the MelonLoader console).
11. **Local self-shadow (you cast a shadow when a teammate lights you)** — ✅ **DONE (2026-08-26).**
    `src/Client/Sync/LocalShadowSync.cs`. Iron Blight is first-person: the local `Player` has **no
    third-person body mesh**, so when Player 1 shines their flashlight on Player 2, P1 sees P2's doll
    shadow but **P2 saw nothing of themselves**. Fix: spawn an invisible shadow-caster body for the local
    player — clone the same rigged soldier the doll uses (via the extracted `PlayerSync.BuildVisualModel`),
    follow it to the player's feet each frame, drive its walk/run from `PlayerMovement`, and set every
    renderer to **`ShadowCastingMode.ShadowsOnly`** (casts a shadow, renders zero pixels → never clips the
    FP camera). **Three lessons:** (1) put the body on a dedicated **free layer** and clear that bit from the
    LOCAL `Flashlight`'s cull masks (`flashlight`/`flashPointLight`/`itemLight`) so your own head-mounted beam
    never throws a giant self-blob onto the wall/map you're reading; (2) the **remote doll beam MUST re-include
    that layer** (`FlashlightSync.EnsureDollLight`: `cullingMask |= 1<<LocalShadowSync.ShadowLayer`) — it clones
    the owner's now-modified mask, so without the OR a teammate's beam ignores your body and the whole feature
    silently does nothing; world lights (`cullingMask` = Everything) cast it for free; (3) on transient
    `Player.instance == null` frames (load/cutscene flicker) **skip, don't `Clear()`** — clearing every flickery
    frame thrashed the body so it never stuck (the client-never-spawned bug); real teardown is on scene load.
    Toggle off with `IBMP_NO_SELF_SHADOW=1`.

Then iterate down the §5 backlog.

**Longer-horizon / speculative feature ideas** (new co-op mechanics beyond raw
singleplayer-parity sync — e.g. barricades, hauntings) are parked in
[`docs/future-ideas.md`](docs/future-ideas.md), mostly gated on having a Mono build.

---

## Environment probe & loader history (old §6) — RESOLVED (2026-08-24)

Inspected the install at `C:\Steam\steamapps\common\Iron Blight`. Findings:

1. **Scripting backend: IL2CPP.** ✅ `GameAssembly.dll` (66 MB) in root, plus
   `Iron Blight_Data/il2cpp_data/Metadata/global-metadata.dat` (13.9 MB). No shipped
   managed `Assembly-CSharp.dll` — but it *is* listed in `ScriptingAssemblies.json`, so
   the game namespace exists and can be dumped/interop-generated.
2. **Unity version: 6000.3.15f1 (Unity 6.3).** ✅ Read from `globalgamemanagers` header
   (build-guid `e775223efe7640f3b90185d811aeb135`). **This is a very new engine build**
   — loader support may be bleeding-edge (see §6 risk below).
3. **Loader choice: MelonLoader (modern).** Unity 6 IL2CPP means the **Il2CppInterop +
   Cpp2IL** toolchain — *not* the old Unhollower that SkyCoop (older TLD/IL2CPP) used.
   Requires **MelonLoader ≥ 0.6.6 (0.7.x nightly likely needed for Unity 6.3)** or
   BepInEx 6 (BleedingEdge). Reference DLLs will be `Il2CppInterop.Runtime.dll` +
   `Il2Cpp*`-prefixed assemblies the loader generates on first launch — **different
   names than SkyCoop's `.csproj`.**
4. **Steamworks: native, already linked.** ✅ `Iron Blight_Data/Plugins/x86_64/
   steam_api64.dll` present; `steam_appid.txt` = **4001350**. The game already
   initializes Steam, so our Steam P2P layer inits against 4001350 — we still bundle
   `Steamworks.NET.dll` (managed wrapper) for our own calls, as SkyCoop does.
5. **Anti-tamper / EAC:** none observed (plain IL2CPP Unity build, no EAC/BE binaries).
   Confirm no anti-cheat before shipping, but modding looks unobstructed.
6. **Community scene:** unknown / likely none yet (game is 0 days old). We're early —
   expect to build tooling ourselves. Re-check for an Iron Blight modding
   Discord/Thunderstore/Nexus periodically.

### ✅ Loader BOOTS — feared blocker does not affect our build (tested 2026-08-25)
We feared Unity 6000.3 would crash loaders (open Il2CppInterop bug
[#274](https://github.com/BepInEx/Il2CppInterop/issues/274): `Internal CLR error
(0x80131506)` in `il2cpp_runtime_invoke`, reported for a *different* game at 6000.3.6f1).
**Empirically, it does not affect Iron Blight 6000.3.15f1.** With **MelonLoader v0.7.3**
(manual x64 install) on a copy of the game:
- Il2Cpp **assembly generation succeeded** (Cpp2IL/Il2CppInterop handled metadata v39);
- the game **boots to the main menu** normally;
- our **mod loads** ("1 Mod loaded") and its lifecycle callbacks fire;
- **game interop works** — our code read `Il2Cpp.Player.instance` live.

So **milestone 1 is done** (see §11). The benign-looking log noise ("Failed to restore
N fields/methods", "IL unstrip … failed", a first-try ".NET domain" fallback) is normal
Il2CppInterop best-effort output, not errors. Full detail: `docs/research-2026-08-24.md`.

Loader choice note: BepInEx 6 shares the same Il2CppInterop core, so it wasn't a
workaround anyway — but moot now; **MelonLoader works and keeps us aligned with the
SkyCoop/Reborn template** (see §3).

**Steam:** the game uses **Facepunch.Steamworks** in managed code (interop DLL
`Il2CppFacepunch.Steamworks.Win64.dll` generated), so Steam (lobbies +
`SteamNetworkingSockets` P2P/relay) is available via interop — no Steamworks.NET, no
separate init. The game's code is unobfuscated & small; full map in `docs/game-code-map.md`.

### ⚠️ Plain Harmony crashes since game 1.01 — we use NATIVE DETOURS (re-validated 2026-12-18)
Game patch 1.01 (2026-08-26) made Harmony patches on methods with **value-type params**
(float/bool/Vector3/CallbackContext) crash in Il2CppInterop's trampoline
(`il2cpp_value_box`, ExecutionEngineException 0x80131506). Re-tested on the **current build**
(Steam build 27095103 — engine still 6000.3.15f1, GameAssembly 66→71 MB) with **MelonLoader
0.7.4-ci.2707 / Il2CppInterop 1.6.0-ci.1191** (has upstream #291): plain Harmony **still
crashes ~29 s into gameplay**. So:
- **Hook value-type-param methods with raw native detours** (`Net/NativeHooks.cs`,
  `Hooks/*Detours.cs`), not Harmony. Harmony is fine for reference-only signatures. Recipe,
  x64-ABI gotchas (Vector3 by hidden pointer, bool = `byte`) and bisect tooling:
  `docs/handoff-native-detours.md`.
- **Loader:** MelonLoader **0.7.4 CI nightly** (alpha-development, `winhttp.dll` proxy). No
  stable release since 0.7.3. Watch **MelonLoader 0.8.0 + Il2CppInterop v2** (ML PR #1180,
  Interop PR #238) — likely to make plain Harmony viable again; re-test then.
- The **Mono beta branch** the dev floated (2026-08-27) never shipped — IL2CPP is the only path.
- Test copies live at **`E:\IronBlight-loadertest`** and **`E:\IronBlight-loadertest2`**
  (csproj `IronBlightDir`, `scripts/launch-coop.ps1`).

Full detail: **`docs/research-2026-08-24.md`**, `docs/handoff-native-detours.md`.

---

## Toolchain & IL2CPP crash history (consolidated 2026-12-18)

### Game 1.01 broke the mod (2026-08-26 → fixed 2026-08-27)
- Patch 1.00→1.01 (build-guid `e775…` → `102cd469…`, engine unchanged) made both instances crash seconds
  into gameplay: access violation in `coreclr` inside `Il2CppInterop.il2cpp_value_box`, raised from a
  Harmony detour trampoline marshaling a value-type argument. Systemic, showed up as whack-a-mole:
  postfix trampolines AV even without value params; some methods (`Player.TakeDamage(float)`) were
  unpatchable by Harmony in any form; calling value-arg methods (`CutsceneManager.PlayCutscene(false)`)
  from managed code crashed in `il2cpp_runtime_invoke`.
- Spikes that did NOT fix it: Il2CppInterop 1.5.3 (latest release then); Il2CppInterop `master`
  (+#266/#267) and `master` + PRs #280/#281. Gotcha when swapping in a self-built Il2CppInterop: #267 adds a
  `TerraFX.Interop.Windows` dependency — copy `TerraFX.Interop.Windows.dll` next to the swapped DLLs or
  MelonLoader logs `No Support Module Loaded!` and patches silently never apply (looks like a false
  "survived"). Building Il2CppInterop needs `global.json` relaxed (`rollForward: latestMajor`).
- Root-cause theory then: Il2CppInterop's signature-scanned internal hooks (`Class::Init`,
  `Class::FromIl2CppType`, `GetTypeInfoFromTypeDefinitionIndex`, `GetFieldDefaultValue`) mis-resolve on
  Unity 6000.3, corrupting class resolution → bad class pointer → AV in `il2cpp_value_box`.
- **Fix: raw native detours** (`MelonLoader.NativeUtils.NativeHook`) for every value-type-param patch —
  args arrive via plain native marshaling, never touching `il2cpp_value_box`. Two-instance stable ~5 min.
  Recipe in `docs/handoff-native-detours.md`.

### Mono branch idea (2026-08-27) — never happened
- The developer (Ronesans Interactive), aware of the mod, was open to shipping an opt-in Mono Steam beta
  branch alongside the default IL2CPP build (precedent: Schedule I) and floated making co-op official.
  A Mono build would have let us delete all native-detour scaffolding. As of 2026-12-18 it never shipped;
  IL2CPP is the only path.

### Re-validation on the December build (2026-12-18)
- Game: Steam build 27095103 (GameAssembly 66→71 MB, metadata 13.9→15.7 MB, engine still 6000.3.15f1,
  metadata v39). Patches 1.01–1.05, gamepad, Cassette Saves (2026-11-16), six-endings update (2026-12-04),
  Epic Online Services / PlayEveryWare plugin added 2026-11-17 (no multiplayer announced).
- Upstream: Il2CppInterop PR #291 (v1.6.0, 2026-12-02) fixed a `Class::GetDefaultFieldValue` mis-hook on
  6000.3 (the "Class::Init signatures exhausted" warning turned out to be a red herring); #301 fixed a
  `GetTypeInfoFromTypeDefinitionIndex` loop. Both are in **MelonLoader 0.7.4-ci.2707** (Il2CppInterop
  1.6.0-ci.1191). Open fallbacks: Il2CppInterop PR #302 / issue #284 (imm32 signature); long-term
  MelonLoader 0.8.0 + Il2CppInterop v2 (ML PR #1180, Interop PR #238).
- Result on 0.7.4-ci.2707: assembly generation, boot and class injection fine; **plain Harmony still
  crashes** (~29 s, same `il2cpp_value_box`); the native-detour build runs two instances cleanly after
  fixing `NPC.CanSeeTarget`'s new 4th bool, the client connect window, the avatar-template self-pick and
  the self-shadow/Critter layer clash.
