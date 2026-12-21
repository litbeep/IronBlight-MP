# Handoff: Enemy‑vs‑Client Combat (make host enemies actually attack the remote player)

> ## ✅ RESOLVED (2026-08-25)
> Host soldiers now fire at + damage the remote client avatar. Fix (all host‑only, in
> `EnemySync.cs`): **force‑fire** call to `NPC.ZombieRanged` when a soldier targets a remote avatar
> with all gates green (args captured per variant in `NPC_ZombieRanged_Patch`); **aim redirect** via
> `NPCProjectilePool.Get` postfix + a `FiringAtAvatar` flag (projectile velocity → `npcTarget`);
> **damage routing** via `NPCProjectile.OnTrigger/OnCollisionEnter` → `CoopNet.SendPlayerDamage`,
> with `CoopNet.SuppressPlayerDamageRoute` to kill the SanityHooks double‑route and
> `ProjectileHitDedupe` to kill the Body+Head double‑count. Verified two‑instance (client health
> drains 4.5/hit cleanly to downed). The rest of this doc
> is kept for historical context on the investigation.
> **2026-12-20:** force-fire and aim redirect removed (vanilla now fires at the stand-in; force-fire doubled
> the rate). Only a stall fallback remains (`Sync/RangedFallback.cs`, host downed).

> **Goal:** make host‑authoritative enemies (esp. `NPC_Soldier_Rifle`) **fire at and damage the
> remote CLIENT player**, not just the host. This is a core co‑op feature. Enemies already attack
> the **host** player normally; the gap is attacking the **client**, who exists on the host only as
> a network‑driven avatar "doll."

Status as of 2026-08-25 (branch `main`).

---

## 1. What already works (don't redo)

- **Host‑authoritative enemy sync** (`src/Client/Sync/EnemySync.cs`): host runs NPC AI and
  broadcasts transform/anim/death keyed by spawner GUID; client mirrors them as puppets
  (`NPC.Update` suppressed on client).
- **Multi‑player aggro**: `NPC_Update_Patch` (in `EnemySync.cs`) retargets each NPC to the nearest
  of all players via `PlayerSync.PopulatePlayerTargets(list)`. Remote players are represented by
  avatar dolls tagged `"Player"`, on the player layer, with trigger colliders, so the game's own
  detection sees them. The doll's aim point is its `"Body"` child transform.
- **Downed players excluded from targeting**: a downed player is removed from
  `PopulatePlayerTargets`, so enemies retarget to the standing teammate. VERIFIED.
- **Damage routing host→client** (`src/Client/Hooks/SanityHooks.cs`, `Player.TakeDamage` prefix):
  when an alerted NPC is targeting the client (npcTarget != host player), damage dealt to the host
  `Player.instance` is suppressed and re‑sent to the client via `CoopNet.SendPlayerDamage` →
  `PacketType.PlayerDamage`. **This is the key: if we can make the enemy's shot land as
  `Player.TakeDamage` on the host while its npcTarget is the client, the damage already routes to
  the client.** (NOTE: this routing is itself a spawner‑scan heuristic — see §6 caveat.)
- **Client→host enemy damage** (client shooting enemies) works via `NPC.TakeDamage` patch.

---

## 2. The exact problem (with evidence)

On the **host**, spawn a soldier (debug **F6**), down the host player (debug **F11**) so the enemy
must target the **client** avatar. The soldier navigates to the avatar and then **idles — never
fires.** A diagnostic (temporarily added to `NPC_Update_Patch.Postfix`, since reverted) dumped the
soldier's state while sitting 1.8 m from the client avatar:

```
[atk] NPC_Soldier_Rifle(Clone) tgt=Body dist=1.8 alert=True inRange=True playerInRange=True
      canAttack=True isSoldier=True attackRange=95 sightRange=90 canSee=True attackingPlayer=False
```

**Every gate is green** (`IsAlert`, `isInAttackRange`, `canAttack`, `CanSeeTarget`==true,
`isSoldier`), target is the client avatar's `Body`, yet **`isAttackingPlayer` never flips to true
and no projectile is fired.**

### Root‑cause hypothesis (strong)
The game's combat is **singleton‑bound to `Player.instance`** (documented in
`game-architecture-insights.md`). The soldier drives *movement* toward `npcTarget` (the avatar) via
`HandleSoldierMovement(Transform target)`, but the **decision to fire and the projectile spawn/aim
almost certainly read `Player.instance` directly**, not `npcTarget`. With the host player downed /
not in the soldier's line, the fire condition is never met → no shot. Confirming this and redirecting
the fire path to `npcTarget` is the task.

---

## 3. What was already tried and FAILED (don't repeat)

1. **Manually calling `__instance.HandleSoldierMovement(best)`** each frame when engaged with the
   avatar → compiles and runs (no exception) but only affects movement; **no shot**, `isAttackingPlayer`
   stayed false.
2. **Force‑calling `__instance.ZombieRanged(damage, projectileSpeed, delay, projectilesPerShot, timeBetween)`**
   → does NOT compile: `damage` / `projectileSpeed` / `projectilesPerShot` are **not fields on `NPC`**.
   In the Cpp2IL dump they appear indented under a **nested type** (an attack‑config struct/class),
   so the values must be sourced from wherever the vanilla caller gets them. This is the thread to pull.

---

## 4. Recommended investigation plan

Cpp2IL gives **signatures only, no method bodies** — that's why we're stuck guessing. **Decompile
with real method bodies** to see where `Player.instance` is read in the fire path.

1. **Get method bodies.** Open the game's `Assembly-CSharp.dll` (the Il2Cpp‑generated one) in
   **ILSpy**, or run **Il2CppDumper** to produce a DLL with restored bodies. The Cpp2IL stub DLL is
   at:
   `C:\dev\IronBlight-loadertest\MelonLoader\Dependencies\Il2CppAssemblyGenerator\Cpp2IL\cpp2il_out\Assembly-CSharp.dll`
   (a decompiler helper that dumps *signatures* is in `scratchpad/decomp` — see §5 — but for BODIES
   use ILSpy on the interop DLL at `...\MelonLoader\Il2CppAssemblies\Assembly-CSharp.dll`, or dump
   the real one).
2. **Read these `NPC` members' bodies** (all in `Il2Cpp.NPC`):
   - `Update()` — find where the ranged attack is decided/triggered for soldiers.
   - `HandleSoldierMovement(Transform target)` — does it call the fire method? With what target?
   - `ZombieRanged(float damage, float projectileSpeed, float delay, int projectilesPerShot, float timeBetweenProjectiles)`
     and its coroutine `ZombieRangedRoutine(...)` — **where does it aim the projectile?**
     (`eye`, `projectileSpawn`, `projectile` fields exist on NPC.) Does it use `npcTarget` /
     `npcTargetHeadless` or `Player.instance`?
   - `EndRangedAttack()`, `CanSeeTarget60FPS(...)`, `CanSeeTargetInternal(...)` — the attack path may
     use a *different* CanSee variant than the `CanSeeTarget(Vector3,bool,bool)` we patched.
   - The **nested attack‑config type** that holds `damage` / `projectileSpeed` / `projectilesPerShot`
     — where does the caller read it from (a field on NPC? the spawner? a per‑weapon struct)?
   - Attack‑gating fields already confirmed on NPC: `isInAttackRange`, `isPlayerInRange`, `canAttack`,
     `isSoldier`, `attackRange`, `sightRange`, `sightAngle`, `isAttackingPlayer`, `npcTarget`,
     `npcTargetHeadless`, `eye`, `projectile`, `projectileSpawn`.
3. **Pick the seam.** Likely one of:
   - **(a)** Patch the fire method (`ZombieRanged`/`ZombieRangedRoutine` or its projectile‑spawn) so
     the aim direction/target uses `__instance.npcTarget` instead of `Player.instance`. Then the
     vanilla trigger fires and the projectile flies at the avatar.
   - **(b)** If the *trigger* (not the aim) is what's gated on `Player.instance`, patch/replace that
     decision so it triggers when `npcTarget` is a valid avatar in range+LoS, then let the (fixed)
     aim send the projectile at `npcTarget`.
   - **(c)** Fully re‑implement the shot: on our side, when gates are green and target is an avatar,
     spawn the `projectile` prefab at `projectileSpawn`, aimed `eye`→`npcTarget`, on the soldier's
     fire cadence. Sourcing `damage`/`projectileSpeed` from the nested config (found in step 2).
4. **Make damage land on the client.** Two options: (i) let the projectile hit and call
   `Player.TakeDamage` on the host so the existing SanityHooks routing forwards it to the client
   (simplest — but verify the projectile's `NPCProjectile.OnTriggerEnter`/`OnCollisionEnter` targets
   something that produces a `Player.TakeDamage` call); or (ii) directly `CoopNet.SendPlayerDamage`
   from the fixed fire path when the target is the client avatar. Prefer (i) if the projectile can be
   made to physically hit the avatar (its `Body` has a trigger collider on the Player layer).
5. **Verify** in two instances (see §5): host downed via F11, soldier retargets to client, **fires**,
   **client health drops**, muzzle/projectile visible. Also confirm normal host‑target combat still
   works (don't break the common case).

---

## 5. Dev workflow / how to build & test (Windows, PowerShell + Git‑Bash)

- **Game copies:** host = `C:\dev\IronBlight-loadertest`, client = `C:\dev\IronBlight-loadertest2`
  (full 2.6 GB copies with MelonLoader 0.7.3 + our mod). Real install untouched.
- **Build (close BOTH game instances first — a running game locks the deployed DLL):**
  ```bash
  taskkill //IM "Iron Blight.exe" //F   # if running
  dotnet build src/Client/IronBlightMP.Client.csproj -c Release
  ```
  Post‑build auto‑deploys the DLL to `loadertest\Mods` + `UserLibs`. **Manually copy to loadertest2:**
  ```bash
  cp "C:/dev/IronBlight-loadertest/Mods/IronBlightMP.dll" "C:/dev/IronBlight-loadertest2/Mods/IronBlightMP.dll"
  ```
- **Launch two instances** (autoloads both into scene `Prasnova`, host+client roles, localhost):
  `scratchpad/twoinstance2.ps1` — run via `powershell -ExecutionPolicy Bypass -File twoinstance2.ps1`.
  First‑launched process = **host**, second = **client**. Env‑var role select: `IBMP_MODE=host|client`,
  `IBMP_HOST`, `IBMP_PORT`; `IBMP_AUTOLOAD=1`; `IBMP_DEBUG` on unless `=0`.
- **Logs:** `<gamedir>\MelonLoader\Latest.log`. Our lines are tagged `[IronBlight-MP]` / `[enemy]` /
  `[enemy-ai]` / `[atk]` / `[combat]` / `[downed]` / `[revive]` / `[world]` / `[dbg]`.
- **Debug hotkeys** (`src/Client/Debug/DebugHotkeys.cs`, **new Input System** —
  `UnityEngine.InputSystem.Keyboard`; legacy `UnityEngine.Input` THROWS): **F6** spawn enemy at
  nearest spawner, **F7** kill nearest enemy, **F8** give blowtorch, **F9** dump nearest NPC animator
  params, **F10** self‑revive, **F11** force‑down self, **V** noclip. F11 is how to force the
  "enemy must target the client" scenario for testing.
- **Signature dumper** (no method bodies): `scratchpad/decomp` — a small ICSharpCode.Decompiler
  program. Run e.g.:
  ```bash
  cd scratchpad/decomp
  dotnet bin/Release/net10.0/Decomp.dll "C:/dev/IronBlight-loadertest/MelonLoader/Dependencies/Il2CppAssemblyGenerator/Cpp2IL/cpp2il_out/Assembly-CSharp.dll" "NPC"
  ```
  For **method bodies**, point ILSpy at `...\MelonLoader\Il2CppAssemblies\Assembly-CSharp.dll` or dump
  the real assembly.

---

## 6. Constraints & gotchas (bit us already)

- **IL2CPP interop.** Project is net6 `MelonMod`, `Nullable`/`ImplicitUsings` OFF. Game types under
  `Il2Cpp.*`. Il2CppInterop exposes private members as callable, so you CAN call `NPC.ZombieRanged`
  etc. once you can source the args.
- **String‑keyed Animator methods throw** `Il2CppInterop ReadOnlySpan.GetPinnableReference` — use
  `Animator.StringToHash` + int overloads (see `EnemySync` for the pattern). Same class of bug can
  surface with other string‑keyed APIs; prefer int/enum overloads.
- **`Animator.parameters` throws**; use `parameterCount` + `GetParameter(i)` (see F9 dump code).
- **Client NPCs are puppets** (their `NPC.Update` is suppressed) — any fire logic must run on the
  **HOST** only (`CoopNet.IsHost`). Don't make client puppets shoot.
- **The SanityHooks damage‑routing is a heuristic** (scans spawners; if any alerted NPC targets the
  client it routes the hit). Fine for 2‑player but it can misroute with multiple NPCs. If you build
  a clean fire path, consider routing damage explicitly from the shooter (you know its `npcTarget`)
  instead of relying on the scan.
- **Add patches idempotently.** New Harmony patches auto‑apply; watch the "Harmony sanity: N game
  method(s) patched" count in the log to confirm.
- **Don't break host‑vs‑host combat.** Gate any new fire logic to the case where `npcTarget` is a
  remote avatar (`best != Player.instance.transform`); leave the local‑player case to vanilla.

---

## 7. Quick reference — key files

| File | Role |
|------|------|
| `src/Client/Sync/EnemySync.cs` | enemy sync + `NPC_Update_Patch` (aggro/retarget) + other NPC AI patches. Put fire logic here (host‑only). |
| `src/Client/Sync/PlayerSync.cs` | `PopulatePlayerTargets`, avatar dolls (`"Body"` child = aim point), downed exclusion. |
| `src/Client/Hooks/SanityHooks.cs` | `Player.TakeDamage` prefix = host→client damage routing. |
| `src/Client/Net/CoopNet.cs` | `SendPlayerDamage`, `SendNpcTransform`, packet senders. |
| `src/Client/Net/NetProtocol.cs` | `PacketType` enum (add new packets at the end). |
| `src/Client/Debug/DebugHotkeys.cs` | F6/F7/F11 etc. for reproducing the scenario. |
| memory `enemy-sync.md` | full enemy‑sync state + this gap's diagnosis. |
| memory `game-architecture-insights.md` | singleton‑bound combat, key seams. |

**First concrete step:** ILSpy‑decompile `NPC.ZombieRanged` / `ZombieRangedRoutine` and whatever in
`NPC.Update`/`HandleSoldierMovement` triggers them, and find every read of `Player.instance` in that
path. That tells you whether to fix the *aim*, the *trigger*, or both.
