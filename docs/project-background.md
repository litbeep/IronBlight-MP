# Project background & original design brief

> Moved here from the old project notes on 2026-12-18.
> Section numbers below (§N) refer to the layout of the old project notes; see `docs/project-background.md` for the other old sections.
> Kept for context: the goal, the game, the target architecture, the sync backlog, the tech-stack
> decisions and the legal constraints as first written (2026-08-24). Where it disagrees with
> the code and the newer docs, those win (e.g. there is no `src/Server/` project; native detours are required).

## 1. The goal in one sentence

Add **real-time cooperative multiplayer** to the singleplayer survival-horror campaign
of *Iron Blight*, with **frictionless player-to-player connection over Steam**
(invite a friend, they join — no port forwarding, no IP sharing).

The north star is *co-op campaign*, not deathmatch or a separate game mode: two (or a
few) players progressing through the same story world together.

---

## 2. The game we're modding

| Field | Value |
|-------|-------|
| Title | **Iron Blight** |
| Steam AppID | **4001350** |
| Store page | https://store.steampowered.com/app/4001350/Iron_Blight/ |
| Developer | Ronesans Interactive |
| Publisher | Rock Paper Publisher |
| Released | 2026-08-24 (brand new — expect patches) |
| Genre | Action / Indie / **Survival Horror**, **singleplayer only** |
| Engine | **Unity 6000.3.15f1** (Unity 6.3), **IL2CPP** backend, native Steamworks — see §6 |
| Install path | `C:\Steam\steamapps\common\Iron Blight` |

**Setting/story:** A cold, rainy Eastern-Bloc town during a post-apocalyptic collapse.
The player is trapped and must survive to find their wife, Valeria, while facing
"abominations."

**Gameplay characteristics that shape our mod design:**
- **Diegetic, no-HUD** presentation. Any co-op UI we add (player nameplates, join
  prompts, status) must respect this aesthetic or be toggleable — a floating health
  bar would break the game's whole feel.
- **Grid-based inventory**, resource scarcity, inventory management.
- **Manual, deliberate mechanics** — magazine checking, slow reloads. These are
  stateful actions that likely need syncing.
- **Combat favors caution/stealth** over aggression; enemies ("abominations") are
  the primary threat to synchronize.
- **Environmental puzzles** — shared world state (doors, switches, triggers) matters
  for two players solving them together.

Because it's a horror game, **pacing and atmosphere are features**. Co-op inherently
changes the fear dynamic (you're not alone). Decide deliberately where to preserve
tension (e.g., don't trivialize scripted scares) vs. where shared play is the point.

---

## 4. Target architecture for IronBlight-MP

Provisional, mirrors SkyCoop and will be refined once §6 unknowns are resolved.

```
Iron Blight (Unity, singleplayer)
        │
        ▼
  Mod loader (MelonLoader or BepInEx — decided by scripting backend, §6)
        │
        ├── Harmony patches ......... intercept game logic (spawn, damage, doors,
        │                             inventory, save/load, scene transitions)
        ├── Networking core ......... host/client, packets, main-thread dispatch
        │       └── Steam transport . Steamworks.NET lobbies + P2P (invite-to-join)
        ├── State sync layer ........ players, enemies, world objects, inventory
        ├── Remote player avatars ... spawn/animate other players in the world
        └── Co-op UI ................ join flow, nameplates, downed/revive, chat
                                      (diegetic-respecting / toggleable)
```

**Connection model (target):** host-authoritative. The host runs the "real"
simulation; clients send inputs/intents and receive authoritative state. Start with
**2-player co-op**; design data structures to allow N players but don't over-invest
in scaling before 2-player is solid.

**Steam join flow (target):** Host creates a Steam lobby → invites friend (Steam
overlay / rich presence "Join Game") → friend's game auto-connects via P2P. No manual
IP entry. This is copied conceptually from `SteamConnect.cs`.

---

## 5. What co-op actually has to synchronize

Rough backlog, ordered by "makes it feel like multiplayer" priority. Each becomes one
or more packet types. **Each item is now mapped to Iron Blight's real classes/methods in
[`docs/coop-sync-design.md`](docs/coop-sync-design.md)** — read that for the concrete
patch/packet plan. Key architectural finding: the game is **singleton-bound to one
player** (`Player.instance`, `GunHandler.instance`, …), so remote players are lightweight
network-driven **avatars ("dolls")**, never second `Player` instances; and the game's
**GUID-based `ObjectStateSave`/`SaveData`** system doubles as our world-state replication +
late-join snapshot schema.

1. **Player presence & transforms** — position, rotation, velocity, stance; spawn a
   visible avatar for the remote player. *(First milestone: "I can see my friend
   walking around.")*
2. **Player animation state** — walk/run/crouch/aim/reload/interact.
3. **Scene / level transitions** — keep players in sync across area loads; handle
   "who's in which scene."
4. **World time & environment** — game clock, weather/lighting (horror pacing depends
   on it).
5. **Enemies ("abominations")** — spawns, positions, aggro/target, attacks, deaths.
   Host-authoritative AI; clients render + report hits.
6. **Combat** — shooting, hit registration, damage, the manual reload/magazine state.
7. **Interactive world state** — doors, switches, puzzle triggers, breakables,
   openable containers.
8. **Loot & inventory** — item pickups, container contents, the grid inventory;
   prevent item duplication (a classic co-op bug).
9. **Player health / downed / revive** — co-op survival needs a downed+revive loop.
10. **Save/load** — a shared campaign save so a session can be resumed.
11. **Story/scripted events & cutscenes** — trigger for all players; decide how
    scares/cutscenes behave in co-op.
12. **Chat / comms** — text at minimum; nameplates.

---

## 7. Tech stack (decisions — post-probe)

| Concern | Choice | Notes |
|---------|--------|-------|
| Language | C# | class library targeting the game's runtime |
| Loader | **MelonLoader ≥0.6.6 (likely 0.7.x nightly)** | Chosen for SkyCoop/Reborn alignment. BepInEx 6 shares the same Il2CppInterop core, so it's not a workaround for the 6000.3 blocker — see §6 |
| IL2CPP interop | **Il2CppInterop + Cpp2IL** | loader-generated; **not** Unhollower (SkyCoop is out of date here) |
| Hooking | Harmony (0Harmony) | ships with the loader |
| Steam | **Facepunch.Steamworks** (the game's own — via interop) | game already uses it in managed code (AppID 4001350, already inited); Facepunch lobbies + `SteamNetworkingSockets` P2P/relay. NOT Steamworks.NET (that's SkyCoop's) |
| Netcode | **LiteNetLib (reliable UDP)**, host-authoritative | Reborn's choice; far better than hand-rolled UDP. Target: relay over **Steam P2P** for zero-config join (proven in BeforeTFTFT `SteamConnect.cs`), **Mono.Nat UPnP** + direct IP as fallback. Connectivity decision still open — see research doc §4 |
| Serialization | Manual `Packet` reader/writer | port SkyCoop's `Packet.cs` (game-agnostic) |
| Project | **SDK-style `net6.0`**, client + server projects | mirror Reborn's `SkyCoopClient`/`SkyCoopServer` split |
| Build | `dotnet build` → mod DLL(s) | + AssetBundles if we add custom models |
| Voice (optional, later) | OpenVoiceSharp | Reborn proves it's feasible; not a v1 goal |

---

## 8. Repository layout (planned)

Currently the repo holds only `.gitattributes`. Planned structure:

Mirror Reborn's client/server split and modular layout:

```
IronBlight-MP/
├── IronBlightMP.sln
├── src/
│   ├── Client/               # the MelonMod that loads into the game
│   │   ├── IronBlightMP.Client.csproj   # SDK-style net6.0
│   │   ├── ModEntry.cs       # MelonMod entry point
│   │   ├── Hooks/            # Harmony patches, one file per game system
│   │   ├── Sync/             # per-feature client sync (players, enemies, loot…)
│   │   └── UI/               # co-op UI (diegetic-respecting)
│   └── Server/               # host/dedicated logic, referenced by Client
│       ├── IronBlightMP.Server.csproj
│       ├── Server.cs, ServerSend.cs, ServerHandle.cs
│       ├── Packet.cs, NetworkHelper.cs   # transport (LiteNetLib) + UPnP
│       └── managers…         # authoritative world state
├── assets/                   # Unity project / AssetBundle sources (if needed)
└── docs/                     # deeper design notes as they grow
```

**Never commit game-owned assemblies or assets** (copyright + size) — the modern setup
gets Il2Cpp interop assemblies as NuGet `PackageReference`s and/or from the loader's
generated `Il2CppAssemblies/` output, referenced by a **parameterized** local path
(an MSBuild property / `*.local.props`), never a hard-coded absolute path like SkyCoop's
older `.csproj`.

---

## 9. Build & deploy loop (target)

Mirror SkyCoop's workflow:
1. Build the mod DLL against game + loader reference assemblies.
2. Copy the DLL (and any `Steamworks.NET.dll`, AssetBundles) into the game's `Mods/`
   folder (MelonLoader) or `BepInEx/plugins/` (BepInEx).
3. Launch the game; read the loader console / log for our `Msg` output.
4. For netcode: test host+client on one machine (two instances or loopback) before
   testing over real Steam P2P with a second player.

A post-build copy step (like SkyCoop's `.csproj` `PostBuildEvent`) makes iteration
fast. Debugging aids the TLD scene uses and we should adopt: an in-game console /
UnityExplorer-style inspector to discover class/field names at runtime.

---

## 10. Constraints, legal & ethics

- **We do not own Iron Blight.** This is a free, non-commercial fan mod. Never
  redistribute the game's assets or DLLs. Ship only our own code + our own assets.
- **Respect SkyCoop's license** when reusing its code (see its `LICENSE`). Prefer
  learning-from over copy-paste; attribute where we do copy.
- **The game is brand new and will patch.** Hard-coding offsets or fragile assumptions
  will break. Prefer robust Harmony patches keyed on method signatures; expect to
  re-verify after game updates. Track a game-version compatibility table (as SkyCoop
  does in its README) once we ship anything.
- **Don't build anything for cheating/griefing** in others' games. This is co-op with
  invited friends; mod-parity validation (SkyCoop's `ModsValidation`) exists to keep
  sessions consistent, not to enable exploits.

---

## 12. Working agreements

- When implementing a sync feature, **check how SkyCoop did the analogous thing first**
  (`C:\dev\SkyCoop`), then adapt to Iron Blight's real class names.
- Never commit game-owned DLLs or assets.
- Netcode touching Unity objects **must** marshal to the main thread (SkyCoop's
  `ThreadManager` pattern).
- Prefer signature-based Harmony patches over brittle assumptions; the game will patch.
