using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AI;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// Host-authoritative enemy sync (docs/coop-sync-design.md §5). Only the HOST runs enemy AI; it
// broadcasts each NPC's transform + alive/dead keyed by the NPC's spawner GUID (NPC.spawner /
// NPCSpawner.GetGUID — a stable 1:1 id). CLIENTS suppress their own NPC AI (NPC.Update prefix),
// lazily spawn the matching NPC via its spawner on first sight, disable its NavMeshAgent, and
// drive its transform from the host. Death mirrors host→client.
//
// Slice 1: presence/movement/death mirroring host→client. Client-side damage reporting (so the
// client can hurt enemies) and animation-state sync come next.

namespace IronBlightMP.Sync
{
    internal static class EnemySync
    {
        private static readonly int HashDeathAnim = Animator.StringToHash("DeathAnim");

        private sealed class DeathEv
        {
            public double Ms; public byte Clip; public Vector3 Pos; public Quaternion Rot; public byte Flags; public float Health;   // 0 when learned from a settled corpse
        }
        private sealed class Corpse
        {
            public byte Clip; public Vector3 Pos; public Quaternion Rot; public int Hash; public float Norm; public byte Layer; public byte IdleAnim; public float Health;
        }

        private sealed class Mirror
        {
            public string Guid;
            public NPC Npc;
            public readonly SampleBuffer Buf = new SampleBuffer();
            public readonly AnimMirror Anim = new AnimMirror();
            // Host-authoritative state (latest batch). NaN / -1 / -2 = unknown: change nothing.
            public float Health = float.NaN;
            public int Alert = -1;          // 0 / 1
            public int Target = -2;         // -1 none, 0 host, 1+ client id
            // What the game had before we took the local copy over (recorded once by Hold), so it can be handed
            // back when the client is alone in a scene.
            public bool Held;
            public bool AgentWas, RbWas;
            // Nothing more to do for this guid for the rest of the scene: it is a settled corpse that matches the
            // host, or a corpse killed here while the host's copy lives (left alone).
            public bool Final;
            public DeathEv Death;           // host says it died (event received); played when the timeline reaches it
            public bool DieIssued;          // we ran the game's Die() (once, never retried) or the copy was already dead
            public Corpse Corpse;           // settled corpse pose from the host (settled event or roster)
            public double StateMs;           // host time of the health / alert / target values
            public double NextResolve;
            public int ResolveTries;
            public bool Applied, Executed;       // corpse pose applied / Die() already run by us (never twice)
            public double VerifyUntil, NextVerify; // the pose is re-asserted for a few seconds (NPC.Start may run Die() after us)
        }

        private static readonly bool EnemyHost_Verbose = System.Environment.GetEnvironmentVariable("IBMP_ENEMY_VERBOSE") == "1";
        private static readonly Dictionary<string, Mirror> _mirrors = new Dictionary<string, Mirror>();
        private static readonly Dictionary<int, Mirror> _byNpc = new Dictionary<int, Mirror>();      // NPC instance id -> mirror
        private static readonly Dictionary<int, byte> _forcedClip = new Dictionary<int, byte>();     // NPC instance id -> clip to impose after AnimateDeath
        private static readonly Dictionary<ushort, string> _byId = new Dictionary<ushort, string>();
        private static byte _epoch;
        private static bool _wasApart;
        private static bool _needRoster = true;
        private static double _lastRosterReq;
        private static float _lastSend;
        private const float SendInterval = 1f / 20f; // 20 Hz target; the real rate is bounded by the frame rate

        // client stats (bench: `enemystats`)
        public static long RxBatches, RxStale, RxNoEpoch, RxUnknownId, RxDeaths, RxSettled, RxRoster, RxEntries;
        public static string ClientStatsLine => $"rxBatches={RxBatches} stale={RxStale} unknownId={RxUnknownId} noEpoch={RxNoEpoch} entries={RxEntries} deaths={RxDeaths} settled={RxSettled} roster={RxRoster} " +
            $"delayMs={EnemyTimeline.DelayMs} offset={EnemyTimeline.AppliedOffset:F1} latencySteps={EnemyTimeline.LatencySteps} mirrors={_mirrors.Count}";

        private static readonly Dictionary<int, string> _spawnerGuidCache = new Dictionary<int, string>();

        /// <summary>
        /// Safely resolves a stable GUID for an NPCSpawner. Falls back to deterministic
        /// name + position if ObjectStateSave is missing or GetGUID() throws in vanilla.
        /// </summary>
        public static string GetSpawnerGuid(NPCSpawner spawner)
        {
            if (spawner == null) return null;
            int sid = 0;
            try { sid = spawner.GetInstanceID(); if (_spawnerGuidCache.TryGetValue(sid, out var cached)) return cached; } catch { }
            string result = null;
            try
            {
                var oss = spawner.objectStateSave
                       ?? spawner.GetComponent<ObjectStateSave>()
                       ?? spawner.GetComponentInParent<ObjectStateSave>()
                       ?? spawner.GetComponentInChildren<ObjectStateSave>(true);
                if (oss != null)
                {
                    string g = oss.GetGuid();
                    if (!string.IsNullOrEmpty(g)) result = g;
                }
                if (result == null)
                {
                    string guid = spawner.GetGUID();
                    if (!string.IsNullOrEmpty(guid)) result = guid;
                }
            }
            catch
            {
                // Ignore NRE from vanilla GetGUID() when objectStateSave is unassigned
            }
            if (result == null)
            {
                var t = spawner.transform;
                result = $"{spawner.gameObject.name}_{t.position.x:F1}_{t.position.y:F1}_{t.position.z:F1}";
            }
            if (sid != 0) _spawnerGuidCache[sid] = result;
            return result;
        }

        private static readonly Dictionary<int, string> _standaloneGuidCache = new Dictionary<int, string>();

        /// <summary>GUID for any NPC: its spawner's, else (wave / standalone NPCs, no spawner) its ObjectStateSave GUID.
        /// kind: 0 spawner NPC, 1 standalone.</summary>
        public static string GetNpcGuid(NPC npc, out byte kind)
        {
            kind = 0;
            if (npc == null) return null;
            try
            {
                if (npc.spawner != null) return GetSpawnerGuid(npc.spawner);
                kind = 1;
                int id = npc.GetInstanceID();
                if (_standaloneGuidCache.TryGetValue(id, out var g)) return g;
                var oss = npc.GetComponent<ObjectStateSave>() ?? npc.GetComponentInParent<ObjectStateSave>();
                g = oss != null ? oss.GetGuid() : null;
                if (string.IsNullOrEmpty(g)) g = null;
                _standaloneGuidCache[id] = g;
                return g;
            }
            catch { return null; }
        }

        // ---- Host: batched snapshots ----

        private static readonly HashSet<int> _sentThisTick = new HashSet<int>();
        private static readonly HashSet<string> _guidsThisTick = new HashSet<string>();

        public static void HostTick()
        {
            if (!CoopNet.IsHost) return;
            EnemyFacing.Correct();
            EnemyHost.SampleAnims();
            if (Time.time < _lastSend + SendInterval) return;
            // carry the remainder, so the average rate is the target even when frames are long (30 fps gives 20 Hz, not 15)
            _lastSend = Mathf.Max(_lastSend + SendInterval, Time.time - SendInterval);
            PlayerSync.AuditEnemyMasks();

            var mgr = NPCManager.instance;
            if (mgr == null) return;

            _sentThisTick.Clear(); _guidsThisTick.Clear();
            EnemyHost.BeginTick();
            try
            {
                // 1. Spawners list (catches both initial and dynamically spawned enemies)
                var spawners = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
                if (spawners != null)
                {
                    for (int i = 0; i < spawners.Count; i++)
                    {
                        var s = spawners[i];
                        if (s == null || s.npcInstance == null) continue;
                        var npc = s.npcInstance;
                        try
                        {
                            _sentThisTick.Add(npc.GetInstanceID());
                            string guid = GetSpawnerGuid(s);
                            if (string.IsNullOrEmpty(guid) || !_guidsThisTick.Add(guid)) continue;
                            EnemyHost.Add(npc, guid, 0, npc.GetIsDead() ? -1 : TargetPlayerId(npc));
                        }
                        catch (System.Exception e) { MelonLogger.Warning("[enemy] snapshot of one enemy threw: " + e.Message); }
                    }
                }

                // 2. npcs list (non-spawner / standalone NPCs, and any NPC whose spawner list entry is missing)
                var list = mgr.npcs;
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var npc = list[i];
                        if (npc == null || _sentThisTick.Contains(npc.GetInstanceID())) continue;
                        try
                        {
                            string guid = GetNpcGuid(npc, out byte kind);
                            if (string.IsNullOrEmpty(guid) || !_guidsThisTick.Add(guid)) continue;
                            EnemyHost.Add(npc, guid, kind, npc.GetIsDead() ? -1 : TargetPlayerId(npc));
                        }
                        catch (System.Exception e) { MelonLogger.Warning("[enemy] snapshot of one enemy threw: " + e.Message); }
                    }
                }
            }
            finally { EnemyHost.EndTick(); }
        }

        // Target as a player id: -1 none, 0 the host, 1+ the client's id from Welcome.
        private static int TargetPlayerId(NPC npc)
        {
            var t = npc.npcTarget;
            if (t == null) return -1;
            if (Player.instance != null && (t == Player.instance.transform || t.IsChildOf(Player.instance.transform))) return CoopNet.HostPlayerId;
            if (PlayerSync.TryGetAvatarPeer(t, out int peer)) return CoopNet.AssignedPlayerId(peer);
            return -1;
        }

        // ---- Client: packet handlers ----

        private static Mirror GetMirror(string guid)
        {
            if (!_mirrors.TryGetValue(guid, out var m)) { m = new Mirror { Guid = guid }; _mirrors[guid] = m; }
            return m;
        }

        private static void RequestRoster()
        {
            double now = HostClock.NowD;
            if (now - _lastRosterReq < 1000.0) return;
            _lastRosterReq = now;
            CoopNet.SendNpcRosterRequest();
        }

        private static Corpse ReadCorpse(LiteNetLib.Utils.NetDataReader r)
        {
            var c = new Corpse();
            c.Clip = r.GetByte();
            c.Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
            c.Rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
            c.Hash = r.GetInt(); c.Norm = r.GetFloat(); c.Layer = r.GetByte(); c.IdleAnim = r.GetByte(); c.Health = r.GetFloat();
            return c;
        }

        private static void NewEpoch(byte epoch)
        {
            _epoch = epoch; _byId.Clear(); EnemyTimeline.Reset();
            foreach (var mm in _mirrors.Values) { mm.Buf.Clear(); mm.StateMs = 0; mm.Anim.Clear(); }
        }

        public static void OnRoster(LiteNetLib.Utils.NetDataReader r)
        {
            if (!CoopNet.IsClient || Alone) return;
            RxRoster++;
            byte epoch = r.GetByte();
            GibSync.HostDifficulty = r.GetByte();
            if (epoch != _epoch) NewEpoch(epoch);
            int n = r.GetByte();
            for (int i = 0; i < n; i++)
            {
                ushort id = r.GetUShort(); string guid = r.GetString(); r.GetByte();
                byte missing = r.GetByte();               // burst parts
                byte life = r.GetByte();                 // 0 alive, 1 settled corpse, 2 dying
                Corpse c = life == 1 ? ReadCorpse(r) : null;
                _byId[id] = guid;
                var m = GetMirror(guid);
                if (life == 0 && m.Death != null) Respawned(m);
                if (missing != 0) GibSync.ApplyMissing(guid, ResolveNpc(guid, false), missing);
                if (c != null) { SetCorpse(m, c); if (m.Death == null) m.Death = new DeathEv { Ms = 0, Clip = c.Clip, Pos = c.Pos, Rot = c.Rot, Flags = 3 }; }
            }
        }

        // The host declared this enemy dead earlier and now lists it alive: its spawner made a new one. Follow that one;
        // the old corpse stays as it is.
        private static void Respawned(Mirror m)
        {
            var sp = FindSpawner(m.Guid);
            GibSync.Forget(m.Guid);
            NPC fresh = null;
            if (sp != null && (sp.npcInstance == null || sp.npcInstance.GetIsDead()))
            {
                try { fresh = SpawnAlive(sp); }
                catch (System.Exception e) { MelonLogger.Warning("[enemy] respawn mirror threw: " + e.Message); }
            }
            if (m.Npc != null) _byNpc.Remove(m.Npc.GetInstanceID());
            m.Npc = null; m.Death = null; m.Corpse = null;
            m.Final = m.DieIssued = m.Applied = m.Executed = m.Held = false;
            m.Health = float.NaN; m.Alert = -1; m.Target = -2; m.ResolveTries = 0; m.NextResolve = 0;
            m.Buf.Clear(); m.Anim.Clear(); m.StateMs = 0;
            if (fresh != null) { m.Npc = fresh; _byNpc[fresh.GetInstanceID()] = m; }
            MelonLogger.Msg($"[enemy] {m.Guid}: respawned on the host");
        }

        /// <summary>A new living NPC from a spawner whose last one died: Die() leaves the spawner marked dead.</summary>
        internal static NPC SpawnAlive(NPCSpawner sp)
        {
            sp.npcInstance = null; sp.isSpawned = false; sp.isStartDead = false;
            if (sp.npcHealth <= 0f) sp.npcHealth = 100f;
            var fresh = sp.SpawnNPC();
            if (fresh != null) { sp.npcInstance = fresh; sp.isSpawned = true; }
            return fresh;
        }

        public static void OnRosterRequest()
        {
            if (CoopNet.IsHost) { EnemyHost.WantFullRoster(); GibSync.ResendRested(); }
        }

        public static void OnSnapshot(LiteNetLib.Utils.NetDataReader r)
        {
            if (!CoopNet.IsClient || Alone) return;
            byte epoch = r.GetByte(); uint seq = r.GetUInt(); uint hostMs = r.GetUInt(); byte part = r.GetByte(); int count = r.GetByte();
            if (epoch != _epoch) { if (_epoch == 0) RxNoEpoch++; else RxUnknownId++; RequestRoster(); return; }
            double now = HostClock.NowD;
            if (!EnemyTimeline.OnBatch(hostMs, seq, part, now, out double ms)) { RxStale++; return; }
            RxBatches++;
            bool missing = false;
            for (int i = 0; i < count; i++)
            {
                if (r.AvailableBytes < 24) break;
                ushort id = r.GetUShort();
                float x = r.GetFloat(), y = r.GetFloat(), z = r.GetFloat();
                float yaw = r.GetUShort() * (360f / 65536f);
                float speed = r.GetUShort() / 1000f;
                byte flags = r.GetByte(); sbyte target = r.GetSByte(); float health = r.GetFloat();
                Quaternion rot = Quaternion.identity; bool hasRot = (flags & EnemyHost.FlagRot) != 0;
                if (hasRot && r.AvailableBytes < 16) break;
                if (hasRot) rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
                int extLen = 0;
                if ((flags & EnemyHost.FlagExt) != 0)
                {
                    if (r.AvailableBytes < 1) break;
                    extLen = r.GetByte();
                    if (r.AvailableBytes < extLen) break;
                }
                RxEntries++;
                if (!_byId.TryGetValue(id, out string guid)) { if (extLen > 0) r.SkipBytes(extLen); missing = true; continue; }
                var m = GetMirror(guid);
                if (m.Final) { if (extLen > 0) r.SkipBytes(extLen); continue; }
                var anim = extLen > 0 ? m.Anim.Read(r, extLen, ms) : default;
                m.Buf.Add(new EnemySample { Ms = ms, Pos = new Vector3(x, y, z), Yaw = yaw, Rot = rot, HasRot = hasRot, Speed = speed, Flags = flags, Anim = anim });
                if ((flags & EnemyHost.FlagDying) == 0 && ms >= m.StateMs)
                {
                    m.StateMs = ms;
                    m.Health = health; m.Alert = (flags & EnemyHost.FlagAlert) != 0 ? 1 : 0; m.Target = target;
                }
            }
            if (missing) { RxUnknownId++; RequestRoster(); }
        }

        public static void OnDeath(LiteNetLib.Utils.NetDataReader r)
        {
            if (!CoopNet.IsClient || Alone) return;
            RxDeaths++;
            byte epoch = r.GetByte(); ushort id = r.GetUShort(); string guid = r.GetString(); uint hostMs = r.GetUInt(); byte clip = r.GetByte();
            var pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
            var rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
            byte flags = r.GetByte(); float health = r.GetFloat();
            if (epoch != _epoch) NewEpoch(epoch);
            _byId[id] = guid;
            var m = GetMirror(guid);
            if (m.Death != null && m.Death.Ms > 0) return; // already known
            double ms = EnemyTimeline.HaveBatch ? EnemyTimeline.Unwrap(hostMs) : hostMs;
            m.Death = new DeathEv { Ms = ms, Clip = clip, Pos = pos, Rot = rot, Flags = flags, Health = health };
            // the death instant is the last sample of the live movement: the enemy dies exactly where its movement ended
            m.Buf.Add(new EnemySample { Ms = ms, Pos = pos, Yaw = rot.eulerAngles.y, Rot = rot, HasRot = true, Speed = 0f, Flags = EnemyHost.FlagDying | EnemyHost.FlagRot, Death = true });
        }

        // A new or changed final pose from the host: apply it (again).
        private static void SetCorpse(Mirror m, Corpse c)
        {
            var old = m.Corpse;
            m.Corpse = c;
            if (old != null && ((old.Pos - c.Pos).sqrMagnitude > 0.005f * 0.005f || Quaternion.Angle(old.Rot, c.Rot) > 0.5f || old.Layer != c.Layer || old.Health != c.Health))
            { m.Final = false; m.Applied = false; }
        }

        public static void OnSettled(LiteNetLib.Utils.NetDataReader r)
        {
            if (!CoopNet.IsClient || Alone) return;
            RxSettled++;
            byte epoch = r.GetByte(); ushort id = r.GetUShort(); string guid = r.GetString();
            var c = ReadCorpse(r);
            if (epoch != _epoch) NewEpoch(epoch);
            _byId[id] = guid;
            var m = GetMirror(guid);
            SetCorpse(m, c);
            if (m.Death == null) m.Death = new DeathEv { Ms = 0, Clip = c.Clip, Pos = c.Pos, Rot = c.Rot, Flags = 3 };
        }

        // ---- Client: play the timeline ----

        /// <summary>Move mirrored NPCs along the host timeline. Call every frame (client).</summary>
        /// <summary>Client: nothing drives the enemies right now (other scene, or no connection), so the game runs them.</summary>
        internal static bool Alone => SceneSync.Apart || !CoopNet.HasPeer;

        public static void UpdateMirrors()
        {
            if (!CoopNet.IsClient) return;
            if (Alone) { _wasApart = true; ReleaseMirrors(); return; } // alone in a scene: our own enemies run their own AI
            if (_wasApart)
            {
                _wasApart = false;
                EnemyTimeline.Reset(); _byId.Clear(); _epoch = 0;
                foreach (var mm in _mirrors.Values) { mm.Buf.Clear(); mm.Anim.Clear(); mm.StateMs = 0; }
                RequestRoster();
            }
            double now = HostClock.NowD;
            // a level where every enemy is a settled corpse sends no snapshots, so ask once
            if (_needRoster && CoopNet.HasPeer) { _needRoster = false; RequestRoster(); }
            bool valid = EnemyTimeline.Valid;
            double R = valid ? EnemyTimeline.RenderHostMs(now) : 0;
            foreach (var m in _mirrors.Values)
            {
                if (m.Final) continue;
                try { UpdateOne(m, now, R, valid); }
                catch (System.Exception e) { MelonLogger.Warning("[enemy] mirror update threw: " + e.Message); }
            }
        }

        private static readonly List<int> _gone = new List<int>();
        private static void PruneDestroyed()
        {
            _gone.Clear();
            foreach (var kv in _byNpc) if (kv.Value.Npc == null) _gone.Add(kv.Key);
            foreach (var k in _gone) _byNpc.Remove(k);
        }

        private static void UpdateOne(Mirror m, double now, double R, bool valid)
        {
            // 1. make sure we have the local copy
            if (m.Npc == null)
            {
                if (now < m.NextResolve) return;
                bool hostAlive = m.Death == null;
                if (hostAlive && m.Buf.S.Count == 0) return;
                m.NextResolve = now + 500.0;
                m.Npc = ResolveNpc(m.Guid, hostAlive);
                if (m.Npc == null)
                {
                    // dead on the host and no local copy (yet): the level may still be spawning it. Give up after ~2 min.
                    if (m.Death != null && ++m.ResolveTries > 240) m.Final = true;
                    return;
                }
                PruneDestroyed();
                _byNpc[m.Npc.GetInstanceID()] = m;
            }
            var npc = m.Npc;
            if (npc == null) { m.Npc = null; return; }   // destroyed under us

            if (m.Applied)
            {
                if (now >= m.VerifyUntil) { m.Final = true; return; }
                if (now < m.NextVerify) return;
                m.NextVerify = now + 250.0;
                ApplyCorpse(m);
                return;
            }

            bool localDead = npc.GetIsDead();

            // 2. a corpse here that was not made by the host's death event (start-dead, killed while alone)
            if (localDead && !m.DieIssued)
            {
                if (m.Corpse != null) { m.DieIssued = true; ApplyCorpse(m); return; }       // match the host's final pose
                if (m.Death != null) { m.DieIssued = true; PoseDeath(m, npc); return; }     // the settled event finishes the job
                if (m.Buf.S.Count > 0) { m.Final = true; m.Held = false; MelonLogger.Msg($"[enemy] {m.Guid}: local copy is dead but the host's is alive; leaving the corpse"); }
                return;
            }

            // 3. the host's death, on the timeline
            if (m.Death != null && !m.DieIssued)
            {
                bool due = m.Death.Ms <= 0 || (valid && R >= m.Death.Ms) || m.Corpse != null;
                if (due) ExecuteDeath(m, npc);
                else if (!valid) return;
            }

            if (m.DieIssued)
            {
                // dying: follow the host's corpse until it is settled, then pin the final pose
                if (m.Corpse != null) { ApplyCorpse(m); return; }
                if (valid && m.Buf.Eval(R, out var d))
                {
                    var tr = npc.transform; tr.position = d.Pos;
                    tr.rotation = d.HasRot ? d.Rot : Quaternion.Euler(0f, d.Yaw, 0f);
                    m.Buf.Trim(R);
                }
                return;
            }

            if (!valid) return;
            // 4. alive: play the timeline
            if (!m.Buf.Eval(R, out var s)) return;
            if (!m.Held) { Hold(m); Puppetize(npc, s.Pos); }
            ApplyHostState(m);
            var t = npc.transform;
            t.position = s.Pos;
            t.rotation = Quaternion.Euler(0f, s.Yaw, 0f);
            m.Buf.Trim(R);
            npc.animationMoveSpeed = s.Speed;
            var anim = npc.animator != null ? npc.animator : npc.GetComponentInChildren<Animator>(true);
            if (anim != null)
            {
                anim.applyRootMotion = false;
                anim.SetFloat(AnimWire.HashMoveSpeed, s.Speed);
            }
            // the client's own hits and kicks start pushback coroutines that would fight the host's position
            if (npc.pushbackRoutine != null) { npc.StopCoroutine(npc.pushbackRoutine); npc.pushbackRoutine = null; }
            if (m.Buf.Around(R, out var a0, out var a1, out float f)) m.Anim.Apply(npc, R, now, a0.Anim, a1.Anim, f);
        }

        // Run the game's own Die() once (its side effects: layers, joints, sounds, kill count, loot) with the host's
        // death clip forced after AnimateDeath rolls its own. Never retried.
        private static void ExecuteDeath(Mirror m, NPC npc)
        {
            m.DieIssued = true; m.Executed = true;
            m.Anim.Stop();
            var ev = m.Death;
            Release(m, false);
            try { npc.IsAlert = false; } catch { }
            int inst = npc.GetInstanceID();
            _forcedClip[inst] = ev.Clip;
            try
            {
                if (ev.Ms > 0) { npc.transform.position = ev.Pos; npc.transform.rotation = ev.Rot; }
                if (!npc.GetIsDead())
                {
                    // Die() skips AnimateDeath (layer change, scripts, gun drop) for an enemy that is faking death, and a
                    // standing copy here would never fall: always kill the copy the ordinary way.
                    if (npc.isFakingDeath) npc.StopAllCoroutines();
                    npc.isFakingDeath = false;
                    // Die() counts the kill and fires the "all friends dead" triggers from health, not from IsDead:
                    // give the copy the health the host's enemy died with.
                    if ((ev.Flags & 1) == 0) npc.health = ev.Health;
                    npc.Die((ev.Flags & 1) != 0, (ev.Flags & 2) != 0, (ev.Flags & 4) != 0);
                }
            }
            catch (System.Exception e) { LogDieFailure(m.Guid, npc, e); }
            finally { _forcedClip.Remove(inst); }
            ForceClip(npc, ev.Clip);
            ClearUpperBodyLayer(npc);
        }

        // The host's game drops the upper-body (stagger) layer to 0 on the killing hit. A mirrored copy only has the
        // weight last played from the timeline, and keeping it would blend the corpse back towards standing.
        private static void ClearUpperBodyLayer(NPC npc)
        {
            try
            {
                var an = npc.animator != null ? npc.animator : npc.GetComponentInChildren<Animator>(true);
                if (an != null && an.layerCount > 1 && an.GetLayerWeight(1) != 0f) an.SetLayerWeight(1, 0f);
            }
            catch (System.Exception e) { MelonLogger.Warning("[enemy] layer reset threw: " + e.Message); }
        }

        // The copy was already dead here (it died by itself, e.g. isStartDead): impose the host's clip and pose.
        private static void PoseDeath(Mirror m, NPC npc)
        {
            m.Anim.Stop();
            var ev = m.Death;
            Release(m, false);
            ForceClip(npc, ev.Clip);
            if (ev.Ms > 0) { npc.transform.position = ev.Pos; npc.transform.rotation = ev.Rot; }
        }

        private static void ForceClip(NPC npc, byte clip)
        {
            if (clip == 255) return;
            try
            {
                var an = npc.animator != null ? npc.animator : npc.GetComponentInChildren<Animator>(true);
                if (an != null) an.SetFloat(HashDeathAnim, clip);
            }
            catch { }
        }

        /// <summary>NPC.AnimateDeath hook (client): impose the host's clip right after the game rolled its own.</summary>
        internal static void OnClientAnimateDeath(NPC npc)
        {
            if (npc == null) return;
            int id = npc.GetInstanceID();
            if (_forcedClip.TryGetValue(id, out byte clip)) { ForceClip(npc, clip); return; }
            // a mirrored copy that runs Die() by itself (e.g. NPC.Start of a level that starts with dead enemies):
            // the host's clip is already known, use it
            if (_byNpc.TryGetValue(id, out var m) && !Alone)
            {
                if (m.Corpse != null) ForceClip(npc, m.Corpse.Clip);
                else if (m.Death != null) ForceClip(npc, m.Death.Clip);
            }
        }

        /// <summary>The host's final corpse pose. Also used to fix up copies that died by themselves. Idempotent: it is
        /// re-run for a few seconds, because a copy that was still starting up can run its own Die() (and roll its own
        /// clip) after us. Die() itself is never run twice.</summary>
        private static void ApplyCorpse(Mirror m)
        {
            var npc = m.Npc; var c = m.Corpse;
            if (npc == null || c == null) { m.Final = true; return; }
            if (!m.Applied) { m.Applied = true; m.VerifyUntil = HostClock.NowD + 8000.0; m.NextVerify = 0; }
            if (!npc.GetIsDead())
            {
                if (m.Executed || m.Death == null) return;   // not dead yet (still starting up): look again next time
                ExecuteDeath(m, npc);                       // dead on the host (roster), alive here: kill it the game's way, then pose it
            }
            Release(m, false);
            ClearUpperBodyLayer(npc);
            // after Die(), so it counts nothing: the "all friends dead" check reads this from the other friends later
            try { if (npc.health != c.Health) npc.health = c.Health; } catch { }
            try { if (npc.pushbackRoutine != null) { npc.StopCoroutine(npc.pushbackRoutine); npc.pushbackRoutine = null; } } catch { }
            var tr = npc.transform;
            if ((tr.position - c.Pos).sqrMagnitude > 0.003f * 0.003f) tr.position = c.Pos;
            if (Quaternion.Angle(tr.rotation, c.Rot) > 0.3f) tr.rotation = c.Rot;
            // killed while faking death, the host's corpse keeps the fake-death layer: match what shots and sight hit
            if (npc.gameObject.layer != c.Layer) npc.gameObject.layer = c.Layer;   // root only: the bone colliders keep theirs
            try
            {
                var an = npc.animator != null ? npc.animator : npc.GetComponentInChildren<Animator>(true);
                if (an != null && Mathf.Abs(an.GetFloat(AnimWire.HashIdleAnim) - c.IdleAnim) > 0.01f) an.SetFloat(AnimWire.HashIdleAnim, c.IdleAnim);
                if (an != null && c.Clip != 255)
                {
                    bool clipDiffers = Mathf.Abs(an.GetFloat(HashDeathAnim) - c.Clip) > 0.01f;
                    var st = an.GetCurrentAnimatorStateInfo(0);
                    bool stateDiffers = c.Hash != 0 && st.fullPathHash != c.Hash;
                    if (EnemyHost_Verbose && (clipDiffers || stateDiffers)) MelonLogger.Msg($"[enemy] corpse {m.Guid}: clipHere={an.GetFloat(HashDeathAnim)} hostClip={c.Clip} stateHere={st.fullPathHash} hostState={c.Hash} norm={st.normalizedTime:F2}/{c.Norm:F2}");
                    if (clipDiffers || stateDiffers)
                    {
                        an.SetFloat(HashDeathAnim, c.Clip);
                        if (c.Hash != 0) { an.Play(c.Hash, 0, Mathf.Min(c.Norm, 1f)); an.Update(0f); }
                    }
                }
            }
            catch (System.Exception e) { MelonLogger.Warning("[enemy] corpse pose threw: " + e.Message); }
        }

        // Diagnostics only: nothing here retries, resets state or hides the enemy. Every read is guarded so
        // that logging itself can never throw.
        private static void LogDieFailure(string guid, NPC npc, System.Exception e)
        {
            string name = "?", variant = "?", dead = "?", active = "?", animator = "?", agent = "?", agentOn = "?", spawner = "?";
            try { name = npc != null ? npc.name : "null"; } catch { }
            try { variant = npc.npcVariant.ToString(); } catch { }
            try { dead = npc.GetIsDead().ToString(); } catch { }
            try { active = npc.isActiveAndEnabled.ToString(); } catch { }
            try { animator = (npc.animator != null).ToString(); } catch { }
            try { agent = (npc.agent != null).ToString(); } catch { }
            try { agentOn = npc.agent != null ? npc.agent.enabled.ToString() : "n/a"; } catch { }
            try { spawner = (npc.spawner != null).ToString(); } catch { }
            string text;
            try { text = e.ToString(); } catch { text = "(exception text unavailable)"; }
            try
            {
                MelonLogger.Warning($"[enemy] Die() threw: guid={guid} name={name} variant={variant} GetIsDead={dead} isActiveAndEnabled={active} " +
                                    $"animator={animator} agent={agent} agentEnabled={agentOn} spawner={spawner}\n{text}");
            }
            catch { }
        }

        // Re-applied every frame: NPC.Start and local noise alerts overwrite these on the client copy. Direct field
        // writes only (never GetAlert/GetCalm on the client); each one only when the value differs.
        private static void ApplyHostState(Mirror m)
        {
            var npc = m.Npc;
            try
            {
                Hold(m); // the game re-enables the agent / resets the body now and then
                if (!float.IsNaN(m.Health) && Mathf.Abs(npc.health - m.Health) > 0.01f) npc.health = m.Health;
                if (m.Alert >= 0)
                {
                    bool want = m.Alert == 1;
                    if (npc.IsAlert != want) npc.IsAlert = want;
                }
                if (m.Target != -2)
                {
                    var want = ResolveTarget(m.Target);
                    if (want != null && npc.npcTarget != want) { npc.npcTarget = want; npc.npcTargetHeadless = want; }
                }
            }
            catch (System.Exception e) { MelonLogger.Warning("[enemy] apply host state threw: " + e.Message); }
        }

        // Host id -> local transform. The client itself, the host's stand-in, else the safe vanilla default (our own
        // player: a null target would throw in the game's own NPC code if the copy ever runs locally).
        private static Transform ResolveTarget(int id)
        {
            var me = Player.instance != null ? Player.instance.transform : null;
            if (id >= 1 && id == CoopNet.MyPlayerId) return me;
            if (id == CoopNet.HostPlayerId)
            {
                var av = PlayerSync.FirstAvatarBody();
                return av != null ? av : null; // avatar not created yet: keep trying next frame
            }
            return me; // none / another client (not rendered here)
        }

        // One place that takes a living local copy over: record the game's own agent / rigidbody state once, then keep
        // the agent off and the body kinematic every frame so the host's transform writes stick.
        private static void Hold(Mirror m)
        {
            var npc = m.Npc;
            if (npc == null || m.Final || m.DieIssued) return;
            var ag = npc.agent;
            var rb = npc.rb;
            if (!m.Held)
            {
                m.Held = true;
                // a get-up routine of this copy's own (downed at level start, or ours from the last time alone) must not run
                bool downed = false;   // fake-dead or getting up: the agent is off only for now, so a release must turn it on
                try
                {
                    downed = npc.isFakingDeath || npc.getUpRoutine != null;   // UnFakeDeath clears the flag before the get-up runs
                    if (downed) { npc.StopAllCoroutines(); npc.getUpRoutine = null; }
                }
                catch { }
                m.AgentWas = downed || (ag != null && ag.enabled);
                m.RbWas = rb != null && rb.isKinematic;
            }
            if (ag != null && ag.enabled)
            {
                // The game (NPC.Start, activation) switches the agent on a few frames after the copy appears, so the
                // first sight can show it still off: whenever it is seen ON it is what the game wants back on release.
                m.AgentWas = true;
                if (ag.isOnNavMesh) ag.isStopped = true;
                ag.enabled = false;
            }
            if (rb != null && !rb.isKinematic) rb.isKinematic = true;
        }

        // Hand a copy back to the game. Only a living copy gets its agent / body / target restored (a corpse is left
        // alone); the bookkeeping is cleared either way.
        private static void Release(Mirror m, bool restore)
        {
            var npc = m.Npc;
            bool was = m.Held;
            m.Held = false;
            if (!was || !restore || npc == null) return;
            try
            {
                if (npc.GetIsDead()) return;
                if (m.AgentWas && npc.agent != null && !npc.isFakingDeath) { npc.agent.enabled = true; if (npc.agent.isOnNavMesh) npc.agent.isStopped = false; }   // (a fake-dead one: its get-up routine does this)
                if (npc.rb != null) npc.rb.isKinematic = m.RbWas;
                var me = Player.instance != null ? Player.instance.transform : null;
                if (me != null) { npc.npcTarget = me; npc.npcTargetHeadless = me; }
            }
            catch { }
        }

        // The client is alone in a scene (or left): hand every living copy back to the game.
        private static void ReleaseMirrors()
        {
            foreach (var m in _mirrors.Values) { if (m.Held && m.Npc != null) m.Anim.Release(m.Npc); Release(m, true); }
        }

        /// <summary>Client: the link to the host dropped. Ids and clock belong to that connection.</summary>
        public static void OnDisconnected()
        {
            _byId.Clear(); _epoch = 0; _needRoster = true; _lastRosterReq = 0;
            EnemyTimeline.Reset();
            foreach (var mm in _mirrors.Values) { mm.Buf.Clear(); mm.StateMs = 0; }
            ReleaseMirrors();
            foreach (var mm in _mirrors.Values) mm.Anim.Clear();   // the next session numbers its records from the start
        }

        /// <summary>The network is shutting down: hand every copy back and forget it.</summary>
        public static void Shutdown() { ReleaseMirrors(); Clear(); }

        public static void Clear()
        {
            GibSync.Clear(); EnemyFacing.Clear(); _mirrors.Clear(); _byNpc.Clear(); _forcedClip.Clear(); _byId.Clear(); _epoch = 0;
            _spawnerGuidCache.Clear(); _standaloneGuidCache.Clear(); _spawnerByGuid.Clear(); _standaloneByGuid.Clear();
            _nextSpawnerScan = _nextStandaloneScan = 0;
            _needRoster = true; _lastRosterReq = 0;
            EnemyTimeline.Reset();
            EnemyHost.Clear();
            AnimWire.Clear();
            NpcRangeTrigger.ClearCaches();
        }

        /// <summary>Client: a local hit wants to stagger a mirrored enemy. The host decides (and everyone sees it).</summary>
        internal static void RequestStagger(NPC npc, byte first, byte second)
        {
            if (_byNpc.TryGetValue(npc.GetInstanceID(), out var m) && !m.DieIssued && !m.Final && !npc.GetIsDead()) CoopNet.SendNpcStagger(m.Guid, first, second);
        }

        /// <summary>Host: a client's hit staggers the authoritative enemy.</summary>
        public static void OnStaggerRequest(LiteNetLib.Utils.NetDataReader r)
        {
            string guid = r.GetString();
            if (!CoopNet.IsHost || SceneSync.Apart || r.AvailableBytes < 2) return;
            byte first = r.GetByte(), second = r.GetByte();
            var rec = EnemyHost.FindByGuid(guid);
            NPC npc = rec != null && rec.Npc != null ? rec.Npc : ResolveNpc(guid, false);
            if (npc == null || npc.GetIsDead()) return;
            // the managed call, not the trampoline: an exception inside the game's OnStagger is then catchable
            try { npc.OnStagger(first != 0, second != 0); }
            catch (System.Exception e) { MelonLogger.Warning("[enemy] host stagger threw: " + e.Message); }
        }

        /// <summary>True while this NPC is a network puppet or a mirrored corpse on a client that shares the host's scene.</summary>
        internal static bool IsMirroredCopy(NPC npc)
        {
            if (npc == null || !CoopNet.IsClient || Alone) return false;
            try { return _byNpc.ContainsKey(npc.GetInstanceID()); } catch { return false; }
        }

        internal static bool TryGetMirror(string guid, out Vector3 targetPos, out float targetYaw, out bool dead)
        {
            if (!string.IsNullOrEmpty(guid) && _mirrors.TryGetValue(guid, out Mirror m) && m != null && m.Buf.S.Count > 0)
            {
                var n = m.Buf.Newest;
                targetPos = n.Pos; targetYaw = n.Yaw; dead = m.Death != null;
                return true;
            }
            targetPos = Vector3.zero; targetYaw = 0f; dead = false;
            return false;
        }

        /// <summary>Host: apply damage the client reported, to the authoritative NPC for this GUID (spawner or
        /// standalone). The resulting death (if any) goes to every client as an NpcDeath event.</summary>
        /// <summary>The local object of an enemy named in a hit, burst or blood event; corpses included.</summary>
        internal static NPC FindForHit(string guid)
        {
            var rec = CoopNet.IsHost ? EnemyHost.FindByGuid(guid) : null;
            return rec != null && rec.Npc != null ? rec.Npc : ResolveNpc(guid, false);
        }

        public static void ApplyRemoteDamage(string guid, float amount)
        {
            var rec = EnemyHost.FindByGuid(guid);
            NPC npc = rec != null && rec.Npc != null ? rec.Npc : null;
            if (npc == null) npc = ResolveNpc(guid, false);
            if (npc == null || npc.GetIsDead()) return;
            try { npc.TakeDamage(amount); }
            catch (System.Exception e) { MelonLogger.Warning("[enemy] host apply damage threw: " + e.Message); }
        }

        // ---- lookup (spawner NPCs and standalone ones) ----

        private static readonly Dictionary<string, NPCSpawner> _spawnerByGuid = new Dictionary<string, NPCSpawner>();
        private static readonly Dictionary<string, NPC> _standaloneByGuid = new Dictionary<string, NPC>();
        private static double _nextSpawnerScan, _nextStandaloneScan;

        internal static NPCSpawner FindSpawner(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            if (_spawnerByGuid.TryGetValue(guid, out var cached) && cached != null) return cached;
            double now = HostClock.NowD;
            if (now < _nextSpawnerScan) return null;     // a miss rescans at most once a second
            _nextSpawnerScan = now + 1000.0;
            var mgr = NPCManager.instance;
            if (mgr == null) return null;
            var list = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
            if (list == null) return null;
            _spawnerByGuid.Clear();
            NPCSpawner found = null;
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                if (s == null) continue;
                string g = GetSpawnerGuid(s);
                if (g != null) _spawnerByGuid[g] = s;
                if (g == guid) found = s;
            }
            return found;
        }

        // Standalone (no spawner) NPCs: wave / scripted enemies. Same GUID on both machines only if the game gives
        // them a stable one; an id we cannot resolve is simply not mirrored (safe).
        internal static NPC FindStandalone(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            if (_standaloneByGuid.TryGetValue(guid, out var cached) && cached != null) return cached;
            double now = HostClock.NowD;
            if (now < _nextStandaloneScan) return null;
            _nextStandaloneScan = now + 1000.0;
            var mgr = NPCManager.instance;
            var list = mgr != null ? mgr.npcs : null;
            if (list == null) return null;
            NPC found = null;
            _standaloneByGuid.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                var n = list[i];
                if (n == null || n.spawner != null) continue;
                string g = GetNpcGuid(n, out _);
                if (g == null) continue;
                _standaloneByGuid[g] = n;
                if (g == guid) found = n;
            }
            return found;
        }

        internal static NPC ResolveNpc(string guid, bool spawnIfNeeded)
        {
            var sp = FindSpawner(guid);
            if (sp != null)
            {
                NPC npc = sp.npcInstance;
                if (npc == null && spawnIfNeeded)
                {
                    try { npc = sp.SpawnNPC(); }
                    catch (System.Exception e) { MelonLogger.Warning("[enemy] client mirrored spawn threw: " + e.Message); return null; }
                    if (npc != null) MelonLogger.Msg($"[enemy] client mirrored spawn for spawner {guid}");
                }
                return npc;
            }
            return FindStandalone(guid);
        }

        // Turn a client NPC into a network puppet: kill its self-motion so host transforms hold.
        // (Agent and rigidbody are handled by Hold, every frame, with the originals recorded.)
        private static void Puppetize(NPC npc, Vector3 pos)
        {
            var anim = npc.animator != null ? npc.animator : npc.GetComponentInChildren<Animator>(true);
            if (anim != null) anim.applyRootMotion = false;
            npc.transform.position = pos;
        }
    }

    // Enemies are host-authoritative, so a CLIENT's hit must not kill its local puppet directly —
    // it reports the damage to the host (keyed by the NPC's GUID), the host applies it, and
    // any death goes back to every client as an NpcDeath event. Host (and singleplayer) apply damage normally.
    // NOTE: NPC.TakeDamage(float) CANNOT be Harmony-patched on Iron Blight 1.01 — the Il2CppInterop
    // trampoline access-violates boxing its by-value float arg. It's hooked with a RAW NATIVE DETOUR
    // instead (Hooks/CombatDamageDetours.cs); this class now just holds the plain co-op logic the
    // detour shim calls (§6 of docs/handoff-native-detours.md).
    internal static class NPC_TakeDamage_Patch
    {
        // Called from the native detour shim. Returns whether the original TakeDamage should run.
        public static bool HandleTakeDamage(NPC __instance, float damage)
        {
            if (!CoopNet.IsClient || EnemySync.Alone) return true; // host / singleplayer / alone in a scene: apply normally
            if (__instance == null) return true;
            string guid = EnemySync.GetNpcGuid(__instance, out _);   // spawner NPCs and standalone (wave) NPCs alike
            if (string.IsNullOrEmpty(guid)) return true;             // unidentifiable → local
            CoopNet.SendNpcDamage(guid, damage);
            return false; // suppress local application; the host owns enemy health
        }
    }

    // Host: retarget to the nearest player (local host player or remote client dolls).
    // Client: suppress local AI ONLY when co-located with the host (the host drives the shared
    // enemies as puppets). A client alone in a different scene runs its own local enemy AI.
    [HarmonyPatch(typeof(NPC), nameof(NPC.Update))]
    internal static class NPC_Update_Patch
    {
        private static readonly List<Transform> _playerTargets = new List<Transform>();

        private static bool Prefix(NPC __instance)
        {
            if (Debugging.AiTest.AiPaused) return false;
            if (CoopNet.IsClient) return EnemySync.Alone; // suppress (puppet) when together/unknown; run own AI only when apart

            // Host AI: evaluate nearest player target each frame
            if (CoopNet.IsHost && __instance != null && !__instance.GetIsDead())
            {
                PlayerSync.PopulatePlayerTargets(_playerTargets);
                if (_playerTargets.Count > 0)
                {
                    Vector3 npcPos = __instance.transform.position;
                    Transform best = null;
                    float bestDistSq = float.MaxValue;
                    for (int i = 0; i < _playerTargets.Count; i++)
                    {
                        var t = _playerTargets[i];
                        if (t == null) continue;
                        float d = (t.position - npcPos).sqrMagnitude;
                        if (d < bestDistSq)
                        {
                            bestDistSq = d;
                            best = t;
                        }
                    }
                    if (best != null)
                    {
                        if (__instance.npcTarget != best)
                        {
                            __instance.npcTarget = best;
                            __instance.npcTargetHeadless = best;
                        }

                        EnemyFacing.Before(__instance, best);
                        float dist = Mathf.Sqrt(bestDistSq);
                        if (NpcRangeTrigger.UsesTrigger(__instance))
                        {
                            // Melee / ranged non-soldiers: the game sets this from the NPC's own trigger
                            // collider touching Player.instance. Emulate it for the chosen target, both ways,
                            // so it never stays latched (and never reads true at sightRange*1.5).
                            __instance.isPlayerInRange = NpcRangeTrigger.TargetInside(__instance, best);
                        }
                        else if (dist <= __instance.sightRange * 1.5f)
                        {
                            __instance.isPlayerInRange = true; // soldiers / headless: unchanged
                        }

                        if (!__instance.IsAlert && dist <= __instance.sightRange)
                        {
                            try
                            {
                                if (__instance.CanSeeTarget(best.position, false, false))
                                {
                                    __instance.GetAlert(true, false, false);
                                    MelonLogger.Msg($"[enemy-ai] NPC {__instance.name} alerted by target {best.name} at {dist:F1}m");
                                }
                            }
                            catch { }
                        }
                    }
                }
                else if (NpcRangeTrigger.UsesTrigger(__instance))
                {
                    __instance.isPlayerInRange = false; // nobody to chase: do not stay latched
                }
            }

            return true;
        }

        private static readonly Dictionary<int, float> _fireCooldowns = new Dictionary<int, float>();

        // Default ranged args per soldier variant (used until we capture real values at runtime).
        private static NPC_ZombieRanged_Patch.RangedArgs DefaultArgs(NPC.Variant v)
        {
            switch (v)
            {
                case NPC.Variant.soldierPistol:
                    return new NPC_ZombieRanged_Patch.RangedArgs { Damage = 10f, ProjectileSpeed = 60f, Delay = 0.3f, ProjectilesPerShot = 1, TimeBetween = 0f };
                case NPC.Variant.soldierShotgun:
                    return new NPC_ZombieRanged_Patch.RangedArgs { Damage = 8f, ProjectileSpeed = 50f, Delay = 0.4f, ProjectilesPerShot = 5, TimeBetween = 0f };
                case NPC.Variant.soldierSniper:
                    return new NPC_ZombieRanged_Patch.RangedArgs { Damage = 30f, ProjectileSpeed = 100f, Delay = 0.8f, ProjectilesPerShot = 1, TimeBetween = 0f };
                case NPC.Variant.soldierRifle:
                default:
                    return new NPC_ZombieRanged_Patch.RangedArgs { Damage = 12f, ProjectileSpeed = 70f, Delay = 0.3f, ProjectilesPerShot = 3, TimeBetween = 0.1f };
            }
        }

        // Per-frame host pass, driven from ModEntry.OnUpdate (NOT a Harmony postfix). On Iron Blight
        // 1.01 the MelonLoader/Il2CppInterop POSTFIX trampoline access-violates for some methods, so
        // we do this post-vanilla work from OnUpdate instead. OnUpdate runs after the frame's NPC
        // Updates, so re-asserting the target here still overrides vanilla's revert-to-local-player.
        public static void HostRetargetTick()
        {
            if (!CoopNet.IsHost || Debugging.AiTest.AiPaused) return;
            var mgr = NPCManager.instance;
            if (mgr == null) return;

            var spawners = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
            if (spawners != null)
                for (int i = 0; i < spawners.Count; i++)
                {
                    var s = spawners[i];
                    if (s != null && s.npcInstance != null) RetargetAndFire(s.npcInstance);
                }

            var list = mgr.npcs;
            if (list != null)
                for (int i = 0; i < list.Count; i++)
                    if (list[i] != null) RetargetAndFire(list[i]);
        }

        private static void RetargetAndFire(NPC __instance)
        {
            if (!CoopNet.IsHost || __instance == null || __instance.GetIsDead()) return;

            // Re-assert target so vanilla NPC.Update doesn't revert to local player
            PlayerSync.PopulatePlayerTargets(_playerTargets);
            if (_playerTargets.Count > 0)
            {
                Vector3 npcPos = __instance.transform.position;
                Transform best = null;
                float bestDistSq = float.MaxValue;
                for (int i = 0; i < _playerTargets.Count; i++)
                {
                    var t = _playerTargets[i];
                    if (t == null) continue;
                    float d = (t.position - npcPos).sqrMagnitude;
                    if (d < bestDistSq)
                    {
                        bestDistSq = d;
                        best = t;
                    }
                }
                if (best != null && __instance.npcTarget != best)
                {
                    __instance.npcTarget = best;
                    __instance.npcTargetHeadless = best;
                }

                // Force-fire: when a soldier targets a remote avatar and all vanilla gates are
                // green but vanilla won't fire (because its fire path reads Player.instance),
                // we trigger ZombieRanged ourselves. The projectile pool patch redirects aim
                // and the NPCProjectile patches route damage to the client.
                if (best != null && __instance.isSoldier && AvatarUtil.IsRemoteAvatar(best)
                    && __instance.IsAlert && __instance.canAttack
                    && __instance.isInAttackRange && !__instance.isAttackingPlayer
                    && __instance.projectile != null && __instance.projectileSpawn != null)
                {
                    int id = __instance.GetInstanceID();
                    float now = Time.time;
                    float lastFire;
                    _fireCooldowns.TryGetValue(id, out lastFire);
                    float cooldown = 2.5f;

                    if (now - lastFire >= cooldown)
                    {
                        try
                        {
                            if (__instance.CanSeeTarget(best.position, false, false))
                            {
                                NPC_ZombieRanged_Patch.RangedArgs args;
                                if (!NPC_ZombieRanged_Patch.CapturedArgs.TryGetValue(__instance.npcVariant, out args))
                                    args = DefaultArgs(__instance.npcVariant);

                                _fireCooldowns[id] = now;
                                __instance.ZombieRanged(args.Damage, args.ProjectileSpeed, args.Delay,
                                                        args.ProjectilesPerShot, args.TimeBetween);
                                MelonLogger.Msg($"[combat] force-fired {__instance.name} at remote avatar ({args.Damage} dmg, {args.ProjectilesPerShot} shots)");
                            }
                        }
                        catch (System.Exception e)
                        {
                            MelonLogger.Warning($"[combat] force-fire failed: {e.Message}");
                        }
                    }
                }
            }
        }
    }

    // NATIVE DETOUR (float param — unpatchable via Harmony on 1.01); see Hooks/EnemyAiDetours.cs.
    internal static class NPC_UpdateHeadlessTarget_Patch
    {
        // Returns whether the original should run. Suppress vanilla from resetting npcTargetHeadless to
        // the local player whenever we're in co-op (host or client).
        public static bool HandleUpdateHeadlessTarget()
            => !CoopNet.IsHost && (!CoopNet.IsClient || EnemySync.Alone);
    }

    [HarmonyPatch(typeof(NPC), nameof(NPC.ClampDistanceWithPlayer))]
    internal static class NPC_ClampDistanceWithPlayer_Patch
    {
        private static bool Prefix(NPC __instance)
        {
            if (CoopNet.IsClient) return EnemySync.Alone;

            // On host, clamp using the active multi-player target
            if (CoopNet.IsHost && __instance != null && __instance.npcTarget != null)
            {
                __instance.clampPlayerDistance = Vector3.Distance(__instance.transform.position, __instance.npcTarget.position);
                return false;
            }
            return true;
        }
    }

    // NATIVE DETOUR (Vector3 by-value param + bool return — unpatchable via Harmony on 1.01); see
    // Hooks/EnemyAiDetours.cs.
    internal static class NPC_CanSeeTarget_Patch
    {
        // Returns whether the original should run; when it returns false, `result` is the value to
        // report. Our augmented line-of-sight check only UPGRADES a vanilla "false" to "true" for co-op
        // targets — net result = (ours OR vanilla).
        public static bool HandleCanSeeTarget(NPC __instance, Vector3 targetPosition, bool isInfiniteFOV, out bool result)
        {
            result = false;
            if (!CoopNet.IsHost || __instance == null || __instance.eye == null || __instance.npcTarget == null)
                return true; // let vanilla run

            Vector3 eyePos = __instance.eye.position;
            Vector3 dir = targetPosition - eyePos;
            float dist = dir.magnitude;
            if (dist <= __instance.sightRange)
            {
                float angle = Vector3.Angle(__instance.eye.forward, dir);
                if (isInfiniteFOV || angle < __instance.sightAngle * 0.5f)
                {
                    RaycastHit hit;
                    if (!Physics.Raycast(eyePos, dir.normalized, out hit, dist - 0.2f, __instance.obstacleMask))
                    {
                        result = true;
                        return false; // we can see it — skip vanilla
                    }
                }
            }
            return true; // fall through to vanilla's own check
        }
    }

    // ---- Enemy-vs-client combat: make host soldiers fire at remote player avatars ----

    // Capture ZombieRanged args per variant so we know what values to use when force-firing.
    // NATIVE DETOUR (float params — unpatchable via Harmony on 1.01); see Hooks/EnemyAiDetours.cs.
    internal static class NPC_ZombieRanged_Patch
    {
        internal struct RangedArgs
        {
            public float Damage;
            public float ProjectileSpeed;
            public float Delay;
            public int ProjectilesPerShot;
            public float TimeBetween;
        }

        internal static readonly Dictionary<NPC.Variant, RangedArgs> CapturedArgs =
            new Dictionary<NPC.Variant, RangedArgs>();

        // Track which NPC is currently firing at a remote avatar so the projectile pool
        // patch can redirect the projectile aim.
        internal static NPC FiringAtAvatar;

        public static void HandleZombieRanged(NPC __instance, float damage, float projectileSpeed, float delay,
                                   int projectilesPerShot, float timeBetweenProjectiles)
        {
            if (__instance == null) return;
            var args = new RangedArgs
            {
                Damage = damage,
                ProjectileSpeed = projectileSpeed,
                Delay = delay,
                ProjectilesPerShot = projectilesPerShot,
                TimeBetween = timeBetweenProjectiles
            };
            CapturedArgs[__instance.npcVariant] = args;

            // If the NPC is targeting a remote avatar, flag it so the projectile pool patch
            // can redirect aim. The coroutine will spawn the projectile later, so we store
            // the NPC reference and clear it in EndRangedAttack.
            if (CoopNet.IsHost && __instance.npcTarget != null && AvatarUtil.IsRemoteAvatar(__instance.npcTarget))
            {
                FiringAtAvatar = __instance;
            }
        }
    }

    [HarmonyPatch(typeof(NPC), nameof(NPC.EndRangedAttack))]
    internal static class NPC_EndRangedAttack_Patch
    {
        // PREFIX (postfix trampolines AV on 1.01). Clearing the flag before the original runs is
        // fine — the projectile was already spawned during the ranged-attack coroutine.
        private static void Prefix(NPC __instance)
        {
            if (NPC_ZombieRanged_Patch.FiringAtAvatar == __instance)
                NPC_ZombieRanged_Patch.FiringAtAvatar = null;
        }
    }

    // Redirect projectile aim toward the avatar when an NPC is firing at a remote player.
    //
    // DISABLED on Iron Blight 1.01: this read the pooled projectile via a Postfix `__result`, and
    // postfix trampolines access-violate on 1.01 (MelonLoader/Il2CppInterop). A Prefix can't see the
    // returned projectile, so this needs a redesign (e.g. hook the projectile's own launch/enable, or
    // grab the just-spawned projectile from a per-frame tick) before it can be re-enabled.
    // Impact while disabled: co-op-combat polish only — an enemy firing at a REMOTE client's avatar
    // will aim its projectile at the host's position instead of the avatar. No effect in
    // single-player, and not a crash. TODO(coop-combat): reimplement without a postfix __result.
    /*
    [HarmonyPatch(typeof(NPCProjectilePool), nameof(NPCProjectilePool.Get))]
    internal static class NPCProjectilePool_Get_Patch
    {
        private static void Postfix(NPCProjectile __result)
        {
            var npc = NPC_ZombieRanged_Patch.FiringAtAvatar;
            if (npc == null || __result == null) return;
            if (npc.npcTarget == null || !AvatarUtil.IsRemoteAvatar(npc.npcTarget)) return;

            var rb = __result.rb;
            if (rb == null) return;

            Vector3 origin = __result.transform.position;
            Vector3 target = npc.npcTarget.position;
            target.x += Random.Range(-npc.rangedDissipationHor, npc.rangedDissipationHor);
            target.y += Random.Range(-npc.rangedDissipationVert, npc.rangedDissipationVert);
            target.z += Random.Range(-npc.rangedDissipationHor, npc.rangedDissipationHor);

            Vector3 dir = (target - origin).normalized;
            float speed = rb.linearVelocity.magnitude;
            if (speed < 1f) speed = 50f; // fallback
            rb.linearVelocity = dir * speed;
            __result.transform.forward = dir;
        }
    }
    */

    // An enemy projectile that touches the host's stand-in for a remote player (tagged "Player", layer 31 which the
    // projectile's own mask does not contain). The host handles the hit completely here and skips the game's code:
    // damage (+ sickness when the projectile is a sickening one) goes to the client once, the hit effect plays, and
    // the projectile goes back to its pool exactly once, so it cannot fly on into the host standing behind it and the
    // host's own Player.TakeDamage / sickness never run for it. Prefixes only (postfixes crash on this build).
    internal static class StandInProjectile
    {
        public static void Hit(NPCProjectile p, bool trigger)
        {
            // The stand-in has a Body and a Head collider: the second contact of the same step finds the projectile
            // already released (inactive) or inside the dedupe window and does nothing.
            if (p == null || p.gameObject == null || !p.gameObject.activeInHierarchy) return;
            if (!ProjectileHitDedupe.TryConsume(p)) return;

            float sick = trigger && p.isSicken ? 0.1f : 0f; // the collision path adds no sickness in vanilla
            CoopNet.SendPlayerDamage(p.damage, 0, sick, CoopNet.PdEnemy);
            MelonLogger.Msg($"[combat] projectile {(trigger ? "" : "collision ")}hit remote avatar - routed {p.damage} damage" + (sick > 0f ? $" + {sick} sickness" : "") + " to client");
            try
            {
                var vfx = p.hitVFX; // what the game spawns where the projectile lands
                if (vfx != null)
                {
                    var fx = UnityEngine.Object.Instantiate(vfx, p.transform.position, Quaternion.identity);
                    if (fx != null) UnityEngine.Object.Destroy(fx, 3f);
                }
            }
            catch { }
            try { NPCProjectilePool.Release(p); }
            catch { try { p.gameObject.SetActive(false); } catch { } }
        }
    }

    [HarmonyPatch(typeof(NPCProjectile), nameof(NPCProjectile.OnTriggerEnter))]
    internal static class NPCProjectile_OnTriggerEnter_Patch
    {
        private static bool Prefix(NPCProjectile __instance, Collider other)
        {
            if (!CoopNet.IsHost || __instance == null || other == null) return true;
            if (!AvatarUtil.IsRemoteAvatarPart(other.transform)) return true;
            StandInProjectile.Hit(__instance, true);
            return false;
        }
    }

    [HarmonyPatch(typeof(NPCProjectile), nameof(NPCProjectile.OnCollisionEnter))]
    internal static class NPCProjectile_OnCollisionEnter_Patch
    {
        private static bool Prefix(NPCProjectile __instance, Collision other)
        {
            if (!CoopNet.IsHost || __instance == null || other == null) return true;
            var contact = other.collider;
            if (contact == null || !AvatarUtil.IsRemoteAvatarPart(contact.transform)) return true;
            StandInProjectile.Hit(__instance, false);
            return false;
        }
    }

    // Projectiles are pooled + reused and pass through both the Body and Head avatar colliders,
    // so a single shot would otherwise route damage twice. Consume once per projectile instance;
    // the short time window lets a later reuse of the same pooled instance hit again.
    internal static class ProjectileHitDedupe
    {
        private static readonly Dictionary<int, float> _lastHit = new Dictionary<int, float>();
        private const float Window = 0.25f;

        internal static bool TryConsume(NPCProjectile p)
        {
            int id = p.GetInstanceID();
            float now = Time.time;
            float last;
            if (_lastHit.TryGetValue(id, out last) && now - last < Window)
                return false;
            _lastHit[id] = now;
            return true;
        }
    }

    internal static class AvatarUtil
    {
        internal static bool IsRemoteAvatar(Transform t)
        {
            if (t == null) return false;
            var root = t;
            if (root.parent != null && root.parent.name != null && root.parent.name.StartsWith("IBMP_RemotePlayer_"))
                root = root.parent;
            return root.name != null && root.name.StartsWith("IBMP_RemotePlayer_");
        }

        internal static bool IsRemoteAvatarPart(Transform t)
        {
            if (t == null) return false;
            if (t.name != null && t.name.StartsWith("IBMP_RemotePlayer_")) return true;
            if (t.parent != null && t.parent.name != null && t.parent.name.StartsWith("IBMP_RemotePlayer_")) return true;
            return false;
        }
    }
}


namespace IronBlightMP.Sync
{
    // Emulates the game's per-enemy "player in range" trigger (NPC.OnTriggerEnter/Exit set
    // NPC.isPlayerInRange when Player.instance's collider touches the NPC's own trigger SphereCollider)
    // for an arbitrary target transform: the host, or a remote stand-in that the game's physics never sees.
    internal static class NpcRangeTrigger
    {
        private const float TargetRadius = 0.4f;
        private static readonly Dictionary<int, SphereCollider> _spheres = new Dictionary<int, SphereCollider>();
        private static readonly Dictionary<int, Collider> _targetCols = new Dictionary<int, Collider>();

        // isPlayerInRange per variant (NPC.Update / OnTriggerEnter, see docs/sync-gotchas.md):
        //  goon/fast/tank: set by the NPC trigger touching the player; gates the chase block (must be false to
        //    chase) and the attack branch (must be true to attack)  -> emulate from the chosen target.
        //  ranged (4): same trigger, but radius 17 and it gates shooting; kept on the old forcing (tuned).
        //  poison (3): trigger does NOT set it, it sets Player.isPoisonZombieInRange instead -> unchanged.
        //  gopnik (9)/taller (11): default path but no prefab to test with -> unchanged.
        //  headless (10): OnTriggerEnter sets it to IsAlert -> unchanged.  soldiers: Update recomputes it.
        public static bool UsesTrigger(NPC n)
        {
            if (n == null || n.isSoldier) return false;
            var v = n.npcVariant;
            if (v == NPC.Variant.goon || v == NPC.Variant.fast || v == NPC.Variant.tank) return true;
            // gopnik / taller: same default path in NPC.Update, but there is no prefab to test with (UNTESTED).
            if (v == NPC.Variant.gopnik || v == NPC.Variant.taller) return TriggerOf(n) != null;
            return false;
        }

        private static readonly HashSet<int> _hadCol = new HashSet<int>();
        private static readonly HashSet<int> _hadSphere = new HashSet<int>();

        /// <summary>Scene load / reconnect: instance ids are stale.</summary>
        public static void ClearCaches() { _spheres.Clear(); _targetCols.Clear(); _hadSphere.Clear(); _hadCol.Clear(); }

        public static SphereCollider TriggerOf(NPC n)
        {
            int id = n.GetInstanceID();
            // "no trigger sphere" is cached too (null entry), so it is not searched for every frame; a destroyed sphere is looked up again.
            if (_spheres.TryGetValue(id, out var sc)) { if (sc != null || !_hadSphere.Contains(id)) return sc; }
            sc = null;
            try { foreach (var c in n.GetComponents<SphereCollider>()) if (c != null && c.isTrigger) { sc = c; break; } } catch { }
            _spheres[id] = sc;
            if (sc != null) _hadSphere.Add(id); else _hadSphere.Remove(id);
            return sc;
        }

        private static Collider ColliderOf(Transform t)
        {
            int id = t.GetInstanceID();
            if (_targetCols.TryGetValue(id, out var c)) { if (c != null || !_hadCol.Contains(id)) return c; }
            c = t.GetComponent<Collider>();
            if (c == null) c = t.GetComponentInChildren<Collider>();
            _targetCols[id] = c;
            if (c != null) _hadCol.Add(id); else _hadCol.Remove(id);
            return c;
        }

        // Gap from the NPC trigger sphere's surface to the target's collider surface (<= 0 means overlapping).
        // Returns false when the NPC has no trigger sphere.
        public static bool Gap(NPC n, Transform target, out float gap, out float radius)
        {
            gap = float.MaxValue; radius = 0f;
            var sc = TriggerOf(n);
            if (sc == null || target == null) return false;
            var st = sc.transform;
            Vector3 ls = st.lossyScale;
            radius = sc.radius * Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
            Vector3 center = st.TransformPoint(sc.center);
            float surf = SurfaceDistance(target, center);
            gap = surf - radius;
            return true;
        }

        public static bool TargetInside(NPC n, Transform target)
            => Gap(n, target, out float gap, out _) && gap <= 0f;

        // Distance from a world point to the target's collider surface (0 when inside).
        private static float SurfaceDistance(Transform target, Vector3 p)
        {
            var col = ColliderOf(target);
            if (col == null || !col.enabled) return Vector3.Distance(p, target.position);
            var tt = col.transform;
            Vector3 ls = tt.lossyScale;
            var cc = col.TryCast<CharacterController>();
            var cap = cc == null ? col.TryCast<CapsuleCollider>() : null;
            if (cc != null || (cap != null && cap.direction == 1))
            {
                // Effective body radius, measured: the host's trigger fires at sphere radius + ~0.4 (3D 1.955 in,
                // 2.02 out), not at its CharacterController radius (0.55). Use it for the stand-in too.
                float radius = TargetRadius;
                float height = (cc != null ? cc.height : cap.height) * Mathf.Abs(ls.y);
                Vector3 c = tt.TransformPoint(cc != null ? cc.center : cap.center);
                float half = Mathf.Max(0f, height * 0.5f - radius);
                Vector3 seg = new Vector3(c.x, Mathf.Clamp(p.y, c.y - half, c.y + half), c.z);
                return Mathf.Max(0f, Vector3.Distance(p, seg) - radius);
            }
            Vector3 cp = col.ClosestPoint(p);
            return Vector3.Distance(p, cp);
        }
    }
}
