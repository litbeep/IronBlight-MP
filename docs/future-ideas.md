# Future feature ideas

> Parking lot for co-op features. Most are gated on having a **Mono build** of the game
> (Mono gives us far easier hooking/reflection than the current IL2CPP path); each entry is
> tagged with whether it needs Mono or is **buildable now** on the current IL2CPP build.
> These are intentionally rough — capture the idea and the *why*, flesh out design later.
> Promote an item into `docs/coop-sync-design.md` (with a concrete class/patch plan) when we start it.

## Ideas

### Barricade system
Players find scrap out in the world that lets them **place barricades over door openings**,
or **repair already-broken doors**. Gives players something to scavenge for and leans into
the game's existing resource-management / scarcity loop. Co-op angle: shared defensive prep —
one player scavenges scrap while the other holds a position.

- Ties into the existing door/`InteractionObject` world-state sync (see `Sync/WorldSync.cs`) —
  a barricade is arguably just another synced object state on a door GUID.
- Open questions: scrap as a new item vs. reuse an existing one; barricade HP / enemies
  breaking through; placement UI in the no-HUD aesthetic.

### Hauntings
Players who wander **off on their own** randomly encounter an enemy that **screams and then
sprints at them — usually while their back is turned**. When the enemy reaches the player it
**disappears into dust/ash** (a fake-out scare, not a real kill). Punishes splitting up and
restores horror tension that co-op naturally erodes (you're not alone → less scary), so this
deliberately targets the "preserve the fear" goal in `docs/project-background.md` §2.

- Trigger condition: player beyond some distance from every teammate for some time.
- Host-authoritative spawn; the phantom is cosmetic (no damage) — despawn-on-reach with an
  ash/dust VFX. Could reuse a rigged enemy prefab (we already clone `NPC_Soldier_Pistol` for
  avatars — see memory `remote-player-model`).
- Open questions: cooldown / frequency so it stays rare and scary; audio cue; whether it can
  ever be a *real* enemy to keep players honest.

### Proximity VOIP (with environmental reverb)  — **buildable NOW (does not need Mono)**
Real-time in-game voice chat with **3D proximity falloff** (teammates get louder as they
approach, pan with direction) and **environmental "echo"** — voices reverberate down concrete
corridors, cellars, and stairwells. Leans hard into the horror aesthetic and pairs with the
isolation/Hauntings ideas (hearing a muffled teammate through a wall, losing them as they walk
off into the dark).

**Effort estimate: ~3–4 focused days for solid proximity voice + reverb; +1–2 days for wall
occlusion.** It's cheaper than it sounds because we already own the hard substrate.

- **Reference:** SkyCoop Reborn's `SkyCoopClient/ClientVoice.cs` (~480 lines) +
  `SkyCoopServer/ServerVoice.cs` (~211). Read those first — this is mostly a *port*.
- **Pipeline:** mic → `NAudio` capture → `OpenVoiceSharp` (Opus encode + noise suppression) →
  LiteNetLib (unreliable/sequenced) → jitter buffer → streaming `AudioClip` → Unity
  `AudioSource` **on the peer's doll** with `spatialBlend=1` + min/max distance. Proximity
  falloff is then **free** (Unity's spatializer does it).
- **Already have:** LiteNetLib transport (`Net/NetNode`, `CoopNet`), per-peer dolls to attach
  the `AudioSource` to, main-thread marshaling, packet dispatch. Voice is just a new
  `PacketType.Voice` on the connection we already have (no separate voice server/port like
  SkyCoop used).
- **To add:** capture+encode (~1d), voice packet send/recv (~0.5d), playback+3D source (~1d),
  push-to-talk / VAD / mic-select / volume — port SkyCoop's (~1d), jitter-buffer tuning (~0.5–1d).
- **"Echo" is a gift from Unity, not netcode:** because voice plays through a real world-
  positioned `AudioSource`, attach `AudioEchoFilter` / `AudioReverbFilter` or drop
  `AudioReverbZone`s per area — environmental reverb for ~an hour of work. **Occlusion**
  (walls muffle voice) is the one non-free extra: raycast speaker→listener and drive an
  `AudioLowPassFilter` cutoff by how blocked they are (~1–2d, high horror value).
- **Why buildable now:** NAudio/OpenVoiceSharp are pure managed libs running in our mod domain
  (not IL2CPP-converted); the `AudioSource`/filter components are stock Unity we add via interop
  exactly like we already add doll components. **Unlike the other ideas here, this doesn't wait
  for Mono.**
- **Hard bits / risks:** latency budget (capture frame + jitter buffer + RTT; aim ~100–200 ms
  mouth-to-ear — jitter buffer depth is make-or-break); `OpenVoiceSharp`/`NAudio` behaving under
  Il2CppInterop — **do a 1-hour spike (capture→encode→decode→local playback) before committing**;
  mic device edge cases (no mic / device change). Never play back your own mic (feedback).
- Bandwidth is a non-issue: Opus mono ~16–24 kbps/speaker. When we move to Steam P2P relay, voice
  rides the same transport (see `docs/steam-p2p-design.md`).
