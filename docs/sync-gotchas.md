# Sync gotchas — per-subsystem reference

Hard-won, non-obvious lessons, grouped by subsystem. Read the section for the system you are
touching **before** changing it. Chronological history is in `docs/milestones.md`; the native-detour
recipe and x64 ABI details are in `docs/handoff-native-detours.md`.

Consolidated 2026-12-18 from older per-subsystem notes.

---

## General patterns (apply to any new sync feature)

- **Singleton-bound game.** `Player.instance`, `PlayerMovement.instance`, `PlayerInventory.instance`,
  `GunHandler.instance`, `Interaction.instance`, `NPCManager.instance`, `Flashlight.instance`… are one
  per process. Never create a second `Player`; remote peers are network-driven **dolls**.
- **Key replicated objects by the game's own save GUID.** `ObjectStateSave.GetGuid()` for world
  objects/loot, `NPCSpawner.GetGUID()` for enemies (wrap it: vanilla NREs when `objectStateSave` is
  unassigned → fall back to `ObjectStateSave.GetGuid()`, then `name_x_y_z`). Both instances load the same
  save, so GUIDs match. `SaveData`/`ObjectSaveData` doubles as the late-join snapshot schema.
- **Patch the low-level state mutation, not the high-level interaction.** Tool/proximity-gated entry
  points (`InteractionObject.InteractObject`, `PuzzleKeyHandler.UseCurrentKey`) replayed on a peer that
  lacks the tool do nothing. Patch the setter, then force the result on the peer.
- **Grace window + dedupe + suppress flag are mandatory.** The game re-calls state methods during
  save-restore right after scene load (→ ~4 s post-load grace window) and on timers with unchanged state
  (→ per-object+kind dedupe; only broadcast real changes). A `Suppress` flag stops apply→rebroadcast loops.
- **Animated setters flip state at the END.** Read the *intended target* in a Prefix (e.g. `ToggleDoor`:
  `forceClose ⇒ closed`, else `!isDoorOpen`); a Postfix sees the stale pre-animation value.
- **Gate cross-scene sync on `SceneSync.SameScene`** (avatars, enemy mirroring, client AI suppression).
- **Cold singletons.** `GunHandler.instance` / `PrefabHandler.instance` are **null until the local player
  first draws/fires a weapon**. Receive/apply paths must not depend on them: cache the asset and fall back
  to a `Resources.FindObjectsOfTypeAll` scan (pattern: `DecalSync.ResolveBloodTemplate()`).
- **`Resources.FindObjectsOfTypeAll` also returns OUR clones.** Skip anything rooted under an `IBMP_*`
  object (2026-12-18 bug: the avatar template scan picked the invisible self-shadow body).
- **Animator by hash only.** String-keyed `SetFloat/SetBool` throw an Il2CppInterop ReadOnlySpan crash —
  use `Animator.StringToHash` + the `int` overloads.
- **IMGUI:** `new GUIStyle(...)` / passing a GUIStyle to `GUI.Label` breaks under Il2CppInterop — use the
  default `GUI.Label(rect, text)` overload.
- **Never assume a free layer.** A late-2026 update named all 32 layers (31 = `Critter`). Choose layers at
  runtime by usage (see Self-shadow).
- **Native-detour shims fail open** (catch, log, run the original) and install lazily: the methodinfo
  pointer is 0 until the class is live (gate on `Player.instance != null`). A game update that changes a
  signature shows up as `[native] <Type.Method>: method is null` in `Latest.log`.

## Interop / hooking

- Plain Harmony on value-type-param methods crashes (`il2cpp_value_box`, 0x80131506) on our Unity 6000.3
  build — use native detours (`Net/NativeHooks.cs`). Calling a value-arg il2cpp method from managed code
  (`il2cpp_runtime_invoke`) crashes the same way → call its native pointer. Postfix trampolines can AV even
  without value params → prefer Prefix or a polling tick. Details + ABI: `docs/handoff-native-detours.md`.
- **Signature dumping:** reflection over the interop `Assembly-CSharp.dll` fails on dependency load.
  Use Mono.Cecil (metadata-only) or `System.Reflection.MetadataLoadContext` with a `PathAssemblyResolver`
  over `MelonLoader/Il2CppAssemblies` + the MelonLoader tree, `coreAssemblyName: "System.Private.CoreLib"`.
  `ilspycmd -t Il2Cpp.<Type> <Assembly-CSharp.dll>` also works for quick signature checks. Interop DLLs
  have stub bodies — signatures only.
- **Input:** the game uses the new Input System (legacy `UnityEngine.Input` throws every frame).
  Disabling Input System actions/maps does **not** stop gameplay input — block at the
  `void Handler(CallbackContext)` methods instead (list in `Hooks/CoopPauseHooks.cs`). Never block
  `MainMenu.TogglePauseMenu`.

## Networking / transport

- **Main thread:** LiteNetLib events fire inside `NetNode.Poll()` (`PollEvents`), called from the mod's
  update loop — handlers run on the main thread. Steam messages are pumped in `SteamTransport`'s poll.
  Never touch Unity from a LiteNetLib/background thread.
- **`Application.runInBackground = true`** (re-asserted on scene load) + `MainMenu.OnApplicationFocus`
  pause suppression: without them an unfocused instance stalls polling and drops the connection.
- **Connect window:** the host only accepts connections during its main-thread poll and stalls ~10 s at
  startup (detour install + autoload), so the client uses `MaxConnectAttempts = 60` (~30 s).
- **Two instances on one PC work** (Steam doesn't block it) — but **Steam relay P2P cannot loop to the
  same SteamID**: testing the Steam path needs two accounts. LiteNetLib stays the dev/loopback transport.
- **Steam P2P (`SteamTransport.cs`) uses raw `SteamNetworkingSockets.Internal` calls** on the game's
  Facepunch interop (`Il2CppSteamworks.*`). Hard rules:
  - `ClassInjector` can't subclass `SocketManager`/`ConnectionManager` (struct types in virtual signatures).
  - Managed events with non-blittable struct params (`OnConnectionStatusChanged`) don't marshal → register
    a raw native fn-pointer via `SteamNetworkingUtils.Internal.SetGlobalConfigValuePtr(201, fnPtr)`; keep
    the delegate in a static field.
  - In that callback read only the connection handle at offset 0; `GetConnectionInfo` NREs. Build a
    `Connection` via the implicit `uint` operator, not `new Connection()` + setter.
  - Host accepts on first sight (HashSet-gated `AcceptConnection`); pump
    `SteamNetworkingSockets.Internal.RunCallbacks()` each frame (not Facepunch `SteamClient.RunCallbacks`,
    which the game pumps and which throws re-entrantly). NetMsg offsets 0/8/184.
- **>2 players:** avatars/names are keyed by transport `peerId`, not a global id; `PlayerTransform` isn't
  relayed to third parties. Promote the handshake's `myId` to a host-assigned global id once, shared.
  `EjectionSync`'s `sourceKey` is already forward-compatible.

## Remote avatar ("doll") — `Sync/PlayerSync.cs`

- The player has no reusable third-person body (`oldBody` is a gutted stub; `Death Anim` is entangled with
  camera/skeleton/death — **don't retry cloning it**). Enemy prefabs are clonable: template =
  `NPC_Soldier_Pistol`, found via `Resources.FindObjectsOfTypeAll` after `Resources.LoadAll("")`.
- The prefab bundles two sibling rigs (`Mutant_3` and `Soldier_Pistol_Rigged`). Select the animator whose
  object/controller name contains "Soldier"; destroy the other variant.
- Rigs are **Generic** (`avatar == null`, `mixamorig:*` by name). Keep the clone's native controller +
  avatar; never swap in the first-person `Player` controller (frozen bind pose). A log line
  `clone had no controller — fell back to 'Player'` means the wrong template was picked.
- The soldier body child **ships disabled**: activate every ancestor of the Animator, then `Rebind()` +
  `Update(0f)`; verify `parameterCount > 0`.
- Strip AI (`NPC`, `NavMeshAgent`, …) **while the clone is inactive** so their Awake never runs.
- Walk/run clips carry AnimationEvents targeting the stripped `NPC` script → native crash with no managed
  stack the first time a doll walks. `PlayerSync.NeutralizeAnimationEvents` clears `clip.events`.
- Locomotion = single float `MoveSpeed` (0 idle / ~1.8 walk / ~3.5 run); controller also has `IsDead`,
  `IsAttack`, `IsStagger`, `DeathAnim`, `IsGetUp`. Sync FEET position (CharacterController centre/height).
- Hitboxes: doll `Body` (capsule) + `Head` (sphere) on layer 6 `NPC`, `Surface.Type.flesh`,
  `DamageableObject`, tagged `"Player"` with trigger colliders so enemy detection sees it.

## Enemies — `Sync/EnemySync.cs`, `Hooks/EnemyAiDetours.cs`

- Host runs AI; clients suppress `NPC.Update`, lazily spawn the NPC via its spawner, **puppetize** it
  (NavMeshAgent off, kinematic, no root motion) and lerp to host state (`NpcTransform`, ~15 Hz). Death via
  `NPC.Die()` after snapping to the host's death position (loot drops match).
- Client animator driven directly: `MoveSpeed` + `IsAttacking`/`IsAttackingDoor` (hash overloads).
- Multi-player aggro: retarget each NPC to the nearest standing player via
  `PlayerSync.PopulatePlayerTargets` (downed players excluded). `CanSeeTarget` is detoured — the
  late-2026 update added `CanSeeTarget60FPS` / `CanSeeTargetInternal`; check whether AI now bypasses our hook.
- Enemy-vs-client fire: vanilla fire/aim is bound to `Player.instance`, so the host **force-fires**
  `NPC.ZombieRanged(...)` at a remote avatar (args captured per `NPC.Variant`, fallbacks in `DefaultArgs`)
  and redirects projectile velocity toward `npcTarget` while `FiringAtAvatar` is set.
  **The aim redirect (`NPCProjectilePool.Get` postfix) is currently DISABLED** (1.01 postfix crash) —
  needs a non-postfix reimplementation.
- Projectile→avatar damage: `NPCProjectile.OnTrigger/OnCollisionEnter` → `CoopNet.SendPlayerDamage`;
  `CoopNet.SuppressPlayerDamageRoute` prevents the double route, `ProjectileHitDedupe` the Body+Head
  double count. The `Player.TakeDamage` host→client routing is still a spawner-scan heuristic.
- Client→host damage: `NPC.TakeDamage` on a client reports `NpcDamage` (spawner GUID) and suppresses local.
- Debug hotkeys (on unless `IBMP_DEBUG=0`): F6 spawn nearest spawner, F8 blowtorch, F9 animator dump, F10 self-revive, F11 force-down. F1 menu needs `IBMP_DEBUG=1`.

## World state — `Sync/WorldSync.cs`, `Hooks/WorldStateDetours.cs`

- Patched: `InteractionObject.ToggleDoor/UnlockDoor/SetState/Activate*Generator/ActivatePump/
  SetTargetAsTransform/MiscInteraction/NextPuzzleSwitchState`, `PuzzleLock.TryUnlock`.
- Tool-gated locks apply on the peer via `PuzzleLock.UnlockByLoadGame()` (unlocks + fires `onUnlock`).
- See General patterns for grace window / dedupe / animated-state rules.

## Loot — `Sync/LootSync.cs`

- Inventories are per-player; only **world loot** syncs (pickup → `ItemPickup` GUID → peer deactivates).
- Backpack upgrades intentionally not deduped (both players want capacity). Dropped items don't sync yet
  (vanilla dropped-weapon mag-refill bug — careful). Containers (`BoxItems`) untested.

## Scenes & cutscenes — `Sync/SceneSync.cs`, `Sync/CutsceneSync.cs`

- Each instance broadcasts its scene on load; a teammate in a different gameplay level is **followed** via
  `MainMenu.instance.OnLoadLevel(scene)` (guards: `_following`, skip `MainMenu`). Follower lands at the
  level's default entry and skips the leader's cutscene.
- Cutscene sync patched `CutsceneManager.PlayCutscene/StopCurrentCutscene` and replayed by index on the peer
  (`CutsceneManager` found via `FindObjectOfType`; static `.instance` is not set). **Currently DISABLED** —
  replaying `PlayCutscene(bool)` crashes (value-arg invoke); re-home via a native-pointer call.
  Interaction-spawned cutscenes (e.g. the dormitory car) can't replay: their manager only exists on the
  interacting peer.

## Downed / revive — `Sync/DownedState.cs`, `Sync/ReviveSystem.cs`

- `Player.Die()` is intercepted in co-op → downed (health = 1, `canMove = false`, `PlayerDowned`).
- Revive: hold **E** within 3 m of the downed avatar for 3 s → `PlayerRevive`. IMGUI ring indicator.
- Both downed → fade to black → `MainMenu.OnContinue(false)` (last autosave).
- Gaps: no bleed-out timer, no downed pose (avatar only tints), no distant marker.

## Combat, decals & ejection — `Sync/CombatSync.cs`, `Sync/DecalSync.cs`, `Sync/EjectionSync.cs`

- Only sync a shot when a round actually discharges.
- Friendly fire: `DamageableObject.TakeDamage` on a doll (native-pointer registry) → blood FX locally,
  `PlayerDamage` to the victim, suppress vanilla NPC destruction.
- `GunHandler.SpawnWallBloodDecal` is **never called on NPC hits** — broadcast blood from CombatSync's shot
  handler when the target is living (`DamageableObject` or `Surface.Type.flesh`); NPC hits are
  broadcast-only (game already drew local blood).
- Blood projection casts 5 rays (trajectory, horizontal spread, floor) within 4 m; decals offset along the
  normal (`0.006 + rand(0.001..0.008)`) to avoid z-fighting.
- Host must not echo decal relays back to the originating client (`SendToAllExcept`).

## Flashlight — `Sync/FlashlightSync.cs`

- **Sample, don't patch:** read `flashlight.enabled`/`intensity` each frame (catches on/off and the flicker
  coroutine). Edges reliable, intensity unreliable ~30 Hz, 1 s reliable heartbeat.
- Beam pitch comes from the flashlight's **actual forward** (heavily damped), not the camera.
- The game has no in-air beam geometry (lights + `light_03` cookie only, URP). A fake volumetric cone was
  prototyped and cut for the aesthetic — don't re-attempt without an art decision.
- Doll lights are cloned from the owner's Flashlight (range/angle/colour/cookie/shadows).

## Self-shadow — `Sync/LocalShadowSync.cs`

- Invisible `ShadowsOnly` clone of the soldier follows the local player's feet so teammates' lights and
  world lights cast your shadow.
- It lives on a layer the LOCAL flashlight excludes (no self-blob on near walls). The remote doll beam
  clones the owner's mask, so it must OR the layer back in (`FlashlightSync.EnsureDollLight`).
- The layer is chosen at runtime: first layer ≥ 8 with zero game objects that the main camera renders
  (currently 22 `IgnoreCollisionAll`). Before 2026-12-18 it fell back to 31 = `Critter`, which made the
  local flashlight ignore critters.
- On transient `Player.instance == null` frames **skip, don't Clear()** (thrashing bug); tear down on scene load.

## Pause & focus — `Hooks/CoopPauseHooks.cs`

- In co-op, Escape is a **personal** pause: hold `Time.timeScale = 1` from `MainMenu.Update` while paused,
  disable local `PlayerCamera` + `PlayerMovement`, free the cursor, and swallow the 24 gameplay
  `CallbackContext` handlers (native-detoured). Vanilla pause logic lives on `MainMenu` (`PauseMenu` is a stub).
- Opening the pause menu must not hard-skip the peer's cutscene.

## Difficulty / modifiers (not implemented)

- Difficulty is a bag of `Player.is*Mode` booleans (`isHardcoreMode`, `isRealisticReloadMode`,
  `isNoRunningWhileReloadingMode`, `isIronManMode`, `isSicknessMode`, `isCassetteMode`, …) + `GameModeSaveData`
  via `SaveSystem.SaveModifiers`. Enemy scaling needs no sync (host-run), but reload/movement/death rules are
  client-enforced → push the host's flags one-shot at join, before the world spawns (SkyCoop:
  `m_ExperienceMode` in `DataStr.SaveSlotSync`, applied in `ForcedCreateSave`).
