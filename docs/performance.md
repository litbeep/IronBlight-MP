# Performance findings

## Prasnova apartments: FPS dips (measured 2026-12-21, game v1.08)

**Mostly the base game, and limited by the CPU.** Halving the URP render scale did not change the frame rate. Our mod adds
0.7-0.9 ms per frame. Nothing has been fixed yet; the cuts below were only tried at runtime.

### Conditions
- i7-13700K, RTX 4070 Ti, 2560x1440, quality Medium (`PC_RP_Asset_Medium`), vsync and FPS limit off.
- One hidden instance hosting with no peer, bench save, MelonLoader and the bench command server running, god mode on.
- `FrameTimingManager` returned no timings, so every cost is the change in average frame time when one thing is switched off.
  Items overlap and do not add up. Repeat baselines at one spot varied by a few tenths of a ms.

### Where it is slow
| Area | Result |
|---|---|
| `Village/Apartments` (x 41-88, y -20..-7, z 204-254), enemies frozen | median 187 FPS, worst 116, over 152 samples at 38 spots |
| Same building, enemies active, looking roughly south | about 120-141 FPS with the mod, 126-140 without, at the slowest spots |
| Towers A/B, floor 16 (y about 62) | median 203 FPS, worst 147, over 216 samples; no enemies were loaded |

The slow direction is south (yaw 180), toward the rest of the town. Spots used for the isolation tests:
- **Kitchen:** `tp at=67.402,-12.724,208.848 yaw=180`. It has a window onto the town.
- **Street:** `tp at=44.242,-15.424,222.321 yaw=180`.

### What costs time (baseline 7.4-8.4 ms)
| Switched off | Kitchen | Street |
|---|---|---|
| Renderers beyond 60 m (about 4,900) | 1.60 ms | 1.87 ms |
| Renderers beyond 150 m (about 3,850) | 1.26 ms | - |
| All NPC objects (39 loaded, 30 alive) | 1.65 ms | 1.35 ms |
| All non-directional lights (about 1,390) | 1.28 ms | - |
| Lights whose range ends beyond 40 m | 0.95 ms | 0.81 ms |
| Lights whose range ends beyond 80 m | 0.91 ms | - |
| `OverlayCam` (second camera for hands and items) | 1.2 ms | - |
| `OverlayCam` far clip cut to 5 m | 0.54 ms | - |
| `OverlayCam` shadows only | 0.25 ms | 0.23 ms |
| Sun shadows | 0.91 ms | - |
| **Our mod's update loops** (native detours stay active) | 0.73 ms | 0.83 ms |
| All animators | 0.67 ms | - |
| Renderer features (SSAO, volumetric fog, decals...) | 0.54 ms | - |
| Physics simulation | 0.53 ms | - |
| Particles | 0.51 ms | 0.43 ms |
| `TriggerObjectActivator` (845) / `LightPulse` (588) | 0.27 / 0.23 ms | - |

- **No useful gain:** point/spot light shadows, shadow distance 50 m, post-processing, and the other scripts tested, including
  `LightShadowManager` and `ObjectVisibilityManager` (under 0.1 ms each).
- **Occlusion culling works:** switching it off cost another 0.9 ms or so.
- **Map cameras:** a `--- Map ---/.../Camera` renders to a 1920x1080 minimap texture with the map closed. It cost 0.5 ms at the
  tower spawn and nothing measurable in the kitchen.
- **Combat:** alerting 4 enemies in the kitchen took it from 120 to 113 FPS.

### Trial fix
| Cuts applied together | Kitchen | Street |
|---|---|---|
| None | 118 FPS | 114 FPS |
| `OverlayCam` far 5 m and no shadows, lights beyond 80 m off, renderers beyond 150 m off | 169 FPS | 166 FPS |
| Same, plus all animators off (cost test only, not usable) | 194 FPS | 198 FPS |

**Visual cost is not settled.** The kitchen looked nearly the same. On the street some distant scenery seemed to disappear, but
the player had moved between the screenshots. A real version must also re-check distances as the player moves; the trial
picked its objects once, from a standing position.

### Not confirmed
- Steady drops far below 120 FPS were not reproduced. One 0.8 s sample read 51 FPS (84.1, -12.7, 208.4, yaw 135, mod on);
  repeat runs at that spot gave 140-157.
- Not tested: a connected peer, the game without MelonLoader, a normal playthrough save, other quality levels.

## Open: enemy alert log spam (our mod)
In the 2026-12-20 Dormitory session the host logged `[enemy-ai] NPC ... alerted by target` 22,543 times, mostly over about
3.5 minutes and up to 148 lines per second. The line is in the host retarget code in `src/Client/Sync/EnemySync.cs`: it runs
when `IsAlert` is false and the enemy can see its target, so `IsAlert` was apparently not staying set after `GetAlert`.
The cause and the frame-time cost have not been checked.

## Measuring again
The profiling mod was a throwaway and is not in the repo. The method:
1. Start one host on a hidden desktop with `IBMP_AUTOLOAD=1`, `IBMP_AITEST_PORT` and its own `IBMP_SAVE_TAG`. Keep a handle to
   the desktop open until the game window exists, or the game exits at startup.
2. Set `vSyncCount = 0` and `targetFrameRate = -1` every frame.
3. Use `tp` from the AI test bench (`docs/ai-test-bench.md`), wait about a second, then average `unscaledDeltaTime` for 2 s.
4. Switch one thing off, measure, restore it, and measure the baseline again.

`GeometryUtility.CalculateFrustumPlanes` and `Bounds.SqrDistance` fail in this build; do that maths by hand.
