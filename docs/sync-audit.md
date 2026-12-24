# Sync audit (2026-12-21, game v1.08, protocol /28; gap 2 fixed in /29, generator power on a rejoin in /30, gap 1 in /31, gap 3 in /32, gap 4 in /33, gap 5 in /35, gap 6 in /36, gap 7 in /37, gap 8 in /39, endings in /40, punch card in /42, noise in /45, sounds, kick and heal of the teammate in /46)

What the game keeps as state, compared with what the mod sends. Evidence: **bench** = seen on two instances,
**code** = read from the mod and the decompiled game, not yet run. Object counts come from the bench `census` command
(Tutorial not covered: loading it deletes save slots).

## Gaps, most important first

1. **FIXED in /31** (sync-gotchas "Scripted event triggers"). **Scripted event triggers (`NPCEventTrigger`)** - bench. Prasnova 84, Dormitory 28, Epilogue 12. No hook at all before /31. They
   switch on ambush groups, drop the tree, start the army arrival, advance the boat repair and swap map objectives. Only the
   player who walks in gets the event; the doll does not set it off on the other side (tried both ways).
   - Entered by the client: its ambush enemies exist only there (client 42 alive, host 37) and stand still, because
     client AI is suppressed and the host has no such enemies to send.
   - The client's progress is lost on the next host save/load (host world wins).
   - Must stay local: talk lines, look-at, move/teleport player, hand shake. World parts (`objectActivate`, `doorBreakState`,
     `destructible`, `alertAll`) should run on both; `loadLevel` belongs to scene sync.
2. **FIXED in /29** (sync-gotchas "Switches and misc toggles"). **Repeated presses of a switch are dropped** - bench. `WorldSync` sends `PuzzleSwitch` and `Misc` with state 0 through the
   unchanged-state dedupe, so only the first press per object is sent. Elevator Switches Puzzle, one switch pressed 3 times:
   host 1111, client 1121. `Misc` (214 toggles in Prasnova) has the same path (code). `ChangeLog` gets the same dedupe flag.
   Send the resulting `currentState` / on-off instead of "next".
3. **FIXED in /32** (sync-gotchas "Breakables"). **Breakables (`DamageableObject` that is not an enemy)** - bench. A door, barricade or crate broken by a player or an enemy
   breaks only on that machine. Prasnova has 136 breakable doors. No scene object uses the random crate item (`isSpawnItem`).
4. **FIXED in /33** (sync-gotchas "Attachments and cures"; both players get it). **Attachments and cure items stay for the teammate** - bench. `InteractObject` does not go through `TryAddItem` for them, so
   no `ItemPickup` is sent. Backpack upgrades behave the same on purpose. Decide: one owner, or one each?
5. **FIXED in /35** (sync-gotchas "Random loot zones"). **Random loot (`ItemSpawnTrigger`)** - code. Prasnova 49, Dormitory 14, Epilogue 1. The first entry rolls an item from that
   player's own health/ammo, so each player gets different loot, with runtime objects the other side does not have.
   Rarely seen: a bug in the original game switches every trigger off once a save is loaded (`game-bugs.md`, 1).
6. **FIXED in /36** (sync-gotchas "Kill Zombies" zones). **"Kill Zombies" zones** - bench. 3 in Prasnova (police station). `NPCManager.KillAllZombies` ran only for the player who enters:
   the client's 28 copies died, all 28 lived on at the host. Every soldier spawn starts the same kill.
7. **FIXED in /37** (sync-gotchas "Dropped items" and "Enemy loot"). **Dropped items and enemy loot** - bench. A dropped item existed only for the player who dropped it. Each machine rolled its own loot for police
   and soldiers (2 of 3 corpses differed), and both players could take it. The audit had missed the enemy loot.
8. **FIXED in /39** (sync-gotchas "Bicycles"). **Bicycles** - bench. 4 in Prasnova. The rider was not shown on a bike and the bike did not move for the teammate.

## Second audit (2026-12-22, protocol /42)

Compared every game script placed in Dormitory, Prasnova and Epilogue, plus the direct callers of the methods that change state, with the mod's hooks.
Same evidence labels as above.

9. **FIXED in /43** (sync-gotchas "Tank zombies"). **The two tank zombies in Prasnova (apartments, `NPC_Tank_1/2`)** - bench. Not synced at all. They are the only enemies placed in a level without a spawner; they have no save guid
   and are not in `NPCManager.npcs`, the two lists `EnemySync` reads. On the host they patrol, on the client they stand frozen at their start position.
   A client's shot at one stays local (`HandleTakeDamage`: no guid, so it is applied to the client's copy only) - code. `TankZombie` patrols, hunts and flees
   from `TankZombie.player`, which is always the local player, so the host's tanks ignore the client - code. Needs a fixed id for each tank and a target choice for `TankZombie`.
10. **FIXED in /44** (sync-gotchas "Enemy groups from area triggers"). **Enemy groups switched on by plain area triggers (`TriggerObjectActivator`)** - bench. Dormitory only, 4 triggers' groups with 18 enemies: "NPC Wave - Before Exiting Building" (2),
    "NPC Wave - Car Battery And Gate Key" (4), "NPC Wave" (12, from "Room Zombies" and "Tank"; not run). If the client enters first, the group exists only there:
    client 27 enemies, host 21. Those enemies stand still, do not attack and take no damage until the host walks through the same trigger. The first audit filed all of these triggers under
    area streaming. The other targets in the three levels are map pictures, sounds and scenery and can stay local.
11. **FIXED in /45** (sync-gotchas "Noise"). **Enemies do not hear the client** - bench for gunshots, code for the rest. `Distraction.CreateDistraction` runs only on the machine of the player who makes the noise, and the client's enemies have no AI.
    Same shot, 12 m behind the same enemy, free line: sound meter 19.5 for the host, 0 for the client. Also: footsteps and landing (`PlayerMovement.HeadBob`, `FixedUpdate`)
    and the noisy objects (`InteractionObject.isDistracting`: 126 in Prasnova, 10 in Dormitory). Now the client sends position, radius and multiplier, and the host starts `DistractionRoutine` with them.
12. **FIXED in /46** (sync-gotchas "The teammate's sounds"). **The teammate is silent apart from gunshots, bullet impacts and the bicycle** - code. No footsteps, landing, reload, melee swing, kick, healing, coughing or hurt sounds.
13. **FIXED in /46** (same section). **Kicks and healing are not shown on the teammate** - code. The body model has a Kick layer, but no packet carries the kick. Damage and stagger of a kick do reach the host.

**Shared since /48** (sync-gotchas "Explored map"): the explored map (`FogOfWarManager`) was each player's own. Checked in /45: the stand-in does rustle the bushes (`MultiTagSFXTrigger`) on the other machine, with sound.

## Decide, then maybe sync
- **FIXED in /40** (sync-gotchas "Playtime and the ending"). **Endings** - bench. The cures are shared since /33, but the playtime that also picks the ending was each player's own: different endings near a cut-off, and always
  the speedrun one for a client that rejoined in the Epilogue with a restarted game.
- **FIXED in /41** (sync-gotchas "Pressure puzzle"). **Pressure puzzle**: every valve turn was sent (since /29), but each side ran its own gauge and hold timer, and a turn that crossed a reset locked the puzzle up for both (bench).
- **FIXED in /42** (sync-gotchas "Punch card puzzle"). **Punch card puzzle** - bench. After one reset the teammate's machine was dead until a reload, a rejoin lost the machine's progress, and a
  Screwdriver with the card's guid led to two cards.

## Fine as local
Area streaming (`TriggerObjectActivator`, 1007 in Prasnova; the enemy groups in Dormitory were gap 10), tutorial hints, thunder flicker, rats and crows.

## Not covered by this audit
Soldiers against the client, the host closing the game, the Steam path, 3+ players.

## Tools
- `aitest.ps1 host census`: stateful objects in the current scene. `aitest.ps1 host symdump path=<file>`: every game method
  address and field offset for IDA (dump again after a game update).