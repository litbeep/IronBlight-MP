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
- **Native-detour shims fail open** (catch, log, run the original). They are installed in the main menu, so a shim
  also runs without a `Player` and through the whole first load (`docs/handoff-native-detours.md` §4). A game update that
  changes a signature shows up as `[native] <Type.Method>: method is null` in `Latest.log`.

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
- **One throwing LeanTween callback stops every animation in the game, for good.** `LeanTween.update` runs all tweens in one loop without a catch; finished ones are removed and get their callback only after it. If a per-frame callback
  throws, tweens in lower slots restart forever (a door that keeps swinging), and nothing that waits for a tween goes on: inventory, holster, menu fade, every `delayedCall`. The game does this itself (`game-bugs.md`, 6).
  - `Hooks/TweenGuard.cs` (no wire change, kill-switch `IBMP_NO_TWEEN_GUARD=1`): `LeanTween.frameRendered` two or more frames old = the loop broke off at `LeanTween.tween`. It takes that tween's per-frame callback away, so it still
    runs out and its completion callback comes; if it goes on throwing, it is switched off. One `[tween]` warning names the callback: look there first when "doors, inventory and menu hang at once" is reported.
  - Fields only. A detour around the loop would let the il2cpp exception pass through our frame and end the game.
  - A throwing COMPLETION callback does no lasting harm: the tween is removed before the call. Running out of the 400 slots is something else (the new tween is refused, `LeanTween.delayedCall` throws at its caller).
  - Bench: `tweens [list=1]`, `toolhand type=8 lock=<guid>` (inventory open on its Puzzle Keys page). Verified 2026-12-24 on two local instances, client and host: second click, quit to the lobby after it, plain unlock; the guard stays
    out of a stalled frame, mass kill, level change, reload and menu. Not tested: Steam, 3+ players, a tween that throws without a callback.

## Networking / transport

- **Main thread:** LiteNetLib events fire inside `NetNode.Poll()` (`PollEvents`), called from the mod's
  update loop — handlers run on the main thread. Steam messages are pumped in `SteamTransport`'s poll.
  Never touch Unity from a LiteNetLib/background thread.
- **`Application.runInBackground = true`** (re-asserted on scene load) + `MainMenu.OnApplicationFocus`
  pause suppression: without them an unfocused instance stalls polling and drops the connection.
- **Connect window:** the host only accepts connections during its main-thread poll and stalls ~10 s at
  startup (autoload), so the client uses `MaxConnectAttempts = 60` (~30 s).
- **Two instances on one PC work** (Steam doesn't block it) — but **Steam relay P2P cannot loop to the
  same SteamID**: testing the Steam path needs two accounts. LiteNetLib stays the dev/loopback transport.
- **Steam P2P (`SteamTransport.cs`) uses raw `SteamNetworkingSockets.Internal` calls** on the game's
  Facepunch interop (`Il2CppSteamworks.*`). Hard rules:
  - `ClassInjector` can't subclass `SocketManager`/`ConnectionManager` (struct types in virtual signatures).
  - Managed events with non-blittable struct params (`OnConnectionStatusChanged`) don't marshal → register
    a raw native fn-pointer via `SteamNetworkingUtils.Internal.SetGlobalConfigValuePtr(201, fnPtr)`; keep
    the delegate in a static field.
  - In that callback read fields by fixed offset only (see "Single client" below); `GetConnectionInfo` NREs. Build a
    `Connection` via the implicit `uint` operator, not `new Connection()` + setter.
  - Host admits connections per the single-client rule below (HashSet-gated, so late callbacks are ignored); pump
    `SteamNetworkingSockets.Internal.RunCallbacks()` each frame (not Facepunch `SteamClient.RunCallbacks`,
    which the game pumps and which throws re-entrantly). NetMsg offsets 0/8/184.
  - **Single client.** Every Steam connection is transport peer 0, so the host admits ONE active connection
    (the lobby allows 4 members). A 2nd SteamID is refused ("session full"); the SAME SteamID replaces its stale
    handle (accept new first, then close old + clear peer-0 state, then Welcome). The native callback only enqueues;
    Poll processes. Fields read by offset from `SteamNetConnectionStatusChangedCallback_t` (Windows pack 8):
    hConn @0, identity type @8 / cbSize @12 / steamID64 @16, listen socket @152, state @184. Trusted only when the
    identity is a valid individual SteamID, state is -3..5 and the listen socket equals ours; untrusted events never
    prune or replace (negative-receive prune is the fallback) and the first client is still admitted (fail open).
    Undecoded events log a `NOT decoded (raw: …)` warning: if that shows on a live run, the offsets are wrong.
    Layout is unverified until a two-account test (ConnectP2P to your own SteamID returns handle 0, no callback).
- **Steam's send buffer is 512 KB by default and its send rate about 250 KB/s.** A message that does not fit is refused with `LimitExceeded` and is gone unless it is sent again: `SteamTransport.Send` raises the buffer to 4 MB
  and keeps refused reliable messages in a queue, in order. Never ignore the result of `SendMessage`.
- **>2 players:** avatars/names are keyed by transport `peerId`, not a global id; `PlayerTransform` isn't
  relayed to third parties. Promote the handshake's `myId` to a host-assigned global id once, shared.
  `EjectionSync`'s `sourceKey` is already forward-compatible.

## Remote avatar ("doll") — `Sync/PlayerSync.cs`

- **Default doll = the player's own body** (`Sync/PlayerBodyModel.cs`, `IBMP_DOLL_MODEL=player`; the
  soldier below is the fallback). Verified two-instance 2026-12-18: full figure, walk anims, 0 errors.
  - Source: `Player/Body/Body Parent/Body Model/ViewModelRigged` (ctrl `Player`, avatar
    `ViewModelRiggedAvatar`, Generic mixamo); SMR `ViewModel` = complete low-poly human (979 verts).
    The `PlayerBody` class is dead code; `oldBody/Ch18` has no mesh; don't clone `Death Anim`.
  - First person hides head/arms two ways: `Neck`/`Left|RightShoulder` inactive + scale 0, AND **every
    Player clip has scale curves that re-zero them each frame**. Re-activate at clone time, then reset all
    bones under `mixamorig:Hips` to scale 1 in **LateUpdate** (`Driver.RestoreBoneScale`); Update is too early.
  - Clone under an inactive holder; strip `PlayerFootstepPlayer` + `KickTrigger` (RightLeg). Clips fire
    `BobLeft/BobRight/PlaySFX` and are **shared with the local player**: `animator.fireEvents = false`,
    never clear `clip.events`.
  - Controller: Override layers 1 Walk / 2 Crouch / 3 Sprint (code sets weights 2/3) / 4 Kick. Any-state
    transitions on the sign of `moveX`/`moveZ` (±0.1), `IsMoving`, `IsSprinting`; `half` blends diagonals;
    `Rotation` > ±0.21 = turn in place. No attack/death/stagger anims (downed = crouch + hanging head).
  - Crouch clips bend the knees but keep the hips at standing height (FP lowers the body elsewhere):
    `Driver.GroundFeet` (LateUpdate) drops the model so the lowest foot bone meets the synced feet.
  - **`Walking Backwards` and every crouch clip hold an invisible rifle** (arms, twisted torso, tilted head).
    `DollRelaxedArms` replaces that in LateUpdate, before the weapon rig: arm poses sampled once from `Idle` /
    `Standard Walk` (`AnimationClip.SampleAnimation`, bones restored after), swung against the feet. Follow the animator's own cross-fade
    (`GetAnimatorTransitionInfo`), not a timer, or the rifle pose flashes up on the way in and out. Turn the torso first,
    then level it: turning swings the hunch sideways. Tune with `IBMP_RELAXED_ARMS="elbow,outward,forward,swing"`.
  - **Shift held while backing up / strafing**: `PlayerMovement.isSprinting` is true, and the Sprint layer (3) plays
    `Walking Backwards` too (rifle pose) while `RelaxArms` is scaled by `1 - _wSprint`. The Driver only sprints when
    the smoothed move direction is forward (`_dir.y > 0.3`); otherwise the walk layers (and relaxed arms) run.
  - Dev check: `IBMP_DEMO_WALK=stances` (on the RECEIVER too when using `IBMP_DEMO_NEAR_RX=1`, which parks the doll
    so its velocity is 0; phases include `sprint back`) (scripted phases, `[demo] phase` lines) + `IBMP_DOLL_STATE_LOG=1`
    (`[doll-state]` per-layer state, weights, ground offset `dy`). Verified 2026-12-18: all 11 phases
    land in the right state. Set it on the RECEIVER with `IBMP_DEMO_NEAR_RX=1` to play the phases on a doll parked in
    front of the camera.
- **Held weapon (player-body doll only)** — `Sync/WeaponSync.cs` (state) + `Sync/DollWeaponRig.cs` (visual + IK).
  - `WeaponState` (36): id byte (`WeaponSync.Defs`, 0 = none/consumable), flags ushort (drawn/aim/reload/holster/swing/melee),
    attachment byte, sourceKey; polled from the 11 `GunHandler`s under the Player (active one = activeInHierarchy), sent on
    change + every 2 s, host relays. `PlayerShot` now carries a sourceKey and is host-relayed too.
  - Gun mesh = clone of `Attachment Grid Object/Guns/<name>` (scaled **0** while the screen is closed: reset to 1 before
    measuring), stripped to renderers. Axes come from the MAIN mesh's own local axes (longest = barrel, 2nd = height; the
    copies are rotated ~45 degrees so a clone-space AABB lies); per-weapon `FwdSign/UpSign/FwdRank/UpRank` if one is wrong.
    Skinned guns (RMB-93) become static MeshRenderer copies of the raw mesh (BakeMesh was unstable); `RMB-93_Pump`'s SMR has
    no materials (use the sibling MeshRenderer's). Attachment parts toggle by name.
  - Pose: LateUpdate after GroundFeet; two-bone IK on world positions, bones edited are restored next frame only if the
    Animator didn't overwrite them. Fire sound = `AudioManager.equipmentSounds` entry named exactly like the weapon
    (`OTs-20 Gnom` -> `44 Magnum`, `<name> Silenced` for suppressed).
  - **Melee mesh**: template = the local Player's melee `GunHandler` (matched by GameObject name = def name)
    `normalMeleeModel` / `damagedMeleeModel` / `brokenMeleeModel`, same strip + static-copy path as guns (Lead Pipe is
    skinned). For melee the `Attach` byte carries wear 0/1/2 (whichever model is activeSelf on the sender); templates
    are cached per id | wear<<8 and `ApplyAttachments` is skipped. Orientation from BuildGun's axis measuring; no
    head-end heuristic (bounds are symmetric, meshes may be non-readable) — per-def `FwdSign` if one is upside down.
  - **Draw / holster**: `_w` ramps over 0.3 s; the weapon rides the right hand (right-arm weight `SmoothStep(_w)`,
    left `InverseLerp(0.6, 1, _w)`), so it rises from the hanging hand instead of popping in front of the chest. FP
    rig: shifted so `HandR` starts at the animated hand, slerped from muzzle-down, and re-anchored to the solved hand
    mid-transition. After holster (Id 0) the last def stays posed until `_w` reaches 0; `_stAttach` only updates
    while a def is present (parts stay on during the ramp-out).
  - Dev: `IBMP_DEMO_WEAPON=1` (+ `_ONLY=1,2`, `_YAW=180` to see the right arm, `_PITCH`, `_ATTACH=1`) on the sender.
  - sourceKey `-1` = unset (0 is a valid peer key); the host always keys by `peerId`, never a client-sent key.
    `WeaponSync.FlushBeforeShot()` sends a changed WeaponState right before each PlayerShot.
  - The FP rig hangs off the doll's eye, which a hunched body pushes beyond arm's length (gun floated up to 0.33 m ahead of
    the hands): `PullIntoReach` moves the rig back until the gun hand reaches. The support hand's share is eased
    and dropped when it is far out (reloads, the SR-3M foregrip): those left-hand misses are expected. Check `reachErr=` in the `[fprig]` log lines.
  - FP-rig merge (`Sync/DollWeaponRigFp.cs`, `Sync/FpAnimSync.cs`; `IBMP_DOLL_FPRIG`: unset/`all` = every firearm (ids 1-8),
    `0` = procedural, `1,2` = list; melee stays procedural): clone the FP weapon rig (keep Transform/Animator/renderers, hide
    `Arms_Mesh*`, `fireEvents=false`), place it by its camera-relative pose at the doll's eye, IK body arms onto `Hand_L/R`, aim
    finger segments along the FP finger chains (`Index/Middle/Ring/Thumb_X.001..003`, no pinky). Sender sends per-layer state hash +
    normalizedTime (`FpAnim` 37, ~15 Hz + on change); receiver `CrossFadeInFixedTime` (0.1 s) into a freshly entered state, `Play`
    on late join / drift. Interop `Animator.Play/CrossFade/SetBool/SetTrigger/HasState` are safe. Any failure (or
    `IBMP_FPRIG_FAIL=<ids>` dev switch) falls back to the procedural gun, which is built lazily only then.
    - Rig root = the ACTIVE animator child of `<handler>/Recoil Position` (`FpAnimSync.FindRigRoot`). Every handler also holds a
      stale disabled `TT33_With_Anims` sibling: never take the first animator child. Bones are found by name, not path.
    - Attachment parts inside the clone are toggled by exact lower-cased name from the WeaponState bits (`lasersight`, `sniperscope`,
      `reddot`, `silencer`, `muzzlebrake`, `extendedbarrel`, `extendedmag`); the clone otherwise carries the LOCAL player's parts.
    - Loose ammo renderers (`Shell`, `*Bullet*`, `9x18mm_NN`, `12.5x40mm*`, `7.62x*`) sit visible at their rest spot: enabled only
      while the peer reloads. Per-weapon eye-frame nudge `FpOffsetFor` (MP5, SR-3M ride low); `IBMP_FPRIG_OFF_<id>="x,y,z"`.
    - `HasState` returns true for clip-name hashes that are not states: mirror the sender's hashes, never guess by clip name.
    - `animator.layerCount` is 0 while the rig is inactive. Layers 1-3 sit in finished "Empty" states: skip drift
      correction on finished one-shots.
    - FP arm chain is ~19% longer than the doll's (0.79 vs 0.67 m): wrists miss by ~0.1 m (0.23 m in MP5 reload), not visible.
    - Controller params (same on every gun): `Reload1`(bool), `Reload 2`(trigger), `Reload3`(bool), `IsEndReload`(trigger),
      `IsLastReload`(bool), `IsEmpty`(float), `FireGun`, `FiringGun`. Full demo reload: magazine guns `IsEmpty=1`, Reload1, then
      Reload 2 **+ IsLastReload**, Reload3 (needs IsLastReload or it stays in Reload_2), IsEndReload. Shell guns: Reload1, Reload 2 per
      shell, IsLastReload on the last, Reload3, IsEndReload. `IBMP_DEMO_WEAPON=1` runs this script (`FpAnimSync.ReloadScript`).
    - **Mirror the controller PARAMETERS, not just state hashes** (`AnimSample.P`: every non-trigger param, controller order, sent with
      each FpAnim sample and change-detected). The clone's `IsCocked`/`ReloadAnimSpeed` defaults differ from the live gun
      (`IsCocked=1`, `ReloadAnimSpeed=0`), so a forced `Play(idleHash)` was undone next frame by the state machine (the clone
      stayed in its initial state: gun pointing straight up, check-ammo never entered, "loops forever"). Triggers cannot be read back;
      the mirrored hashes cover them. `parameterCount` is 0 while the rig is inactive: rebuild the param table lazily (`FpBuildParams`).
    - **Direct weapon switch bug**: `_fpActive` is per doll, not per clone; after `_fpCur` changed it stayed true so the new clone
      was never `SetActive(true)` (empty hands, arms low, invisible gun). Reset it when `_fpCur` changes. FpAnim packets carry the
      weapon id (`Remote.Wid`); samples whose id != the current clone's weapon are ignored.
    - The check-ammo magazine needs no special handling: it is skinned/animated inside the rig (renderer set is identical idle vs
      check-ammo on the sender); it appears once the clone really plays `Mag-Check-Out/In`.
    - Dev harness `Debug/DemoInput.cs` (`IBMP_DEMO_INPUT=1` on the SENDER, `IBMP_DEMO_INPUT_SCRIPT="op;op;..."`,
      `IBMP_DEMO_INPUT_DELAY` s after Player exists, `IBMP_DEMO_INPUT_VERBOSE=1`): injects Input System DELTA events (key bit offset is
      absolute: byte=bit/8; needs `backgroundBehavior=IgnoreFocus`). Ops `w<sec> cap<tag> say<txt> grant eb<id> holster
      t/d/u<Action> (e.g. tReload, dActivateAim, tActivateCurrentItem) snap<label> menu addrs`. `eb<id>` = equipmentParent.SetActive +
      enable only that weapon GameObject: `Player.ActivateWeapon`/quick-slot keys silently do nothing in the autoload state (gate
      unidentified), the bypass still runs real aim/fire/reload/hold-R logic. `IBMP_FPANIM_LOG=1` logs sender/receiver animator,
      params and applied states. `IBMP_DEMO_NEAR_RX=1` (receiver) parks the doll in front of the camera.
- Soldier fallback: template =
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
  `NPC.Die()` after snapping to the host's death position (loot: "Enemy loot" below).
- Client animator driven directly: `MoveSpeed` + `IsAttacking`/`IsAttackingDoor` (hash overloads).
- Multi-player aggro: retarget each NPC to the nearest standing player via
  `PlayerSync.PopulatePlayerTargets` (downed players excluded). `CanSeeTarget` is detoured — the
  late-2026 update added `CanSeeTarget60FPS` / `CanSeeTargetInternal`; check whether AI now bypasses our hook.
- Enemy-vs-client fire (`Sync/RangedFallback.cs`): since the late-2026 update soldiers (rifle/shotgun/sniper)
  and the ranged zombie aim and fire at `npcTarget` themselves, stand-in included: same 3.1-3.4 s cadence as
  at the host, every projectile/pellet reaches the stand-in (bench 2026-12-20, host 24 m or 75 m away). The
  old unconditional force-fire doubled the fire rate and the `NPCProjectilePool.Get` aim redirect was never
  needed again; both are removed. Vanilla's attack gate is still host-bound: it never fires while the **host
  is downed**. `RangedFallback` (host, from `HostRetargetTick`) fires `NPC.ZombieRanged` only when the enemy
  has been eligible for 1 s (alert, canAttack, `isInAttackRange`, not attacking/staggered/stunned/fleeing,
  CanSeeTarget) and no `ZombieRanged` call for it happened in 3.5 s. Args = the last vanilla call per
  variant (logged `[combat] ranged args ...`), else measured defaults. The `NPC.ZombieRanged` native detour
  only records calls. Soldier pistol: no prefab, unmeasured.
- Projectile→avatar damage: `NPCProjectile.OnTrigger/OnCollisionEnter` → `CoopNet.SendPlayerDamage`;
  `CoopNet.SuppressPlayerDamageRoute` prevents the double route, `ProjectileHitDedupe` the Body+Head
  double count. The `Player.TakeDamage` host→client routing is still a spawner-scan heuristic.
- Client→host damage: `NPC.TakeDamage` on a client reports `NpcDamage` (spawner GUID) and suppresses local.
- **The line after a kill** (`Sync/KillQuips.cs`; key /52, kill-switch `IBMP_NO_QUIP_SYNC=1`): `NPC.Die` itself rolls it (7.5%, not for start-dead or kill-all) and calls `PlayerTalk.SaySentence`, whoever made the kill.
  Every machine runs every death, so each player rolled for each kill, and `SaySentence` also cuts off the line on screen. Now only the killer's machine says it: `NpcDeath` ends with the killer's player id
  (`Rec.Killer`, 0 = the host and everything that is nobody's), and a native detour on `SaySentence` drops the line while a teammate's kill runs. It drops only texts from that enemy's `deathLines`: a death can start
  a trigger whose story line comes in the same call. The scope sits around the interop call, not in a detour, because `Die()` can throw (tanks). A LiteNetLib `peerId` is not the player id: `CoopNet.AssignedPlayerId`.
  Bench: `quips`; to force the roll, NOP the `jbe` after the compare in the bench process (`NPC.Die` RVA 0x6d4997 on v1.08).
- Debug hotkeys (on unless `IBMP_DEBUG=0`): F6 spawn nearest spawner, F8 blowtorch, F9 animator dump, F10 self-revive, F11 force-down. F1 menu needs `IBMP_DEBUG=1`.

## World state — `Sync/WorldSync.cs`, `Hooks/WorldStateDetours.cs`

- Patched: `InteractionObject.ToggleDoor/UnlockDoor/SetState/Activate*Generator/ActivatePump/
  SetTargetAsTransform/MiscInteraction/NextPuzzleSwitchState`, `PuzzleLock.TryUnlock`.
- Tool-gated locks apply on the peer via `PuzzleLock.UnlockByLoadGame()` (unlocks + fires `onUnlock`).
- See General patterns for grace window / dedupe / animated-state rules.
- **`ToggleDoor` on a locked/sealed door only unlocks or rattles** (never opens), and `isOnlyOpen` + open skips the
  toggle. The shim reads the pre-state, runs the original, and broadcasts only if `isAnimating` is set after the call
  (target from the pre-call `isDoorOpen`). Applying `Door` open on a still-locked door calls `UnlockDoor(false)` first.
- **Doors and locks in a sleeping area** (peer's copy off because of a parent): apply the change at once, do not queue it. The swing is LeanTween only and finishes on an
  inactive object, `SaveSystem.LoadObjectState` toggles sleeping doors itself, and a host save reads the state from the copy. Look copies up with `WorldSync.FindCopy`
  (awake copy first, then a sleeping one, only in `SceneSync.LocalScene`: both big levels use the same guids). Area streaming owns no door or lock (0 of 203 / 233); the sleeping ones
  are story variants: Prasnova 3c3634ac, Dormitory 16e2a811 (sealed), Epilogue 28d3d208, bc0c41e0, 4a5446be, d4bfac9e.
- **`isOpenAtStart` doors open in `Start`, on every load, whatever the save says** (Epilogue endings). `originalPos == zero` = `Start` never ran. For such a copy `ApplyRemote` never toggles: open = nothing
  to do, close = clear the flag (`_closedBeforeStart` remembers it). On a rejoin the host sends a close from its live state for each of these doors that is closed (`AddClosedDoorEntries`).
- **Both players use a door in the same moment**: `isDoorOpen` flips at the END of the swing, so the peer's "open" looked like a new change to a door already opening; a second `ToggleDoor` turned
  it twice as far and left it marked closed. `ApplyRemote` skips a door that is `isAnimating`.
- **A host save during a swing holds the old door state** (autosaves too). `ChangeLog.CaptureSwitchesAtSave` stamps each press whose door is still `isAnimating` with the time of that save
  (`Entry.MovingAt`) and `TrimBefore` keeps it until a later save; a new level drops it (the big levels share guids). Stamp the entry, not a set: a trigger save may write no file.
- Limit: a press in the opposite direction during a swing is lost.
- **`PressButton(bool)`** (gate buttons; NOT elevator buttons, see Elevators) is a native detour -> `Kind.Button` (9), no `StateChanged` dedupe
  (presses repeat; the game guards the target move itself). Protocol /21.
- **Gate buttons over a rejoin (key /34).** A button moves its gate once: from where the gate stands, by `targetObjectMoveOffset`, unless `isButtonActivated`. The save holds the gate's position (mid-way if it
  is moving) but not that flag, so a rejoined client could move the gate a second time on its side only. `HandlePressButton` remembers where each used button's gate ends (`_gateEnds`); the replay sends it as
  `Kind.ButtonSet` (float bits: end point measured along the move direction), and the client stops a running gate tween, sets the flag and the position. Replay only: refused live in `PacketRouter`.
  Only one such button exists: Dormitory 10f2cdfa. The host loading a save loses the flag too, on both players alike, as in the vanilla game.
- **`PressButton` is not the whole press.** `InteractObject` does the rest before it, for the presser only: `deactivateObject` off, `activateObject` on, and for the object named "Dorm Gate Switch"
  `Player.isDormGateOpen = true`. `ShareButtonUse` does all of it on the other side, for a live press and in the `ButtonSet` replay. The flag is in the save (a world key), so the host needs it after a client's press too.
  - `Player.CheckLevelLeave` (the car out of the Dormitory) wants the flag AND the Car Battery from the player who uses the car. The battery has one owner, so before this fix nobody could leave when one player
    pressed the switch and the other one held the battery (first Steam playtest). Now the holder of the battery can always leave; the other one still hears that a battery is missing, as with every single-owner item.
  - **The same two fields sit on 37 other objects** (`gatecar-test.py census` lists them), and `InteractObject` switches them first, whatever the type. `WorldSync.SwitchLinked` does it for the teammate.
    Done for keys and tools (`KeyItemSync.ApplyRemote`, and `ChangeLog.HideOne` for a rejoin):
    - Both Circuit Boards (de3a21a3, da332c3e) switch on "Circuit Board Ambush" (d33b641d, a box next to the first one). Before, only the picker could set it off; when the client had taken the board, the host's save
      had no board and no ambush, so after a load it never came for anybody.
    - Crowbar, Blowtorch, Workshop Alley Key switch on "Rhodes 1 / 5 / 6". These are no ambushes: each is a sphere that plays a one-shot sound (6 also a talk line) for the player who walks in, on that side only. Event triggers switch on Rhodes 2, 3, 4, 7, 8, and
      `TriggerSync` already did that for both.
    - Car Batteries: the map objective "Find A Battery" goes away for both.
    - The switch happens when the packet arrives, not when the 0.35 s absorb ends: a save in between must hold both. In a replay the pickups come before the triggers, so an ambush that already ran ends switched off.
    - A pickup made while the host is alone goes into `ChangeLog` too (`OnGained`). Between 43c564e and this fix only a pickup that was sent got recorded, so a client that came back without a host save in between still saw the item.
    - **Still for the picker only:** pairs where taking one removes its twin (9 pairs of attachments, the Workshop Alley Key Clue, the Dormitory Double-Barrel).
  - **One-way locks ("One Way Unlock", type `unlockDoor`)** are objects of their own that name their door in `doorToUnlock`. The game swaps the plank (`Plank.0xx` off, the falling pieces "Wood Plank" on), unlocks the door and switches the
    lock off 0.3 s later. Only `UnlockDoor` was synced, so the teammate's door opened but still had its plank and a lock to use again. `WorldSync.RemoveOneWayLock` finds the lock by its door when an unlock arrives.
    - In a rejoin replay the plank is just gone, nothing falls: "Wood Plank" is not in the save either. Lock, plank and door are.
    - Prasnova has 139 of them, 8 are usable: 5 metal gates with a plank (6084feb2, 35caf6d8, 71df1032, eee46910, 3e0f95a7) and 3 doors without (28f44091, 26d8af47, 34b76f9b). The others are off from the start.
    - No clean-up at load: "Taller Stop Door" (5d5c4882) is unlocked with its lock on by default. A save from an older build can hold an open gate with its plank; using the lock once clears it for both.
  - Bench: `objs` shows `turnsOff` / `turnsOn`, `state` shows `dormGate`, `dormgate open=0` clears it, `take id=Reno.013` uses the car.
- **Identity**: gates, barricades, elevator doors have no `ObjectStateSave`, and many buttons share a PARENT's guid.
  `KeyOf(io)` uses the guid only if that `ObjectStateSave` maps back to this object, else a path key
  `p:scene|name#k/...` (k = ordinal among same-name siblings, inactive included). `FindIo` resolves either form.
- **Same scene only**: send and apply require `SceneSync.SameScene`, not `SceneSync.LoadingLocally`, and the object's own
  scene == `LocalScene`. A level load restores the new scene's save before scene init opens the grace window, and a
  menu autoload/save-load runs while both peers still report "MainMenu": both used to send bursts ("unknown object").
  Changes made while apart are not replayed on arrival, except for a rejoin: the host records pickups (hide by guid)
  and world changes in `Sync/ChangeLog.cs` (recorded in `Broadcast` BEFORE the same-scene gate, so it works with the
  client away; client changes recorded in the router) and replays them after the catch-up load (see Saves & loads).

### Switches and misc toggles (`Kind.PuzzleSwitch`, `Kind.Misc`; key /29)
- **The host runs every press, in one order.** The prefix on `NextPuzzleSwitchState` / `MiscInteraction` turns a client press into a
  request (`SwitchReq` / `MiscReq`, original skipped); the host runs it and sends the outcome. The press sound is played before, in
  `InteractObject`; the switch moves one round trip later. No dedupe and no grace window: only a real press calls these two.
  Both sides run the same presses in the same order, so puzzle checks and resets match without being sent.
- The outcome ALIGNS the receiver, then runs one real press: a switch gets the target index (`-1` when `maxStates <= 1`), a misc
  the mask of its objects before the press (bit 0 misc object, 1..29 others) + bit 30 "this press interrupted the timer".
- **Asleep switches**: some puzzles are switched off until a story step (Prasnova: elevator, water pump). `Awake` stores
  `defaultState = currentState`, so never step one before it woke. Steps wait in `WorldSync._presses`, and a waiting step also holds back
  later steps of the same puzzle. If only the host's copy sleeps, the client gets `SwitchOwn` and runs it unsuppressed, so an
  `UnlockDoor` it causes still reaches the host.
- **Saves hold neither switch states nor misc on/off.** `ChangeLog` keeps them in a baseline (one entry per object) that a host save does
  not trim; switch states are captured when SaveGame runs. Replayed as `SwitchSet` / `MiscSet` WITHOUT events: `UnlockByLoadGame` does not set
  `SequentialPuzzleLock.hasSolved`, so an event could solve the puzzle twice. Cleared on a real scene load (`OnWorldReset`).
- A client request forces the host's two power flags (generator/pump changes made while apart are not replayed, so the host's may be stale).
- **A single-state button that hid itself** (generator, water pump: `maxStates` 1, own event switches it off) must never get a queued press: the press
  would wait for the puzzle reset that shows it again and fire then. `Consumed` drops it (both players pressing at once triggers this).
- Not covered: preset progress from before the last save is lost on a rejoin.

### Generator and pump power (`Kind.Generator`, `Kind.Pump`; key /30)
- `ActivateGenerator` / `DeactivateGenerator` / `ActivatePump` only write a bool that `NextPuzzleSwitchState` reads. They are called only by scene
  UnityEvents, all in Prasnova and all on the water pump button: generator button -> on, `PressurePuzzleLock.onReset` -> off (also once from its
  `Awake`), "Pressure Control" lock -> pump. To find such wiring, read the persistent calls in the scene file (UnityPy) or `onStateChangedEvent.m_PersistentCalls`.
- The generator button also switches lights, its own model and the "Generator Ambush" group. The save holds none of it except the ambush, so the
  power is never logged: `WorldSync.AddPowerEntries` reads the host's live state when the rejoin replay is sent, and the client runs the press.
  Pressed and reset since the load = press, then "off", which runs `onReset` on the client (the reset leaves the construction lights and the ambush on).
- The pump flag needs nothing: its lock is saved and `UnlockByLoadGame` fires the event again.

### Pressure puzzle (`Sync/PressureSync.cs`, `Hooks/PressureDetours.cs`, `Kind.Pressure`; key /41, kill-switch `IBMP_NO_PRESSURE_SYNC=1`, set it on both sides)
- One in the game: Prasnova "Water Pump Puzzle" 47252804. The pump button calls `StartPressurize`; pressure climbs 50/s from 72, a valve turn takes 20 off; 30 s between 10 and 272 solves it, leaving that band resets
  it (`onReset`: generator off, buttons back). `Update` alone decides, so each side used to reset or solve at its own moment.
- **The host decides.** It sends pressure and timer every 0.25 s while the pump runs, every reset and solve, and its state every 5 s, which also repairs a client that missed something. Host simulation unchanged.
- The client runs the game's own `Update` for the needle and the water, but its resets are refused (native detour on `ResetPuzzle`, value params) and its timer is kept just below the goal (the solve is inlined in `Update`).
  Only once the host was heard since the load, so a host without the sync leaves the client on the game's rules.
- **A valve turn that arrives after the reset must be dropped** (`IsIdleValve`; independent of the kill switch). Queued like other sleeping switches it waited for a valve that only the generator and pump can wake, and those presses
  waited behind it (same `PuzzleGroup`): the generator was dead for both players until a reload. Before /41 any fast turning with some lag did this.
- The valve's `currentState` is only a turn counter: not logged, not replayed, may differ while the valve is hidden.
- `UnlockByLoadGame` does not set `hasSolved`, and a solve never goes through `TryUnlock`. The rejoin replay sends the pump press + `Run`, or `Solved` (silent). If the save already unlocked it, only the "off" calls of
  `onUnlock` run again (the replayed pump press turns the pump sound on); the "on" ones would arm the ambush twice.
- **A `Solved` during a load is ignored** until the world has settled: the save restore would undo the effects but leave `hasSolved` set.
- Not covered: solved by a client alone while the host is in another level; two attempts within one rejoin replay are put right only by the 5 s message.

### Punch card puzzle (`Sync/PunchCardSync.cs`, `Kind.PunchCard`, `Kind.PunchTaken`; key /42, kill-switch `IBMP_NO_PUNCHCARD_SYNC=1`, set it on both sides, each machine is then local)
- One in the game: Prasnova 050921a0 (`PasscodePuzzleLock`), door lock 96343448. Digit buttons and "Reset Interaction" are puzzle switches with `maxStates` 0. Neither digits nor the "right code" flag are saved.
- **The host sends the machine's state, not presses**: digits, flag, reset button, card graphic, on every change and every 5 s. The client plays the difference (silently after a load or in a
  replay), so a lost, late or repeated message does no harm. Before /42 the reset press waited in `_presses` for a button that never woke on the other side and blocked every later digit.
- **The game turns the reset button on only for the player who takes the card.** The client reports that (`PunchTaken`). Do not derive it from `KeyItemPickup`: the game adds no second card
  to a bag that still holds one, so no pickup message goes out.
- 5 digits + reset button on = card taken, off = card still lying there. A digit during the reset slide cancels the game's own clean-up and would leave the button on: the host finishes it.
- **All cards look alike** (prefab guid 365d780c, and a Prasnova Screwdriver has the same one). `KeyItemSync` compares guid + kind + value, a card pickup is never logged for the replay, and a
  pickup message hides a card only while the state says "taken" (`MayHideCard`), else a late one would hide the next card.
- `Player.isPasscodeCorrect` is one flag for the last finished card, on every machine. As in the game: a new wrong code spoils a right card somebody still holds, and a save load clears the flag.
- Never call `InputDigit(int)` from our code (value param): run the button that calls it.
- Not covered: machine used by a client alone while the host is in another level; both taking the card in the same instant (both get one); the wrong card shown in the door slot for 2 s.

### Scripted event triggers (`Sync/TriggerSync.cs`, `Kind.Trigger`; key /31, kill-switch `IBMP_NO_TRIGGER_SYNC=1`)
- `NPCEventTrigger.OnTriggerEnter` starts one coroutine per entry (sound, wait 0-120 s, one action). Whoever walks in runs the game's own code;
  the teammate gets `Trigger` and runs only the SHARED entries from a small scheduler (their copy may be inactive). Shared = `objectActivate`
  (unless the target holds a `TutorialStopInput`, `Camera`, `CutsceneManager` or `Canvas`), `destructible`, `doorBreakState`. Talk, looks,
  moves and hand shake stay with the player who entered; a trigger with nothing shared (talk lines) stays fully local.
- **A trigger that switches itself off cancels its own later entries** (the coroutines live on it). 11 Prasnova triggers rely on it, e.g.
  "6th Division Trigger 1" never switches off "Trigger 2". `Cancelled` copies that rule. An entry with wait 0 runs at once, without a yield.
- Both walk in together: the later one still gets their own talk/look (`RunOwnEntries`, within 10 s).
- **Lift bottom ("Tower Deactivate Trigger")** switches enemy groups off. Skipped while the teammate is in the same level (`Withheld`).
- Rejoin: never logged. The host sends its live state per fired trigger (`TriggerSet` mask, `TriggerRun` elapsed ms), so items taken since stay gone.
  `hasTriggered` is not saved by the game, and some targets have no save component.
- An event during a coordinated load is not sent: the save restore still follows and would undo it on that machine only.
- The "City Enter" cutscene has its own body, which can set off triggers (it reaches the boat ones). It is not the local player, so nothing is sent; it runs on
  both machines anyway. Bench trap: waking the Army Arrival group during that intro starts the boat ending, with or without this sync.
- Not covered: fired while the teammate is in another level; closing an OPEN door through `doorBreakState` on a rejoin is untested; the second
  door-break sound is not played for the teammate.

### The falling tree in Prasnova (`Sync/TreeFall.cs`; key /51, kill-switch `IBMP_NO_TREE_EDIT=1`, set it on both sides)
- In the game "Tree Fall" (`e4215d9f`) drops a tree across the road and there is no way around it: two players could end up apart, and a downed one could not be revived.
  In co-op the tree stays up. Single player is unchanged.
- The trigger's `events` list is cut once per level load, on every machine: 15 of 19 entries are about the tree (fall, dust, jump aside, stopped input, looks, holster,
  "I'm blocked off!"). Left: `Tree Ambush` after 8 s, the two music tracks, the trigger switching itself off. The game and `TriggerSync` run those as before.
- `TriggerSet` bits are entry indexes, so both sides need the same list: that is why the key went up without a new packet.
- Both trees are in the save. One that already lies in an older save is put back up; checked every frame, because the game's restore and `DelayedSetActive` run after the scene is up.
- "Wood Crack" just before it (the tree creaks and leans) is untouched, the road is still open then.
- Bench: `treefall`. The usual bench save is from after the army event: no zombies, so no ambush either.

### Breakables (`Sync/BreakableSync.cs`, `Kind.BreakReq/BreakHit/BreakSet/Broke`; key /32, kill-switch `IBMP_NO_BREAKABLE_SYNC=1`)
- Synced: every `DamageableObject` with a save guid and an `objectToDestroy` that is not an enemy (doors and bottles: Prasnova 147, Dormitory 64, Epilogue 5).
  Rats, cockroaches and crows stay local. No scene uses `isSpawnItem`, so there is no random crate loot.
- The game's rule (`TakeDamage`): random roll x `damageMult`, `health -= dmg`, and it breaks when `dmg >=` the health LEFT. 30 then 36 breaks a
  100 door. A door at 0 or below ignores hits; `damageMult 0` doors cannot be shot open.
- The host's health is the truth. A client's hit shows at once and goes to the host as damage (`BreakReq`); the host answers with the health left
  (`BreakHit` with sound, `BreakSet` silent). A break by anyone is final (`Broke`).
- **Client copies of enemies do no damage**: only `NPC.AttackDoor` asks for a shake with penetration 1, so the client skips that hit and gets the host's.
- **Never started copy** (area not streamed in): `col` null and health 0, and `Start()` later resets health. Values wait in `_pending` until `col` is set.
- Rejoin: never logged. The host sends the live health of everything touched (`_touched`), last in the replay. `Break` itself records the key.
- Scripted breaks (`TriggerSync`) go through `BreakableSync.Break`. The police barricade has no `objectToDestroy`: only its collider goes off and health
  becomes -5. It has no synced guid; the trigger replay brings it back down.
- `PlayAtLocationVaried` takes value params: play the hit sound with a zero-damage `TakeDamageOriginal`.
- Not covered: sound, shake and debris of hits in a client's first ~4 s after a load (the health is right); hits while the teammate is in another level
  reach them only through the save or a rejoin.

## Loot — `Sync/LootSync.cs`

- Backpack inventories are per-player (door keys and single-use key items have ONE owner each; reusable tools and tapes are a shared pool, below); only **world loot** syncs (pickup → `ItemPickup` GUID → peer deactivates).
- **Sleeping areas.** Each machine streams areas around its own player, so the peer's copy can be inactive because of a parent. `FindObjectsOfType<T>()` skips it, and until
  2026-12-22 such loot, keys and pages were back when the area woke. Look a pickup up with `LootSync.FindCopy` (awake copy first, then `activeSelf` under a sleeping parent, only in
  `SceneSync.LocalScene`). Never treat `activeInHierarchy == false` as "already gone". Pickups never share a guid with another object, and a map icon sits on the item itself (bench, both levels).
- **Remembered guids end with the loaded world, not with the scene name.** `KeyItemSync._removed` / `JournalSync._worldDone` were cleared on a scene change only: after loading a save in the
  same level, a key or page taken again stayed on the peer. `OnWorldReset()` (ModEntry, scene initialized) clears them.
- **The 10 Hz aim poll misses a quick look-and-press**, and the gain then counts as a script grant (copy stays on the peer). `KeyItemSync.NotePress` (the `Interaction.Interact()` prefix) keeps what
  the key was pressed on; it wins over the polled aim. `Interact()` only acts while `isUsing` is true.
- Backpack upgrades intentionally not deduped (both players want capacity). Dropped items and enemy loot: own sections below. Containers (`BoxItems`) untested.
- **Key items / tools bypass `TryAddItem`** (`Sync/KeyItemSync.cs`): door keys (`ObjectType.Key`, `Player.collectedKeys`)
  and tools/puzzle items (`ObjectType.puzzleKey`, `PuzzleKeyHandler.ownedKeyTypes`) are added by value-param methods,
  so no hook: a polling tick remembers the aimed `Interaction.interactGO` object and, when the owned set grows for
  that kind+value within 5 s, sends `KeyItemPickup` (GUID, kind, value, name).
- **Take the baseline when the game has restored the inventory, not when the new Player appears.** `Player.Start` waits 0.5 s (scaled), then `SaveSystem.LoadGame` APPENDS
  the saved tools to `ownedKeyTypes`. A baseline taken before that made the restored tools look like a gain: the client sent them as deltas, the host added them on top, and
  every load doubled them (1, 2, 4 ... then +99; a bench save held 1287). `LoadGame` ends every path, "no save" included, in `Player.LoadSaveLastPart()` (no params):
  its Harmony prefix (`Hooks/InventoryRestoreHook.cs`) takes the baseline. It belongs to the instance ids of Player and handler; without one `Tick` does nothing (after 10 s
  outside a load it takes one anyway and warns).
- The peer hides the object plus its `mapIcon` (never `RemoveFromMap`: value param) and pushes a `CoopMessages`
  notice "<name> picked up the <item>". 
- **Door keys (kind 1) and SINGLE-USE tools are single-owner; reusable tools stay pooled** (protocol /20, 2026-12-21).
  Single-use = the game's `PuzzleKey.usage == SingleUse` on `PuzzleKeyHandler.puzzleKeys` (v1.08: CarBattery, CircuitBoard,
  PumpGauge, ConnectorKey, MidtownKey, WorkshopAlleyKey, PunchCard; that list is the fallback before the handler exists).
  `IsKeyItem(kind, value)` / `IsPooled(kind, value)` decide it. The single-use arbitration `GateUse`/`KeyUseReq`/`KeyUseResp`
  53/54 is gone (one owner, and reusable tools are never consumed by a lock). Each player keeps what they pick
  up; each player's own save/profile persists it (`collectedKeys`, `ownedPuzzleKeys` are player keys).
  - Client -> host `KeyHoldings` (55): full list on connect, every rebase and every change. Host registry peer -> items;
    host -> all `KeyHolders` (56): (kind, value, holderKey (-1 = host), name) on change and every 10 s.
  - Duplicates are settled ONLY on a client's first report after (re)joining (old pooled saves, keys migrated on a
    disconnect): host first, then the first client; the loser gets `KeyDrop` (57) -> removes it, "<holder> already carries
    the <item>". No later duplicate rule: the world holds several copies of some tools (lockpicks), and a pickup is hidden for
    everyone, so a later same-type gain is a real second copy. "First" means the first one after its catch-up load (`OnPeerRestored`): a rejoining client that still
    stands in the old world reports before that, and its profile then brought items back that the host had taken over.
  - Peer leaves (NetNode disconnect, Steam prune, `PlayerLeave`) -> `HostOnPeerLeft` before `RemovePeer`: their items move to
    the host next tick, "<name> left - you now carry ...". Tools add their counts; door keys are a set. The PlayerSync
    8 s heartbeat is NOT a leave: a stalled main thread (`freeze ms=20000`, level loads) stops transforms while LiteNetLib's
    own thread / Steam keep the link up, so `PruneDisconnected` skips peers `CoopNet.IsPeerConnected` still reports (it used
    to say a false "left", then "A teammate joined"). A killed client drops the LiteNetLib link in ~5 s (`Timeout`) and
    migrates normally; bench-verified 2026-12-21.
  - Lock notice: Harmony prefix on `Interaction.Interact()` (no params) -> `LockNoticeFor(interactGO)`: a still-locked
    `PuzzleLock`'s key types (KeyValPair int at +24; skip `KeyType.None`), else a locked door's `doorKey` red..black or
    `puzzleLocked` + `puzzleKeyType` (not None). Many "Interactable Door"s carry a PuzzleLock with NO key types: fall
    through to the door check. Local player lacks it and a teammate holds it -> "<name> has the <item>" (only for the
    player at the lock, 4 s throttle per object).
  - Door keys only show in the backpack after `Player.SetKeys()` (`keyList*Backpack` objects; inventory open also calls it);
    call it after any door-key change we apply. Tools: nothing while the inventory is closed (the tool page fills itself when it opens); an open tool page needs
    `InventoryUI.ResetSlots()`. **Never `PuzzleKeyHandler.SetKeyStates()`**: the game uses it only for "take this tool in hand", and it ends in `ToggleInventory`, so it opened the teammate's inventory (or closed an open one).
  - Bench: `keyholders`, `lockcheck id=<InteractionObject or PuzzleLock guid>`, `keyvis [refresh=1]`, `keypool give=k:v`.
- Reusable tools (kind 2) and tapes (kind 3) keep the shared pool: the HOST's own counts are the pool (persist in its save). Client changes go
  client -> host as `KeyPoolDelta(token, seq, kind, value, delta)`; the host applies them and broadcasts `KeyPoolState`
  (hostSeq, per-token acks, entries) on change, on `KeyPoolReq` (every client rebase) and every 10 s. A client reconciles
  exactly (host wins) but skips a snapshot while its token's ack < its last sent seq. Kill switch `IBMP_NO_KEYITEM_SYNC=1`.
  - **A reusable tool is owned or not, never counted** (since 2026-12-22). Vanilla `InteractObject` checks `Contains` before it adds any tool. `Snapshot` counts one, `ApplyOne`
    adds only if absent, and extra copies in the real list are removed, which heals old saves at their next save. Tapes keep real counts.
  - **Load round** (`SaveSync.LocalLoading`): no pool traffic. The host acknowledges and drops deltas queued before or during its own load (`OnLoadStarted`, `OnPoolDelta`): they belong
    to the old world. The host's save wins exactly. Limit: a round released by the 45 s timeout would still take a delta that was under way that long.
  - **Level change** (no round): the pool goes along. Each peer saves at the exit, so a pickup applied after the host's exit save would be missing in the next level:
    `OnLevelExit` -> the host's next baseline adds the tools it had before. The same list keeps a queued tool gain when the client disconnects meanwhile.
  - Bench: `keypool` shows `count` and `raw` (copies in the game's list). Verified 2026-12-22 on two local instances: load, save + reload, both level changes, pickups from either side.
- `InteractionObject.nameText` is a localization ID (`PUZZLE_ITEM_LOCKPICK_NAME`): resolve it with
  `LocalizationManager.instance.GetText(id)`; door keys have none, so the notice humanizes the enum ("black key").
  Pool-only tool names are built as `PUZZLE_ITEM_<UPPER_SNAKE>_NAME` (works for Hammer, Screwdriver, Car Battery);
  `Util.GetPuzzleKeyLocalizationID` would be exact but has a value-type param. The "Shared" notice skips anything the
  player already held this process (a reconnect's catch-up reload would otherwise repeat it).
- Bench: `objs kind=key` lists keys/tools with their type; `take id=<guid>` runs the game's own
  `InteractObject` natively. Synthetic E/F input does not pick up on the hidden desktop. `take` sets `interactGO` and grants
  in the same frame, so `lookat` the object first for an instantly granted door key, or it counts as a script grant
  (still pooled, but the world object is not hidden for peers).
- Kill switch `IBMP_NO_KEYITEM_SYNC=1`. Verified 2026-12-20 on the bench: tools host->client and client->host, door key,
  pool: pickups both ways, removal (use) propagates, client netstop -> host gains 2 -> netconnect -> client gets both + one notice.
- (History, pool era) Real single-use locks are all in **Prasnova** (bench `scene name=Prasnova`, then `locks`): Locked Door (MidtownKey),
  Electric Door (PunchCard), Board Socket (CircuitBoard), Pressure Control (PumpGauge), Workshop Alley Door, Connector
  Door. Verified 2026-12-20 with real locks: contested press on the Locked Door (client granted, host refused, unlocked on
  both, pool 0 both), host alone on the Board Socket, client alone on the Workshop Alley Door; 0 errors. The Electric Door
  eats a Punch Card with the wrong code (see "Punch card puzzle"). Pressure Control
  was not reachable by `tp`+`lookat` from 1.5 m offsets.
- **Cassette tapes (Cassette Saves) share the pool as kind 3** (value 0, count = `Player.cassetteCount`, a plain int at
  +64; field writes + `Player.UpdateCassettes()` for the visuals, never `AddCassette`/`UseCassette`). IDA of
  `InteractionObject.InteractObject`: case `casette` -> `AddCassette()` (count++), case `tapeRecorder` ->
  `if (!UseCassette()) "no cassette" message; else ... SaveSystem.SaveGame(false)`; no cassette-mode check in either.
  A tape aimed when the count grows is a world pickup (`KeyItemPickup`, peers hide it).
- **Tape-recorder use = a host save.** `Hooks/CassetteDetours.cs` native-detours `Player.UseCassette()` (no params,
  byte return; its only caller is the recorder branch). Aim tracking did NOT work: `interactGO` is not the recorder by the
  next tick. A success bumps `KeyItemSync._tapeUses`; the next 10 Hz tick pairs it with the cassette-count drop. Client:
  sends `KeyPoolDelta(kind 4 "tape save", 0, -1)` instead of a plain -1 (same token/seq/ack path). Host: spends one pool
  tape; on success queues `SaveDetours.CallSaveGame(false)` (via the detour, so it mirrors) until `SaveSync.CanHostSave()`
  (30 s cap) and shows "Your teammate saved the game at a tape recorder"; pool empty -> `[tapesave] refused`, no save.
  The client's own vanilla save still runs into its redirected folder (harmless). The host's own use is plain vanilla.
  Log tag `[tapesave]`. Bench: `keypool give=3:0`, `take id=<recorder guid>`.
- **Vanilla v1.08 does not persist held tapes** (game bug): `cassetteCount` is not a `SaveData` field, SaveGame never
  reads Player+64, and only AddCassette/UseCassette write it. Confirmed 2026-12-21 in plain singleplayer
  (`IBMP_MODE=off`, recorder save as the only slot): picked-up tapes stay gone, held count loads as 0.
  Note: vanilla Continue picked an OLDER slot (`savegame_0`) over newer ones there; make the test save the only slot.
- **Co-op fix: the host save carries the held count.** `SaveSync.HostOnSaveGame` captures `cassetteCount`; the mirror
  step stamps a top-level `"ibmpCassetteCount": N` into the written file (text insert after `{`, game formatting kept,
  atomic rewrite) before hashing/mirroring. The game loads it fine (unknown key ignored). `HostBeginLoad` reads it ->
  `KeyItemSync.SetPendingTapes`; `EndLoading` (host) -> `OnHostLoadEnded` restores it (retries 10 s for the Player)
  and the pool reconciles clients. Co-op folder only; older saves without the key leave the count alone.
- Verified on the bench 2026-12-20/21: pickups pool 2/2; client recorder -> host SaveGame + mirror, pool 1/1; host
  recorder -> 0/0; recorder with 0 tapes -> no save; 3 tapes -> client recorder save (stamped 2) -> reload -> 2/2 on
  both -> host recorder -> 1/1 (stamped 1); 0 errors, vanilla folder untouched.

### Extra guns and a full bag (`Hooks/FullBagDetours.cs`; no wire change, kill-switch `IBMP_NO_FULLBAG_GUNS=1`, picker's side)
- Game (v1.08), `PlayerInventory.TryAddItem`: a gun whose `itemName` is already in the bag is used up and gives `baseAmmoCount` rounds (TOZ-34 2, TT-33 9, OTs-48K 5, RMB-93 7, MP5 26, PP-91 Kedr 21, SR-3M 21,
  OTs-20 Gnom 5), whatever was loaded in it. A gun of another name is a new gun, also with the same ammo. Bench-verified for all 8, dropped and placed.
- But `InteractObject` asks `CanAddItem(null, 0)` first, which only counts slots: a full bag refused the extra gun. A player who drops the own gun to make room
  gets the other one as a gun, which is probably what happened in the first Steam playtest.
- The detour turns that no into a yes in co-op when the gun is owned, a box of its ammo is in the bag and all its rounds fit. Otherwise the no stands: `AddAmmoWithOverflow` drops what does not fit, and `AddAmmo` adds the
  first box of a type without looking at the limit. Melee weapons are left alone.
- Box sizes: pistol 16, shotgun 6, smg 30, rifle 8, revolver 8, assault rifle 30. Empty boxes go away, so there is never a whole box of room: an RMB-93 (7) never fits into a full bag, an MP5 only with 4 rounds or fewer in the last box.
- A null ammo means `InteractObject`: the other two callers (`TryAddItem`, `ActionButton.PerformAction`) pass one. The item is `Interaction.interactGO`. `InteractObject` itself is not hooked, because it can throw and a
  game exception must not cross a managed frame.

### Journal pages (`Sync/JournalSync.cs`)
- Game (v1.08): a page is a `Readable` ScriptableObject; `InteractionObject.InteractObject` case 0xE calls
  `ReadableSwapper.AddReadable(Readable)` (no duplicate check, sets `readableIndex`, opens the journal), then tweens the
  page away. No events. Saves store `ownedReadables` by asset name (`SaveSystem.LoadGame` matches against `allReadables`).
  Some names exist as several world copies.
- Local pickup = Harmony PREFIX on `AddReadable` (reference-only signature, safe). In co-op an already-owned name is
  skipped (`return false`, "Already in your journal"); otherwise the page runs and `JournalPickup` (58: guid or "",
  asset name, sourceKey) is sent; the guid comes from the aimed `InteractionObject` when its `readable` matches.
- Receivers add straight to `ownedReadables` (never `AddReadable`: no pop-up/sound), refresh the page buttons/number if
  the journal is open, show "<peer> found a journal entry: <label>", and hide the world copy only in the same scene.
- `JournalSet` (59: count + names) is the catch-up: client -> host on link-up and each rebase, host replies (or
  broadcasts its grown set). Pages are never removed, so a union is correct. Names apply only 4 s after a rebase
  (swapper/Player pointer or scene change) because `LoadGame` refills the list. Kill switch `IBMP_NO_JOURNAL_SYNC=1`.
- `Readable.englishLabel` is a localization ID (`READ_LORE_11_HEADER`): resolve it with `KeyItemSync.Localize`.
- An empty journal keeps `readableIndex = -1` (only AddReadable/LoadReadables set it): after a direct `ownedReadables.Add`
  set it to 0 if negative, or opening the journal would index -1.
- Bench `journal` (owned names, index, open). Verified 2026-12-21: pickups both ways (notice + world copy hidden), offline
  pickup caught up on reconnect, duplicate copy skipped. Not tested: real E press, opening the journal on the receiver,
  Steam, 3+ peers.

### Explored map (`Sync/MapSync.cs`, `Hooks/MapFogHook.cs`, `MapReveal` = 81; key /48, kill-switch `IBMP_NO_MAP_SYNC=1`, set it on both sides)
- Game (v1.08): `FogOfWarManager` (one per level) holds `FogArea`s, one per floor or zone (17 in Prasnova, 2 in Dormitory, none in Tutorial). `FogArea.pixels` is 512x512 bytes, only 0 or 255, and the game only adds.
  `Update` reveals around the player in the areas whose `visibilityTarget` is on. `areaId` is the same on every machine.
- We send newly explored CELLS (runs, every 0.5 s), not positions: the mask is per floor, so revealing around the stand-in would hit the wrong one. `RevealAt` and `SetRevealRadius` take value types: never call them.
- `FogOfWarManager.Load` runs in the frame of the save restore and OVERWRITES the cells from `FOW<scene>`. Its prefix marks the moment; nothing is sent or accepted before the next frame.
- After every load, link-up or campaign change each side sends HELLO ("send me yours") and all it has. The result is the union of both. A receiver that is loading or in another level drops the packets; its own HELLO brings everything later. No queues.
- `LoadExploredData(area.pixels)` copies the array onto itself and uploads the texture: that is how received cells get into the picture.
- The game saves the union in each player's own `FOW<scene>`, so it stays after the session. Objective and item icons are not part of the fog and are not sent.
- Bench: `mapfog`; the map opens with `key name=M`. `newcampaign` from inside a level keeps the old map of that level (the game saves once more after the delete); from the menu, the only way for a player, it is fresh.
  Tests: `python .review/map-test.py join live save reload rejoin level new logs`, `menunew` on a fresh pair, control `off` with `bench-up-nomap.ps1`. Not tested: Steam, 3+ players.

### Teammates on the map (`UI/MapPlayers.cs`; nothing on the wire, kill-switch `IBMP_NO_MAP_PLAYERS=1`, each side for itself)
- Game (v1.08): every map (`MapManager.mapObjects`, one is on; `WorldMap.OveralMap` while the whole town is unfolded) has an orthographic camera that looks straight down on the level and draws only layer 17.
  An icon is a sprite at the object's WORLD position. Sprites sort by `sortingOrder` (player 10001, others 9999), not by height.
- The player's Body has two `MapIcon`s: "PlayerIcon" (`isPlayer`) for the area maps and the larger "PlayerIcon Overall" for the town. We copy the matching prefab and tint it (`PlayerColors`); our own arrow is tinted too. Its arrow mesh is on layer 0, so in the world: switched off.
- The icon hangs 10 m under the map camera, not at the feet: cutscene cameras draw every layer.
- The camera objects are scaled: `InverseTransformPoint` gives wrong metres. The picture lies upside down on the paper (camera "up" = down on the paper), and the paper shows only about 0.8 of it.
- Outside the shown map the icon stays at the edge. More than 2.5 m higher or lower: a mark above or below it (not on the town map). Downed: it blinks.
- Bench: `mapplayers`, `mapinfo` (floors, cameras, icons). `key name=M down=1` + `keys release=1` opens the map, once more the town, once more closes it; Escape with a closed map opens the pause menu. `look pitch=50` shows the whole paper.

### Player colors (`Sync/PlayerColors.cs`, `PlayerColor` = 83; key /54; picker in `UI/LobbyMenu.cs`)
- The host decides, so two picks at the same moment cannot give the same color. It starts with the game's red, a joiner gets the first free other one, the host may change too. A client sends a wish; the answer is always the whole list, so a refusal shows the old color.
- A client keeps its wish while the game runs and asks for it again after a rejoin until it has it: its own dead link can still hold the color for a few seconds. A refused click is forgotten. Nothing is saved to disk.
- Palette: red, cyan, pink, white. Measured (CIEDE2000) against every icon of the game's maps, the paper and each other. **Not possible:** yellow (key in Dormitory), green (tools, key), blue (objectives, items, lockers), purple (puzzles), orange (one-way doors, bikes). Bench `mapinfo` lists all icon colors as `tints`.
- White alone is lost on explored ground: every color but red gets a wider black edge (`MapPlayers.Paint`), the same sprite larger and behind.
- Lobby: the color buttons are copies of the game's menu button, for its sounds and gamepad handling. The map's arrow sprite is not loaded in the menu, so the lobby draws its own.
- The name column is widened in the player list only (`NameColumn`); the save view gets the game's layout back. Names shrink to 15 pt, then "...".
- Bench: `coopmenu op=click name=IBMP_Color_<0..3>`, `op=forcecolor n=` (a wish past the lobby's own check), `op=name text=` (teammate's name); `state` has `colors`. There is no `sameScene` in the bench's `state`: compare `localScene` and `remoteScene`.

### Attachments and cures (`Sync/UnlockSync.cs`, `UnlockPickup` = 66, `UnlockSet` = 67; key /33, kill-switch `IBMP_NO_UNLOCK_SYNC=1`)
- Decision (2026-12-22): one pickup gives it to BOTH players and the world copy goes for both. Active attachments stay each player's own choice. Backpack upgrades stay one each.
- Game: `Player.attachments` is filled inline in `InteractObject` (nothing to hook), `obtainedCures` by `ObtainCureItem` (value param: never call it; add to the list + `ActivateCureItems()`). Neither shrinks in play. A load
  replaces the lists: read them live, 4 s settle.
- **Pickup signal = the item's layer turning 22** on an aimed object, not list growth: a second copy of an owned type is taken too and must go on the peer.
- Lists are a union (`UnlockSet` on link, rebase, growth). Grant and world hide are one queue entry, drained before a host save and at a level exit, so a save has both or neither.
- **Rollback**: a union would bring back what an older save took away. Nothing is accepted or sent while `SaveSync.Loading`, and a client packet names its load round (older than the host's last real load = ignored).
  A host catch-up is not a load of its world: its pickups count, and go out again after the release (`_afterRound`).
- **Save merge**: `playerAttachments` / `obtainedCureNames` come from the host's save, not the client's profile. Exception: the exact profile of that save from an older build (no `_unlocks` stamp) adds its own once.
- Rejoin: `_taken` (guids since the host's scene load) is added to every replay, never logged. `ChangeLog.Apply` now also hides copies in streamed-out areas.
- **Ending**: the epilogue reads the cures from the save FILE. `Hooks/CureDetours.cs` (native, `GetObtainedCuresFromSave`) adds the live shared list, so a file that missed the last cure does not matter. Do not call
  `MultipleEndingObjectManager.ActivateObjects` again: it ends in `NPCManager.SpawnNPCS()`. The playtime that also picks the ending: next section.
- Not covered: a pickup while the players are in different levels leaves the copy in the other one; a cure that arrives after the epilogue started does not change the ending.

### Playtime and the ending (`Sync/PlaytimeSync.cs`, `Hooks/EndingDetours.cs`, `PlayTime` = 75; key /40, kill-switch `IBMP_NO_PLAYTIME_SYNC=1`, set it on both sides)
- Game: `ActivateObjects` (from `Start` in the Epilogue) picks the ending from `SaveSystem.totalPlayTimeSeconds` and the cures: < 8100 s speedrun, < 14400 mercy (+ cure / half cure), < 19800 zombified, or the cure one with all
  cures, else too late. With all cures the 14400 cut-off changes nothing: test at 8100 and 19800.
- **`LoadGame` sets the playtime one yield after `Player.Start`, so after the ending is picked.** A load straight into the Epilogue uses what the process had before: 0 in a fresh game. A client that rejoined there with a
  restarted game got the speedrun ending while the host showed another one.
- The host's time counts. It is taken when the host starts to load a level (`SceneSync.OnLocalLevelLoadStart`, hit by every kind of load) and sent before the load announcement, on the handshake and before every LoadBegin. The detour puts
  it in place for the one call only.
- If it arrives too late, or names another scene, the client picks with its own live playtime, which the 5 s sync keeps within about half a second of the host's. A reload clears the old time before its LoadBegin, so a previous pick in
  the same scene is never reused.
- During a catch-up load the campaign is not committed yet when the scene starts: accept the host's time while `SaveSync.Loading`, not only with `CampaignMatch`.
- The live playtime is sent every 5 s and corrects the client (also read by the end-of-game achievement check, 7200 s), but only while its saves go to the co-op folder.
- The host's own pick stays the original game's, except that the ~1 s it spends loading does not count. That includes its bug on a fresh Continue in the Epilogue (`game-bugs.md`, 3). Both players then see the same ending.
- Bench: `playtime [v=N]`, `endingcures`. Verified 2026-12-22 on two local instances: host-led and client-led change on both sides of a cut-off, rejoin with a restarted client, reload in the Epilogue (also across a cut-off), 3 s of delay, switch off (endings differ).
  Not tested: Steam, 3+ players. The choice and the end of an ending: "Scenes & cutscenes", "One manager at a time".

### Random loot zones (`Sync/LootZoneSync.cs`, `LootZoneRoll` = 68, `LootZoneState` = 69; key /35, kill-switch `IBMP_NO_LOOTZONE_SYNC=1`, set it on both sides)
- Decision (2026-12-22): each `ItemSpawnTrigger` fires once per campaign for both players together, remembered through saves, reloads and level changes. Both see the same items; whoever grabs one takes it.
  A save without our stamp = every zone unused.
- **Two game bugs** (`game-bugs.md`): every load switches all zones off, and zone items have no guid, so the game does not save them. The first is worked around in `Sync/LootZoneRepair.cs`
  (own switch `IBMP_NO_LOOTZONE_REPAIR=1`), which **may have to be deleted after a game update**. The second is part of the sync: `Tag` sets guid, `wasSpawnedAtRuntime` and `prefabName` like the game's own
  drops, and then saves, loads and `LootSync` pickups work by themselves.
- The walker's own game rolls (its health and ammo decide; a well-stocked player often gets nothing). The items are collected in the next mod tick, before any packet, save or level exit is handled.
  The client hides its items until the host answers: same guids = shown, others = destroyed and the host's made. No answer: asked again every 5 s.
- **Nothing happens before the world is restored** (`Player.LoadSaveLastPart`, no load round): the zones are on for ~0.5 s before `LoadGame`. `Refresh` then switches unused zones off and on, because Unity
  sends no second enter to a player who already stands inside.
- Used zones = stamp `ibmpLootZones` in the host save ("scene|zone name"). The stamp of a load is staged and swapped in at the scene init. Rolls stay in memory for the session: rejoin, late arrival in a level and
  repeated packets all go through `Apply`, which skips guids that exist.
- The doll does not fire a zone (its colliders send no enter); the prefix ignores it anyway.
- **Save stamps** (tapes, campaign id, zones), fixed on the way: SaveGame writes its file before it returns. A load, a quit or a second save within the ~0.3 s before `HostTick` stamps it now stamps it first
  (`StampPendingSave`). A trigger save the game skips (cassette mode) no longer replaces the waiting one: `saveindex.json` does not change then. Pickups still flying to the doll are finished before a host save.
- Bench: `lootzones [pool=1]`, `lootzoneenter name= [item=<prefab>] [health=N]`, `lootzoneset`, `lootzoneroll`, `newcampaign`. Verified 2026-12-22 on two local instances: entry by either side, both at once, real physics,
  pickups, reload, older and unstamped saves, rejoin, link loss, both levels, New Campaign, repair off. Not tested: Steam, 3+ players, the Epilogue's one zone, a real E press.

### Dropped items (`Sync/DropSync.cs`, `Hooks/DropDetours.cs`, `ItemDrop` = 71; key /37, kill-switch `IBMP_NO_DROP_SYNC=1`, set it on both sides, covers enemy loot too)
- Decision (2026-12-22): everything is shared, soldier morphine included. Both see the same item, whoever takes it has it.
- Every inventory drop ends in `ItemSpawnManager.SpawnItemInventoryDrop`, which makes the item ~0.3 s later in a closure. The detour sits on that closure (`DisplayClass24_0`, no params): the item, its guid and its ammo exist right
  after it ran. The game saves and loads these items by itself.
- Records (guid, prefab, scene, place, ammo, taken) live for the session and are sent again after a catch-up load; a real load clears them, because the save holds what it knows. A drop waits until its level is loaded.
- **Compare rounds with "older than", not "equal".** A catch-up raises the round but the host keeps its world, and after a failed catch-up the client's round stays lower for good in the same world. Client to host:
  send `WorldRound`, check `IsStaleClientWorld`. Host to client: send `HostWorld` (its last reload), check `IsBehindHostWorld`. A release that comes before the client left its old world puts the old round back.
- **`SaveSync.WorldRound` on a client is the OLD round until its new scene is up.** The client can still act in the old world after `LoadBegin`; a pickup stamped with the new round would hide the item the save just restored.
  `ItemPickup` carries the round since /37 and the host ignores an old one.
- An empty gun: `TryAddItem` writes the magazine only when ammo > 0, so the taker's last magazine of that gun type came back. `LootSync.ClearEmptyDropAmmo` sets it to 0.
- Swapping a melee weapon before any weapon was drawn: the game throws in `DropMelee` (no `GunHandler`) and the item stays, so no pickup is sent (`TryAddItem_Broadcast`).
- Items left in another level are gone after a load, as in the original (a save holds the objects of one level).
- Bench: `drops`, `dropitem`, `droppkt`, `pickuppkt`, `bagforget`, `myhp`. The bench saves have a full host bag (11 of 8): pickups then fail for that reason. A weapon can be drawn only ~40 s after a load (`isBusy`).

### The bag over a rejoin (`Sync/LiveBag.cs`, key /38, kill-switch `IBMP_NO_LIVE_BAG=1`, client side only)
- A catch-up load brings the host's last save, but the host's world has run on. The client therefore keeps its bag as it is now in `<co-op folder>/livebag.json`: polled 4x/s, written on change, so a killed client has it too.
  `MergeAndStage` lays it over the profile in a catch-up round only. A real reload uses the profile of that save, as before.
- It holds what `SaveGame` writes from plain fields: items, reserve and loaded ammo (melee durability is the same field), backpack, quick slots, active attachments, door keys, tools. Health, sickness and position still come from the save's profile.
- **World id:** the host makes a random id per world load and sends it in `LoadBegin`. A copy from another id does not count, so a host that reloaded or started a New Campaign meanwhile gives the save's bag. Host saves and level changes keep the id.
- **Leaving freezes the copy.** What the client does alone afterwards never reached the host. After a lost link the copy goes back to the state at the host's last packet; quitting after 5 s without a packet counts as a lost link too.
- **Door keys and single-use tools are taken out after a leave:** the host took them over (`HostOnPeerLeft`) or has used them since.
- The bag is empty between a scene load and `Player.LoadSaveLastPart`. Recording waits for that hook, or the copy would be an empty bag.
- A profile captured while away (rejoin in the same process after a host save) gets the live bag too (`_away`), or a later reload of that save would bring back the bag from the time alone.
- Known limits: up to 0.25 s before a crash or link loss is open; a host stalled > 5 s while the client quits counts as a dead link; if the host saved within about a second before the link broke, a later reload of that save can lack the client's keys.
- Bench: `livebag`; `netsim on=1 loss=100` on both sides is a dead link (below 100 a reliable packet only comes later). The slot limit falls back to 8 on a load, so set `bag max=30` again or pickups fail.
  Verified 2026-12-22 on two local instances: drop, pickup, ammo and durability after the save; killed client; dead link; host saves, reloads or changes level meanwhile; keys, also used up by the host; level change; switch off.
  Not tested: Steam, 3+ players, a catch-up load without a leave.

### Enemy loot (`Sync/EnemyLoot.cs`, `NpcLoot` = 72; same key and switch)
- `NPC.Die` rolls `dropRate` and switches one child of `itemDropList` on; soldiers also get `soldierMophineDrop` when the local player is below 22 % health. In v1.08 only police and soldiers carry anything (pistol or shotgun ammo, morphine).
  Each machine rolled for itself, and the items have no guid, so no pickup was ever sent.
- The host's roll counts. `EnemyHost.Add` sees every death, however it happened, and `HostCapture` gives the items guids. Morphine also drops when a TEAMMATE in the same level is low (`StanceLowHealth` bit in `PlayerTransform`).
- The client takes its own loot away inside `Die`, in the `AnimateDeath` detour that runs before both rolls (`dropRate = -1`, `soldierMophineDrop = null`). The host's list is applied every 0.5 s and sent again with every full roster.
- **After the army came, a rejoining client's level has no old corpses.** `ApplyWithoutCorpse` makes the items from the enemy's prefab after 5 s without a copy.
- `_taken` items are left alone: they are still flying to whoever took them.
- Every load rolls the loot again, as in the original; both players then get the host's new roll.
- Verified 2026-12-22 on two local instances (`.review/dr-test.py`): kills by either side, playing dead, kill-all, morphine, respawn, reload, rejoin, different levels, 80-140 ms with 2% loss, switch off. Not tested: Steam, 3+ players, a real E press.

### "Kill Zombies" zones (`Sync/KillZoneSync.cs`, `Hooks/KillZoneDetours.cs`, `KillZone` = 70; key /36, kill-switch `IBMP_NO_KILLZONE_SYNC=1`, set it on both sides)
- Three `TriggerObjectActivator` with `isKillAllZombies` in the Prasnova police station: basement (always on) and two exits (on from the army event until 120 s after it). Not once-only.
- **Every soldier spawn runs the same kill**: `NPCSpawner.SpawnNPC` starts the routine itself, without `NPCManager.KillAllZombies`, and sets `Player.isArmyHere` (zombie spawners stay empty from then on).
  The first soldiers come 2.5 s after the exit zone, and a client's mirrored soldier spawn kills its copies too. Hence the detour on the routine's `MoveNext`, first step only.
- Decision (2026-12-22): whoever walks in, the host runs the kill for both. Spared: zombies within 40 m of a player who is somewhere else, and alert ones chasing that player. "Somewhere else" = more than 40 m from the
  last zone entered (zones are 17-32 m apart); before any zone was entered, everyone. Same rule for soldier spawns and for every later entry.
- The game never kills soldiers or spawners with `dontKillOnKillAll` (15 in Prasnova, the station's own zombies among them, which spawn when a player comes near). They outlive a run by design.
- `KillZoneSync` copies the game's loop (one per frame, `killDelay` after 5), minus corpses: the original calls `Die` on them again. A zombie playing dead skips `AnimateDeath`, so `EnemyHost.OnSilentKill` announces it.
- A zone entered while a load is in flight is remembered and run after the release, if the player still stands in it. Players in different levels: the game's own kill. The same condition as the enemy mirroring
  decides (`SceneSync.Apart`): a client that mirrors must never run the routine, or it loses copies the host keeps alive.
- Spared zombies are gone after the next load once the army is there (`isArmyHere`). Accepted.
- Bench: `killzones`, `spawners` field `noKillAll`; walk in for real with `tp at=-76.86,-35.02,-369.99`. Verified 2026-12-22 on two local instances: either side walks in, both there, chaser, playing dead, soldier spawn, real army arrival,
  second entry, rejoin, load inside a zone, reload during a run, AI on with 80-140 ms delay and 2% loss, different levels, switch off. Not tested: Steam, 3+ players. `killzones vanilla=1` = the debug menu's "Kill ALL Enemies" (spares nobody).

### Save points (`Sync/SavePointSync.cs`, `SavePoint` = 82; key /53, kill-switch `IBMP_NO_SAVEPOINT_SYNC=1`, set it on both sides)
- `TriggerObjectActivator` with `isSaveTrigger`: `OnTriggerEnter` calls `SaveSystem.SaveGame(true)`, then `triggerOnce` switches the object off. Nothing else calls `SaveGame(true)` except the debug menu. With Cassette Saves on
  the trigger does not call it at all, so nothing is sent. `Awake` keeps the collider off for the first 3 s of a level.
- A client used to save into its own folder only, so a reload went back to the host's last save. Now the client writes nothing and asks the host, which saves as soon as it can (not downed, saving, loading or in a lift).
  The save comes back as the usual mirror, and the client captures its profile (its own position) from it.
- Each save point counts once for both. The host decides: a request for one that is used there does nothing. The host's own use is not sent, so the client's copy stays on and its later request is ignored (same after a rejoin).
- **All 16 save points in Dormitory lack `triggerOnce`** (`docs/game-bugs.md`, 7); Prasnova (52) and the Epilogue have it. In co-op we set it when somebody walks in, and the game does the rest.
- Different levels: the client's own save, as before. Reached while a load is in flight: sent after the release.
- The game saves BEFORE it switches the trigger off, so a load puts the host's last save point back on, and standing in it saves once more. One the client reached is already off in the save.
- Bench: `savepoints`, `python -X utf8 .review/sp-test.py <case...>`. The bench save has Cassette Saves on: trigger saves need `gameModifiers.json` without it.

### Bicycles (`Sync/BikeSync.cs`, `Sync/DollBike.cs`, `Sync/DollWeaponRigBike.cs`, `Sync/BikeSound.cs`, `Hooks/BikeDetours.cs`; `BikeRequest` = 73, `BikeState` = 74; key /39, kill-switch `IBMP_NO_BIKE_SYNC=1`, set it on both sides)
- Prasnova only, one bike per `BikeColor`, so the colour is the key. The host owns the table colour -> rider + parked place and sends it on every change and every 2 s. A client's get-on waits for the host's answer (one round trip);
  if both press at once, one rides and the other can go on.
- The game DESTROYS the world bike ~0.6 s after `HopOnBike` and makes a new one from `bikePrefabs` inside `HopOffBike` (same guid). A bike ridden by the teammate is not destroyed here: collider, NavMeshObstacle and interaction are
  off and it follows the doll. So the host's save holds it at the place where the client rides.
- `InteractObject` sets `io.enabled = false` right AFTER `HopOnBike` returns: a refused get-on is switched on again in the next Tick.
- World bike pose = (player transform, `bikeParent.rotation`); the player transform is 1.15 m above the feet. The rider's pose (rotation, steer, speed, lamp, pedalling, braking, crash counter) rides in the `PlayerTransform` tail behind
  stance bit 5; `yaw` stays the camera yaw and turns the head.
- In the world bike the front wheel is a sibling of the handlebar. `DollBike` hangs it under the bar for the ride and puts it back. Rear wheel, crank and pedals are one mesh with the frame and do not turn.
- Ticks run between a level's objects appearing and `OnSceneWasInitialized`: never lock during a load, or the new bike stays disabled for a rider of the old world.
- Grip targets are the bones of the game's first-person bike hands, cloned without renderers. Tune the rider with `IBMP_BIKE_POSE="hipY,hipZ,lean,bend,ankleUp,ankleBack,pedalSide,crankRadius"`.
- Sounds are our own FMOD instances (P/Invoke `fmodstudio`): `AudioManager.Stop(name)` stops every instance of a name, the local rider's too. The event GUID is read from the `Sound` object's memory.
- A rider who goes down is taken off the bike; the get-off hop gives `canMove` back, so it is taken away again.
- As in the original: a save made while the HOST rides does not hold that bike, it is back at its first place after a load.
- **Speed-up against a rider** (`Hooks/BikeChaseDetours.cs`): `NPC.GetAgentSpeed` gives alert `fast` and `taller` enemies up to 20 % more sprint speed (total capped at 1.1 x `sprintSpeed`) while `PlayerMovement.instance` rides, whoever
  they chase. On the host that is the host player only, so for an enemy whose `npcTarget` is a teammate the detour sets the flag to whether THAT player rides, for the length of the call. One call only eases `NPC.speed`: compare settled values (bench `chasespeed`).
- **Passenger** (`Sync/BikePassenger.cs`, `Sync/DollWeaponRigSeat.cs`, `Sync/RideTrack.cs`; key /55, kill-switch `IBMP_NO_BIKE_PASSENGER=1`, set it on both sides): a teammate sits on the rear rack, keeps their hands free and gets off with the use key.
  - The host's table also holds the passenger. No rider, no passenger. A client's request (`Board`) is answered by the next table; an empty seat in it is NO refusal, the regular update may have been under way before the request arrived.
  - Getting on goes through the ridden bike's own `InteractionObject`: `OfferSeat` switches it on for a player on foot, within 3.5 m, below speed 2. Its box shrinks to the rack, because the whole one stops bullets, and it must not be a trigger, because the
    game's scan does not see triggers; the local controller ignores it instead. The game switches only the interaction off after a press, never the box: check both.
  - `canMove` stays TRUE: aiming, healing and kicking ask for it. Instead `PlayerMovement.Update` (Harmony prefix) and `FixedUpdate` are skipped. `FixedUpdate` already has a native hook in `PlayerSoundDetours`; a Harmony patch on top of it calls itself until the
    stack is full, so the check sits in that hook.
  - The player is put on the seat in LateUpdate, after the teammate's bike has moved. `isNoScan` is set only during the scan: while it is set the game does not open the backpack.
  - The usual easing toward the newest position shakes a camera that sits on it. The rider sends the time with the pose and `RideTrack` plays it back 0.12 s late. The time has to belong to the position: in `OnUpdate` the position is still last frame's.
    With the wrong frame the speed was 10-16 % uneven, now below 1 %.
  - Getting off: beside or behind the rack, on ground as high as the bike's, nothing between at hip AND knee height (else the player lands on the parapet of the river), else where the rider is.
  - Everybody draws the passenger on the bike as it stands on their own machine, not at the position sent. Looking back beyond 105 degrees turns the doll round. Tune with `IBMP_SEAT_POSE="rackY,rackZ,hipUp,lean,footSide,footDown,footForward"`.
  - Rider and passenger cannot hit each other (`SetTeammateHits`, `BikeSync.SharesBike`). Pistols never hit teammates, their `shootLayers` lack the doll's layer; test with a long gun.
  - Enemies speed up against a passenger as against a rider. A bite pulls the host off; the client gets bites as damage only and stays on.
- Bench trap: a freshly spawned enemy moves to a start point of its own in its first frame, so `spawn at=` needs a `place` about 1 s later.
- Bench: `bikes [tree=1]`, `take id=<bike guid>` (get on), `bikeride v= h= speed= yaw=`, `bikeoff`, `seatrec` (how even the ride is), `bikecam` (the own bike from outside), `rayhits`, `interact use=1` (the scan with the use key down). Get off is refused above speed 2 and in the river.
  A clear road: `tp at=55.2,-28.6,36.5`, `yaw=180`. The parked green bike faces a parapet.

### Tank zombies (`Sync/TankSync.cs`, `Hooks/TankDetours.cs`, `TankEvent` = 76; key /43, kill-switch `IBMP_NO_TANK_SYNC=1`, set it on both sides)
- `NPC_Tank_1/2` in the Prasnova apartments are the only enemies placed in a level: no spawner, no own save guid (the lookup in the parents would find the group's), not in `NPCManager.npcs`.
  Guid `tank:1` / `tank:2` from the name. Every place that walks the enemy lists also takes `TankSync.ActiveNpcs` (`HostTick`, `HostRetargetTick`, `MeleeProxy`, mask audit, bench).
- **`NPC.Die` destroys the `TankZombie`**, so a corpse cannot be found by that component again: the registry keeps the NPC and its guid until the next scene.
  `Die` then throws for any enemy without a spawner (its last lines write to the spawner). Everything else has run by then: `DiedWithoutSpawner` swallows it.
  The host's own hits come through the game, not our code: the exception also cut off the shot or blow that killed (no casing, no noise). `CombatDamageDetours.NpcDetour` stops it around the original `TakeDamage`.
  It must be an exception **filter** (`catch ... when`): a rethrow from a detour turns the game's C++ exception into a CLR one, which the game cannot catch.
- **`SaveSystem.LoadGame` destroys every active enemy of the fresh scene** before it restores the saved ones. Waking the group before that lost both tanks on the client for good.
  `Wake` waits for the grace window and the end of the load.
- **Mirrors and corpse records outlive the group.** The host says once a second whether the group is on; the client wakes its copies only on a message from well after it saw them off.
- `TankZombie.player` is the local player for good (set in `Start`). A prefix on `Update` sets it to the nearest standing player (`TargetFor`); the client's `Update` runs only when alone.
- Noise: `UpdateBias` reads the local player's sprint and kick only. The detour writes "somebody near runs" (60 m) into those fields for the call and restores them. A teammate's kick is not heard (gap 13).
- Our own `GetAlert` must not hit a tank that flees or whose partner is alert (`MayAlert`): the game cancels it again and switches the shared alert music off, every frame.
- Roar, suspense sounds and the slow-down of `Flee` are sent as events; each player is slowed only within 60 m. The client works out the alert music from its mirrors.
- The lift-bottom trigger does not switch the group off while both players are in the level (`Withheld`, see event triggers).
- Not covered: a tank killed by a client that was alone in the level stays dead there until the next load.

### Enemy groups from area triggers (`Sync/EnemyGroupSync.cs`, `EnemyGroups` = 77; key /44, kill-switch `IBMP_NO_ENEMYGROUP_SYNC=1`, set it on both sides)
- Dormitory only: 6 `TriggerObjectActivator` switch on "NPC Wave", "NPC Wave - Before Exiting Building", its child "NPC_Goon_c: 2c" and "NPC Wave - Car Battery And Gate Key" (18 enemies), next to rain and map
  pictures that stay each player's own. They ran only for the player who walks in; the spawners then made enemies that only the client had.
- State, not events, and no game hook: the host sends the list of groups that are on (on a change and every 2 s), the client switches them on and asks for one that is on here and missing in the list. Nothing is ever switched off.
- A group counts only if no area trigger switches it off again; otherwise it would be area streaming. "On" means `activeInHierarchy`: the child is `activeSelf` under its sleeping parent.
- Nothing is switched on while a level loads (`ChangeLog.WorldSettled`): `LoadGame` destroys active enemies, see "Tank zombies".

### Noise (`Sync/NoiseSync.cs`, `Hooks/NoiseDetours.cs`, `Noise` = 78; key /45, kill-switch `IBMP_NO_NOISE_SYNC=1`, set it on both sides)
- Every noise that fills an enemy's sound meter goes through `Distraction.CreateDistraction` (native detour); a door only makes enemies look (`CreateLookAtDistraction`, below). It ran only on the machine of the player who made the noise, so the host's enemies never heard the client.
- **Every machine reports only what its own player does.** The client sends position, radius and multiplier and skips its own routine (its puppets' meters would only pile up and go off once it is alone); the host starts `DistractionRoutine`.
- **Not every noise may be sent**, some are already made on the host too (measured with a recorder on both sides): a stand-in rustles the 336 bushes of Prasnova like a player, in both directions (`MultiTagSFXTrigger`: ignored, the maker's
  machine reports it), the debris of a broken door falls on both machines (`CollisionSFX`, 10-13 noises per door), and a noticed corpse (`mustHaveLOS`, `NPCDeadBodyDistraction`) would be on both too (no such object in Dormitory or Prasnova, code only). Doors use `CreateLookAtDistraction` inside `ToggleDoor`, which the host replays.
- The game's own gate (dead, in a save room, no-clip) looks at the LOCAL player. The client applies it before it sends; the host goes past it, or a client would be silent while the host stands in a save room.
- `isInstantAlert` has no effect: the game never stores it. An alert comes from `soundMeter > soundMeterMax` in `NPC.Update`; the target is the nearest standing player, as for every alert.
- Radii: steps 5, sprint 7.5, crouch 0, landing 8/30/40, bush 20, objects 10-35, gun 40, silenced 5 x2; reached are enemies within 3/4 of that, the meter usually gets half (loud shot: +20). Behind walls nothing. Over 20 a tank's `sprintTimer` grows too.
- Tank steps are no double count with `WantsNoise`: the game counts both for the local player as well. "Tank Sus" sounds played by the routine are forwarded too, as plain sounds: only `UpdateBias` stops the cue before.
- Some scenery makes the game's own `TryShoot` throw (NullReferenceException in the log) before it gets to the noise: such a shot is silent, for the host too. Hits on enemies are fine.
- A bush has a cooldown (`isBusy`). A stand-in still rustles it but must neither use the cooldown up (with both players in one bush nobody was heard) nor end it early (one player counted twice); bench case `together`.
- Not covered: debris of a door whose area sleeps on the host (streaming) makes no noise there.

### The teammate's sounds, kick and heal (`Sync/PlayerSoundSync.cs`, `Sync/PeerAudio.cs`, `Sync/FmodSound.cs`, `Hooks/PlayerSoundDetours.cs`, `PlayerSound` = 79; key /46, kill-switch `IBMP_NO_PLAYER_SOUNDS=1`, set it on both sides)
- **`AudioManager.Play` and `PlayVaried` have no position**; they serve this machine's own player, UI and cutscenes only. A list of names (`PlayerSoundSync.Defs`, its index is the wire id: append only) picks the body sounds. Feet are the exception: NPCs use
  `PlayAtLocationVaried` with the same names, so steps are caught only inside `PlayerFootstepPlayer.PlaySFX`, `PlayerMovement.SetVerticalSpeed` and `FixedUpdate`.
- **Most player sounds are 2D events in FMOD** (bench `soundinfo` lists all): no fade and no direction, whatever position they are given. We set the volume of the instance and the pan of its channel group. The group exists only a frame or two after the start, so the instance starts paused.
  `ChannelGroup.setMode(3D)` gives no left/right difference. Many reloads, eating and drinking are 3D events with a range of 200 m: they get our fade on top.
- Gunshots and `Hop On/Off Bike` are 2D as well. They are not in the list (the shot packet and the bike state announce them); the receiver plays them with `PeerAudio.PlayAt`, which stays at its place and is not tied to the stand-in: loud shots full up to 10 m, silent at 150 m, silenced 3 to 30 m, hops up to 18 m.
  With the switch off, or if FMOD refuses, the old way through `AudioManager` is used.
- Never play a teammate's sound through `AudioManager`: `Stop(name)` ends every instance of that name, so one player's kick would cut the other's off.
- `Stop` matters for the loops (`Out of Breath`, `Scared Breathe`) and for swings cut off by a hit. The game calls it all the time: only the stop of something that was sent goes out. A loop is renewed every 2 s and ends after 5 s without. One that began while the player was alone stays silent until it starts again.
- `AudioManager.CheckLOS` returns 1 for a clear line and 0 for a blocked one (value params: native pointer only).
- Landings are silent in the original too: the sounds it asks for ("Feet Land", "Feet Wood Land") do not exist.
- Kick: trigger `Kick` on layer 4 of the doll's animator (weight 1, idle state empty), then `KickLand` after 0.93 s, which is the only way out of the kick state. A teammate who goes down in mid-kick gets it at once.
- A heal has nothing to copy in first person (a health light and a sound): the left-arm gesture is ours (`DollWeaponRig.HealTick`). It is dropped for good on a bicycle, with the journal open or while down.
- Not sent: tools (`Bolt Cutter`, `Screwdriver` ...), `Pick Up`, dropping items.

### Pickup absorb (`Sync/PickupAbsorb.cs`)
- Vanilla: a picked-up world item flies to the player over a fixed ~0.35 s, ease-in-out, ending at a point ~1.2-1.4 m
  behind / below the camera, no scale change, then `SetActive(false)`. Measured with the bench: `track id=<guid>`, then
  `take id=<guid>`, then `track get=1`.
- Peers used to hide the item at once. Now `LootSync.ApplyRemotePickup` / `KeyItemSync.ApplyRemote` pass their
  `SetActive(false)` as a `finish` callback to `PickupAbsorb.Begin(go, peerKey, finish)`, which lerps the item to the
  picker's doll torso (root + 1 m) over 0.35 s (colliders off, rigidbodies kinematic meanwhile, restored after).
  No doll, inactive item or > 6 m away = instant hide. `ItemPickup` carries `sourceKey` (host relays, protocol /17) so a
  3rd peer sees the right picker. Kill switch `IBMP_NO_PICKUP_ABSORB=1`.
- A key/tool's `mapIcon` can sit on the item's own GameObject (or a parent): hiding the icon first hid the item and
  skipped the absorb. `KeyItemSync.ApplyRemote` now hides such an icon in the finish callback, other icons at once.
- Verified 2026-12-20 on the bench (Dormitory): client loot pickup seen on the host, host tool pickup seen on the
  client, both ending at the doll torso in ~0.35 s; 0 errors. Not tested: a human pressing E, Steam, 3+ peers.

## 3D inventory on the doll — `Sync/InventorySync.cs`, `Sync/DollInventory.cs`
Visual only: inventories stay per player. While a player has the pack or journal open, peers see a live copy of it
at their doll. Kill-switch `IBMP_NO_INVENTORY_SYNC=1`.
- **Three roots:** A `InventoryUI.inventoryBackpack` (always active; open = `isBackpackToggled || isMoving`),
  B `BeltUI` (under the camera), C `ReadableSwapper.journalObject` (inactive when closed; can be open without the pack,
  so A/B are only marked present when the pack itself is open).
- **Generic node mirror:** each Transform is keyed by an FNV-1a path hash (name + same-name ordinal), so both sides
  derive the same ids from the same hierarchy. Spawned content must stay OUT of the ordinals: slot models and the
  journal page (`"<prefab>(Clone)"` under `readableParent`) travel as a slot name and are spawned on the peer from its
  own assets (`Readable.prefab`, `AbstractInventoryItem.inventorySlotObject`, `PuzzleKey`).
- **Wire:** `InventoryState` (38), reliable; diffs at 15 Hz, full snapshot on open and every 5 s; the host relays the body
  verbatim. A non-full diff is ignored while the peer's pack is closed.
- **Clones go on layer 0.** The originals' layers are drawn by `OverlayCam` on top of the world.
- **Strip before activating:** clone under an inactive holder, or `Awake` on the copied scripts hijacks the singletons.
- **Materials:** TMP "... Overlay" shaders ignore depth (text shows through bodies and walls), even as the font's
  default material, so swap the shader on a copy. Some renderers have empty slots (RMB-93 pump → magenta): borrow from a
  sibling. One-sided panels need `_Cull=0` copies.
- **Hand on the journal** (`DollWeaponRigJournal.cs`, kill-switch `IBMP_NO_JOURNAL_HANDS=1`): the journal's own `Arms_Rig` is
  mirrored (bones only, `Arms_Mesh*` stays hidden) and the doll's LEFT arm is solved onto its `Hand_L`. The right arm is left
  alone: the only journal clip parks `Hand_R` behind the camera. The journal owns the arms while its weight is above 0, so the
  held gun is hidden. The doll's arm is shorter than the first-person one, so the journal is pulled towards it
  (`JournalOffset`, override `IBMP_JOURNAL_OFF="x,y,z"`); without that the forearm goes through the board. With the pack
  open the player crouches and leans in, so a much smaller pull applies (`JournalOffsetCrouched`), else the arm is cramped.
- **Never copy the first-person hand rotation or finger pose:** the doll's hand is ~5 cm longer wrist to knuckle. The palm
  frame is built from the knuckles (a thumb-based normal was ~34 degrees off) and laid on the board, and fingers curl as
  hinges over its top edge. Tune live with `IBMP_JOURNAL_HAND="back,up,thumb out,reach deg,thumb up,tip deg"`.
- TMP text is double-sided by default: set `_CullMode=2` or labels float in the air when seen from behind.
- **Floor:** `OverlayCam` draws the pack over the world, so its owner never sees that it sits below the floor (a small bag is
  entirely under it). The sender moves each piece along the ray from the owner's eye and shrinks it until it rests on the
  floor (`InventoryPiece.Lift`); it looks the same to the owner, and the wire format is unchanged.
- **Out of view:** pieces swing in from behind and park off screen. The sender tests each piece against `OverlayCam` and sends
  unseen ones as inactive; the receiver fades them over 0.25 s (`PieceFader`).
- **Fading URP Lit:** on a material COPY set `_Surface=1`, the blend properties and the queue; alpha alone does nothing. Restore
  the originals at full alpha, and re-collect renderers when a slot model changes mid-fade.
- Harness (`IBMP_DEMO_INPUT_SCRIPT`): `fill<small|medium|large>`, `keys`, `pages`, `nextpage`, `rmitem`, `t@inv`,
  `btn<Attachments|Puzzle Keys|Inventory|Journal>`, `inv<label>` / `invt<label>` (dump, with tree), `jmats`, `hands`, `track<s>`. Viewer side:
  `IBMP_DEMO_NEAR_RX=1`, `IBMP_DEMO_DIST`, `IBMP_DEMO_RAISE`, `IBMP_DEMO_WEAPON_YAW` (115-130 = over the shoulder).
- The debug menu's "all puzzle keys" grants types without a `PuzzleKey` asset; the game's Tools page then throws in
  `InventorySlot.SetSlotPuzzleKey`.

## Scenes & cutscenes — `Sync/SceneSync.cs`, `Sync/CutsceneSync.cs`

- **Host-authoritative scenes (protocol 18).** The host's scene is the truth; a client is never allowed to stay in a
  different gameplay scene. The host never follows a client report: `MaybeFollow` returns on the host, and its
  `PlayerScene` handler just records `RemoteScene`. The one exception is a client's **in-game transition**: its own
  level load that starts FROM the host's current scene (`LevelLoadBegin.from == host LocalScene`; fixing the car and
  driving away, a cutscene's end-of-level load). The host accepts it (`[scene] client transition ... accepted`),
  follows via `OnLoadLevel`, and re-announces it to the other clients (not back to the origin). Otherwise it is
  refused (`[scene] client load ... REFUSED (<reason>)`: host loading, in a coordinated save-load, not in gameplay,
  `nofollow`, or `from` differs) and the host sends the client its authoritative PlayerScene so it is **pulled back**.
- **Heartbeat.** `SceneSync.Tick()` (ModEntry `OnUpdate`) makes the host send `PlayerScene` to every client every 3 s
  while it is in/loading into a gameplay scene (skipped during `SaveSync.Loading`). It names `HostTarget` =
  the scene the host is loading into, else the scene it is in, so a client that arrived first is not sent back
  while the host is still loading the same level. It re-converges after a missed packet or a follow-breaker pause.
  Follows driven by it log `[scene] following host into ...`; the heartbeat send itself is not logged.
- **seq/ack stale guard.** A host report sent BEFORE the host received the client's `LevelLoadBegin` could arrive
  after the client started loading (fresh receive time) and send it back (ping-pong). The client numbers each
  `LevelLoadBegin` (`seq`, reset on connect); the host keeps the last seq per peer and sends `PlayerScene` PER PEER
  with `ack = lastSeq(peer)` (`CoopNet.SendSceneTo`, peer ids from `CoopNet.GetClientPeerIds`; Steam, single
  client today, sends to the one connection). The client ignores host reports with `ack < ownSeq`. A refusal
  carries `ack == seq`, so it counts. The origin of an accepted transition also ignores a host `LevelLoadBegin`
  for the scene it is already loading.
- Verified 2026-12-20 on the bench: host `scene name=Prasnova` -> client follows; client `scene name=Dormitory`
  (stands in for an in-game transition) -> host accepts and follows; host `nofollow on=1` + client load -> REFUSED,
  the client arrives and is pulled straight back (~10 s round trip); 0 errors, no follow loop. Not tested: the real car
  ending, two loads started at once, Steam, 3+ peers. The bench `scene` command on a client counts as an in-game load.
- **Follow at load START, not load end.** `PlayerScene` is sent only once a load finishes, so following on it
  starts the teammate a whole load-time late. Harmony prefixes on `MainMenu.OnLoadLevel(string)` /
  `LoadSceneAsync(string)` (`Hooks/LevelLoadHooks.cs`) send `LevelLoadBegin` (35) the moment a load starts;
  the peer starts the same load at once (~10 ms apart on localhost). `PlayerScene` remains the fallback.
  Not announced during a coordinated save-load (it has LoadBegin) or while following (no echo). A side that's
  mid-load ignores follow triggers (`LoadingLocally`) — otherwise the faster loader's PlayerScene made the
  slower one start a SECOND load of the same level; it re-checks on arrival.
- **Stale scene reports cause ping-pong.** On arrival the teammate's last `PlayerScene` still names the level
  they were in BEFORE the transition; following it sent the first arriver straight back, forever. Reports
  received before our own latest level-load start are ignored (`_remoteAt < _lastLocalLoadAt`), and a
  circuit breaker pauses auto-follow after 3 follows in 30 s (clients only; the heartbeat retries afterwards). Test both arrival orders
  (`IBMP_DEBUG_CLIENT_LOAD_DELAY` makes the host arrive first). Follower lands at the
  level's default entry and skips the leader's cutscene.
- Cutscene sync: native detours on `CutsceneManager.PlayCutscene(bool)` / `StopCurrentCutscene(bool)`
  (`Hooks/CutsceneDetours.cs`) broadcast play (with `cutsceneIDX`) / stop; the peer replays by index
  (`CutsceneManager` found via `FindObjectOfType`; static `.instance` is not set). Replays call the
  detour's trampoline (`CallPlay/CallStop`), which skips our detour → no echo; never call these via
  Il2CppInterop (bool arg → il2cpp_value_box crash). Hook `StopCurrentCutscene`, not `StopCutscene`
  (that one fires on the pause menu). Kill-switch `IBMP_NO_CUTSCENE_SYNC=1`. F1 → Co-op State Actions
  has Play/Stop buttons that go through the detour (so they broadcast).
  Interaction-spawned cutscenes (e.g. the dormitory car) can't replay: their manager only exists on the
  interacting peer.
- **Gather (`IBMP_CUTSCENE_GATHER`, default on):** a mid-level story cutscene is a shared beat, so before replaying a
  received PLAY the peer teleports to the trigger-er's avatar (same scene, > 5 m apart; CharacterController
  disabled around the move), waits 2 frames, then re-finds the manager and plays. Reason: a client far from the
  trigger saw the manager vanish right after we activated it (log: "Enter Car 1" activated, nothing else, 2 managers
  left). Likely cause (unverified, interop has no method bodies): the manager GameObject is owned by a scene
  `TriggerObjectActivator` (`objectsToActivate`; flags `triggerOnce`, `destroyOnExit`, `isDestroyObjectsTrigger`) whose
  own logic removes it when the player is not in/near its volume. `DoPlay` logs the owner trigger's flags before
  activating (`[cut]   diag:`) and the deferred-play tick logs when the manager was destroyed. Read those on a repro.
- **One manager at a time.** `CutsceneManager.Awake`/`OnEnable` DESTROY their own object, for good, while another manager is `instance`; `OnDisable` clears `instance`, also when a destroyed newcomer leaves.
  The game always switches the running one off first. `DoPlay` did not: after an ending choice the teammate's ending destroyed itself, the click on the same option then switched the picture off and had nothing to start (frozen game,
  first Steam playtest). `MakeRoom` now decides before an inactive manager is activated; probably also the real reason for the vanished "Enter Car 1" above (not checked).
  - Ending choice: the buttons' own click lists name both managers, in this order: the one behind the screen ('Cutscene - Dazed Wife Loop') off, the option on. `ChoiceButtons` reads them, so no names are in the code.
  - The first pick counts for both. Two picks within the latency: the host's. The client's own ending is taken back (`Abandon`), never stopped: `StopCurrentCutscene` would load the main menu.
    What its first frame did is undone too (one curtain, a spoken line). Afterwards the buttons are dead: a click during the fade would clear `instance` under the running ending.
  - Something else runs: the teammate's cutscene is not started. A client gets it from `TickCatchup` when there is room and the host is still in it; a host skips it.
  - A STOP ends only the manager it names. It used to fall back to whatever was playing.
  - The loop's routine runs on `Player` and goes on behind the ending, in the game too. `OnMoveNext` ignores routines whose manager is not `instance`; else two routines alternate and the 1 Hz heartbeat goes out every frame.
  - "The host already finished it" (`_ended`) is dropped at a level change: a STOP that came just after our own natural end made the next level's cutscene of the same name be skipped for 120 s.
  - An ending loads the level "MainMenu" on both; they stay linked in the lobby.
  - Sign of a cleared `instance` in Unity's log: `BeltUI.HandleWallPushback` throws every frame (it only pauses while `instance` plays, and there is no main camera in a cutscene).
  - Bench: `cutscenes [events=1] [send=<manager>]`, `endingui [press=<button>]`. The choice needs a player really standing in the room: `tp at=187.86,24.88,-208.29`. Verified 2026-12-24 on two local instances: either side first,
    both at once with different picks and 150 ms delay, a late click, a late PLAY of the loop, an ending to its end. Not tested: Steam, 3+ players (a client's PLAY is not passed on to other clients).
- **Level-intro deferral:** during a coordinated load (`SaveSync.LoadInFlight`) `PlayDetour` holds `PlayCutscene` back
  (skips the original, no broadcast; log `[cut] deferred '<name>' until load release`). At release the HOST plays held
  cutscenes through the hooked entry (-> broadcast); the CLIENT drops its held copy when the host's PLAY arrives (normal
  replay), or plays it locally (Suppress) 2.5 s after release if none came. Fixes intros starting at each machine's own
  scene-load time.
- **Timeline catch-up (`IBMP_NO_CUTSCENE_CATCHUP=1` disables):** `_PlayCutsceneRoutine_d__29.MoveNext` (decompiled): state 0 sets
  `IsCutscenePlaying`, waits `startDelay`, activates `cutsceneObject` + plays sfx, waits `startAnimDelay`, enables the Animator, sorts
  the 4 event lists, then (state 3, per frame) fires every event with `startTime <= elapsed`, `elapsed += Time.deltaTime`; ends via
  `StopCurrentCutscene(false)` at `duration`. The timeline is ONE float (iterator +80; state +16, this +32, cutscene +40, talkList +56,
  talkIdx +88). `PlayCutscene` allocates the iterator itself (never calls `PlayCutsceneRoutine`), so we native-detour **MoveNext**
  (`CutsceneDetours`) to see it. Host sends `CutsceneTime` (id 34, ~1 Hz, unreliable: name, idx, elapsed, timeScale). Client keeps
  `_host[name]`; a PLAY for a manager we don't have yet is flagged `Missed`. Whenever the client's iterator is in state 3 and
  `hostElapsed + (now - recvAt) * rate - clientElapsed > 0.25 s` it seeks: writes elapsed (next MoveNext burst-applies past
  material/object/fade events), skips past talk events (index), `Animator.Update(delta)` on cutscene animators, `AudioSource.time += delta`
  for the clip matching `sfxName`. Forward-only (never rewinds). A `Missed` PLAY whose manager appears without auto-starting is replayed
  after 1.5 s. A host STOP with nothing to stop is remembered 120 s (`_ended`): our own copy then starts and is skipped immediately.
  Dev repro: `IBMP_CUTSCENE_SELFTEST=<scene|1=Prasnova>` on the host loads that level 12 s after both share a scene.

## Downed / revive — `Sync/DownedState.cs`, `Sync/ReviveSystem.cs`, `Sync/DollBlood.cs`, `UI/ReviveMeter.cs`, `UI/DownedScreen.cs`

- `Player.Die()` is intercepted in co-op → downed (health = 1, `PlayerDowned`, resent every 2 s so a joining teammate learns it).
- **The state is held every frame** (`DownedState.Hold`). `canMove = false` alone does not last: `Player.EndBite`, the kick, closing the
  backpack, a journal page, ladders and the bike hop all set it true again. `PlayerMovement.Crouch()` returns at once while `canMove` is false,
  so the hold switches it on for that one call; `isCrouch` alone changes nothing. Looking around does not depend on `canMove`.
- **The player object survives a scene load**: whatever the hold changed has to be undone in `ResetOnSceneLoad` too, or both players are stuck
  crouched after the both-down reload.
- No interaction: the use key is consumed in `Interaction.ScanObject()` (`Interact()` is inlined there), so the block is a prefix that sets
  `isNoScan` (drops aim, outline and prompt). `Player.Update` resets that flag after 10 s and `ElevatorSync` borrows it. All other input goes through
  `CoopPauseInputBlock`. Open backpack, map, journal, belt and weapon are put away; `ToggleInventory` refuses while `isNoScan` is set. The
  flashlight and the pause menu still work.
- Doll: driven from `ReviveSystem.RemoteDowned` each frame (a rebuilt doll is right as well). Crouch, head hanging (`Driver.HangHead`, last in
  LateUpdate), body heading frozen while the flashlight beam follows the real look.
- Blood: `DecalProjector`s on the bones with the game's wall-blood material. URP decals only hit renderers that share a rendering-layer bit, so the
  projectors and the doll's mesh get a bit of their own (picked at runtime) and nothing lands on the floor. Fades 5 s after the revive.
- Revive: hold **E** within 3 m for 3 s → `PlayerRevive`. Meter = uGUI overlay with the game's heart/ECG sprite and Molot font.
- Call out: **E** while downed → `PlayerCallOut` (80, key /47), 2 s cooldown. The teammate sees a beating heart over the downed player for 10 s,
  through walls, clamped to the screen edge, 110 px at 50 m down to 36 px at 3 m; in reach the revive meter replaces it.
- Both downed → fade to black → `MainMenu.OnContinue(false)` (last autosave).
- Bench: `downedprobe state=1 [use=1]`. **Injected E presses never reach the game's "Use" action on the hidden desktop** (our own
  `Keyboard.current` reads do see them); `use=1` sets the flag the game's handler sets.
- Gaps: no bleed-out timer; one downed flag for all teammates (3+ players).

## Combat, decals & ejection — `Sync/CombatSync.cs`, `Sync/DecalSync.cs`, `Sync/EjectionSync.cs`

- Only sync a shot when a round actually discharges.
- **`GunHandler.shotCount` belongs to one gun.** Every gun has its own `GunHandler`, and `GunHandler.instance` moves to the drawn one, so polling the count across a swap looked like a shot (flash, sound and
  a friendly-fire ray). Compare it only for the same instance id.
- Friendly fire: `DamageableObject.TakeDamage` on a doll (native-pointer registry) → blood FX locally,
  `PlayerDamage` to the victim, suppress vanilla NPC destruction.
- `GunHandler.SpawnWallBloodDecal` is **never called on NPC hits** — broadcast blood from CombatSync's shot
  handler when the target is living (`DamageableObject` or `Surface.Type.flesh`); NPC hits are
  broadcast-only (game already drew local blood).
- Blood projection casts 5 rays (trajectory, horizontal spread, floor) within 4 m; decals offset along the
  normal (`0.006 + rand(0.001..0.008)`) to avoid z-fighting.
- Host must not echo decal relays back to the originating client (`SendToAllExcept`).
- **Bullet impacts (`Sync/ImpactSync.cs`, packet `BulletImpacts`)**: the game never calls `Surface.CreateBulletHole` for
  shots (0 calls in 51 real shots). It instantiates `GunHandler.decal|metalDecal|waterDecal` = `WFX_BImpact Concrete`
  (smoke + debris + child `Decal` DecalProjector) / `WFX_BImpact Metal` (sparks + `Decal`) / `BigSplash`, **parented to the
  hit object** (never use `transform.root` to find the impact). Penetration and every shotgun pellet produce their own
  impact. The sender diffs live impact roots (instance ids of the `WFX_BImpact*` parent of each DecalProjector, plus
  `BigSplash(Clone)` ancestors) against a baseline on the shot frame and the next, keeps those in the camera cone/muzzle
  ray (enemy shots spawn the same prefabs), and sends the survivors one frame later. The receiver resolves the prefabs
  by name (`Resources.FindObjectsOfTypeAll`; `GunHandler`/`PrefabHandler.instance` are null on a cold client and
  `Surface.GetDecalToUse()` NREs), parents to the solid collider behind the point (triggers and NPC/player layers
  excluded), and plays FMOD `Bullet Decal` / `Bullet Decal Metal` / `Bullet Decal Water`. The old crosshair-ray
  `SurfaceDecal` send in `CombatSync` is gone (one hole per shot, no spread/pellets/penetration).
- **Casings / mags from the doll's gun** (`EjectionSync`): eject transforms live inside the FP rig
  (`.../BulletEjectTransform`, `ShellEjectTransform`, `Bolt/EjectTransform`, OTs-20 `Cylinder/EjectTransform`) except
  TT-33/MP5, whose `EjectTransform`/`MagEjectTransform` hang directly under the handler: the rig clone gets
  `IBMP_Eject`/`IBMP_MagEject` anchors at the recorded pose. Packets carry the weapon id and velocities in the eject
  frame; the receiver uses that weapon's own `bulletPrefab`/`jammedBullet`/`pumpShotgunLastShell`/mag prefab. Casing
  prefabs keep their Rigidbody + collider on the `Model` CHILD: use `GetComponentInChildren`, never add a root one.
- Dev: `IBMP_IMPACT_PROBE=1` logs the impact prefabs, FMOD impact sound names and each handler's eject paths. Bench
  `newobjs` under-counts impacts (`FindObjectsOfType<Transform>`); trust `[impact] sent/applied` lines instead.
  Demo bypass-equip shots can throw a `GunHandler.TryShoot` NRE before the ejection (bench artifact).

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

## Elevators — `Sync/ElevatorSync.cs`, `Hooks/ElevatorDetours.cs`, `Hooks/WorldStateDetours.cs` (key /28, kill-switch `IBMP_NO_ELEVATOR_SYNC=1`)
- Own channel, not WorldSync: `ElevatorRequest` (64, client->host) / `ElevatorState` (65, host->clients: epoch, rev,
  phase 0 departing / 1 settled, flags 1 snapshot / 2 correction, car key, floor key, from-floor key, elapsed s).
  **One shared car:** only the host ever starts a ride on its own; a connected client never moves a car locally
  unless the peers are CONFIRMED apart (`ClientDefers` = running && HasPeer && !SceneSync.Apart; SameScene is still
  false before the host's scene report, so it must not be the gate). Cars keyed by the car
  transform's path key, floors by floor transform path key (never button-local indexes).
- **Landing call (requirement):** vanilla has NO landing call panel; the landing `Elevator_Door` (objectType Door,
  `isElevatorDoor`) opens whatever the car position (onto an 88 m shaft) and auto-closes. In co-op the door's button
  is the call: `ElevatorSync.InterceptLandingDoor` runs first in the ToggleDoor shim; car settled at that floor ->
  vanilla open; otherwise the original (and the WorldSync broadcast) is skipped and a player press calls the car
  (host: `HostDepart`; client: `ElevatorRequest`; car moving / no power -> ignored). The interlock also blocks
  WorldSync replays and NPC opens while the car is away. Landing doors have no `elevator` reference (only buttons
  do): find the car by `Doors` membership; door floor = nearest floor by y. Singleplayer stays vanilla.
- Departures are refused while any landing door is open or animating (host in-car presses too); requests/calls
  refused only for "doors busy" are queued per car (latest wins) and retried for 5 s.
- Detect at `StartElevator` (native detour; a departure only if `isElevatorInUse` went false->true and the car
  tweens). Host press: vanilla move + broadcast. Client press: waits for host state and requests without local
  movement. Host validates (`CanDepart`: idle, at `from`, any distinct target, powered, doors not busy), moves EXPLICITLY, or sends a
  correction. Peers never call `StartElevator`; moves are main-thread interpolation with the vanilla ease/duration.
  No `LeanTween.cancel`; a client vanilla move toward another floor defers the host state until it ends.
- Riding = parented to the car AND inside its footprint. **The Prasnova car transform is scaled ~100x (FBX)**:
  footprint and offsets use car space in METRES (`CarSpace`: rotation only), never `InverseTransformPoint` (that
  made the 1.2 m fallback radius cover the whole level: a client 7 m away was "boarded" and dragged up the shaft,
  and every load logged "inside after a load"). Real footprint from colliders ~5 x 5 x 3.8 m. A player standing in
  the footprint but not parented is boarded (parented) when a move starts. The game never unparents a player who left the car: before/while any move, a non-rider still parented
  to the car is re-parented to its home parent (else a far player gets dragged up the shaft, seen after a cutscene
  teleport). Rider effects (`isElevatorInUse`, `isNoScan`, native `ElevatorShake`) are undone only by their owner.
- `StanceRiding` (stance bit 3) sends feet in car-relative METRES (`ElevatorSync.ToCar/FromCar`, rotation only). The receiver uses the sole indexed car, or the nearest
  indexed car to an existing doll if there are several. It interpolates the feet and measures movement in car-local
  space, then reapplies the position in `LateUpdate` after the car moves.
- **Exit rule (requirement):** a player never stays inside a car across a disconnect, rejoin or reload. Session
  end / peer lost: settle (our move snaps, a vanilla move is waited out) then place outside at the game's
  `Player Top/Bottom Floor` point. Profile capture while inside writes that exit point + `isInElevator=false`.
  After a load the client waits for the host snapshot (8 s), then steps an occupant out (an in-flight move keeps
  running). `isInElevator` is a player/position save key (was world: the host's flag reached the client).
- Snapshots per car go to a client after LoadRelease, on SameScene, and on connect. Mid-ride state carries departure
  floor and elapsed time: the client replays the remainder from the host's origin (even when its freshly loaded car
  already stands at the destination floor), and a same-destination local move is re-timed to the host (>0.5 s off).
  Known gap (defended in review): a client rider whose local apart-time ride is still running when the first host
  state is already "settled" at that floor finishes the physical ride (riders are never teleported).
  Prasnova power is a puzzle; bench: `elevator power=1`, `elevator press=1`, `elevator call=<floor>` (press that
  landing door natively), `elevators [offsets=1]` (doorFloors, doorsOpen, queued, dollOffsets, myFeetOffset). Bench
  `tp` snaps to the navmesh (the car is not on it): stage riders with `tp at=... snap=0`. With `snap=0` the y is
  the player's WAIST (feet + 1.15 m): Prasnova floor 0 = `y=-25.35`. Too low sinks the player into the floor, and the peer
  then draws the doll low, correctly (this once looked like a 0.8 m doll offset bug). Mid-ride `dollOffsets` read up to
  ~0.13 m low at 30 fps: commands run after the car moved but before `LateGlueRiders`. The level-intro cutscene teleports both
  players ~60-90 s after a bench load: wait it out before staging rides.

## Saves & loads - `Sync/SaveSync.cs`, `Hooks/SaveDetours.cs`
- `SaveSystem.saveDirectory`, `saveIndexPath`, `modifiersSavePath`, ... are computed **get-only properties**, not static
  fields: there is nothing to assign. Redirect by detouring the slot/index getters (`GetSlotPath(int)`,
  `ResolveSavePath(int)`, `get_saveIndexPath`; the `get_` method is found via `typeof(SaveSystem).GetProperty(..).GetGetMethod(true)`)
  and rewriting the string they return (`IL2CPP.Il2CppStringToManaged` / `ManagedStringToIl2Cpp`). Leave `saveDirectory` alone:
  other files (modifiers, gameMode) may be derived from it. Verify at runtime from `GetAllSaveSlotInfos()` paths.
- Both test instances share one save folder (`LocalLow\Ronesans Interactive\Iron Blight`). Without the redirect the client
  clobbers the host's slots. A client `OnContinue` that fires BEFORE the handshake (autoload) would read and, under Iron Man,
  DELETE the real slot: hold it (deferred) until the link is up, then turn it into a `LoadRequest`.
- Iron Man deletes the slot file right after loading it (and `saveindex.json`). Keep the loaded bytes in memory (`_hostBlob`) for
  join pushes; `GetLatestValidSavePath()` is empty after the first load until the next `SaveGame`.
- `SaveGame(false)` works with Cassette + Iron Man on (trigger saves are the skipped ones); the file appears ~0.3 s later and
  `isSaving` is false by then. The latest slot rotates (`saveindex.json` nextSlotIndex), so always ask the game for the path.
- **The save goes over the wire packed (Deflate, key /49).** It grows to 4-5 MB late in a campaign, and all reliable messages share one ordered stream, so an unpacked one held up doors, pickups and spawns for up to 18 s
  (measured live). Packed it is about a twelfth. The hash is still that of the unpacked file.
- Save JSON is pretty-printed; re-serialising with `System.Text.Json` (`JsonNode`) drops the indentation (109 KB -> 53 KB) and the game
  still loads it. .NET 6 has no `JsonNode.DeepClone`: re-parse `ToJsonString()`. Write the merged save as the ONLY slot
  (`savegame_0.json` + `{"nextSlotIndex":1}`) so any "latest slot" rule finds it.
- `NetDataWriter.PutBytesWithLength(arr, off, len)` takes `ushort` offset/length: slice into a new array. Il2Cpp `GUIStyle` has no
  copy ctor: `new GUIStyle { ... }`.
- Our own calls to `SaveGame`/`OnContinue` use the native pointer or the detour trampoline (bool arg). The client runs the ORIGINAL
  `OnContinue` (trampoline) for a coordinated load so its own shim does not swallow it.
- `itemSpawnTriggers` is keyed by Unity instanceID: may differ between processes (only the count is logged so far).
- Dev test driver: `IBMP_SAVE_SELFTEST=1` makes the host SaveGame(false) 25 s after the first completed round, then reload.
- **Own-player profile is tied to the host save it belongs to.** On every complete host blob the client captures a
  profile (`SaveGame(false)` into the redirect folder, player keys only) stored as `IBMP_Coop\<host>\profiles\<sha12>.json`
  (newest 10 kept; `player.json` = latest copy). `LoadBegin(sha)` merges THAT sha's profile; fallback = most recent stored
  profile, last resort = capture now. No capture at LoadBegin / after load any more (that put the client at its
  post-save position after a reload); a post-load capture only creates the very first profile. Captures retry for 90 s if
  the client can't save yet (downed, loading, saving).
- **Campaign id (key `/26`, `CampaignInfo` = 63).** The save JSON has no campaign identity, so the "most recent profile"
  fallback used to hand a New Campaign the client's OLD inventory, keys and journal pages (and JournalSync then pushed
  those pages to the host). Now:
  - **Host.** A Harmony Prefix on `MainMenu.OnNewGame()` (no params; the Easy/Normal/... buttons only open the Modifiers
    panel, Prologue etc. call `OnNewGame`; cancelling with X calls nothing) creates a GUID, drops the old mirror state
    (blob, hash, ChangeLog, VisualHistory) and stamps `"ibmpCampaign"` into every mirrored save next to
    `ibmpCassetteCount`. The stamped bytes are mirrored even if the write-back fails. `HostBeginLoad` reads the id back;
    a save without one is "legacy" (`""`) and stays unstamped.
  - **Mirror freshness.** The mirror only takes a latest file written after `SaveDetours` saw the SaveGame START
    (`LastSaveStartUtc`; the game writes before the detour returns).
  - **Client profiles.** Profiles carry `_campaign`. `ChooseProfile` uses this sha's profile only if it is the same
    campaign, else the most recent profile of the SAME campaign, else none: a clean start on the host's fresh player
    state.
  - **Captures.** Blob-time, last-resort and post-load captures only run when the world the client stands in
    (`_clientCampaign`, committed when a coordinated load's scene is up, unknown after a load abandoned mid-way) is that
    blob's campaign.
  - **Live-sync gate.** Each side sends its campaign (`?` = none, `*` = save sync off) on Welcome/Ack, on New Campaign,
    on host loads and on client commits. `SaveSync.CampaignMatch` gates:
    - `SceneSync.SameScene`/`Apart`, so dolls, enemies, world, decals and replays treat another campaign's world as apart;
    - scene following (both directions);
    - JournalSync and KeyItemSync "linked" state. Their queues, cached pool snapshot and holdings are dropped
      SYNCHRONOUSLY when `SaveSync.CampaignEpoch` changes (any change of either side's campaign). Doing it on the next
      throttled tick would also wipe a valid delta accepted right after the change, and the client would wait forever
      for its ack;
    - the host's ChangeLog recording of client ObjectState;
    - incoming journal/key/`ItemPickup` packets (dropped in `PacketRouter.Dispatch`).

    Cutscene packets are NOT gated: the held level-intro handoff runs while the client's campaign is still changing.
    Downed/revive, damage and inventory packets aren't campaign-gated either: they are player-state, and dolls/damage are
    already hidden by `Apart`.
  - **Handshake.** Welcome and HandshakeAck carry `NetProtocol.Key`. A mismatch rejects the peer at once (packets from it
    are no longer dispatched) and tears down on the next poll. This is the only build check on Steam, because
    LiteNetLib refuses a wrong key at connect.
  - **Bench 2026-12-21.** Legacy save -> New Campaign: the client started clean, and a journal page it owned was not
    pushed. A restart + Continue read the id back. A same-campaign reload with no profile for its sha fell back to that
    campaign's profile even with a newer legacy profile on disk.
  - **The prologue has no saves of its own.** `SaveSystem.LoadGame` starts with `DeleteSave()` when the scene is "Tutorial", so every load of it starts from the beginning. Saves made later in it persist until the next load.

- **A New Campaign is a load round without a save (key /50).** The `MainMenu.OnNewGame` prefix opens the round and sends `LoadBegin` with the new campaign id instead of a save hash. The client sets `isStartFromCH1` /
  `isPlaytestCity` from the scene name and runs the game's own `OnNewGame()`, so both load the fresh level at the same time, as after a level change. Tests: `python .review/nc-test.py <case...>`.
  - It used to be a catch-up: the host loaded, saved and played on, and the client left the lobby only then. It missed the start of the prologue (live 2026-12-23: 45-60 s).
  - **Never save right after a scene comes up.** `SaveSystem.LoadGame` runs 0.5 s later on EVERY level start. Without a save it only calls `NPCManager.SpawnNPCS`; with one it restores it. The old early save was loaded
    over the half-built level: in Chapter 1 the host lost 11 of 21 living enemies, the client had them all. Wait for `WorldUp` (the round's own save, `JoinTick`).
  - **The opening must not run behind the black screen**, neither while the teammate loads nor during the own first load, which can stall after `Player.Start` (a slow PC, or a loader where the hooks go in only then: 15-45 s). Three holds until the release:
    level cutscenes (`CutsceneSync.TryHold`); game time once this machine is ready (`HoldTime`, `Time.timeScale` 0: the prologue's typed location text, enemies); and entering an `NPCEventTrigger`
    (`TriggerSync.HoldEnter`), because its entries wait on REAL time. Chapter 1 starts inside "First Talk": 28 s of radio talk, then it switches the intro cutscene on.
  - The round lasts up to 120 s instead of 45 s: it is often the first level load of the run. Any round ends at once when the client is gone.
  - The host saves when its world is up, before the release: the first reload or rejoin has a save, and the client captures its first profile from it.

- **A client that loads longer than the round (no wire change).** The host stops waiting after 45 s (`LoadTimeout`) and plays on: a hung client
  must never hold it. That `LoadRelease` does NOT end the client's load. It used to, and then nobody committed the scene once it was up:
  campaign unknown, gate closed, no stand-ins until the next load.
  - **Client.** A release before `WaitRelease` only sets `_cLate`; the load goes on behind the black screen and `LoadReady` goes out late. Its own limits
    (45 s, 180 s for the scene load) count time that really ticked, at most 1 s per frame, so a stalled main thread does not use them up.
  - **Host.** `_hLate` = this round's `LoadReady` is still due. While it is set no save trims the ChangeLog, because the client loads the older blob.
    The late `LoadReady` gets what a catch-up gets (`SendWorldTo`), then a second `LoadRelease`. Also after a late RELOAD round: the log was cleared at the
    host's load, so it holds what the client missed.
  - **Host changed level meanwhile** (also away and back: `_hRoundScene` is null after any level change): a fresh catch-up round instead, one more load.
    `JoinTick` waits while the host itself is loading a level. Host at the menu: only the release, the lobby return does the rest and never cuts into a
    running scene load (`SceneLoadRunning`).
  - **Host loads again meanwhile.** The new `LoadBegin` waits in `_cNext` until the running scene load is committed. Starting it at once would take the OLD
    scene's init for the new round, and swap the staged slot, loot and drops under the running load.
  - **Do not** answer a late client with another load of the same level: a PC that always needs 60 s would never get in.
  - An own-player profile is only captured once the game has filled this Player's bag (`LiveBag.BagRestored`, about 0.65 s after scene init on a fast PC). Before that a
    save, also one right after a plain level change, would hold an empty bag.
  - Bench: `python .review/slow-test.py <case...>`; `freeze ms=` stalls the client's main thread in its load.

- **A load is over when the game's restore is, not when the scene is up.** `Player.Start` waits 0.5 s, then `SaveSystem.LoadGame` restores everything in one frame, except that
  `LoadObjectState` switches objects saved as "on" back on through `DelayedSetActive`, 1 s later (all game time; "off" and positions apply at once). What anybody takes in
  that second comes back, for the taker too (`docs/game-bugs.md`, 4). The round used to end about 0.5 s after the restore, so an item taken right after a load, or by the host
  during a rejoin, was there twice. `SaveSync.WorldUp` now holds "host ready" and `LoadReady` until that step has run (`InventoryRestoreHook` marks the restore; 10 s of
  game time without one = go on). Costs about 0.6 s of black screen. Everything we hide or switch on a loaded world has to come after it: the change log and later live
  packets do, because they follow `LoadReady`. Tests: `python .review/slow-test.py quick rush`.
- **Co-op save isolation (whole session, host AND client).** While `CoopSession.Active` every save path getter is
  redirected: `SaveSystem.saveDirectory`, `saveIndexPath`, `modifiersSavePath`, `gameModeSavePath`, `tutorialSavePath`,
  `GetSlotPath`, `ResolveSavePath`, and `FogOfWarManager.DefaultSavePath` (map fog, `FOW<scene>`, 1 MB per scene; it is
  NOT under SaveSystem and leaked into the vanilla folder until hooked). Host folder `IBMP_Coop\host`, client
  `IBMP_Coop\<hostKey>` (`pending` before the link). `_origDir` comes from the saveDirectory TRAMPOLINE. A new folder is
  seeded with `settings.json` + tutorial files; dev modes (explicit `IBMP_MODE`) also copy the vanilla slots into an empty
  host folder so the launcher's autoload still has a save. Start/New Campaign/Continue stay disabled until every path
  verifies under the co-op folder. Session end compares a snapshot of the vanilla folder (`*.log` ignored: Unity's
  Player.log lives there) and logs `[ERROR] VANILLA SAVE FOLDER CHANGED` on any difference.
- **Campaign slots (`Sync/CampaignSlots.cs`, host only).** The game's five save slots are a rotating autosave of ONE campaign, so each co-op campaign has its own folder: `IBMP_Coop\host`
  (campaign 1, where all saves from before live), `host-2`, `host-3`, then the `IBMP_SAVE_TAG` suffix. The choice is in `IBMP_Coop\campaign[_tag].txt`. Loads always take the latest save of the
  selected folder. `Select` works at the main menu only and stamps a waiting quit save first (it belongs to the old folder). `Info` reads another campaign through the game's own functions with a
  short folder override; look on disk first, because asking the game for a path creates the folder. Dev modes seed the vanilla saves into campaign 1 only.
  Clients keep one folder per host: profiles carry their campaign (10 kept per campaign, 5 campaigns), and the map fog is swapped when the campaign changes (`fog\<campaign>`, owner in `fogcampaign.txt`).
- **`SaveSystem.DeleteSave` is replaced while redirected** (`SaveDetours`, native). It runs on every New Campaign and deletes `FOW*` through `Application.persistentDataPath`, which no getter
  redirects: a co-op New Campaign deleted the single-player map files and kept the co-op ones. Ours deletes the same files in the co-op folder; `OnNewGame` removes the co-op fog.
- **A second New Campaign in one process lost its difficulty and playtime.** The New Game panel outlives the menu scene, but its buttons and toggles call the `MainMenuCaller` of the first menu scene
  (`docs/game-bugs.md`, 5). `LobbyMenu.SaveNewGameChoice` writes what the panels show. `totalPlayTimeSeconds` goes on from the campaign before, so `OnNewGame` sets it to 0 (the game then adds 600 s for a Chapter 1 start).
- Bench: `coopmenu op=slot n=`, `op=click name=IBMP_Row_2`; `state` returns `campaign` and `rows`. Tests: `python .review/slots-test.py list switch new back delete logs`, `keep`, `ironman`, `overwrite`.
- Any new game file written next to the saves must be checked the same way: run a co-op save and diff the vanilla folder.
- **Inventory across levels.** A new level restores inventory with `Player.LoadLastSceneInventory()` ->
  `SaveSystem.LoadInventoryAttachmentsAndTools(db, -1)`, and -1 goes through `MainMenu.slotToLoad` (IDA, v1.08).
  `OnContinue(true)` sets slotToLoad = -1 (latest); `OnContinue(false)` leaves it (0 after New Game) -> every level change
  restored the stale slot 0. All co-op loads now call `OnContinue(true)` and `OnSceneInitialized` sets slotToLoad = -1.
  Vanilla `Player.CheckLevelLeave` saves (`SaveGame(false)`) then `OnLoadLevel`, but in co-op the follower (and the cutscene
  path) never save: `SaveSync.OnLevelExit` (OnLoadLevel prefix) saves on every peer unless a coordinated load is running,
  same scene, downed/dead, saving, or a save ran < 3 s ago. SMG ammo items are dropped on load while `allowSmgAmmo=false`
  (vanilla). Bench-verified 2026-12-21: unsaved items survive Prasnova <-> Dormitory on both peers.
- **Rejoin replay (`Sync/ChangeLog.cs`, `WorldReplay` = 60, key /23).** The catch-up pushes the host's LAST save, so
  changes since then are stale on the client. The host logs them (cap 4000; trimmed to entries after `LastSaveAt` when
  a save is mirrored in `SetHostBlob`, cleared on a host "load" and when the session ends). On `LoadReady` of a
  catch-up round (`_hCatchUp`) the log goes to that one peer; the client queues it and applies in order once not
  loading, same scene and out of the grace window (30 s limit): hide by guid, `WorldSync.ApplyRemote` for the rest.
  Kill switch `IBMP_NO_CHANGE_REPLAY=1`. Not covered: changes made while in different scenes, enemies, decals.
  A host save while a client is still loading the OLDER save trims the log only after that client's replay went out (`SaveSync.TrimLog`).
  A live change that reaches the client while the replay waits (about 4 s) is newer than it: `QueueBehindReplay` appends it, or the replay would undo it.
  Only a door's LAST state in the replay runs: a door ignores a second toggle during its ~3 s animation, so open + close ended up open.
  Not covered for the same reason: the host toggling a door again within ~3 s after the client applied its replay.
  **Grace window only after a real load.** A catch-up reloads nothing on the host, so its release calls `WorldSync.ForgetSent()`, not `NotifySceneLoaded()`: the window
  used to drop every lock/door change the host made in the 4 s after a join. Locks ignore the window (only a key use calls `TryUnlock`); a client's own
  doors in the first 4 s after its load are still dropped.
  The replay arrives at `LoadReady`, BEFORE the host releases the round: gate on `SaveSync.Loading` too, or it applies
  before the client's `EndLoading` opens the grace window. Enemies killed while the client was away come back dead at
  the right spot via the `NpcRoster` resend (bench 2026-12-21); gibbed corpses and decals on rejoin are unchecked.

- **Visual replay (`Sync/VisualHistory.cs`, `VisualReplay` = 61, key /24).** Decals are runtime-only, so a rejoining client has none
  of the marks made since the host's scene load. The host records the raw bytes of SurfaceDecal/WallBloodDecal/ExplosionDecal/
  BulletImpacts/Gib-SubDecal in `CoopNet.Deliver`/`SendReliable`/`RelayReliable` (before the per-peer loop, so it works with no
  peer; cap 6000; cleared on host scene change, host load, session end), sends them on catch-up `LoadReady`, and the client
  feeds them through `PacketRouter.DispatchFromHost` once `ChangeLog.WorldSettled` (150 per tick). `VisualHistory.Replaying`
  makes ImpactSync skip sound/particles (water splashes skipped) and GibSync accept the client's own old decals.
  Rested gib chunks (`GibSync.RestedPackets`) are appended: the roster-request `ResendRested` lands DURING the rejoin load
  and the load wipes it. Kill switch `IBMP_NO_VISUAL_REPLAY=1`; bench `visuals`. Not covered: marks made while apart.
- **Debris snapshot (`Sync/DebrisSnapshot.cs`, `DebrisSnapshot` = 62, key /25).** Casings/mags spawn from the doll's gun with
  velocities, so they are not replayed: on catch-up `LoadReady` the host scans active Rigidbodies whose OWN MeshFilter
  mesh matches a resolved EjectionSync casing/mag prefab body (the game unparents the body `Model` to the scene root, the
  `...(Clone)` root stays at the ejection point; enemy roots and anything under an `InteractionObject`/`ObjectStateSave` --
  world ammo/mag loot shares the meshes -- are excluded). The client spawns each asleep once `WorldSettled` (25 per tick,
  AudioSources muted 1 s, tracked in EjectionSync's pools). Kill switch `IBMP_NO_DEBRIS_REPLAY=1`; bench `debris`.
  Bench 2026-12-21: wall impacts, gib blood, head gib (missing part + 3 chunks at the host's exact poses) and 4 casings
  all matched after a rejoin. Magazine drops and explosion decals not yet exercised.

## Main menu / lobby UI - `UI/MainMenuButton.cs`, `UI/LobbyMenu.cs`, `UI/MenuClone.cs`
- Main buttons: `3d GUI/MainMenu/Button Grid` (WorldSpace canvas, scene object, rebuilt each MainMenu load). Panels live
  on the DontDestroyOnLoad `Canvas` (`LoadGameMenu/Content`, `NewGameMenu/Content` + `Modifiers`). Our lobby is a clone
  of `LoadGameMenu/Content` created once and reused; it must be hidden on any non-menu scene and during a coordinated load.
- Clones: destroy `Il2CppLocalization.TextObject` (it re-applies the localised text) and replace every
  `Button.onClick` with a new `ButtonClickedEvent` (persistent vanilla targets survive Instantiate). Row `Highlight` is
  hover-only in vanilla (the row Button tints it to alpha 0 otherwise). We mark the selected campaign with it: transition off, `CanvasRenderer.SetColor`. The bitmap font ignores text alpha.
- `MainMenuCaller.ActivateButtonGrid(bool)` / `ActivateButtonGridESC(bool)` are value-type: never call them; toggle the
  grid GameObject. `MainMenu.DisplaySaveSlotsToTexts()` OPENS the Load Game panel - don't use it as a refresh.
- Vanilla New Game X buttons get an extra runtime listener so a cancelled New Campaign returns to the lobby.
- `IBMP_UI_PROBE=1` dumps every canvas (paths, TMP fonts, persistent onClick targets) to `UserData\ibmp_ui_<scene>.txt`.
  Bench: `coopmenu op=open|close|save|back|start|newgame|slot n=<1..3>|click name=<GameObject>|state`.
- Quit to menu (`Hooks/MenuDetours.cs`, native detour on `MainMenu.OnMainMenu(bool)`; kill switch `IBMP_NO_LOBBY_RETURN=1`):
  host quit sends `ReturnToLobby` (48); each client waits 1.5 s (8 s cap; no load/profile capture in flight), then calls
  OnMainMenu itself and lands in the lobby, still connected. A client quit sets `LeavingAtMenu`; >= 1 s after the menu is
  up and `!SaveSystem.isSaving` it calls `LeaveLobby()` (vanilla main menu, can rejoin the host's running game). Never leave
  while still in a gameplay scene. Our own calls (`SaveDetours.CallOnMainMenu`, Iron Man game over) use the trampoline
  (`asPlayer:false`): everyone stays in the session and lands in the lobby. Bench: `quitmenu [save=0|1]`.
- **The host is gone** (`CoopSession.HostGone`, no wire change). Two kinds. The host closed the session itself: `PlayerLeave`, Steam state 4 (closed by peer), LiteNetLib `RemoteConnectionClose` -> `OnHostLeft`, no waiting. The link is
  just lost (Steam state 5, silence, timeout): 5 s first.
  - In the lobby the client leaves at once. In a level it takes the lobby-return path to the menu (1.5 s, load and capture settled, 8 s cap, never into a running scene load) and leaves the session there; before, it stood alone in a level
    without enemies' AI or saves for good. `IBMP_NO_LOBBY_RETURN=1` keeps it in the level.
  - A running cutscene is left to finish (cap 180 s), and then 6 s more: an ending goes to the menu by itself, and a second `OnMainMenu` loads the menu twice.
  - `LeaveLobby(force: true)`: a load that waits for the host never ends by itself, so it must not block the way out here.
  - Steam, from the playtest logs: the goodbye queued 8.8 s behind a save that was still going out, so the host now closes WITHOUT linger (the client keeps it, the host wants its last changes). And the client dropped the connection on
    state 4 before it had read the `PlayerLeave`, so state 4 itself counts as the goodbye.
  - A client that joined through a Steam lobby stayed a member of it, and Steam made it the owner once the host had left. `SteamLobby` now leaves the joined lobby with the session, and the own hosted one before joining a friend.
  - A host that crashed comes back with its last save, so the client's bag is the one from that save (new world id, see "Saves & loads").
  - Verified 2026-12-24 on two local instances: lobby closed (0.1 s, was 5.2 s), host gone in a level, crash, gone during each stage of a client load, during an ending, both quit at once, the same client process joining a new host after
    each. Not tested: anything Steam (no linger, state 4, the lobbies), 3+ players. Bench: `coopmenu op=close|state`; `netstop` on the host = closing the game.
- `scripts/launch-coop.ps1` defaults to `-Autoload $false`: both instances stop in the connected lobby; `aitest.ps1 up`
  passes `-Autoload $true`.

## Difficulty / modifiers — `Sync/DifficultySync.cs`

- Host-authoritative difficulty and modifier sync (`PacketType.Difficulty = 47`, reliable, protocol `ironblight-mp/14`).
- **Files:** the host reads `SaveSystem.gameModeSavePath` (`{"gameMode": N}`) and `SaveSystem.modifiersSavePath`
  (6 bools: `isCassetteMode`, `isRealisticReloadMode`, `isNoRunningWhileReloadingMode`, `isSicknessMode`,
  `isIronManMode`, `isIronSights`) from its redirected co-op folder with tolerant `System.Text.Json`. Clients write
  vanilla 4-space indented JSON into their redirected paths only when `SaveSync.RedirectActive && SaveSync.RedirectVerified`,
  comparing parsed values on disk (not a cache). `gameModifiers.json` is skipped when `hasMods` is false; an unknown
  `gameMode` (`-1`) is derived from the host's player bits (`easy -> 0`, `hardcore -> 3`, `standart -> 1`, else `2`).
- **Payload:** `byte ver = 1`, `sbyte gameMode`, `byte modBits`, `bool hasMods`, `bool hasPlayer`, `ushort playerBits`
  (9 `Player` fields in order: `isEasyMode`, `isStandartMode`, `isHardcoreMode`, `isRealisticReloadMode`,
  `isNoRunningWhileReloadingMode`, `isIronManMode`, `isSicknessMode`, `isCassetteMode`, `isIronSights`).
- **When sent:** host calls `DifficultySync.HostSend()` on `HandshakeAck` (before `SaveSync.HostOnPeerJoined()`), at the
  start of every `SaveSync.SendLoadBegin`, and from a 1 Hz poll in `Tick()` when the snapshot changes (while `HasPeer`).
- **Enforcement:** client calls `EnsureFiles()` when the redirect verifies (and at 1 Hz in `Tick()`, plus right before
  coordinated `CallOnContinue` in `SaveSync`). Every frame while `Enforcing` (client, connected, host player bits held),
  any differing `Player.instance` flag is corrected via plain field writes — never call value-arg game setters
  (`ApplyGameModeToPlayer`, `SetModifier`, `SetCasetteMode`, `SetDifficulty`). The first sync per `Player` instance
  pointer logs only; later corrections on the same instance push `CoopMessages.Push("Difficulty is set by the host")`
  (rate-limited 10 s). Cleared in `CoopNet.ResetMyPlayerId()`.
- **Gib swap interplay:** `GibDetours.SwapDifficulty` returns early while `DifficultySync.Enforcing` is true; it stays
  as a fallback before the first host packet or under the kill switch. `DifficultySync.OnPacket` also feeds
  `GibSync.HostDifficulty` from the host's player bits.
- **Kill switch:** `IBMP_NO_DIFFICULTY_SYNC=1`.
- Observed: the game sets `isStandartMode` ~20 s after the scene starts (`0x1F8` -> `0x1FA` with Standard + all
  modifiers), so the host re-sends once after every load. A changed host packet re-arms the "first apply" state, so a
  host-side change never shows the client toast. Before this sync the client folder had no `gameMode.json` /
  `gameModifiers.json` at all and played on game defaults.
- Bench: `difficulty` reports `flags` (9 bits), `ironManFile` (`SaveSystem.GetIronManMode()`, proves the game parsed our
  file) and `sync`; `difficulty bits=N` writes all 9 fields (enforcement test), `v=N` easy/hardcore only.

## Enemy sight of the stand-in body — `PlayerSync.CreateDoll`
- Enemies' `obstacleMask` (0x0101004B = Default, TransparentFX, Ground, NPC, Door, SoundGoThrough) contains NPC (6), so a doll collider on 6 blocks its own sight line: enemies never saw the client.
- The doll's Body/Head colliders sit on layer **"Critter" (31)**, looked up by name (`PlayerSync.HitLayer`); visuals/root stay on NPC (6). 31 is in `GunHandler.shootLayers` and `meleeLayerMask` (so host guns and melee hit it via the game's own code) and in no enemy `obstacleMask`; Projectile collides with 31 and not 6.
- Why not Ignore Raycast (2) or a trigger on 6: 2 is in no shot/melee mask; a trigger on 6 fixes sight and guns but host melee ignores triggers.
- Layer 6 vs the player CharacterController is ignored by the physics matrix, 31 is not, so `CreateDoll` calls `Physics.IgnoreCollision(cc, col)` per collider. `DecalSync` blood rays also skip `HitLayer`.
- `UpdateAvatars` re-applies the ignore (`ReapplyPlayerIgnore`) when the controller was missing at creation, was replaced or re-enabled; walking into the doll was verified after teleports, down/up on both sides and scene reloads. The local `GunHandler.laserHitLayers` gets the layer added (`SyncLaserMask`) so laser dots stop on a teammate.
- `AuditEnemyMasks` (host, from `EnemySync.HostTick`, never throws) logs an error if any enemy mask ever contains `HitLayer`. Re-check after game patches.
- The bench `see` blocker column ignores triggers (like the game's LOS check).
- Known, not caused by the layer (same with the doll on NPC): `GunHandler.TryShoot` throws a NullReferenceException (il2cpp trampoline error in the log) after most shots that hit the doll; enemy melee on the doll is now delivered by `MeleeProxy` (see "Enemy melee on a stand-in"); non-soldier ranged enemies shoot the doll, soldiers use the force-fire path.
- Fixed: enemies alerted by us stood still because our prefix forced `isPlayerInRange` (see "Enemy chase and `isPlayerInRange`" in the Enemies section).

## Enemy chase and `isPlayerInRange` — `EnemySync.NPC_Update_Patch`, `NpcRangeTrigger`
- Native meaning (`NPC.Update`, `NPC.OnTriggerEnter/Exit`): the flag is "the player touches this enemy's own trigger SphereCollider" (goon 1.6 m, ranged 17 m). Melee Update only chases (SetDestination to `npcTarget`) while it is FALSE; TRUE sends it to the attack branch, which stops it in place, sets `isAttackingPlayer` after `attackDelayTimer` and starts the bite/punch. Forcing it true at `sightRange * 1.5` made enemies stop 8-9 m away "attacking".
- Per variant: goon/fast/tank use the default trigger path (we emulate it from the chosen target, true AND false every frame, host or stand-in, so it never latches); ranged (4) is the same flag but gates shooting, kept on the old forcing; poison (3) trigger does NOT set it (sets `Player.isPoisonZombieInRange`), headless (10) trigger sets it to `IsAlert`, soldiers recompute it from `Player.instance` in Update; gopnik/taller have no prefab to test: all unchanged.
- Emulation: gap = distance from the trigger sphere centre (`center`, world scale) to a capsule of radius **0.4** around the target collider's axis, minus sphere radius. 0.4 is measured: the host's trigger fires at 1.955 m (3D) and not at 2.02 m, not at its 0.55 CharacterController radius. Bench `npc` prints `trigger.radius/hostGap/targetGap`.
- Without our `GetAlert` call the game still raises the alert itself once it sees the stand-in (3 s) or the host (12 s, awareness meter), slower than ours (instant within sightRange).
- Gopnik/taller are now in `NpcRangeTrigger.UsesTrigger` when they own a trigger sphere (UNTESTED, no prefab). `isInAttackRange` (+0x208) is still rewritten every `NPC.Update` against `Player.instance`; melee on the stand-in no longer reads it (next section).

## Enemy melee on a stand-in — `Hooks/MeleeDetours.cs`, `Sync/MeleeProxy.cs`
- Why the game's attack cannot be reused: `Player.ZombieBite`/`ZombiePunch` start coroutines on `Player.instance` (host): movement lock, camera shake, pin, `TakeDamage` on the host, and they re-check `isInAttackRange`, which `NPC.Update` computes against the host. So the mod owns the attack.
- Native detours (`IBMP_NO_MELEE_DETOUR=1` opts out; fail open) on `Player.ZombieBite(npc, isOnlyPin, baseDamage)` and `ZombiePunch(npc, damage, isFlyOff, delay, isSFX, attackCount, isSicken)`. Host + `npc.npcTarget` is a stand-in: skip the original, record ONE `Pending` per enemy. Every other case runs the original unchanged (host attacked normally = unchanged, verified).
- Skipped original parts we reproduce for punches: attack animator bool (`IsAttacking`, ends with the swing), agent velocity x0.02 + `SetDestination(own position)`. Cooldown/state recovery lives in `NPC.Update` and works without the coroutines (no rapid fire, no stuck enemy). Not reproduced: tank roar, knockback/fly-off, pushing/holding the client (by design).
- Impact timeline (measured): goon bite hits at 0.6 / 1.1 / 1.77 s with damage x1 / x0.5 / x0.25 (sickness +0.1 on the first); punches at `delay * k`, `attackCount` hits (base damage x `isArmGone?0.5:1`, read from the Update disassembly: goon bite 8, fast 20 (+0.1 sickness, 0.5 s), tank **40** (0.75 s; bench-captured 40, 100->68 after x0.8), taller **30** (0.75 s, cooldown 3.0, from the code, untested), headless 13 x3 (0.445 s)). Per frame: cancel on dead / staggered / stunned / fleeing / faking death / not alert / target changed / client downed; per impact also: connected, `SceneSync.SameScene`, distance to the stand-in Body <= range (gopnik 3.0, headless 2.5, else `attackRange`), and no `obstacleMask` collider between the enemy's eye and the Body (own/target colliders ignored). A miss ends the rest of a goon bite, skips only that hit for punches. `NPC.Unbite` (death/stagger) prefix, disconnect and scene change clear pending attacks.
- Damage message: `PlayerDamage` = amount, targetPeer, **sickness (float), flags (byte, bit0 = die at sickness >= 1.0 like a finished bite)** (protocol key /7, trailing fields read guarded). The client clamps `currentSicknessPercent` to 0..1 and only when `isSicknessMode` (the game zeroes it otherwise). Vanilla's fast punch does not clamp and never kills; the proxy clamps and does not kill. Bench: sickness 0.95 + bite -> client downed with sickness 1.0.
- Damage routing: `SanityHooks.HandleIncomingDamage` no longer forwards host damage to the client (the old "any alert enemy targeting the client" scan hit the host's own bites). Sources and how they reach the client now: enemy melee = `MeleeProxy`; enemy projectiles = `NPCProjectile` prefixes (`StandInProjectile`); friendly fire = `CombatSync`. NOT covered (gaps): poison enemy, and `TakeDamage` callers on the unidentified 5AA600 one-liner / UnityEvent hooks.
- Gotchas hit while building: `Object.name` on a destroyed NPC throws (cache the name; wrap per-attack ticks); the own bone colliders (layer 6) sit in `obstacleMask`; a goon that has not walked (spawned/teleported next to the target) may never start its attack (pre-existing); a goon seemingly "losing `IsAlert` mid-bite" was the bench: `mel.ps1`/`calm id=` at the end of a run called `NPC.GetCalm` (a native-detour probe showed every drop 30 ms after such a call). Natural calm (`NPC.Update`) needs `forgetTimer` > forget+25 s without sight, only for variants 0/1/4/9/10, so nothing to fix.

## Mirror spawns during a load — `EnemySync.ResolveNpc`
- The new level is live about 50 ms before `OnSceneWasInitialized` clears the mirrors. In that gap the old world's mirrors were resolved against the new spawners and spawned enemies the host does not have
  (after going back to an earlier save; they stood still and took no damage). No mirror spawn while a load runs.

## Enemy health / alert / target mirroring (`NpcTransform` tail, key `ironblight-mp/7`)
- `NpcTransform` ends with health (float, NaN = unknown), flags byte (bit0 alert) and target player (sbyte: -1 none, 0 host, >=1 assigned client id). Reads are guarded; a missing field changes nothing.
- Ids: host = 0; the client stores its id from Welcome (`CoopNet.MyPlayerId`, reset in `Stop()` and on disconnect). The host maps peer to id in `NetNode._assigned` (LiteNetLib) and Steam peers to 1. A rejoin gets a new id (2, 3...).
- Client: values live on the `Mirror`; `EnemySync.ApplyHostState` rewrites them each frame only when they differ (health > 0.01, `IsAlert`, `npcTarget`). Fields are written directly; never call `GetAlert` on the client. Target: own id -> local player, 0 -> host avatar (retry while it does not exist), otherwise the local player (a null target throws in NPC code).
- Living copy of an enemy dead on the host dies via the existing spawner's `npcInstance` (nothing spawned). Death clears alert.
- Hold/Release (`EnemySync.Hold/Release`): every frame, for living mirrors only, the agent is kept off and the rigidbody kinematic; the game's own state is recorded once (`AgentWas` becomes true whenever the agent is seen ON, because `NPC.Start`/activation enables it a few frames after the copy appears; `RbWas` first sight). On Apart each LIVING copy gets that state back (agent on, rb restored, target = local player); the bookkeeping is cleared for all. A copy whose local enemy is already dead (late join, or killed by the client while alone: damage is applied locally when Apart) is `Settled`: never held, moved, revived or searched for again. If the host's copy of such an enemy is alive, the host's enemy is simply not shown on this client until the next scene load (a corpse is never dragged). Verified through together / alone / together without reload: corpse moved 0 m, 18/21 agents back on (host: 18/21), 0/19 on while mirrored.
- Steam numbering: Welcome carries a fixed id 1 (`SteamTransport.HostOnConnected`) and `AssignedPlayerId` returns 1 for Steam, so host and client agree for the one supported Steam client; a second Steam client would also get 1 (N-ready numbering is LiteNetLib only). The client never resets `MyPlayerId` on a Steam connection drop (no Steam disconnect handling exists), only in `CoopNet.Stop()`; harmless because the same id is re-assigned on the next Welcome.
- `SceneSync.Apart`: `ReleaseMirrors` re-enables the NavMeshAgent, restores `rb.isKinematic`, targets the local player, writes nothing. Verified: the client alone in another scene has goons that move, alert and chase; syncing resumed after `nofollow on=0` (diffRows 0).
- Sickness kills: `EndBite` (end or miss of a bite, and end of `PushPlayer`, so every landed fast punch) calls `Die()` at sickness >= 1. A bite cut short by `NPC.Unbite` never reaches `EndBite`. Revive leaves sickness unchanged (owner decision), so the next finished bite downs the client again. `EnemyDamageRx` ignores enemy packets while downed/god and never calls `Die()` twice (1 s guard).
- `NPC.Unbite` shield (native detour): hides `Player.getDamagedRoutine` only when `MeleeProxy.CancelForUnbite` says that enemy had a pending stand-in attack, so a host bite held by another enemy survives.
- Fallback attack (host downed / gate closed): `NPC.Update` will not start an attack while the host is downed (`canMove` false) or being bitten. `MeleeProxy.FallbackScan` (every enemy in `npcSpawnersWithInactive` + `mgr.npcs`, deduped) starts the attack itself when: alert, canAttack, stand-in target, in attack range, inside the enemy's own trigger, facing, clear view, and `attackDelayTimer` stalled 0.3 s (the gate-closed signature, so an open inventory is not treated as blocked). Every early exit forgets the stall record; the start stops the agent like the game's attack branch. Verified: normal, wall (inside trigger but blocked: no attack), stand-in at 3.3 m (inside attack range 3.5, outside trigger 1.6: attacks only once inside), enemy only in `mgr.npcs`.
- Enemy projectiles on the stand-in: `NPCProjectile.OnTriggerEnter/OnCollisionEnter` prefixes (`StandInProjectile`) handle the hit completely and return false: damage (+0.1 sickness when `isSicken`, trigger path only) to the client once (Body+Head dedupe, inactive-projectile check), hit VFX instantiated at the projectile, `NPCProjectilePool.Release` once. The game's own code never runs for the stand-in, so the projectile cannot reach the host behind it and the host's sickness/health are untouched; `isSicken` is never modified (no pooled-state to restore). `SuppressPlayerDamageRoute` is gone. The ranged enemy's projectile is natively `isSicken` (client +0.1 per hit, host +0.1 per host hit).
- Fallback attack (host downed / gate closed) requires: alert, canAttack, stand-in target, in range, inside the trigger, facing, clear view, and `attackDelayTimer` stalled 0.3 s (so an open inventory is not treated as blocked).
- Stand-in trigger: Harmony prefixes on `NPC.OnTriggerEnter/Exit` (`StandInTrigger`) skip stand-in parts for the poison variant on BOTH host and client (the stand-in must never set `Player.isPoisonZombieInRange`) and for trigger-sphere melee on the host only; ranged/headless/soldier keep the base path. Poison: no prefab is loaded in the build's scenes (`NPC_Temp_Posion` is a temp asset in sharedassets0), so UNTESTED live.
