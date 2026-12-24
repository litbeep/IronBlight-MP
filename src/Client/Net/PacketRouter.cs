using System;
using LiteNetLib.Utils;
using MelonLoader;

namespace IronBlightMP.Net
{
    /// <summary>
    /// Transport-agnostic packet dispatch. Both the LiteNetLib transport (<see cref="NetNode"/>) and
    /// the Steam P2P transport feed received bytes here as a <see cref="NetDataReader"/>. Replies go
    /// back through the <paramref name="reply"/> delegate (reliable/unreliable), so this code has no
    /// dependency on which transport delivered the packet.
    /// </summary>
    internal static class PacketRouter
    {
        /// <param name="peerId">stable id of the sending peer (avatar key etc.)</param>
        /// <param name="isHost">whether WE are the authoritative host</param>
        /// <param name="reply">send a packet back to the source peer; bool = reliable</param>
        public static void Route(int peerId, bool isHost, NetDataReader reader,
                                 Action<NetDataWriter, bool> reply, Action<string> log)
        {
            var type = (PacketType)reader.GetByte();
            if (!isHost) CoopNet.NoteHostPacket();
            Dispatch(type, peerId, isHost, reader, reply, log);
        }

        /// <summary>Feed one recorded raw packet (type byte first) through the normal handlers as if the host had just sent it.</summary>
        internal static void DispatchFromHost(byte[] data)
        {
            var reader = new NetDataReader(data);
            var type = (PacketType)reader.GetByte();
            Dispatch(type, 0, false, reader, (w, reliable) => { }, s => { });
        }

        private static bool IsCampaignGated(PacketType t) =>
            t == PacketType.JournalPickup || t == PacketType.JournalSet || t == PacketType.KeyItemPickup || t == PacketType.KeyPoolDelta
            || t == PacketType.UnlockPickup || t == PacketType.UnlockSet
            || t == PacketType.KeyPoolReq || t == PacketType.KeyPoolState || t == PacketType.KeyHoldings || t == PacketType.KeyHolders
            || t == PacketType.KeyDrop || t == PacketType.ItemPickup   // ItemPickup hides by guid with no scene check
            || t == PacketType.ElevatorRequest || t == PacketType.ElevatorState
            || t == PacketType.LootZoneRoll || t == PacketType.LootZoneState
            || t == PacketType.KillZone || t == PacketType.ItemDrop
            || t == PacketType.BikeRequest || t == PacketType.BikeState
            || t == PacketType.MapReveal || t == PacketType.SavePoint;

        private static void Dispatch(PacketType type, int peerId, bool isHost, NetDataReader reader,
                                     Action<NetDataWriter, bool> reply, Action<string> log)
        {
            if (CoopNet.IsRejected(isHost, peerId)) return;   // handshake rejected: nothing from this source is processed (the message is already consumed)
            if (type != PacketType.Welcome && type != PacketType.HandshakeAck && !CoopNet.IsVerified(isHost, peerId))
            {   // no passed key check yet from this source: only the handshake itself is processed
                CoopNet.NoteUnverifiedDrop(isHost, peerId, type);
                return;
            }
            // The teammate stands in another campaign's world: their journal / key-item state must not leak into ours.
            if (IsCampaignGated(type) && !Sync.SaveSync.CampaignMatch) { Sync.SaveSync.NoteGateDrop(type.ToString()); return; }
            switch (type)
            {
                case PacketType.Welcome:
                {
                    int myId = reader.GetInt();
                    string greeting = reader.GetString();
                    if (!isHost && greeting != NetProtocol.Key)
                    {   // old or different build: the host greets with its protocol key
                        MelonLogger.Error($"[net] version mismatch (host '{greeting}', ours '{NetProtocol.Key}') - leaving the session");
                        Sync.CoopMessages.Push("Version mismatch: the host runs a different build of the mod");
                        CoopNet.RequestLeave();
                        break;
                    }
                    if (!isHost) { CoopNet.SetMyPlayerId(myId); CoopNet.MarkVerified(false, peerId); }
                    log($"got Welcome (myPlayerId={myId}, '{greeting}') — sending Ack");
                    var w = new NetDataWriter();
                    w.Put((byte)PacketType.HandshakeAck);
                    w.Put(NetProtocol.Key);
                    reply(w, true);
                    SendMyName(reply);            // tell the host our display name
                    if (Sync.SaveSync.Disabled) { MelonLogger.Msg("[net] save sync disabled here: telling the host the campaign gate is off"); CoopNet.SendCampaignInfo("*"); }
                    Sync.SceneSync.OnConnected(peerId);
                    if (!isHost) Sync.PlayerColors.OnWelcome();
                    Sync.SaveSync.OnWelcome();    // client: redirect saves into the per-host mod folder
                    break;
                }
                case PacketType.HandshakeAck:
                {
                    string msg = reader.GetString();
                    if (msg != NetProtocol.Key)
                    {
                        MelonLogger.Error($"[net] peer {peerId} version mismatch (client '{msg}', ours '{NetProtocol.Key}') - disconnecting it");
                        CoopNet.KickPeer(peerId);
                        break;
                    }
                    if (isHost) CoopNet.MarkVerified(true, peerId);
                    log($"got HandshakeAck ('{msg}') — HANDSHAKE COMPLETE");
                    SendMyName(reply);            // tell the client our display name
                    if (Sync.SaveSync.Disabled) { MelonLogger.Msg("[net] save sync disabled here: telling the client the campaign gate is off"); CoopNet.SendCampaignInfo("*"); }
                    Sync.SaveSync.SendCampaign(); // before the join push: the client gates its live sync on this
                    Sync.SceneSync.OnConnected(peerId);
                    Sync.DifficultySync.HostSend();   // host: push difficulty/modifiers before catch-up LoadBegin
                    Sync.PlaytimeSync.HostSend();
                    if (isHost) Sync.PlayerColors.HostOnPeerJoined(peerId);
                    Sync.SaveSync.HostOnPeerJoined(); // host: push our save + pull the client into our world
                    break;
                }
                case PacketType.CampaignInfo:
                {
                    string camp = reader.GetString();
                    Sync.SaveSync.OnCampaignInfo(camp == "?" ? null : camp);
                    break;
                }
                case PacketType.PlayerName:
                {
                    string name = reader.GetString();
                    Sync.PlayerSync.SetPeerName(peerId, name);
                    break;
                }
                case PacketType.PlayerLeave:
                {
                    if (isHost) Sync.KeyItemSync.HostOnPeerLeft(peerId);   // before RemovePeer: the name is still known
                    if (isHost) Sync.BikeSync.HostOnPeerLeft(peerId);
                    if (isHost) Sync.PlayerColors.HostOnPeerLeft(peerId);
                    Sync.PlayerSync.RemovePeer(peerId);   // instant, no heartbeat-timeout wait
                    if (!isHost && peerId == 0) { CoopSession.OnHostLeft(); CoopNet.HostLeft(); CoopNet.ResetMyPlayerId(); Sync.EnemySync.OnDisconnected(); }   // Steam has no other notice of a host that quit
                    break;
                }
                case PacketType.Ping:
                {
                    long stamp = reader.GetLong();
                    var w = new NetDataWriter();
                    w.Put((byte)PacketType.Pong);
                    w.Put(stamp);
                    reply(w, false);
                    break;
                }
                case PacketType.Pong:
                {
                    long stamp = reader.GetLong();
                    long rttMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp;
                    if (rttMs > 500) log($"got Pong — round-trip {rttMs} ms");   // one every 2 s: only the slow ones
                    break;
                }
                case PacketType.PlayerShot:
                {
                    int shotCount = reader.GetInt();
                    bool aiming = reader.GetBool();
                    int shotSrc = reader.AvailableBytes >= 4 ? reader.GetInt() : -1;
                    // -1 = unset (0 is a valid peer key). The host never trusts a client-sent key.
                    int shotKey = (!isHost && shotSrc >= 0) ? shotSrc : peerId;
                    log($"REMOTE peer {shotKey} fired — shot #{shotCount} (aiming={aiming})");
                    Sync.PlayerSync.ShowMuzzleFlash(shotKey);
                    if (isHost) CoopNet.RelayShot(shotCount, aiming, shotKey, peerId);
                    break;
                }
                case PacketType.WeaponState:
                {
                    byte wid = reader.GetByte();
                    ushort wflags = reader.GetUShort();
                    byte wattach = reader.GetByte();
                    int wsrc = reader.AvailableBytes >= 4 ? reader.GetInt() : -1;
                    int wkey = (!isHost && wsrc >= 0) ? wsrc : peerId;
                    Sync.WeaponSync.ApplyRemote(wkey, wid, wflags, wattach);
                    if (isHost) CoopNet.SendWeaponState(wid, wflags, wattach, wkey, peerId);
                    break;
                }
                case PacketType.InventoryState:
                {
                    if (reader.AvailableBytes < 8) { log("truncated InventoryState header"); break; }
                    int isrc = reader.GetInt();
                    int ilen = reader.GetInt();
                    if (ilen < 0 || ilen > reader.AvailableBytes || ilen > 2 * 1024 * 1024)
                    {
                        log($"invalid InventoryState length {ilen} (avail={reader.AvailableBytes})");
                        break;
                    }
                    byte[] ibody = new byte[ilen];
                    if (ilen > 0) reader.GetBytes(ibody, ilen);
                    int ikey = (!isHost && isrc >= 0) ? isrc : peerId;
                    Sync.InventorySync.ApplyRemote(ikey, ibody);
                    if (isHost) CoopNet.SendInventory(ibody, ilen, ikey, peerId);
                    break;
                }
                case PacketType.FpAnim:
                {
                    byte fwid = reader.GetByte();
                    int fsrc = reader.GetInt();
                    int fkey = (!isHost && fsrc >= 0) ? fsrc : peerId;
                    var fa = Sync.FpAnimSync.Read(reader);
                    if (fa != null)
                    {
                        Sync.FpAnimSync.ApplyRemote(fkey, fwid, fa);
                        if (isHost) CoopNet.RelayFpAnim(fwid, fa, fkey, peerId);
                    }
                    break;
                }
                case PacketType.PlayerTransform:
                {
                    float x = reader.GetFloat(), y = reader.GetFloat(), z = reader.GetFloat();
                    float yaw = reader.GetFloat();
                    byte stance = reader.AvailableBytes >= 1 ? reader.GetByte() : (byte)0;
                    float pitch = reader.AvailableBytes >= 4 ? reader.GetFloat() : 0f;
                    Sync.BikePose? bike = null;
                    if ((stance & Sync.PlayerSync.StanceBike) != 0 && reader.AvailableBytes >= 31)
                    {
                        var b = new Sync.BikePose { Color = reader.GetByte() };
                        b.Euler = new UnityEngine.Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
                        b.Steer = reader.GetFloat();
                        b.Speed = reader.GetFloat();
                        b.Light = reader.GetFloat();
                        byte flags = reader.GetByte();
                        b.Pedalling = (flags & 1) != 0;
                        b.Braking = (flags & 2) != 0;
                        b.Crash = reader.GetByte();
                        b.Time = reader.GetFloat();
                        if (float.IsFinite(b.Euler.x + b.Euler.y + b.Euler.z + b.Steer + b.Speed + b.Light + b.Time)) bike = b;
                    }
                    Sync.PlayerSync.ApplyRemoteTransform(peerId, x, y, z, yaw, stance, pitch, bike);
                    break;
                }
                case PacketType.ObjectState:
                {
                    string guid = reader.GetString();
                    byte kind = reader.GetByte();
                    int state = reader.GetInt();
                    var worldKind = (Sync.WorldSync.Kind)kind;
                    if (worldKind == Sync.WorldSync.Kind.ButtonSet) break;   // only valid inside a WorldReplay
                    if (worldKind == Sync.WorldSync.Kind.BreakReq)
                    {
                        if (isHost) Sync.BreakableSync.ApplyRemote(guid, worldKind, state, peerId, replay: false);
                        break;
                    }
                    if (worldKind == Sync.WorldSync.Kind.SwitchReq || worldKind == Sync.WorldSync.Kind.MiscReq
                        || worldKind == Sync.WorldSync.Kind.PunchTaken)
                    {
                        if (isHost) Sync.WorldSync.HandleRequest(peerId, guid, kind);
                        break;
                    }
                    if (isHost && (worldKind == Sync.WorldSync.Kind.PuzzleSwitch || worldKind == Sync.WorldSync.Kind.Misc
                        || (worldKind >= Sync.WorldSync.Kind.SwitchOwn && worldKind <= Sync.WorldSync.Kind.MiscSet)
                        || worldKind == Sync.WorldSync.Kind.TriggerSet || worldKind == Sync.WorldSync.Kind.TriggerRun
                        || worldKind == Sync.WorldSync.Kind.BreakHit || worldKind == Sync.WorldSync.Kind.BreakSet
                        || worldKind == Sync.WorldSync.Kind.Pressure || worldKind == Sync.WorldSync.Kind.PunchCard)) break;
                    if (isHost)
                    {   // a client's change: part of the host world now, but not when it comes from another campaign's world
                        if (Sync.SaveSync.CampaignMatch) Sync.ChangeLog.RecordWorld(guid, kind, state, false);
                        else Sync.SaveSync.NoteGateDrop("ObjectState (not recorded)");
                        if ((worldKind == Sync.WorldSync.Kind.Trigger || worldKind == Sync.WorldSync.Kind.Broke) && Sync.SaveSync.CampaignMatch)
                            CoopNet.RelayObjectState(guid, kind, state, peerId);
                    }
                    Sync.WorldSync.ApplyRemote(guid, kind, state);
                    break;
                }
                case PacketType.WorldReplay: if (!isHost) Sync.ChangeLog.OnReplay(reader); break;
                case PacketType.DebrisSnapshot: if (!isHost) Sync.DebrisSnapshot.OnSnapshot(reader); break;
                case PacketType.VisualReplay: if (!isHost) Sync.VisualHistory.OnReplay(reader); break;
                case PacketType.NpcSnapshot: Sync.EnemySync.OnSnapshot(reader); break;
                case PacketType.NpcRoster: Sync.EnemySync.OnRoster(reader); break;
                case PacketType.NpcRosterReq: if (isHost) Sync.EnemySync.OnRosterRequest(); break;
                case PacketType.NpcDeath: Sync.EnemySync.OnDeath(reader); break;
                case PacketType.NpcLoot: Sync.EnemySync.OnLoot(reader); break;
                case PacketType.NpcSettled: Sync.EnemySync.OnSettled(reader); break;
                case PacketType.NpcStagger: Sync.EnemySync.OnStaggerRequest(reader); break;
                case PacketType.Gib: Sync.GibSync.OnPacket(reader, peerId, isHost); break;
                case PacketType.Difficulty: Sync.DifficultySync.OnPacket(reader, isHost); break;
                case PacketType.PlayTime: Sync.PlaytimeSync.OnPacket(reader, isHost); break;
                case PacketType.ReturnToLobby: if (!isHost) CoopSession.OnReturnToLobby(); break;
                case PacketType.DebugSpawnRequest:
                {
                    float x = reader.GetFloat(), y = reader.GetFloat(), z = reader.GetFloat();
                    if (isHost) Debugging.DebugHotkeys.SpawnEnemyNear(new UnityEngine.Vector3(x, y, z));
                    break;
                }
                case PacketType.DebugKillRequest:
                {
                    float x = reader.GetFloat(), y = reader.GetFloat(), z = reader.GetFloat();
                    if (isHost) Debugging.DebugHotkeys.KillEnemyNear(new UnityEngine.Vector3(x, y, z));
                    break;
                }
                case PacketType.PlayerDamage:
                {
                    float amount = reader.GetFloat();
                    int targetPeer = reader.AvailableBytes >= 4 ? reader.GetInt() : 0;
                    float sickness = reader.AvailableBytes >= 5 ? reader.GetFloat() : 0f;
                    int dmgFlags = reader.AvailableBytes >= 1 ? reader.GetByte() : 0;
                    if (isHost)
                    {
                        if (targetPeer == 0)
                        {
                            if (Il2Cpp.Player.instance != null) Il2Cpp.Player.instance.TakeDamage(amount);
                        }
                        else
                        {
                            // Forward damage (and sickness + flags) to the intended client peer
                            CoopNet.SendPlayerDamage(amount, targetPeer, sickness, dmgFlags);
                        }
                    }
                    else
                    {
                        Sync.EnemyDamageRx.Apply(amount, sickness, dmgFlags);
                    }
                    break;
                }
                case PacketType.BulletImpacts:
                {
                    if (reader.AvailableBytes < 5) break;
                    int impSrc = reader.GetInt();
                    byte impCount = reader.GetByte();
                    if (impCount == 0 || impCount > Sync.ImpactSync.MaxBatch) break;
                    int needed = impCount * (1 + 7 * 4);
                    if (reader.AvailableBytes < needed) break;
                    var entries = new Sync.ImpactSync.Entry[impCount];
                    for (int i = 0; i < impCount; i++)
                    {
                        byte kind = reader.GetByte();
                        float px = reader.GetFloat(), py = reader.GetFloat(), pz = reader.GetFloat();
                        float rx = reader.GetFloat(), ry = reader.GetFloat(), rz = reader.GetFloat(), rw = reader.GetFloat();
                        entries[i] = new Sync.ImpactSync.Entry
                        {
                            Kind = kind,
                            Pos = new UnityEngine.Vector3(px, py, pz),
                            Rot = new UnityEngine.Quaternion(rx, ry, rz, rw)
                        };
                    }
                    int impKey = (!isHost && impSrc >= 0) ? impSrc : peerId;
                    Sync.ImpactSync.ApplyRemoteImpacts(impKey, entries, impCount);
                    if (isHost)
                    {
                        CoopNet.SendBulletImpacts(entries, impKey, peerId);
                    }
                    break;
                }
                case PacketType.SurfaceDecal:
                {
                    byte surfaceType = reader.GetByte();
                    float px = reader.GetFloat(), py = reader.GetFloat(), pz = reader.GetFloat();
                    float nx = reader.GetFloat(), ny = reader.GetFloat(), nz = reader.GetFloat();
                    float sx = reader.GetFloat(), sy = reader.GetFloat(), sz = reader.GetFloat();
                    var pos = new UnityEngine.Vector3(px, py, pz);
                    var norm = new UnityEngine.Vector3(nx, ny, nz);
                    var size = new UnityEngine.Vector3(sx, sy, sz);
                    Sync.DecalSync.ApplyRemoteSurfaceDecal(surfaceType, pos, norm, size);
                    if (isHost)
                    {
                        CoopNet.SendSurfaceDecal(surfaceType, pos, norm, size, peerId);
                    }
                    break;
                }
                case PacketType.WallBloodDecal:
                {
                    float px = reader.GetFloat(), py = reader.GetFloat(), pz = reader.GetFloat();
                    float nx = reader.GetFloat(), ny = reader.GetFloat(), nz = reader.GetFloat();
                    var pos = new UnityEngine.Vector3(px, py, pz);
                    var norm = new UnityEngine.Vector3(nx, ny, nz);
                    Sync.DecalSync.ApplyRemoteWallBloodDecal(pos, norm);
                    if (isHost)
                    {
                        CoopNet.SendWallBloodDecal(pos, norm, peerId);
                    }
                    break;
                }
                case PacketType.ExplosionDecal:
                {
                    float px = reader.GetFloat(), py = reader.GetFloat(), pz = reader.GetFloat();
                    float rx = reader.GetFloat(), ry = reader.GetFloat(), rz = reader.GetFloat(), rw = reader.GetFloat();
                    var pos = new UnityEngine.Vector3(px, py, pz);
                    var rot = new UnityEngine.Quaternion(rx, ry, rz, rw);
                    Sync.DecalSync.ApplyRemoteExplosionDecal(pos, rot);
                    if (isHost)
                    {
                        CoopNet.SendExplosionDecal(pos, rot, peerId);
                    }
                    break;
                }
                case PacketType.CasingEjection:
                {
                    byte weaponId = reader.GetByte();
                    byte casingType = reader.GetByte();
                    float px = reader.GetFloat(), py = reader.GetFloat(), pz = reader.GetFloat();
                    float rx = reader.GetFloat(), ry = reader.GetFloat(), rz = reader.GetFloat(), rw = reader.GetFloat();
                    float vx = reader.GetFloat(), vy = reader.GetFloat(), vz = reader.GetFloat();
                    float avx = reader.GetFloat(), avy = reader.GetFloat(), avz = reader.GetFloat();
                    var pos = new UnityEngine.Vector3(px, py, pz);
                    var rot = new UnityEngine.Quaternion(rx, ry, rz, rw);
                    var vel = new UnityEngine.Vector3(vx, vy, vz);
                    var angVel = new UnityEngine.Vector3(avx, avy, avz);
                    int srcKey = reader.AvailableBytes >= 4 ? reader.GetInt() : 0;
                    // 0 = "direct sender"; resolve to the transport peer id so the spawn attaches
                    // to the shooter's avatar (correct for 2-player and for host<->client direct).
                    int routeKey = srcKey != 0 ? srcKey : peerId;
                    Sync.EjectionSync.ApplyRemoteCasing(routeKey, weaponId, casingType, pos, rot, vel, angVel);
                    if (isHost)
                    {
                        // Relay to the OTHER clients (never back to the origin peerId), stamping the
                        // origin's key so downstream clients can still identify the shooter.
                        CoopNet.SendCasingEjection(weaponId, casingType, pos, rot, vel, angVel, routeKey, peerId);
                    }
                    break;
                }
                case PacketType.MagazineEjection:
                {
                    byte magWeaponId = reader.GetByte();
                    bool isExtended = reader.GetBool();
                    float px = reader.GetFloat(), py = reader.GetFloat(), pz = reader.GetFloat();
                    float rx = reader.GetFloat(), ry = reader.GetFloat(), rz = reader.GetFloat(), rw = reader.GetFloat();
                    float vx = reader.GetFloat(), vy = reader.GetFloat(), vz = reader.GetFloat();
                    var pos = new UnityEngine.Vector3(px, py, pz);
                    var rot = new UnityEngine.Quaternion(rx, ry, rz, rw);
                    var vel = new UnityEngine.Vector3(vx, vy, vz);
                    int magSrcKey = reader.AvailableBytes >= 4 ? reader.GetInt() : 0;
                    int magRouteKey = magSrcKey != 0 ? magSrcKey : peerId;
                    Sync.EjectionSync.ApplyRemoteMagazine(magRouteKey, magWeaponId, isExtended, pos, rot, vel);
                    if (isHost)
                    {
                        CoopNet.SendMagazineEjection(magWeaponId, isExtended, pos, rot, vel, magRouteKey, peerId);
                    }
                    break;
                }
                case PacketType.FlashlightState:
                {
                    bool on = reader.GetBool();
                    float intensity = reader.GetFloat();
                    int flSrcKey = reader.AvailableBytes >= 4 ? reader.GetInt() : 0;
                    int flRouteKey = flSrcKey != 0 ? flSrcKey : peerId;
                    Sync.FlashlightSync.ApplyRemote(flRouteKey, on, intensity);
                    if (isHost)
                    {
                        CoopNet.SendFlashlight(on, intensity, flRouteKey, peerId);
                    }
                    break;
                }
                case PacketType.NpcDamage:
                {
                    string guid = reader.GetString();
                    float amount = reader.GetFloat();
                    if (isHost) Sync.EnemySync.ApplyRemoteDamage(guid, amount, (byte)CoopNet.AssignedPlayerId(peerId));
                    break;
                }
                case PacketType.PlayerDowned:
                {
                    bool downed = reader.GetBool();
                    Sync.ReviveSystem.ApplyRemoteDowned(downed);
                    break;
                }
                case PacketType.PlayerCallOut:
                {
                    Sync.ReviveSystem.OnCallOut();
                    break;
                }
                case PacketType.PlayerRevive:
                {
                    Sync.DownedState.Revive();
                    break;
                }
                case PacketType.ItemPickup:
                {
                    string guid = reader.GetString();
                    if (reader.AvailableBytes < 8) break;
                    int iSrc = reader.GetInt();
                    int world = reader.GetInt();
                    if (isHost && Sync.SaveSync.IsStaleClientWorld(world)) break;
                    int iRoute = iSrc != 0 ? iSrc : peerId;
                    Sync.LootSync.ApplyRemotePickup(guid, iRoute);
                    if (isHost)
                        CoopNet.SendItemPickup(guid, iRoute, peerId);
                    break;
                }
                case PacketType.KeyItemPickup:
                {
                    string kGuid = reader.GetString();
                    byte kKind = reader.GetByte();
                    int kValue = reader.GetInt();
                    string kName = reader.GetString();
                    int kSrc = reader.GetInt();
                    int kRoute = kSrc != 0 ? kSrc : peerId;
                    Sync.KeyItemSync.ApplyRemote(kRoute, kGuid, kKind, kValue, kName);
                    if (isHost)
                        CoopNet.SendKeyItemPickup(kGuid, kKind, kValue, kName, kRoute, peerId);
                    break;
                }
                case PacketType.JournalPickup:
                {
                    string jGuid = reader.GetString();
                    string jName = reader.GetString();
                    int jSrc = reader.GetInt();
                    int jRoute = jSrc != 0 ? jSrc : peerId;
                    Sync.JournalSync.ApplyRemote(jRoute, jGuid, jName);
                    if (isHost)
                        CoopNet.SendJournalPickup(jGuid, jName, jRoute, peerId);
                    break;
                }
                case PacketType.JournalSet:
                {
                    int jCount = reader.GetInt();
                    if (jCount < 0 || jCount > 512) break;
                    var jNames = new System.Collections.Generic.List<string>(jCount);
                    for (int i = 0; i < jCount; i++) jNames.Add(reader.GetString());
                    Sync.JournalSync.OnSet(peerId, jNames, fromHost: !isHost);
                    break;
                }
                case PacketType.UnlockPickup:
                {
                    int world = reader.GetInt();
                    string guid = reader.GetString();
                    byte kind = reader.GetByte();
                    int value = reader.GetInt();
                    string name = reader.GetString();
                    int source = reader.GetInt();
                    Sync.UnlockSync.OnPickup(world, isHost || source == 0 ? peerId : source, guid, kind, value, name,
                        exceptPeer: isHost ? peerId : -1);
                    break;
                }
                case PacketType.UnlockSet:
                {
                    int world = reader.GetInt();
                    int attachmentCount = reader.GetInt();
                    if (attachmentCount < 0 || attachmentCount > Sync.UnlockSync.MaxSetValues) break;
                    var attachments = new System.Collections.Generic.List<int>(attachmentCount);
                    for (int i = 0; i < attachmentCount; i++) attachments.Add(reader.GetInt());
                    int cureCount = reader.GetInt();
                    if (cureCount < 0 || cureCount > Sync.UnlockSync.MaxSetValues) break;
                    var cures = new System.Collections.Generic.List<int>(cureCount);
                    for (int i = 0; i < cureCount; i++) cures.Add(reader.GetInt());
                    Sync.UnlockSync.OnSet(world, peerId, attachments, cures, fromHost: !isHost);
                    break;
                }
                case PacketType.KeyPoolDelta:
                {
                    int dToken = reader.GetInt();
                    int dSeq = reader.GetInt();
                    byte dKind = reader.GetByte();
                    int dValue = reader.GetInt();
                    int dDelta = reader.GetInt();
                    if (isHost) Sync.KeyItemSync.OnPoolDelta(dToken, dSeq, dKind, dValue, dDelta);
                    break;
                }
                case PacketType.KeyPoolReq:
                {
                    if (isHost) Sync.KeyItemSync.OnPoolReq();
                    break;
                }
                case PacketType.KeyPoolState:
                {
                    if (!isHost) Sync.KeyItemSync.OnPoolState(reader);
                    break;
                }
                case PacketType.KeyHoldings:
                {
                    if (isHost) Sync.KeyItemSync.OnHoldings(peerId, reader);
                    break;
                }
                case PacketType.KeyHolders:
                {
                    if (!isHost) Sync.KeyItemSync.OnHolders(reader);
                    break;
                }
                case PacketType.KeyDrop:
                {
                    if (!isHost) Sync.KeyItemSync.OnDrop(reader);
                    break;
                }
                case PacketType.LevelLoadBegin:
                {
                    string scene = reader.GetString();
                    string from = reader.GetString();
                    int seq = reader.GetInt();
                    Sync.SceneSync.ApplyRemoteLevelLoad(scene, from, seq, peerId);
                    break;
                }
                case PacketType.PlayerScene:
                {
                    string scene = reader.GetString();
                    int ack = reader.GetInt();
                    Sync.SceneSync.ApplyRemoteScene(scene, ack);
                    break;
                }
                case PacketType.Cutscene:
                {
                    byte action = reader.GetByte();
                    int idx = reader.GetInt();
                    string name = reader.GetString();
                    Sync.CutsceneSync.ApplyRemote(action, idx, name);
                    break;
                }
                case PacketType.CutsceneTime:
                {
                    string name = reader.GetString(); int idx = reader.GetInt(); float el = reader.GetFloat(); float rate = reader.GetFloat();
                    if (!isHost) Sync.CutsceneSync.ApplyRemoteTime(name, idx, el, rate);
                    break;
                }
                case PacketType.SaveBlobBegin:
                {
                    int id = reader.GetInt(); int total = reader.GetInt(); string hash = reader.GetString(); string scene = reader.GetString(); int size = reader.GetInt();
                    if (!isHost) Sync.SaveSync.OnBlobBegin(id, total, hash, scene, size);
                    break;
                }
                case PacketType.SaveBlobChunk:
                {
                    int id = reader.GetInt(); int index = reader.GetInt(); byte[] data = reader.GetBytesWithLength();
                    if (!isHost) Sync.SaveSync.OnBlobChunk(id, index, data);
                    break;
                }
                case PacketType.LoadBegin:
                {
                    int id = reader.GetInt(); string hash = reader.GetString(); string scene = reader.GetString(); bool catchUp = reader.GetBool(); string world = reader.GetString(); string newCampaign = reader.GetString();
                    if (!isHost) Sync.SaveSync.OnLoadBegin(id, hash, scene, catchUp, world, newCampaign);
                    break;
                }
                case PacketType.LoadRequest:
                {
                    byte reason = reader.GetByte();
                    if (isHost) Sync.SaveSync.OnLoadRequest(reason);
                    break;
                }
                case PacketType.LoadReady:
                {
                    int id = reader.GetInt();
                    if (isHost) Sync.SaveSync.OnLoadReady(id, peerId);
                    break;
                }
                case PacketType.LoadRelease:
                {
                    int id = reader.GetInt();
                    if (!isHost) Sync.SaveSync.OnLoadRelease(id);
                    break;
                }
                case PacketType.GameOver:
                {
                    string why = reader.GetString();
                    if (!isHost) Sync.SaveSync.OnGameOver(why);
                    break;
                }
                case PacketType.ElevatorRequest: if (isHost) Sync.ElevatorSync.OnRequest(reader, peerId); break;
                case PacketType.ElevatorState: if (!isHost) Sync.ElevatorSync.OnState(reader); break;
                case PacketType.LootZoneRoll: if (isHost) Sync.LootZoneSync.OnRoll(reader, peerId); break;
                case PacketType.LootZoneState: if (!isHost) Sync.LootZoneSync.OnState(reader); break;
                case PacketType.ItemDrop: Sync.DropSync.OnPacket(reader, peerId, isHost); break;
                case PacketType.KillZone: if (isHost) Sync.KillZoneSync.OnRequest(reader); break;
                case PacketType.SavePoint: if (isHost) Sync.SavePointSync.OnReached(reader); break;
                case PacketType.BikeRequest: if (isHost) Sync.BikeSync.OnRequest(reader, peerId); break;
                case PacketType.BikeState: if (!isHost) Sync.BikeSync.OnState(reader); break;
                case PacketType.TankEvent: if (!isHost) Sync.TankSync.OnEvent(reader); break;
                case PacketType.EnemyGroups: Sync.EnemyGroupSync.OnPacket(reader, peerId, isHost); break;
                case PacketType.Noise: if (isHost) Sync.NoiseSync.OnPacket(reader); break;
                case PacketType.PlayerSound: Sync.PlayerSoundSync.OnPacket(reader, peerId, isHost); break;
                case PacketType.PlayerColor: Sync.PlayerColors.OnPacket(reader, peerId, isHost); break;
                case PacketType.MapReveal: Sync.MapSync.OnPacket(reader, peerId, isHost); break;
                case PacketType.LoadDeny:
                {
                    string why = reader.GetString();
                    if (!isHost) Sync.SaveSync.OnLoadDeny(why);
                    break;
                }
                default:
                    log($"unknown packet type {(byte)type}");
                    break;
            }
        }

        private static void SendMyName(Action<NetDataWriter, bool> reply)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.PlayerName);
            w.Put(Sync.PlayerSync.LocalPlayerName());
            reply(w, true);   // reliable — must arrive so join/leave notices can name the peer
        }
    }
}
