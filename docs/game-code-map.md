# Iron Blight — game code map (from Cpp2IL dump, 2026-08-24)

Recovered by statically dumping the IL2CPP binary — **no running loader required**. The
game's `Assembly-CSharp.dll` is **completely unobfuscated** (clean class/method names),
compact (~334 KB, 669 types of which most are third-party/compiler-generated), and has
**no existing networking** — we build all multiplayer ourselves.

> The dumped DLLs are derived from the game's copyrighted code — **kept out of git**.
> Regenerate anytime (see bottom). This file is *our* analysis and is safe to commit.

## How to regenerate the dump
```bash
# Build Cpp2IL (latest master) — needs the .NET SDK
git clone --depth 1 https://github.com/SamboyCoding/Cpp2IL
dotnet build Cpp2IL/Cpp2IL/Cpp2IL.csproj -c Release -f net10.0
# Dump (latest Cpp2IL master parses IL2CPP metadata v39 fine)
dotnet Cpp2IL/Cpp2IL/bin/Release/net10.0/Cpp2IL.dll \
  --game-path "C:\Steam\steamapps\common\Iron Blight" \
  --output-as dll_default --output-to ./cpp2il_out
# Then decompile ./cpp2il_out/Assembly-CSharp.dll in ILSpy/dnSpy for full source-ish view.
```
Confirmed: Unity 6000.3.15f1, "Using actual IL2CPP Metadata version 39", 121,341 methods,
0 errors, ~4.4s.

## Steam
The game bundles **`Facepunch.Steamworks.Win64.dll`** and uses it from managed code
(achievements, etc.) — so **Steam is exposed to C#**. We can drive Steam (friends,
lobbies, P2P/relay, rich presence) through the interop binding of *the game's own*
Facepunch.Steamworks — no need to bundle Steamworks.NET, and no separate SteamAPI init
(AppID 4001350 already initialized by the game). NB: this is **Facepunch.Steamworks**, not
the Steamworks.NET that SkyCoop/Reborn use — API differs, but Facepunch has first-class
lobby + `SteamNetworkingSockets` P2P/relay support, which suits our zero-config join goal.

## System map → co-op hook points

Mapping the §5 sync backlog in `docs/project-background.md` onto real classes/methods. These are candidate
Harmony patch targets; confirm signatures in ILSpy before patching.

### Player (local state to replicate)
- `Player` — `TakeDamage()`, `Die()`, `get/set_IsDead`, `ActivateWeapon()`,
  `HolsterWeapon()`, `DeactivateWeapons()`, `AddKill()`, `ZombieBite()`,
  `LoseHealthFalling()`. → health/death/weapon-state sync.
- `PlayerMovement` — `Movement()`, `FixedUpdate()`, crouch/sprint/ladder, `GroundCheck()`.
  → read local transform+stance each tick to broadcast; drive the remote avatar from it.
- `PlayerCamera`, `PlayerFootstepPlayer`, `PlayerTalk` — camera / footstep audio / voice. The visible
  body is the `ViewModelRigged` child (see sync-gotchas "Remote avatar"); the `PlayerBody` class is unused.
- `PlayerActions` / `IPlayerActions` — Unity Input System bindings (local input only).

### Enemies = zombie-type NPCs (the "abominations") — host-authoritative
- `NPC` — `Update()`, `CanSeeTarget()`, `ZombieRanged()`/`ZombieRangedRoutine()`,
  `AttackDoor()`, `StartWander()`, `UpdateHeadlessTarget()`, `ClampDistanceWithPlayer()`.
  → run AI only on host; sync transform/anim/target/attacks to clients; retarget to
  nearest of *all* players (single-player code assumes one player).
- `NPCManager`, `NPCSpawner`, `NPCWaveSpawner`, `EnemyWave` — spawn authority (host).
- `NPCProjectile`, `NPCProjectilePool` — ranged attacks to replicate.
- `NpcWaypoint`, `NpcWaypointManager` — patrol data (host-side).

### Combat / weapons
- `GunHandler` — `TryShoot()`, `ReloadGun()`, `DoFastReload()`, `CheckAmmo()`,
  `OnCockGun()`, `DropMagAmmo()`, `ToggleAim()`. → sync shots, the deliberate
  reload/magazine mechanics (core to the game's feel), aim state.
- `Gun`, `Ammo`, `WeaponModelRecoil`, `DynamicCrosshair` — weapon data/visuals.
- `MeleeWeaponAttackTrigger(Follow)`, `DamageableObject` — melee + damage application.

### Inventory & loot (host-authoritative to prevent dupes)
- `PlayerInventory` — `TryAddItem()`, `CanAddItem()`, `UseAmmo()`, `AddAmmo()`,
  `AddAmmoWithOverflow()`, `DropAmmo()`, `SubtractFromInventory()`, `SetBackpack()`.
- `AbstractInventoryItem`, `ItemData`, `InventorySlot`, `InventoryUI`, `BoxItems`,
  `ItemActions`/`IItemActions`.
- `ItemSpawner`, `ItemSpawnManager`, `ItemSpawnTrigger` — world loot placement (host).

### Interactive world (doors, puzzles, containers, pickups)
- `Interaction` — `Interact()`, `ScanObject()`, `UseStart()`, `UseEnd()` — the central
  interaction entry point; most world actions flow through here.
- `InteractionObject`, `DoorKey`, `PasscodePuzzleLock` (puzzle!), `ItemPlaceTool`.
- `LevelTransition`, `MapManager` — scene/area transitions (keep players in sync).
- Elevators (only Prasnova, v1.08): one car (transform scaled ~100x), 2 floors 88.5 m apart, ONE `elevatorButton`
  inside the car, 2 landing `Elevator_Door`s (objectType Door, `isElevatorDoor` @473, no `elevator` reference). No
  landing call panel: a landing door opens regardless of the car position, and 0x6886D0 (door tween end) re-toggles
  an elevator door that finished opening (auto-close). Co-op turns the landing door into the call + shaft interlock.
  `InteractionObject` with `objectType == elevatorButton` (the button rides inside
  the car). `InteractObject` -> `UseElevator` (RVA 0x6891D0; waits 4 s via `WaitForDoorsAndUseElevator` if a landing
  door `isDoorOpen`) -> `StartElevator` (0x686BC0): no-op unless `elevatorLight` enabled (power puzzle) and
  `!Player.isElevatorInUse`; next floor = (`GetCurrentFloorIndex` nearest + 1) % n; `LeanTween.move(car, floor,
  max(dist/2.5, 0.75)).setEase(easeInOutSine)`, `Player.ElevatorShake(true)`, `Interaction.isNoScan = true`; the
  onComplete clears them. Riding = the game parents `Player.instance.transform` to the car and never unparents.
  `Player.LoadElevatorPosition()` (on load, save `isInElevator` + Prasnova) puts the player at the nearer of
  `elevatorTopPositionForPlayer`/`elevatorBottomPositionForPlayer` (outside landing points). Not via `PressButton`.

### Scripted story / pacing (co-op design decisions)
- `Cutscene`, `CutsceneManager`, `CutsceneAnimSfxPlayer`, `PlayerTalk(Event)` — decide how
  cutscenes/scripted scares trigger with two players (pause both? gate on both present?).

### Save / persistence (shared campaign)
- `SaveSystem` — `SaveGame()`, `LoadGame()`, `LoadPlayerTransform()`, slot management
  (`GetNextWriteSlot`, `TryLoadValidSave`), `TickPlayTime()`, difficulty.
- `SaveDataManager`, `SaveData`, `SaveFile`, `FileSaveDataHandler`, `GameModeSaveData`.
- **`IDataPersistence`** (`LoadData()` / `SaveData()`) — world objects implement this and
  are driven by the save system. This is the seam for syncing/persisting shared world
  state; host owns the authoritative save.

### Misc managers seen
`GameManager`-style central object not obviously present; central-ish managers include
`AudioManager`, `AchievementManager`, `InputManager`, `FogManager`/`FogOfWarManager`,
`LightShadowManager`, `MeshColliderManager`, `ObjectVisibilityManager`, `MapManager`.
(There's also debug/cheat code like `ArmyKillAllZombies` and a `NoClipController` — handy
for testing.)

## Takeaways for the plan
1. **The dump track is fully unblocked** and the game is exceptionally moddable
   (unobfuscated, small, clean). We can design the entire protocol against real signatures
   now, while the *runtime loader* remains blocked on Il2CppInterop #274.
2. **Steam via Facepunch.Steamworks** simplifies the zero-config join story — plan around
   Facepunch lobbies + `SteamNetworkingSockets`, not Steamworks.NET.
3. **Enemies are single-player-assuming zombies** — multi-player retargeting is a core
   change, not just replication.
4. **`Interaction` + `IDataPersistence` are high-leverage seams** — a lot of world state
   funnels through these two, so they're priority patch points.
