# Bugs in the original game

Bugs in Iron Blight itself, not in the mod, written up so they can be reported to the developers.

## 1. Random loot zones switch off after any save is loaded

**Status:** not reported. Found and reproduced 2026-12-22 on v1.08, without our mod (see "Test").

### Report text

> **Random item spawns stop working after loading a save**
>
> Version: 1.08 (Steam, Windows)
>
> The item spawn triggers that place random items based on the player's health and ammo stop working once a save has been loaded. They
> stay off for the rest of the campaign.
>
> **Steps**
> 1. Start a New Campaign and go on to Dormitory. Item spawn triggers work.
> 2. Save in Dormitory, then load that save with Continue.
> 3. Walk through an item spawn trigger that was not used before saving.
>
> **Expected:** items spawn, as they would have before loading.
> **Actual:** nothing spawns. Every item spawn trigger in the level is inactive. The same happens when entering a new level while a save
> exists.
>
> **Likely cause:** the save stores each trigger in `itemSpawnTriggers` as an object reference, which is written to the file as a Unity
> `instanceID`. These IDs change every time a level is loaded, so none of the saved entries match on load. A trigger without a match is
> set inactive. The loop also runs when the save belongs to a different level, where nothing can match.
>
> **How to see it in a save file:** save again after loading. Every entry in `itemSpawnTriggers` has `"val": false`, and the `name` field is empty.
>
> **Suggested fix:** store the trigger's name instead of a reference (the names already contain a unique ID, for example
> `Item Spawn Trigger: 7229d1cf`), leave a trigger on when the save has no entry for it, and skip the loop when the save is from another level.

### Evidence
- Scene files: all 78 triggers ship switched on (Tutorial 14, Dormitory 14, Prasnova 49, Epilogue 1; 129 spawn points). Names are unique within each level.
- Code (`SaveSystem.SaveGame` / `LoadGame`): saved as `{name: "", key: <reference>, val: activeSelf}`; `LoadGame` looks for an entry whose `key` is alive and has
  the same name, else `SetActive(false)`. The triggers have no `ObjectStateSave`, so nothing switches them back on.
- Saves: all 34 different save files on this PC (co-op, bench and backups) have every zone off, and none holds a spawned item. The Prasnova saves use 6 different sets of IDs with not one ID in common.
- Bench, both players: the 12 triggers sampled per level were off in Dormitory, Prasnova and the Epilogue.

### Test
Run on a copy of the installed game (same `GameAssembly.dll`) without our mod and with its own save folder. A small MelonLoader driver called the game's own
`OnNewGame`, `OnLoadLevel`, `SaveGame` and `OnContinue` and moved the player into the triggers.

| Step | Triggers on | Items |
| :-- | :-- | :-- |
| New Campaign, Tutorial, no save | 14 of 14 | |
| On to Dormitory, no save | 14 of 14 | 3 triggers entered: 4 items |
| Save in Dormitory | 11 of 14 (file says the same) | |
| Continue | **0 of 14** | 3 unused triggers entered: 0 items |
| Save again | file: 0 of 14 | |

Control, second copy: Dormitory loaded twice without a save = 14 of 14 both times. Prasnova with a Dormitory save on disk = **0 of 49**; Prasnova again with the save
files moved away = 49 of 49. So the save file causes it, not the level load.

- The driver hooks nothing. Comparing the game code in memory with the file showed 48 changed bytes, all from the loader: `SceneManager.Internal_SceneLoaded` /
  `Internal_SceneUnloaded` and the il2cpp runtime. No game script was changed.
- Not tested: a game without any loader, and dying instead of Continue.
- Run it again: `.review/vanilla-test/` (local only; `run.ps1` needs the two game copies `E:\IronBlight-bugtestA` and `B`, removed after the test).

### In co-op
The mod makes it slightly worse: it saves at every level exit, so a save always exists in the next level. In the original game the Tutorial -> Dormitory change does not
save by itself, so Dormitory's triggers are still on at the first visit if nothing else saved in the Tutorial.

### Our workaround
`src/Client/Sync/LootZoneRepair.cs`: after a load it switches the unused zones back on. `Sync/LootZoneSync.cs` remembers the used ones (stamp `ibmpLootZones` in the co-op save) and shares them.
**The repair only works around this bug and may have to go once the game fixes it.**
- It is separate from the sync (own file, own kill switch `IBMP_NO_LOOTZONE_REPAIR=1`, one call in `LootZoneSync.Refresh`), so it can be deleted while the sync stays.
- After every game update, check whether the bug is still there: run the test above, or load and save **with the repair off** and look for `"val": true` in `itemSpawnTriggers`. With the repair on, our own
  switched-on zones show up as true.
- The log helps: `[lootzone] the game left N zone(s) on after loading a save` means the bug is probably fixed.
- If the game fixed it: delete the repair. The sync still switches off what our stamp calls used, and old co-op saves keep loading (the game ignores the extra key).

## 2. Items from a random loot zone are not saved

**Status:** not reported. Found 2026-12-22 on v1.08 in the code and in the item prefabs (read at runtime); not reproduced in a game without our mod. Hidden behind bug 1: after a load no zone works anyway.

The items a zone places have no save ID. Dropped items get one (`SpawnItemInventoryDrop` sets the GUID, `wasSpawnedAtRuntime` and `prefabName`), but `ItemSpawnTrigger.OnTriggerEnter` only creates the object. An item the player
leaves lying there is therefore gone after a load, and its zone does not fire again.

**Suggested fix:** give these items the same three fields as dropped items.

In co-op our sync does exactly that, because both players need the same ID for an item. This part is not a removable workaround: the sync depends on it.

## 3. Continue in the Epilogue right after starting the game gives the speedrun ending

**Status:** not reported. Found 2026-12-22 on v1.08 in the code and seen on our host instance with the mod; not reproduced in a game without our mod.

`MultipleEndingObjectManager.Start` picks the ending from `SaveSystem.totalPlayTimeSeconds`, but `SaveSystem.LoadGame` fills that value from the save only later (`Player._LoadWithDelay`, one yield after `Player.Start`). After a fresh
start it is still 0, so a save made in the Epilogue always loads into the speedrun ending. Seen: save with about 20000 s ("too late"), game restarted, Continue: picked with 0 s, speedrun objects on.

**Suggested fix:** read the playtime from the save before the ending is picked, as `GetObtainedCuresFromSave` already does for the cures.

In co-op we leave this as it is; both players see the same ending.

## 4. An item taken right after loading a save comes back

**Status:** not reported. Found 2026-12-23 on v1.08 in the code and seen on two instances with our mod (3 of 5 items taken right after a load were back for the player who took them); not reproduced in a game without our mod.

`SaveSystem.LoadObjectState` does not switch an object on that the save lists as active: it starts `DelayedSetActive`, which waits 1 second and then calls `SetActive(true)` without looking at the object again. An item picked up
in that second is in the inventory and lies in the world again.

**Suggested fix:** call `SetActive(true)` at once, as is already done for `false`, or skip the call if the object was picked up meanwhile.

In co-op the loading screen now stays until that second is over, so it cannot happen there. If the game fixes it, `SaveSync.WorldUp` can go back to the shorter wait.

## 5. Difficulty and modifiers of a second New Game are ignored

**Status:** not reported. Found 2026-12-23 on v1.08, with our mod installed; not reproduced without it.

### Report text

> **The difficulty picked for a New Game is lost after returning to the main menu**
>
> Version: 1.08 (Steam, Windows)
>
> **Steps**
> 1. Start the game, load a save or start a game, then quit to the main menu.
> 2. Choose New Game, pick Hard and start.
>
> **Expected:** the new game runs on Hard. **Actual:** the difficulty is not saved; the game keeps the one stored before (Normal if there is none).

### Evidence

- First visit to the menu: clicking Hard writes `gameMode.json`. After one return to the menu the same click writes nothing.
- The panel (`NewGameMenu`) sits on an object that survives scene changes, but its difficulty buttons call `MainMenuCaller` on `3d GUI`, an object of the menu scene.
  After a reload the likely cause is that they still point at the destroyed first one (not inspected directly). The modifier toggles are probably affected too.

### Our workaround

Co-op only: `LobbyMenu.SaveNewGameChoice` writes the picked difficulty and the visible modifiers when a New Campaign starts. Single-player is unchanged.

## 6. A second click with a tool right after it opened a lock stops every animation

**Status:** not reported. Seen in our first Steam playtest (2026-12-23), reproduced 2026-12-24 on v1.08 with our mod installed and its workaround switched off; not tried without the mod.

### Report text

> **Clicking again right after a crowbar opened a jammed door breaks the game until it is restarted**
>
> Version: 1.08 (Steam, Windows)
>
> **Steps**
> 1. Go to a "Jammed Door" with the crowbar (for example the grocery store in Prasnova), take the crowbar in hand and use it on the door.
> 2. Click again within half a second after the door gives way.
>
> **Expected:** nothing, or "nothing to use it on". **Actual:** the door swings open again and again, the crowbar stays in the hand, the inventory opens but does not close, and quitting to the
> main menu does nothing.
>
> **Likely cause:** `PuzzleKeyHandler.WaitAndUnlock` keeps the player at `currentLock.playerMovePos` with a LeanTween `setOnUpdate` callback that runs 0.5 s longer than the unlock itself. The unlock already allows the tool
> to be used again, and `UseCurrentKey` then sets `currentLock` to null. The callback throws in every frame, `LeanTween.update` never gets to its end, and so no tween in the game finishes any more, including the
> `delayedCall` that would cancel this one.
>
> **Suggested fix:** keep the lock in a local variable for the callback, and leave `isPreventUse` set until the player is released.

### Evidence

- Bench, second click 0-50 ms after the unlock: the LeanTween loop is 71, then 132 frames behind and stays at `WaitAndUnlock>b__3`; the door's `ROTATE_LOCAL` tween restarts every 1.5 s; Tab opens the inventory, a second Tab does
  nothing; the main menu never loads.
- Only locks with `isMovePlayer` do this. Seen on both jammed doors in Prasnova (`c0dd4806`, `d85b10b2`); the nailed boards have no such position.

### Our workaround

`Hooks/TweenGuard.cs`, always on: takes the callback away from a tween that holds up the loop. Off switch `IBMP_NO_TWEEN_GUARD=1`.

## 7. Save points in Chapter 1 save again every time

**Status:** not reported. Seen in our first Steam playtest (2026-12-23), reproduced 2026-12-24 on v1.08 with our mod installed and its fix switched off; not tried without the mod.

### Report text

> **Autosave triggers in Dormitory can be used again and again**
>
> Version: 1.08 (Steam, Windows)
>
> **Steps**
> 1. In Chapter 1 go to an autosave point, for example the shed with the bolt cutters.
> 2. Walk out and in again a few times.
>
> **Expected:** one save, as in the later levels. **Actual:** the game saves every time. There are five save slots in rotation, so five passes replace all older saves.
>
> **Likely cause:** `triggerOnce` is off on all 16 `Game Save Trigger` objects in Dormitory. It is on for all of them in Prasnova and the Epilogue.
>
> **Suggested fix:** switch `triggerOnce` on for the Dormitory triggers.

### Our workaround

`Sync/SavePointSync.cs`, co-op only: sets `triggerOnce` when a player walks in. Off switch `IBMP_NO_SAVEPOINT_SYNC=1`.

## Also known
- **The shot that kills a tank zombie is cut off** (v1.08, host in co-op, 2026-12-24): `NPC.Die` writes to the enemy's spawner at its end, and the two tanks in Prasnova have none. The exception leaves `TryShoot` before the casing and the noise. Not checked without the mod. Fixed in `Hooks/CombatDamageDetours.cs`.
- **A New Campaign started without closing the game keeps the old playtime** (`MainMenu.OnNewGame` never resets `totalPlayTimeSeconds`; seen in the code only). It counts towards the ending.
- **A swapped melee weapon takes over the new one's durability** (v1.08, two of our instances with the drop sync off, 2026-12-22): a spade with 12 swapped for one with 3 lies on the ground with 3. Not checked without the mod.
- **Swapping a melee weapon before any weapon was drawn throws** in `InventoryUI.DropMelee` (no `GunHandler` yet): the bag gets the new durability, the item stays on the ground. Not checked without the mod.
- **An empty gun picked up again keeps the magazine it last had** (`TryAddItem` only writes ammo above 0; seen in the code). Fixed in co-op, because it gave the teammate free ammo.
- **Held cassette tapes are not saved** (v1.08, confirmed in single-player with `IBMP_MODE=off`): see "Vanilla v1.08 does not persist held tapes" in `sync-gotchas.md`. Not written up as a report yet.
