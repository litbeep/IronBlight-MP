# Co-op sync design — mapped to Iron Blight's real code

Turns the `docs/game-code-map.md` inventory into an actionable protocol + patch plan,
using the decompiled fields/methods (Cpp2IL dump, 2026-08-24). Signatures below are real;
re-verify in ILSpy before patching. Host-authoritative model (see `docs/project-background.md` §4).

---

## 0. The central architectural fact: the game is singleton-bound to ONE player

Every core system is a singleton assuming a single local player:
`Player.instance`, `PlayerMovement.instance`, `PlayerInventory.instance`,
`GunHandler.instance`, `Interaction.instance`, `NPCManager.instance`,
`PasscodePuzzleLock.instance`. NPCs target a single `Transform npcTarget`.

**Consequence — do NOT try to instantiate a second `Player`.** That would fight the whole
codebase (duplicate singletons, input, cameras, inventory). Instead, mirror SkyCoop's
**"player doll"** approach:

- The **local** player stays the real `Player`/`PlayerMovement`/`GunHandler` (untouched
  input & control).
- Each **remote** player is a lightweight **avatar**: a `PlayerBody`-style model +
  `Animator` we drive purely from network state. It is *not* a `Player` component and
  never runs game logic. It only shows position/rotation/stance/animation/held weapon.
- All authoritative gameplay (enemy AI, loot grants, world state, save) runs on the host;
  clients send intents and render results.

This keeps us working *with* the game's architecture instead of against it.

---

## 1. Player presence & transform  → *milestone: "see my friend move"*
- **Read (local):** `PlayerMovement.instance` — `moveInput`/`move`, `isSprinting`,
  `isCrouch`, `isGrounded`, `isOnLadder`, plus the transform of the player body/camera.
  `PlayerMovement.instance.transform.position/rotation`.
- **Apply (remote):** drive the avatar transform; set stance flags for animation.
- **Patch/tick:** broadcast local transform+stance each network tick (not per-frame);
  interpolate on the receiving side. No Harmony patch needed to *read* — a `MonoBehaviour`
  tick reading the singleton is enough; patch `PlayerMovement.Movement()` only if we want
  input-event granularity.
- **Packet:** `PlayerTransform { pos, rot, yaw, flags(sprint/crouch/grounded/ladder) }`.

## 2. Player animation & held item
- **Source:** `PlayerBody.SetAnimation(AnimationState)`, `Player.ActivateWeapon(string)`,
  `HolsterWeapon()`, `DeactivateWeapons()`; `GunHandler.instance.currentGun`, `isAiming`,
  `isReloading`, `isMeleeAttacking`.
- **Patch:** Postfix `Player.ActivateWeapon`/`HolsterWeapon` and `PlayerBody.SetAnimation`
  to broadcast; apply to the remote avatar's Animator.
- **Packet:** `PlayerAnim { animState, heldWeaponName, aiming, reloading }`.

## 3. Combat / weapons (the deliberate reload/magazine feel is core)
- **Shooting:** Postfix `GunHandler.TryShoot()` → broadcast a shot (muzzle transform,
  direction, gun type, hit point). Host validates damage. Remote avatars play muzzle
  flash/smoke/recoil (`MuzzleFlashLightShine`, `GunSmoke`, `WeaponModelRecoil`).
- **Reload/magazine:** Postfix `ReloadGun()`, `DoFastReload()`, `CheckAmmo()`,
  `EjectMagazine()`, `DropMagAmmo()`, `CockGun()` to replicate the visible reload steps
  (`StartReloadStep`/`ProceedReloadStep`) on the remote avatar. This preserves the game's
  signature "manual, deliberate" reload as a synced animation.
- **Damage application:** `Player.TakeDamage(float)`, `NPC.TakeDamage(float)`,
  `DamageableObject`/`GunHandler.MeleeLand(DamageableObject)`. Route damage through the
  host (authoritative) to avoid double-application.
- **Packets:** `Shot{...}`, `ReloadStep{gun, step, fast}`, `DamageDealt{targetId, amount}`.

## 4. Enemies ("abominations" = zombie-type `NPC`) — host-authoritative
- **Authority:** only the host runs `NPC.Update()`/AI, `NavMeshAgent agent`,
  `SetDestination()`, `GetAlert()`, `Die()`. Disable/short-circuit NPC AI on clients
  (Prefix `NPC.Update` returning false when not host) and instead apply networked
  transforms/anim.
- **Multi-player targeting (core change):** NPCs use a single `npcTarget`/`CanSeeTarget
  (Vector3 targetPosition)`. Retarget to the **nearest of all players**: patch the
  target-selection path (around `Update`/`CanSeeTarget`/`ClampDistanceWithPlayer`) to pick
  min-distance among all player positions the host knows.
- **Identity:** `NPCManager.instance.npcs` is the roster; `NPCSpawner.GetGUID()` gives a
  stable id → use `spawner GUID` (+ index) as the network NPC id. Spawns via
  `NPCManager.SpawnNPCS()`/`NPCSpawner.SpawnNPC()` (host decides; broadcast spawns).
- **Sync:** host→clients `NpcState{ id, pos, rot, animMoveSpeed, alert, isDead }`;
  events `NpcSpawn`, `NpcDie`, `NpcRangedAttack` (`ZombieRanged`), `NpcAttackDoor`.

## 5. Inventory & loot (host-authoritative → no dupes)
- **Ammo model:** `PlayerInventory.instance` tracks per-type counts (`pistolAmmoCount`,
  `shotgunAmmoCount`, … + `*Max`) and `GetAmmoCount/AddAmmo/UseAmmo/DropAmmo` keyed by
  `Ammo.Type`. Guns are fixed fields (`pistol`, `smg`, `boltAction`, …).
- **Rule:** pickups/drops are *requests* to the host; host mutates authoritative state via
  `TryAddItem`/`AddAmmo`/`SubtractFromInventory` and broadcasts the result. Prefix
  `PlayerInventory.TryAddItem` on clients to send a request instead of applying locally.
- **World loot:** `ItemSpawner`/`ItemSpawnManager`/`ItemSpawnTrigger`; `SaveData` already
  serializes `itemSpawnTriggers` (which have fired) — reuse for consistency.
- **Packets:** `PickupRequest{objGuid}`, `InventoryGrant{...}`, `AmmoUpdate{type,count}`.

## 6. Interactive world (doors, puzzles, containers, generators, elevators)
This is the highest-leverage seam and the game already has a persistence model for it.
- **Central hub:** `Interaction.instance` — `Interact()`, `UseStart(bool isShoot)`,
  `UseEnd()`, `interactObject : IInterractable`.
- **World objects:** `InteractionObject` — doors (`isDoorOpen`, `isLocked`, `isSealed`,
  `ToggleDoor(...)`, `UnlockDoor()`, `SetDoorState(isLocked, isDoorOpen)`), multi-state
  switches (`currentState`/`maxStates`, `SetState(int)`, `NextPuzzleSwitchState()`),
  generators/pumps (`ActivateGenerator`/`ActivatePump`), elevators (`UseElevator`,
  `currentFloor`), breakables (`isBroken`). Each holds an `ObjectStateSave objectStateSave`.
- **Sync strategy:** Postfix the state-changing methods (`ToggleDoor`, `SetDoorState`,
  `UnlockDoor`, `SetState`, `ActivateGenerator/Pump`, `InteractObject`) to broadcast the
  new state keyed by the object's **GUID** (from its `ObjectStateSave`); clients apply the
  same setter. Because these mutate `objectStateSave`, save/late-join stay consistent.
- **Puzzle:** `PasscodePuzzleLock.instance` — `InputDigit(int)`, `onDigitPunched`,
  `onSequenceComplete`; broadcast digit entries so both players see progress.
- **Packet:** `ObjectState{ guid, kind, state, isOpen, isLocked, isBroken, floor }`.

## 7. Shared world state, save & load: host save = world, each player keeps their own player state
**Implemented** (`Sync/SaveSync.cs`, `Hooks/SaveDetours.cs`; kill-switch `IBMP_NO_SAVE_SYNC=1`; logs `[save-sync]`).
- **Source of truth.** The host's save JSON is the WORLD (`objectDatas`, `itemSpawnTriggers`, scene, flags). The
  client keeps its OWN PLAYER keys (`SaveKeys` in SaveSync.cs: health, inventory, ammo, position, ...) per host in
  `<saveDir>\IBMP_Coop\<hostKey>\player.json`, laid over the host's world on every co-op load.
- **Client save redirect.** While linked, the client's slot files + `saveindex.json` resolve into
  `IBMP_Coop\<hostKey>\` (`steam_<id>` / `lan_<addr>_<port>`), via native detours on `GetSlotPath`/`ResolveSavePath`/
  `get_saveIndexPath`. The client never writes the player's real slots; modifiers/gameMode/tutorial files stay shared.
- **Host mirroring.** Detour on `SaveGame(bool)` -> once the file is written, read it and send
  `SaveBlobBegin{id,packed size,sha256,scene,size}` + 32 KB `SaveBlobChunk`s of the Deflate-packed file (reliable; same path on LiteNetLib and Steam).
  The client reassembles and verifies the hash.
- **Coordinated load.** Detour on `MainMenu.OnContinue`: the host sends `LoadBegin{id,sha,scene,catchUp}` (blob first
  if it changed), fades + freezes, runs the original. The client builds the merged save (host JSON + own player keys;
  own position only if the profile is from the same scene), writes it as the only slot, runs the ORIGINAL
  `OnContinue`. After scene init + 1 s each side sends `LoadReady`; the host sends `LoadRelease` when both are
  ready (45 s timeout releases anyway). A client-side `OnContinue` is swallowed and becomes a `LoadRequest`
  (reason 0 catch-up, 1 reload). `SceneSync` does not follow during a round.
- **New Campaign.** The same round without a save: `LoadBegin` carries the new campaign id, the client runs the game's own `OnNewGame` at the
  same time as the host, and whoever is ready first waits with the level's opening held back (120 s limit).
- **Join.** On handshake the host pushes its latest save (taking a fresh `SaveGame(false)` first if its world scene
  differs from the last save) and a catch-up `LoadBegin`; the host itself does not reload.
- **Both down.** Only the host decides: normal = coordinated reload; Iron Man = `GameOver` packet, no reload (the
  mod's copies are never used to undo an Iron Man death).
- **Known risk:** `itemSpawnTriggers` is keyed by Unity instanceID, which may differ between processes.

## 8. Scene / level transitions
- `LevelTransition`, `Interaction`→`InteractionObject.levelTransition` (`Player.
  LevelTransition` enum), `Player.CheckLevelLeave(LevelTransition)`,
  `SaveSystem.GetSceneName()`. Coordinate who loads which scene and gate transitions on
  both players (co-op design choice). Patch `Player.CheckLevelLeave` to negotiate.

## 9. Health / downed / revive & death
- `Player.health`/`baseHealth`, `TakeDamage`, `Die()`/`DeathRoutine`, `get_IsDead`.
  Broadcast health + death; add a co-op **downed→revive** loop (not in base game) rather
  than instant death, so one player can save the other. Sync via `PlayerHealth{hp,downed}`.

## 10. Scripted story / cutscenes / pacing (design decision, not just plumbing)
- `Cutscene`, `CutsceneManager`, `PlayerTalk`, `Player.ToggleCutsceneLetterbox`,
  `dormEndCutscene`/`ElevatorShake`. Decide per-event: play for both (gate until both
  present) vs. play locally. Horror pacing depends on this — see `docs/project-background.md` §2.

## 11. Difficulty / game modifiers must match across players
`Player` exposes many mode flags (`isHardcoreMode`, `isRealisticReloadMode`,
`isNoRunningWhileReloadingMode`, `isIronManMode`, `isSicknessMode`, `isCassetteMode`, …)
and `SaveSystem.SaveModifiers(...)`/`GameMode`. Host's modifiers are authoritative and
pushed to clients at join, so reload/movement rules are identical.

---

## Priority patch/packet order (first playable slice)
1. Player transform + anim (doll) — §1/§2. *(the motivating demo)*
2. Scene sync + join snapshot via `SaveData` — §8/§7.
3. NPC replication + multi-target retargeting — §4.
4. Shooting + damage + reload replication — §3.
5. Interactive world state (doors/puzzles via GUID) — §6.
6. Inventory/loot host-authority — §5.
7. Health/downed/revive — §9.
Then cutscenes/modifiers polish — §10/§11.

## Reusable primitives to build once
- A **NetworkIdentity/GUID map** (reuse `ObjectStateSave` GUIDs where they exist,
  `NPCSpawner.GetGUID()` for NPCs) so every synced entity has a stable id.
- The **player-doll** prefab + a `RemotePlayer` driver component.
- A **"am I host / is this online"** guard used by every Prefix to no-op client-side AI and
  reroute client actions as requests.
