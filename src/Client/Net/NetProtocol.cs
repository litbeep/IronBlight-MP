namespace IronBlightMP.Net
{
    /// <summary>Wire protocol constants and packet ids for IronBlight-MP.</summary>
    internal static class NetProtocol
    {
        /// <summary>Connection key — clients must present this to be accepted (also a coarse
        /// version gate: bump it on breaking protocol changes so mismatched builds bounce).</summary>
        public const string Key = "ironblight-mp/55";

        /// <summary>Default listen/connect port for direct LiteNetLib connections.</summary>
        public const int DefaultPort = 47600;
    }

    /// <summary>
    /// Packet ids (first byte of every message). Host-authoritative model: some flow
    /// host→client, some client→host. Keep values stable; append new ones at the end.
    /// The real co-op packets (player transform, NPC state, world state…) come from
    /// docs/coop-sync-design.md and get added here as we build each feature.
    /// </summary>
    internal enum PacketType : byte
    {
        Welcome = 1,       // host → client: assigned player id + greeting
        HandshakeAck = 2,  // client → host: acknowledges Welcome
        Ping = 3,          // either → other: liveness probe carrying a timestamp
        Pong = 4,          // reply to Ping, echoing the timestamp
        PlayerShot = 5,    // client → host: "I fired" (shotCount, aiming) — first real sync
        PlayerTransform = 6, // either → other: player world pos (x,y,z) + yaw, ~20 Hz
        ObjectState = 7,     // either → other: interactive world object changed (guid, kind, state)
        NpcTransform = 8,    // OBSOLETE since protocol /8 (replaced by NpcSnapshot + NpcRoster); id kept so it is never reused
        DebugSpawnRequest = 9, // client → host: request enemy spawn at position
        DebugKillRequest = 10,  // client → host: request killing nearest enemy to position
        PlayerDamage = 11,      // host → client: apply damage to remote player
        NpcDamage = 12,         // client → host: "I hit this enemy" (spawner GUID, amount)
        PlayerDowned = 13,      // either → other: local player entered/left the downed state (bool)
        PlayerRevive = 14,      // reviver → downed: "you are revived"
        ItemPickup = 15,        // either → other: a world loot item was taken (ObjectStateSave GUID, sourceKey, world round; host relays except origin)
        PlayerScene = 16,       // either → other: scene (string) + ack (int). Host → client: the HOST's authoritative scene (load end, 3 s heartbeat, refusal), sent per peer, ack = last LevelLoadBegin seq of that client the host processed. Client → host: my scene, ack 0
        Cutscene = 17,          // either → other: cutscene play(0)/stop(1) — shared story beats
        PlayerName = 18,        // either → other: sender's display name (Steam name), exchanged at handshake
        PlayerLeave = 19,       // either → other: "I'm leaving" — instant clean-disconnect notice
        SurfaceDecal = 20,      // either → other: bullet hole decal (surfaceType, pos, normal, holeSize)
        WallBloodDecal = 21,    // either → other: wall blood splatter decal (pos, normal)
        ExplosionDecal = 22,    // either → other: explosion decal (pos, rot)
        CasingEjection = 23,    // either → other: weapon casing ejected (casingType, pos, rot, vel, angVel)
        MagazineEjection = 24,  // either → other: weapon magazine dropped (isExtended, pos, rot, vel)
        FlashlightState = 25,   // either → other: flashlight on/off + beam intensity (flicker) (on, intensity, sourceKey)
        SaveBlobBegin = 26,     // host → client: start of a chunked host-save transfer (id, packed bytes, sha256, scene, unpacked bytes)
        SaveBlobChunk = 27,     // host → client: one chunk of the packed (Deflate) save (id, index, bytes)
        LoadBegin = 28,         // host → client: coordinated load starting (loadId, sha256, scene, catchUp, worldId, newCampaign: its id, "" = load the save)
        LoadRequest = 29,       // client → host: "load / pull me in" (reason 0 = catch-up, 1 = reload)
        LoadReady = 30,         // client → host: scene initialised after a coordinated load (loadId)
        LoadRelease = 31,       // host → client: both ready, unfreeze (loadId)
        GameOver = 32,          // host → client: both down in Iron Man mode — no reload
        LoadDeny = 33,          // host → client: can't honour a LoadRequest (reason text)
        LevelLoadBegin = 35,    // either → other: I just STARTED loading level <scene> (string) from <scene> (string), seq (int, the client's per-connection counter). Host: follow now. Client → host: honoured only when from == the host's scene (in-game transition), else refused and the client is pulled back
        WeaponState = 36,       // either → other: equipped weapon (id, flags, attachment bits, sourceKey); host relays
        FpAnim = 37,            // either → other: FP weapon animator sample (weapon id, sourceKey, per-animator/layer state hash + time); host relays
        InventoryState = 38,    // either → other: 3D inventory state (open/closed, root poses, node diffs, sourceKey); host relays
        NpcSnapshot = 39,       // host → clients, UNRELIABLE: batched enemy states (epoch, seq, hostMs, part, entries keyed by u16 roster id)
        NpcRoster = 40,         // host → clients, reliable: u16 id <-> spawner/object GUID (+ settled corpse data); re-sent on request and periodically
        NpcRosterReq = 41,      // client → host, reliable: "I met an unknown enemy id / epoch, send the roster"
        NpcDeath = 42,          // host → clients, reliable: enemy died (hostMs, death clip, root pos + full rotation, Die flags, killer's player id)
        NpcSettled = 43,        // host → clients, reliable: corpse came to rest (final root pose, animator state hash + normalized time)
        NpcStagger = 44,        // client → host, reliable: this client's hit staggers that enemy (guid, OnStagger's two bools)
        Gib = 45,               // either way: burst / blood effect / blood decal / chunk rest (Sync/GibSync.cs)
        BulletImpacts = 46,     // either → other: batched bullet impacts (kind, pos, rot) from ImpactSync; host relays
        Difficulty = 47,        // host → client, reliable: gameMode, modifier bits, and 9 Player difficulty/modifier flags (Sync/DifficultySync.cs)
        ReturnToLobby = 48,     // host → client, reliable, no payload: the host quit to the main menu; clients return to the lobby (CoopSession)
        KeyItemPickup = 49,     // either → other, reliable: a key/tool was picked up (guid, kind, value, name, sourceKey) (Sync/KeyItemSync.cs)
        KeyPoolDelta = 50,      // client → host, reliable: the client's owned key/tool set changed (token, seq, kind, value, delta; kind 1 key, 2 tool, 3 cassette, 4 tape save) (Sync/KeyItemSync.cs)
        KeyPoolState = 51,      // host → clients, reliable: the shared key/tool pool (hostSeq, per-client acks, kind/value/count entries)
        KeyPoolReq = 52,        // client → host, reliable, no payload: please send KeyPoolState
        // 53 and 54 were KeyUseReq/KeyUseResp (single-use key arbitration, removed in /20): reserved, never reuse.
        KeyHoldings = 55,       // client → host, reliable: the client's full key-item list (count, then kind, value, count each) (Sync/KeyItemSync.cs)
        KeyHolders = 56,        // host → clients, reliable: who holds which key item (count, then kind, value, holderKey, holderName each)
        KeyDrop = 57,           // host → one client, reliable: duplicates to remove, a teammate already carries them (count, then kind, value, count, holderName each)
        JournalPickup = 58,     // either → other, reliable: a journal page was picked up (guid or "", readable asset name, sourceKey) (Sync/JournalSync.cs)
        JournalSet = 59,        // either → other, reliable: full owned journal page list (count, then asset names); client → host, host → one/all clients
        WorldReplay = 60,       // host → one client, reliable, after a catch-up load: world changes since the host's last save (count, then type, key, kind, state each) (Sync/ChangeLog.cs)
        VisualReplay = 61,      // host → one client, reliable, after a catch-up load: chunk of the recorded decal/impact/gib-decal packets (chunkIndex, chunkCount, count, then each packet with length) (Sync/VisualHistory.cs)
        DebrisSnapshot = 62,    // host → one client, reliable, after a catch-up load: settled casings/magazines (chunkIndex, chunkCount, count, then kind, pos, rot each) (Sync/DebrisSnapshot.cs)
        CampaignInfo = 63,      // either -> other: campaign id ("?" = no campaign world)
        CutsceneTime = 34,    // host → client: ~1 Hz cutscene timeline heartbeat (name, idx, elapsed, timeScale) for catch-up/drift correction
        ElevatorRequest = 64, // client → host: carKey, fromFloorKey, toFloorKey (strings); a departure the host validates (Sync/ElevatorSync.cs)
        ElevatorState = 65,   // host → client: epoch, rev, phase, flags, carKey, floorKey, fromKey, elapsed (key /28)
        UnlockPickup = 66,    // either way, reliable: world round, guid, kind (1 attachment, 2 cure), value, name, sourceKey
        UnlockSet = 67,       // either way, reliable: world round, attachment count and values, cure count and values
        LootZoneRoll = 68,    // client to host, reliable: world round, zone key, count and rolled items
        LootZoneState = 69,   // host to client, reliable: count, then zone key, count and items for each used zone
        KillZone = 70,        // client to host, reliable: world round, position of the "kill zombies" zone the client entered (Sync/KillZoneSync.cs)
        ItemDrop = 71,        // either way, reliable: world round, count, then scene, item and ammo for each drop
        NpcLoot = 72,         // host → clients, reliable: epoch, enemy count, then enemy GUIDs and active loot entries
        BikeRequest = 73,       // client to host, reliable: world round, action, color, position, rotation (Sync/BikeSync.cs)
        BikeState = 74,         // host to clients, reliable: count, then color, rider and passenger player id (-1 none), position, rotation
        PlayTime = 75,          // host -> client, reliable: live playtime (-1 not in gameplay), ending scene ("" none), ending time (Sync/PlaytimeSync.cs)
        TankEvent = 76,         // host to clients, reliable: the host's last reload round, kind, position, then sound name and range flag, slow duration, or group on/off
        EnemyGroups = 77,       // either way, reliable: world (host: its last reload; client: its round), count and group keys; host lists active groups, client requests activation
        Noise = 78,             // client to host, reliable: world round, position, radius, multiplier
        PlayerSound = 79,       // either direction, reliable: sound id, op, pitch, volume, source key
        PlayerCallOut = 80,     // either to other, reliable, no payload: the sender is downed and calls for help
        MapReveal = 81,         // either way, reliable: op, scene, then newly explored map cells as runs, or nothing (HELLO: send me yours); host relays cells (Sync/MapSync.cs)
        SavePoint = 82,         // client to host, reliable: world round, key of the save trigger the client reached (Sync/SavePointSync.cs)
        PlayerColor = 83,       // client to host, reliable: the map color it wants; host to clients: count, then player id and color of everybody (Sync/PlayerColors.cs)
    }
}
