# SkyCoop reference (The Long Dark co-op mod)

> Moved here from the old project notes on 2026-12-18.
> Section numbers below (§N) refer to the layout of the old project notes; see `docs/project-background.md` for the other old sections.

## Our reference project: SkyCoop (`C:\dev\SkyCoop`)

> **Update 2026-12-18:** Reborn is no longer "not yet playable" — it shipped **1.0.0 on 2026-11-05**
> (README: TLD 2.60+, *Playable*) and gained ~8k lines Aug→Nov 2026 (animals sync, containers/buildings by
> GUID, save hook for dupes, offline-time decay, water sources, weather/sleep hooks, voice). Treat
> **Reborn as the primary reference**; use BeforeTFTFT only for what Reborn lacks: Steam P2P relay
> (`SteamConnect.cs`), `MPSaveManager.cs`, `ModsValidation.cs`. Run `git -C C:\dev\SkyCoop fetch` before reading.
> Neither branch helps with our Unity 6000.3 Harmony/value-box crash (TLD is on an older Unity).


This is the single most valuable asset we have. **SkyCoop is a co-op multiplayer mod
for *The Long Dark*** (another Unity singleplayer survival game), authored by Filigrani.
It solves almost every hard problem we're about to face. It's checked out as an
additional working directory — **read it, mine it, adapt its patterns.** (See
`C:\dev\SkyCoop\LICENSE`; we borrow *techniques and architecture*, and must respect its
license terms if we copy code.)

### Two branches — use both, but Reborn is closer to us

The working tree is on **`BeforeTFTFT`**, but `origin/Reborn` is fetched locally too.
They serve different purposes for us:

| Branch | Targets | Toolchain | Value to us |
|--------|---------|-----------|-------------|
| **BeforeTFTFT** | TLD 2.01–2.02 (older Unity/IL2CPP) | old MelonLoader 0.5.x, **Unhollower**, `net472`, hand-rolled UDP | **Proven, playable.** The reference for *how a technique actually works end-to-end.* |
| **Reborn** | TLD 2.04+ (newest game/Unity), "latest MelonLoader" | **modern**: SDK-style `net6.0`, **Il2CppInterop**, NuGet packages, **LiteNetLib** netcode | **Closest to our stack** (Unity 6 IL2CPP + modern ML). The reference for *architecture & project structure.* In development, **not yet playable** — so treat as a design template, not battle-tested code. |

**Practical rule:** copy **Reborn's structure and tooling** (it matches Unity 6 / modern
MelonLoader), and cross-reference **BeforeTFTFT** when you need a proven, complete
implementation of a specific feature. Read a Reborn file offline with
`git -C C:\dev\SkyCoop show origin/Reborn:<path>` (e.g.
`origin/Reborn:SkyCoopClient/SkyCoopClient.csproj`).

**What Reborn modernized (adopt these):**
- **SDK-style `net6.0` `.csproj`** with `PackageReference`s — the modern MelonLoader
  form (see `SkyCoopClient/SkyCoopClient.csproj`). Il2Cpp interop assemblies come from a
  NuGet package (`Waltz.Modding.TLD.Il2CppAssemblies...` for TLD; we'll use our own
  loader-generated set for Iron Blight — there's no such package for a 0-day game).
- **Netcode = [LiteNetLib](https://github.com/RevenantX/LiteNetLib)** (reliable-UDP
  library) instead of the hand-rolled Tom-Weiland UDP stack. Robust, channels,
  sequencing — a much better foundation. **Strongly consider this for IronBlight-MP.**
- **[Mono.Nat](https://github.com/alanmcgovern/Mono.Nat) UPnP** auto port-forwarding
  (`SkyCoopServer/NetworkHelper.cs`) to reduce direct-connect friction. NB: Reborn
  connects by **direct IP:port**; its Steam rich-presence "Join Game" (`+connect`) hook
  is **WIP/commented out** (`RichPresenceManager.cs`). The *proven* zero-config Steam
  P2P relay is in **BeforeTFTFT's `SteamConnect.cs`**, not Reborn — see
  `docs/research-2026-08-24.md` §4 for the connectivity design.
- **Voice chat** via `OpenVoiceSharp` (`ClientVoice.cs` / `ServerVoice.cs`) — proof it's
  achievable if we want it later.
- **Clean client/server split**: `SkyCoopClient` references `SkyCoopServer` as a project
  (dedicated-server code is shared by reference, not the file-copy `PostBuildEvent` hack
  BeforeTFTFT used).
- **Modular organization**: per-system `Hooks/*.cs` (CraftingHook, FireHook, SleepHook,
  WeatherHook, …) and `*Sync.cs` / `*Manager.cs` files instead of one monolithic
  `Patches.cs`. Adopt this — our `Patches/` and `Sync/` folders mirror it.

### What SkyCoop proves is possible & how it's built (BeforeTFTFT unless noted)
- **Loader:** [MelonLoader](https://melonwiki.xyz/) mod (`MyMod : MelonMod` in
  `MyModMain.cs`), built as a .NET Framework 4.7.2 class library.
- **Game hooking:** [Harmony](https://harmony.pardeike.net/) patches — see the
  enormous `Patches.cs`. This is how singleplayer game methods are intercepted to
  inject multiplayer behavior.
- **Netcode:** a **custom UDP client/server stack** (the `GameServer` namespace:
  `Server.cs`, `Client.cs`, `Packet.cs`, `ServerSend.cs`, `ServerHandle.cs`,
  `ClientHandle.cs`, `ThreadManager.cs`), based on Tom Weiland's "building a
  multiplayer game" tutorial series. Authoritative-host model: one player hosts,
  others are clients.
- **Steam transport:** `SteamConnect.cs` uses **Steamworks.NET** for lobbies, rich-
  presence "join game," and **P2P packet relay** — this is the "connect via Steam
  with no port forwarding" magic. The stack can run over raw UDP *or* Steam P2P
  (`Server.UsingSteamWorks`).
- **Packet protocol:** `ServerPackets` / `ClientPackets` enums + a
  `Dictionary<int, PacketHandler>` dispatch table. Each synced concept (position,
  animation, weather, time, animals, containers, shooting, chat, ...) is a packet type.
- **Main-thread marshaling:** `ThreadManager.ExecuteOnMainThread(...)` — Unity API
  calls must happen on the main thread; network callbacks arrive on other threads.
  **This pattern is mandatory for any Unity mod doing networking.**
- **Public mod API:** `API.cs` exposes a host/client state machine + custom event
  channel so other mods can send data over the same connection.
- **Mod parity enforcement:** `ModsValidation.cs` SHA-256 hashes every loaded mod so
  host and clients can verify they're running the same code (prevents desync/cheating).
- **Save sync:** `MPSaveManager.cs` manages multiplayer save state.
- **Dedicated server:** the same gameplay files compile into a standalone headless
  server via `DEDICATED` / `DEDICATED_LINUX` compile constants (see `.csproj`
  post-build events that copy shared files into a separate server project).
- **Custom assets:** player models/clothing shipped via Unity AssetBundles +
  ModComponent/AssetLoader (ds5678/WulfMarius).

### How to use SkyCoop while working here
When you need to implement feature X (say, syncing enemy positions), **first grep
SkyCoop for how it did the analogous thing** (animal sync) and adapt. Do not blindly
copy TLD-specific game class names — Iron Blight's `Assembly-CSharp` types are
different — but the *shape* of the solution transfers almost 1:1.
