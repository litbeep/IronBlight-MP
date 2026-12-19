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
- `NavMesh.CalculateTriangulation` is stripped from the game, hence the ray-column sampling in `AiTestPoints.cs`.
- The instances use the normal save folder and continue the latest save.
