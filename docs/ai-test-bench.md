# AI test bench

Drives a host + client pair from the command line: spawn enemies, put each player anywhere, read what the AI thinks on
both sides. `scripts/aitest.ps1` (outside) talks to `src/Client/Debug/AiTest.cs` (inside the mod, one text command per line,
one JSON reply). The server exists only when `IBMP_AITEST_PORT` is set, and listens on 127.0.0.1 only.

```
aitest.ps1 up                                   # both instances on a hidden desktop, waits until connected
aitest.ps1 both god on=1
aitest.ps1 spawn prefab=tank at=-40,15,36 yaw=90   # type set on both peers; without at= it appears at its spawner
aitest.ps1 layout cover npc=<id> hold=1         # place both players, leave the AI frozen
aitest.ps1 host see id=<id>                     # who can this enemy see, and what is in the way
aitest.ps1 host ai on=1                         # go
aitest.ps1 watch seconds=10 every=0.5           # host vs client, over time
aitest.ps1 host events since=0 id=<id>          # alert / target / attack / health changes
aitest.ps1 down                                 # stops only the instances `up` started
```

Enemies outside the scene's lists (soldier rifle/shotgun/sniper, gopnik, headless, poison, taller): `prefabs all=1` and
`setprefab spawner=<id> prefab=NPC_Soldier_Rifle all=1` load every NPC asset once (`Resources.LoadAll`); run the setprefab
on BOTH peers, then `spawn spawner=<id>` on the host.

New for melee tests: `state` also reports `sickness`, `sicknessMode`, `bitRoutine` (Player.getDamagedRoutine); `sick on=1 pct=0..1` sets the sickness mode/level; `stagger id=<id>` calls `NPC.OnStagger` natively (damage alone does not stagger). Tank: `setprefab spawner=<free id> prefab=tank` then `spawn spawner=<id>` (a plain `spawn prefab=` ignores the prefab).

`Get-Help scripts/aitest.ps1` lists the actions; `aitest.ps1 host help` lists the in-game commands.

## Placing players
- Layouts: `together split far indoors outdoors inout`, and around an enemy `cover hidden flank frontback`. `seed=N` gives
  other spots. `layout custom host="..." client="..."` takes any `points` query (`where= los= min= max= reach= samefloor=
  npcclear= sort=`). `save name=` / `load name=` keep exact spots (local, `scratchpad/ai/spots.json`).
- Each layout ends with a report of where the players really are. Trust that and `see`, not the layout's name: "blocked" is
  measured at head height, the game's own check aims lower.

## Things to know
- `see`: `coop` = `NPC.CanSeeTarget` through our detour, `vanilla` = `CanSeeTargetInternal`, which we don't hook.
- `compare`: `Diff` values are host/client. Targets are translated first, so `client` means the same player on both sides.
- A type change (`setprefab`) has to reach both peers before the spawn; `aitest.ps1 spawn prefab=` does that.
- Positions: `feet` is what to compare with enemies and dolls. The player's own transform (`pos`) sits 1.15 m higher.
  `tp at=` takes a floor position, but with `snap=0` it sets `pos` itself: add 1.15 m to the floor height or the player is stuck in it.
- `NavMesh.CalculateTriangulation` is stripped from the game, hence the ray-column sampling in `AiTestPoints.cs`.
- The instances continue the latest save. Every copy of the game shares ONE LocalLow save root, so a bench host and the
  user's own co-op host both write `IBMP_Coop\host` unless the bench sets `IBMP_SAVE_TAG=<tag>` (-> `IBMP_Coop\host_<tag>`,
  client `<hostKey>_<tag>`): pass `-HostEnv @{ IBMP_SAVE_TAG = 'bench' } -ClientEnv @{ IBMP_SAVE_TAG = 'bench' }` to `up`
  whenever someone may be playing. A new tagged folder is seeded from the vanilla slots.
- Save/inventory commands: `savegame [trigger=1]`, `lastinv [slot=N] [call=1]` (MainMenu.slotToLoad, latest path,
  LoadLastSceneInventory), `keyvis [refresh=1]` (collectedKeys vs the backpack key objects; refresh = Player.SetKeys),
  `dbgmenu op=dump|grant_ammo type=pistol amount=8`. Inventory: `demo step=tShow/HideInventory`.

## Throttling (so the owner's foreground game stays smooth)
`aitest.ps1 up` throttles the two instances it starts, and only those pids: `-FpsCap 30` (default), `-Cores 4` logical processors
each, `-Priority BelowNormal`, `-Prefer slow|fast`. `-FpsCap 0` turns all of it off (no cap, Normal priority, all cores).
- **Frame cap**: `IBMP_FPS_CAP` is read by `Debug/BenchThrottle.cs`, which writes `Application.targetFrameRate` and
  `vSyncCount = 0` every frame while a cap is held (the game's saved vsync/FPS limit would otherwise win). The cap lives in a mod field,
  never in the process environment, and the game's option setters and settings files are never touched, so nothing capped is saved.
  Live: `aitest.ps1 throttle fps=60` (both instances), `fps=0` = off (the values found at first use are put back), no argument reports.
  Per instance: `aitest.ps1 host fpscap n=60`. With no variable and no command nothing runs.
- **Process limits**: `scripts/hidden-desktop.ps1` `Start-OnHiddenDesktop -Priority -AffinityMask` creates the process suspended, sets
  priority and affinity, then resumes it (a failed limit warns and the process still resumes; callers that pass neither behave as before).
  `scripts/bench-throttle.ps1` reads the real core layout (`GetLogicalProcessorInformationEx`): whole physical cores, hyperthread siblings
  together, the two instances disjoint, the slowest cores (lowest efficiency class: E-cores on a hybrid CPU) first and the highest-numbered
  first within a class, so the foreground game keeps the fast cores and the first cores. On the 13700K: host 0xF00000, client 0x0F0000.
  `Get-CoreLayout | ft` shows the layout.
- **GPU**: the cap is the only GPU lever. A lower URP render scale was measured (1 / 0.6 / 0.5 / 0.35 at cap 30) and saved nothing
  worth having below 0.6, so it was not built. Screenshots keep the full window size.
- **Waiting**: do not use fixed sleeps. `aitest.ps1 settle [timeout=10]` waits until both players stand still and each doll is within 0.25 m on
  the other peer; `layout` and `load` use it. Runners wait on the enemy's position (`npc`) after `place`.
- **What 30 fps changes**: AI and LOS are fine (checked: `see` rows identical row for row). The host sends enemy transforms at 15 Hz by time
  (every second frame at 30 fps), the player transform is sent per frame, the mirror lerp is stable above ~12 fps. Use a higher cap
  (`throttle fps=60` or `-FpsCap 0`) for: fast gunfire timing (shots are polled per frame), movement smoothness / doll error measurements,
  anything timed in frames, and demo/stance harness runs. Tests that only read state are fine at 30. Held-key walking covers less ground
  per real second at a low cap only if frames are skipped; keys are applied per frame.
- Limits: with every logical processor busy at Normal priority (24 busy processes) BelowNormal instances lost their connection and did
  not reconnect; with `-Priority Normal` they survived, and half the machine busy (12 processes) was fine at BelowNormal. Use `-Priority Normal` if
  you run heavy builds beside a bench run. `netstats` (per instance) gives LiteNetLib packet and byte counters.
- Loading is a little slower (about 7 s) and is the heaviest period either way.

## Extra bench commands (sync/review work)
`pdmg amount= sick= flags=` (host: send a fake enemy PlayerDamage packet to the client; flags 1 die-check, 2 enemy, 4 clamp), `netstop` / `netconnect` (drop and rejoin), `scenes`, `nofollow on=0|1` (stop SceneSync auto-follow, needed to test Apart), `npc` field `animAttack`, `fpscap` replies with the applied values. `netstats` now counts from node start (LiteNetLib statistics are enabled in the constructor; before, the first call enabled them and read 0). Live host/client diff: `scratchpad` scripts compare `npcs` of both peers (dead, alert, health, target, position).

`switches [type=puzzleSwitch|misc] [key=] [radius=]` lists every switch and misc toggle (state, objects, timer) and the sequential puzzle locks; `press key=<key> [n=1] [wake=1]` presses one through `InteractObject` (`wake=1` first switches its parents on, on that peer only; `n=0 wake=1` only wakes it). `fx` in a switch row shows the objects the button's own event switches. `unlock id=<guid from locks>` opens a lock with its real key (own the key first: `keypool give=2:<KeyType>`). `pressure [p=N] [hold=N]` shows the pressure puzzle (gauge, timer, limits, whether the client is held, message counters); `p` / `hold` set this peer only, to make it drift. Under `netsim`, wait for the last answer before counting. `savegame` keeps solved puzzles in the bench save, so a later run may start with the elevator puzzle solved.

`triggers [full=1] [name=<part>]` lists the scripted event triggers with what each entry switches and whether it is on now; `triggerenter key=<key> [wake=1]` lets the local player enter one through the game's `OnTriggerEnter` (an inactive trigger does nothing for the player who enters: skip it or use `wake=1`); `trigsync` shows the sync state (fired keys, scheduled entries, counters). `scene name=` with the level you are already in reloads the host only, so go through another level for a clean reload.

`breakables [name=<part>] [all=1]` lists doors, bottles and other breakables with health, centre and size. `breakhit key=<guid> [amount=10] [n=1] [random=1]` hits one through the game's `TakeDamage`; `breakwake key= on=0|1` streams its area out or in; `doorattack id=<npc> key=` lets an enemy attack a door (AI on, `alert` it first); `breaksync` shows the sync counters.
Real input at a door: `demo step=eb1` draws a gun (`eq1` fails when equipment is off), stand about 2.4 m away (below 1.6 m the game refuses to shoot), `gun ready=1`, `demo step=t@fire`; `demo step=t@kick` kicks from 1 m.

`doors [name=<part>]` lists every door, sleeping ones included (open, locked, started, openAtStart, anim, yaw, what keeps it off) and `sharedGuids`; `doorlocks` the same for puzzle locks; `areawake key= on=0|1` switches the parent of a door or lock on this peer only. After a level change take another level in between: loading the current level again reloads the host only.

`unlocks` lists owned attachments and cures and every world copy; `unlockgive kind=1|2 value=<name>` grants one as a script would; `unlockwake id= on=0|1` switches the parent of any pickup, as streaming does; `bag [max=N]` shows the backpack and lifts its slot limit (a full bag refuses pickups); `interact id=` presses use on that object through the game's `Interaction.Interact()`; `endingcures` shows the cures the ending would
read, the save file alone, and the ending objects that are on. `loadsave` (host) loads the latest save again, as after a death: use it to test rollbacks. `playtime [v=N]` sets this player's own playtime and shows the agreed ending time and what the last ending was picked with.

`soundinfo [name=<part>]` lists every named sound with 2D or 3D, one-shot or loop, length, range and live instances. `playersounds [play=<name>] [stop=<name>]` plays or stops a sound as the game would on that player and shows the last 60 sounds (sent, played, local with the reason), the teammate sounds that are on right now (distance, volume, pan) and the stand-in's kick clip and heal gesture. After a holster the bench gun often no longer reacts to `t@fire` (ammo stays the same): run gun cases first, on a fresh pair.
