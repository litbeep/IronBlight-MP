# Steam P2P Transport — Design & Plan

> **Goal:** the north-star connectivity — invite a friend via Steam, they join, no IP / no port
> forwarding. Replace (or sit beside) the current localhost LiteNetLib transport with Steam relay
> P2P. Status 2026-08-25: **foundation proven** — Facepunch Steamworks is callable from
> our interop code; the transport + lobby/invite flow is the remaining build.

## What's proven

`SteamProbe.Log()` (in `src/Client/Net/SteamProbe.cs`) runs on init and logged:
`[steam] OK — name='litbeep' steamId=76561197994003140 appId=4001350`. So the game's Facepunch
Steamworks is initialized (AppID 4001350) and **reachable from our managed interop** under the
`Il2CppSteamworks.*` namespace. That was the biggest unknown. Everything below is engineering.

## API map (all under `Il2CppSteamworks`, interop DLL `Il2CppFacepunch.Steamworks.Win64.dll`)

- **Identity/init:** `SteamClient.IsValid`, `SteamClient.SteamId` (`SteamId` struct, `.Value` ulong),
  `SteamClient.Name`, `SteamClient.AppId`.
- **Transport (relay P2P):** `SteamNetworkingSockets`
  - host: `CreateRelaySocket<T>(int virtualPort)` where `T : SocketManager` — OR the non-generic
    overload taking a `SocketManager` instance + `ISocketManager`.
  - client: `ConnectRelay<T>(SteamId, int virtualPort)` where `T : ConnectionManager` — OR the
    non-generic `ConnectRelay(ConnectionManager, SteamId, int, IConnectionManager)`.
  - `SocketManager` (host side): virtual `OnConnecting/OnConnected/OnDisconnected(Connection, ConnectionInfo)`,
    `Receive(...)`, and an `OnMessage(Connection, NetIdentity, IntPtr data, int size, long recvTime, long msgNum, int channel)` to override for inbound bytes. Send via `Connection.SendMessage(...)`.
  - `ConnectionManager` (client side): virtual `OnConnected/OnDisconnected`, `OnMessage(IntPtr data, int size, ...)`,
    `Connection.SendMessage(...)`, and you must pump `Receive()`.
- **Lobbies:** `SteamMatchmaking.CreateLobbyAsync(int maxMembers)` (async), `JoinLobbyAsync(SteamId)`,
  lobby data set/get; `Data.Lobby` struct. Events are Facepunch static C# events
  (`SteamMatchmaking.OnLobbyCreated += ...`, `OnLobbyEntered`, `OnLobbyMemberJoined`, …).
- **Invites / join:** `SteamFriends.OpenGameInviteOverlay(lobbyId)` or rich presence `+connect`;
  the "friend clicked Join" callback is `SteamFriends.OnGameLobbyJoinRequested` (delivers a `Lobby`
  + host `SteamId`) — that's where the client calls `ConnectRelay(hostSteamId)`.
- Must call `SteamClient.RunCallbacks()` each frame (or ensure the game already does — it likely
  does; verify) so events/callbacks fire.

## Architecture

1. **Transport abstraction.** `NetNode` is currently hardcoded to LiteNetLib (`NetManager`,
   `NetPeer`, `NetDataWriter/Reader`). Introduce an `ITransport` seam: `StartHost()`, `Connect(target)`,
   `SendToServer(bytes, reliable)`, `SendToAll(bytes, reliable)`, `Poll()`, and an
   `OnData(peerId, bytes)` callback. Refactor the existing LiteNetLib code behind a `LiteNetTransport`,
   then add a `SteamP2PTransport`. `CoopNet` picks the transport by mode. Keep the packet layer
   (`PacketType`, the reader/writer dispatch in `OnReceive`) transport-agnostic — it already works on
   raw byte payloads, so this is mostly plumbing.
2. **SteamP2PTransport.** Needs custom IL2CPP subclasses of `SocketManager` and `ConnectionManager`
   with overridden `OnConnected`/`OnMessage`/`OnDisconnected`. In Il2CppInterop that means
   `ClassInjector.RegisterTypeInIl2Cpp<CoopSocketManager>()` (and the ConnectionManager) at init,
   then `CreateRelaySocket<CoopSocketManager>(0)` / `ConnectRelay<CoopConnectionManager>(hostId, 0)`.
   `OnMessage` gives `(IntPtr data, int size)` → marshal to `byte[]` (`Marshal.Copy`) → feed the
   existing packet dispatch. Send: `Connection.SendMessage(IntPtr, size, SendType.Reliable/Unreliable)`
   — marshal our `byte[]`/writer buffer to unmanaged. Pump `socketManager.Receive()` /
   `connectionManager.Receive()` each frame from `CoopNet.Poll()`.
3. **Lobby + invite flow.** Host: `CreateLobbyAsync`, set lobby joinable + store host SteamId in lobby
   data, `OpenGameInviteOverlay`. Client: `OnGameLobbyJoinRequested` → read host SteamId →
   `SteamP2PTransport.Connect(hostSteamId)`. The lobby is just discovery; the data channel is the
   relay socket.

## Incremental slices (each a commit)

- **A. Lobby create/join (solo-testable).** Create a lobby on host start, log its id; join by id.
  Wire `OnLobbyCreated`/`OnGameLobbyJoinRequested`. Verifiable with one account (create + inspect;
  join-request needs the overlay).
- **B. Transport abstraction.** Refactor LiteNetLib behind `ITransport`; no behavior change (regression-test
  the existing localhost two-instance flow still works).
- **C. SteamP2PTransport.** The `RegisterTypeInIl2Cpp` SocketManager/ConnectionManager + send/receive.
  **Needs a SECOND Steam account to test end-to-end.**
- **D. Invite flow + polish.** Overlay invite / rich-presence `+connect`, join-requested → connect,
  disconnect handling, fallbacks.

## Constraints / gotchas

- **Testing needs two DIFFERENT Steam accounts** (relay P2P can't loop to the same SteamId). The
  localhost two-instance setup (same account) that tests everything else CANNOT test the Steam
  connection — keep LiteNetLib as the dev/loopback transport, use Steam for real play.
- **Custom IL2CPP type injection** (`ClassInjector.RegisterTypeInIl2Cpp`) for the SocketManager/
  ConnectionManager subclasses is the trickiest interop step — virtual override marshaling, struct
  args (`ConnectionInfo`, `NetIdentity`), and `IntPtr`+size message marshaling. This is where SkyCoop's
  `SteamConnect.cs` (BeforeTFTFT, Steamworks.NET not Facepunch — different API but same shape) is the
  best cross-reference for the message-pump pattern.
- **Callbacks:** ensure `SteamClient.RunCallbacks()` runs each frame (check whether the game already
  pumps it; if so, don't double-pump — Facepunch throws if RunCallbacks is called re-entrantly).
- Facepunch **async** (`CreateLobbyAsync` returns `Task<Lobby?>`) and **static C# events** across
  Il2CppInterop can be fiddly; if Task/event interop misbehaves, fall back to the lower-level
  `SteamMatchmaking`/callback-struct API.
- Keep it **behind a mode flag** (`IBMP_MODE=steam` alongside host/client/loopback) so dev testing
  stays on LiteNetLib.

## UPDATE 2026-08-25 — ClassInjector wall, use the RAW API

Built the transport on the Facepunch **wrapper** (`SocketManager`/`ConnectionManager` subclasses via
`ClassInjector.RegisterTypeInIl2Cpp`, `CreateRelaySocket<T>`/`ConnectRelay<T>`). It **compiles and the
LiteNet path is unaffected**, but at runtime `RegisterTypeInIl2Cpp<CoopSocketManager>()` throws:
`Couldn't find System.Type for Il2Cpp type: Steamworks.Data.Connection`. Il2CppInterop can't resolve
the **struct** types (`Connection`/`NetIdentity`/`ConnectionInfo`) used in the overridden virtual
method signatures, so subclassing these Facepunch wrappers with overrides is unsupported.
`SteamTransport.EnsureRegistered()` now catches this and degrades gracefully (no crash; logs the
reason) so `IBMP_MODE=steamhost/steamclient` are inert rather than fatal.

**The fix — rewrite `SteamTransport` on the RAW `ISteamNetworkingSockets` API** (confirmed exposed):
- host: `CreateListenSocketP2P(virtualPort, 0, emptyOpts)` → `Socket`.
- client: build a `NetIdentity` from the host `SteamId`, `ConnectP2P(ref id, virtualPort, 0, emptyOpts)` → `Connection`.
- accept incoming (host): subscribe `SteamNetworkingSockets.OnConnectionStatusChanged` (Il2Cpp static
  event — convert the delegate via `DelegateSupport.ConvertDelegate`), and on state `Connecting` call
  `AcceptConnection(conn)`; or poll `GetConnectionInfo(conn, ref info)`.
- send: `SendMessageToConnection(conn, IntPtr pData, uint size, sendFlags, ref long)` — marshal our
  `byte[]` to unmanaged (pinned/`Marshal.AllocHGlobal`+`Copy`).
- receive: `ReceiveMessagesOnConnection(conn, IntPtr ppOutMessages, maxMessages)` — allocate an array
  of message pointers, read each `NetMsg` (data ptr + size), `Marshal.Copy` to `byte[]` → `PacketRouter.Route`,
  then release each message. This manual message-pump is the trickiest part; SkyCoop BeforeTFTFT
  `SteamConnect.cs` is the cross-reference for the pattern.
- get the interface instance via `SteamNetworkingSockets.Internal` (Facepunch exposes the raw
  `ISteamNetworkingSockets` there). No `ClassInjector` needed — everything is by handle + polling.

This is a focused rewrite of `SteamTransport.cs` only (the transport-agnostic CoopNet/PacketRouter/
modes are done and correct). Best done against the two-account setup to iterate on the message pump.

## Key files
`src/Client/Net/`: `CoopNet.cs` (orchestrator, mode select), `NetNode.cs` (→ refactor behind
ITransport), `NetProtocol.cs` (packet ids — unchanged), `SteamProbe.cs` (proof it's callable).
New: `ITransport.cs`, `SteamP2PTransport.cs`, `SteamLobby.cs`.
