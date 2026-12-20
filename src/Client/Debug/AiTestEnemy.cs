using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Debugging
{
    // Enemy state-sync measuring tools for the AI test bench (phase 1 of the "perfect enemy sync" work).
    // Dev-only, inert unless IBMP_AITEST_PORT is set. Nothing here changes game behaviour, except `netsim`
    // (LiteNetLib's own receive-side network simulation).
    internal static unsafe partial class AiTest
    {
        private static double WallMs() => (DateTime.UtcNow.Ticks - 621355968000000000L) / 10000.0;

        // ---- npcdump: what is this enemy made of? ------------------------------------------------

        private static string Path3(Transform t, Transform root)
        {
            var sb = new StringBuilder();
            for (var c = t; c != null && c != root; c = c.parent) { if (sb.Length > 0) sb.Insert(0, '/'); sb.Insert(0, c.name); }
            return sb.ToString();
        }

        private static Dictionary<string, object> CmdNpcDump(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            var d = new Dictionary<string, object> { ["id"] = NpcId(npc), ["name"] = npc.name, ["variant"] = npc.npcVariant.ToString() };
            var root = npc.transform;
            try
            {
                var a = npc.animator != null ? npc.animator : npc.GetComponentInChildren<Animator>(true);
                if (a != null)
                {
                    var ad = new Dictionary<string, object>
                    {
                        ["go"] = Path3(a.transform, root), ["controller"] = a.runtimeAnimatorController != null ? a.runtimeAnimatorController.name : null,
                        ["rootMotion"] = a.applyRootMotion, ["speed"] = F(a.speed), ["isHuman"] = a.isHuman, ["layers"] = a.layerCount,
                        ["updateMode"] = a.updateMode.ToString(), ["culling"] = a.cullingMode.ToString(),
                    };
                    var ps = new List<object>();
                    for (int i = 0; i < a.parameterCount; i++) { var p = a.GetParameter(i); ps.Add($"{p.name}:{p.type}:{p.nameHash}"); }
                    ad["params"] = ps;
                    var ls = new List<object>();
                    for (int l = 0; l < a.layerCount; l++) ls.Add($"{l}:{a.GetLayerName(l)} w={F(a.GetLayerWeight(l))}");
                    ad["layerList"] = ls;
                    var clips = new List<object>();
                    var rac = a.runtimeAnimatorController;
                    if (rac != null) { var cl = rac.animationClips; for (int i = 0; i < cl.Length; i++) clips.Add($"{cl[i].name} len={F(cl[i].length)} loop={cl[i].isLooping}"); }
                    ad["clips"] = clips;
                    d["animator"] = ad;
                }
            }
            catch (Exception e) { d["animatorErr"] = e.Message; }
            try
            {
                var ag = npc.agent;
                if (ag != null) d["agent"] = new Dictionary<string, object> { ["enabled"] = ag.enabled, ["speed"] = F(ag.speed), ["accel"] = F(ag.acceleration), ["angular"] = F(ag.angularSpeed), ["stop"] = F(ag.stoppingDistance), ["radius"] = F(ag.radius), ["updatePosition"] = ag.updatePosition, ["updateRotation"] = ag.updateRotation };
                var rb = npc.rb;
                if (rb != null) d["rb"] = new Dictionary<string, object> { ["kinematic"] = rb.isKinematic, ["gravity"] = rb.useGravity, ["mass"] = F(rb.mass), ["interp"] = rb.interpolation.ToString(), ["constraints"] = rb.constraints.ToString() };
            }
            catch (Exception e) { d["agentErr"] = e.Message; }
            try
            {
                var rbs = new List<object>();
                var all = npc.GetComponentsInChildren<Rigidbody>(true);
                for (int i = 0; i < all.Length; i++) rbs.Add($"{Path3(all[i].transform, root)} kin={all[i].isKinematic} grav={all[i].useGravity} mass={F(all[i].mass)} layer={all[i].gameObject.layer}");
                d["rigidbodies"] = rbs;
                var bp = npc.bodyPartRigidbodies;
                d["bodyPartRigidbodies"] = bp != null ? bp.Count : -1;
                var cols = npc.GetComponentsInChildren<Collider>(true);
                var cl2 = new List<object>();
                for (int i = 0; i < cols.Length; i++) cl2.Add($"{Path3(cols[i].transform, root)} {cols[i].GetType().Name} trig={cols[i].isTrigger} en={cols[i].enabled} layer={cols[i].gameObject.layer}");
                d["colliders"] = cl2;
                var js = npc.GetComponentsInChildren<Joint>(true);
                d["joints"] = js.Length;
            }
            catch (Exception e) { d["rbErr"] = e.Message; }
            try
            {
                var rs = new List<object>();
                var all = npc.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    var r = all[i]; string extra = "";
                    var sm = r.TryCast<SkinnedMeshRenderer>();
                    if (sm != null && sm.sharedMesh != null) extra = $" mesh={sm.sharedMesh.name} blend={sm.sharedMesh.blendShapeCount} bones={sm.bones.Length}";
                    rs.Add($"{Path3(r.transform, root)} {r.GetType().Name} en={r.enabled} active={r.gameObject.activeSelf}{extra}");
                }
                d["renderers"] = rs;
                var ps = npc.GetComponentsInChildren<ParticleSystem>(true);
                var pl = new List<object>();
                for (int i = 0; i < ps.Length; i++) pl.Add($"{Path3(ps[i].transform, root)} active={ps[i].gameObject.activeSelf}");
                d["particles"] = pl;
            }
            catch (Exception e) { d["rendErr"] = e.Message; }
            try
            {
                d["gibFields"] = new Dictionary<string, object>
                {
                    ["gibBlood"] = npc.gibBlood != null ? npc.gibBlood.name : null,
                    ["headGibBone"] = npc.headGibBone != null ? Path3(npc.headGibBone, root) : null,
                    ["objectsToDeactivateOnDeath"] = npc.objectsToDeactivateOnDeath != null ? npc.objectsToDeactivateOnDeath.Count : -1,
                    ["deathLines"] = npc.deathLines != null ? npc.deathLines.Count : -1,
                    ["deathSFXName"] = npc.deathSFXName, ["sfxPrefix"] = npc.sfxPrefix,
                    ["isStartDead"] = npc.isStartDead, ["isDecompose"] = npc.isDecompose, ["canPlayDead"] = npc.canPlayDead,
                    ["hasHelmet"] = npc.hasHelmet, ["isArmGone"] = npc.isArmGone, ["isRepeatingDieAnimBool"] = npc.isRepeatingDieAnimBool,
                    ["safeMove"] = npc.npcDeathAnimationSafeMove != null, ["itemDropList"] = npc.itemDropList != null ? npc.itemDropList.Count : -1,
                    ["health"] = F(npc.health), ["baseHealth"] = F(npc.baseHealth),
                    ["moveSpeedMult"] = F(npc.moveSpeedMult), ["speedDebuff"] = F(npc.speedDebuff), ["sprintSpeed"] = F(npc.sprintSpeed), ["walkSpeed"] = F(npc.walkSpeed),
                };
                var comps = new List<object>();
                var mbs = npc.GetComponentsInChildren<MonoBehaviour>(true);
                for (int i = 0; i < mbs.Length; i++) comps.Add($"{Path3(mbs[i].transform, root)}:{mbs[i].GetType().Name}");
                d["behaviours"] = comps;
            }
            catch (Exception e) { d["gibErr"] = e.Message; }
            return d;
        }

        // ---- parts: active / renderer / position of every child, for before/after-death diffs -----

        private static Dictionary<string, object> CmdParts(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            var root = npc.transform;
            var list = new List<object>();
            var all = npc.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                var r = t.GetComponent<Renderer>();
                var rb = t.GetComponent<Rigidbody>();
                var sm = r != null ? r.TryCast<SkinnedMeshRenderer>() : null;
                string blend = "";
                if (sm != null && sm.sharedMesh != null && sm.sharedMesh.blendShapeCount > 0)
                {
                    var sb = new StringBuilder();
                    for (int b = 0; b < sm.sharedMesh.blendShapeCount; b++) { float w = sm.GetBlendShapeWeight(b); if (w > 0.001f) sb.Append(b).Append('=').Append(Math.Round(w, 1)).Append(' '); }
                    blend = sb.ToString();
                }
                list.Add(new Dictionary<string, object>
                {
                    ["p"] = Path3(t, root), ["active"] = t.gameObject.activeInHierarchy, ["self"] = t.gameObject.activeSelf,
                    ["rend"] = r != null ? (object)r.enabled : null, ["blend"] = blend, ["rb"] = rb != null,
                    ["pos"] = V(t.position), ["lscale"] = V(t.localScale),
                });
            }
            return new Dictionary<string, object> { ["id"] = NpcId(npc), ["root"] = V(root.position), ["n"] = list.Count, ["parts"] = list };
        }

        // ---- snapobjs / newobjs: which objects appeared (gibs, blood, items, particles) ----------

        private static readonly HashSet<int> _snapIds = new HashSet<int>();

        private static Dictionary<string, object> CmdSnapObjs(Args args)
        {
            _snapIds.Clear();
            var all = UnityEngine.Object.FindObjectsOfType<Transform>();
            for (int i = 0; i < all.Length; i++) _snapIds.Add(all[i].GetInstanceID());
            return new Dictionary<string, object> { ["count"] = _snapIds.Count };
        }

        private static Dictionary<string, object> CmdNewObjs(Args args)
        {
            bool hasNear = args.Has("near");
            Vector3 near = hasNear ? args.ReqVec3("near") : Vector3.zero;
            float radius = args.Float("radius", 8f);
            var all = UnityEngine.Object.FindObjectsOfType<Transform>();
            var list = new List<object>();
            int total = 0;
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (_snapIds.Contains(t.GetInstanceID())) continue;
                total++;
                if (hasNear && (t.position - near).sqrMagnitude > radius * radius) continue;
                if (t.parent != null && !_snapIds.Contains(t.parent.GetInstanceID()) && t.parent.position == t.position && list.Count > 400) continue;
                var rb = t.GetComponent<Rigidbody>();
                var ps = t.GetComponent<ParticleSystem>();
                var r = t.GetComponent<Renderer>();
                var au = t.GetComponent<AudioSource>();
                string pn = t.parent != null ? t.parent.name : "";
                list.Add(new Dictionary<string, object>
                {
                    ["n"] = t.name, ["parent"] = pn, ["pos"] = V(t.position), ["active"] = t.gameObject.activeInHierarchy, ["layer"] = t.gameObject.layer,
                    ["rb"] = rb != null ? (object)(rb.isKinematic ? "kin" : "dyn") : null, ["ps"] = ps != null ? (object)ps.isPlaying : null,
                    ["rend"] = r != null ? r.GetType().Name : null, ["audio"] = au != null && au.isPlaying, ["id"] = t.GetInstanceID(),
                });
                if (list.Count >= 600) break;
            }
            return new Dictionary<string, object> { ["total"] = total, ["listed"] = list.Count, ["objs"] = list };
        }

        private static Dictionary<string, object> CmdExplosives(Args args)
        {
            var list = new List<object>();
            var all = UnityEngine.Object.FindObjectsOfType<ExplosionPushForce>();
            for (int i = 0; i < all.Length; i++)
                list.Add(new Dictionary<string, object> { ["i"] = i, ["name"] = all[i].name, ["pos"] = V(all[i].transform.position), ["active"] = all[i].gameObject.activeInHierarchy, ["id"] = all[i].GetInstanceID() });
            if (args.Has("go"))
            {
                int idx = args.Int("go", -1);
                if (idx < 0 || idx >= all.Length) throw new ArgumentException("bad index");
                all[idx].Explode();
            }
            return new Dictionary<string, object> { ["count"] = all.Length, ["list"] = list };
        }

        // ---- netsim --------------------------------------------------------------------------------

        private static Dictionary<string, object> CmdNetSim(Args args)
        {
            bool? on = args.Has("on") ? args.Bool("on", false) : (bool?)null;
            string st = CoopNet.NetSim(on, args.Int("min", 70), args.Int("max", 90), args.Int("loss", 2), args.Int("reorder", 0), args.Has("unseq") ? args.Bool("unseq", false) : (bool?)null);
            return new Dictionary<string, object> { ["state"] = st };
        }

        // corpses: every NPC with its dead flag, DeathAnim, root pose and key bone world positions (compare host vs client)
        private static readonly string[] CorpseBones = { "mixamorig:Hips", "mixamorig:Spine", "mixamorig:Head", "mixamorig:LeftHand", "mixamorig:RightHand", "mixamorig:LeftFoot", "mixamorig:RightFoot" };
        private static Dictionary<string, object> CmdCorpses(Args args)
        {
            var rows = new List<object>();
            var mgr = NPCManager.instance;
            var seen = new HashSet<int>();
            var all = new List<NPC>();
            if (mgr != null)
            {
                var sp = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
                if (sp != null) for (int i = 0; i < sp.Count; i++) { var n = sp[i] != null ? sp[i].npcInstance : null; if (n != null && seen.Add(n.GetInstanceID())) all.Add(n); }
                if (mgr.npcs != null) for (int i = 0; i < mgr.npcs.Count; i++) { var n = mgr.npcs[i]; if (n != null && seen.Add(n.GetInstanceID())) all.Add(n); }
            }
            foreach (var n in all)
            {
                var row = new Dictionary<string, object>();
                row["id"] = NpcId(n); row["name"] = n.name; row["dead"] = SafeIsDead(n); row["lay"] = n.gameObject.layer;
                var cl = new StringBuilder();
                foreach (var col in n.GetComponentsInChildren<Collider>(true)) cl.Append(col.name).Append('=').Append(col.gameObject.layer).Append(';');
                row["cols"] = cl.ToString(); row["hp"] = n.health;
                try { row["drops"] = n.itemDropList != null ? n.itemDropList.Count : -1; } catch { }
                var t = n.transform; var q = t.rotation;
                row["pos"] = new[] { t.position.x, t.position.y, t.position.z }; row["rot"] = new[] { q.x, q.y, q.z, q.w };
                var an = n.animator != null ? n.animator : n.GetComponentInChildren<Animator>(true);
                try { var ans = n.GetComponentsInChildren<Animator>(true); row["anims"] = ans.Length + (ans.Length > 0 ? (ans[0].enabled ? ":on" : ":off") + (ans[0].runtimeAnimatorController != null ? ":ctrl" : ":noctrl") : "") + (n.animator != null ? " field" : " nofield"); } catch { }
                if (an != null) { try { row["clip"] = an.GetFloat(Animator.StringToHash("DeathAnim")); var st = an.GetCurrentAnimatorStateInfo(0); row["state"] = st.fullPathHash; row["norm"] = st.normalizedTime; } catch { } }
                var bones = new Dictionary<string, object>();
                foreach (var tr in n.GetComponentsInChildren<Transform>(true))
                    foreach (var bn in CorpseBones)
                        if (tr.name == bn && !bones.ContainsKey(bn)) bones[bn] = new[] { tr.position.x, tr.position.y, tr.position.z };
                row["bones"] = bones;
                rows.Add(row);
            }
            return new Dictionary<string, object> { ["npcs"] = rows, ["count"] = rows.Count };
        }

        // killall [radius=N]: host only. Calls the game's Die(false, true, true) (kill-all form) on every living NPC.
        private static Dictionary<string, object> CmdKillAll(Args args)
        {
            if (CoopNet.IsClient) throw new InvalidOperationException("killall is host/none only");
            var mgr = NPCManager.instance; int n = 0;
            var list = new List<NPC>();
            if (mgr != null && mgr.npcs != null) for (int i = 0; i < mgr.npcs.Count; i++) if (mgr.npcs[i] != null) list.Add(mgr.npcs[i]);
            foreach (var npc in list) { try { if (!npc.GetIsDead()) { npc.Die(false, true, true); n++; } } catch { } }
            return new Dictionary<string, object> { ["killed"] = n };
        }

        // fakedeath id=<id>: host only. Calls NPC.FakeDeath natively (the game rolls it at random on damage).
        private static IntPtr _fakeDeathPtr;
        private static Dictionary<string, object> CmdFakeDeath(Args args)
        {
            if (CoopNet.IsClient && !args.Bool("local", false)) throw new InvalidOperationException("fakedeath on a client needs local=1 (fakes only this copy)");
            var npc = ResolveNpc(args.ReqStr("id"));
            if (_fakeDeathPtr == IntPtr.Zero)
                _fakeDeathPtr = NativeHooks.ResolveNative(typeof(NPC), nameof(NPC.FakeDeath), new Type[] { typeof(bool) }, "NPC.FakeDeath");
            if (_fakeDeathPtr == IntPtr.Zero) throw new InvalidOperationException("NPC.FakeDeath native ptr unavailable");
            ((delegate* unmanaged[Cdecl]<IntPtr, byte, IntPtr, void>)_fakeDeathPtr)(npc.Pointer, 1, IntPtr.Zero);
            return new Dictionary<string, object> { ["id"] = NpcId(npc), ["faking"] = npc.isFakingDeath };
        }

        // nudge id=<id> [dy=m] [yaw=deg]: move one NPC's root (used to move a settled corpse under the sync's feet)
        private static Dictionary<string, object> CmdNudge(Args args)
        {
            string id = args.ReqStr("id");
            var mgr = NPCManager.instance;
            var list = mgr != null ? (mgr.npcSpawnersWithInactive ?? mgr.npcSpawners) : null;
            if (list != null) for (int i = 0; i < list.Count; i++)
            {
                var n = list[i] != null ? list[i].npcInstance : null;
                if (n == null || NpcId(n) != id) continue;
                var t = n.transform;
                t.position += new Vector3(0f, args.Int("dycm", 0) / 100f, 0f);
                t.rotation = Quaternion.Euler(0f, args.Int("yaw", 0), 0f) * t.rotation;
                return new Dictionary<string, object> { ["id"] = id, ["y"] = t.position.y };
            }
            throw new InvalidOperationException("npc not found: " + id);
        }

        // respawn id=<id>: host only. The enemy's spawner makes a new one (the old object stays where it is).
        private static Dictionary<string, object> CmdRespawn(Args args)
        {
            if (CoopNet.IsClient) throw new InvalidOperationException("respawn is host/none only");
            var npc = ResolveNpc(args.ReqStr("id"));
            var sp = npc.spawner ?? throw new InvalidOperationException("no spawner");
            var fresh = Sync.EnemySync.SpawnAlive(sp);
            return new Dictionary<string, object> { ["old"] = NpcId(npc), ["spawned"] = fresh != null };
        }

        // adopt id=<iid> spawner=<id>: run on both peers. A tank's spawn throws inside the game before it is linked to its
        // spawner; this finishes the link so the enemy has the same GUID on both.
        private static Dictionary<string, object> CmdAdopt(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            var sp = ResolveSpawner(args.ReqStr("spawner"));
            npc.spawner = sp; sp.npcInstance = npc; sp.isSpawned = true;
            return new Dictionary<string, object> { ["id"] = NpcId(npc) };
        }

        // friends: enemies whose death can fire "all friends dead" triggers, and the state of what they switch.
        private static Dictionary<string, object> CmdFriends(Args args)
        {
            var rows = new List<object>();
            var mgr = NPCManager.instance;
            var list = mgr != null ? (mgr.npcSpawnersWithInactive ?? mgr.npcSpawners) : null;
            if (list != null) for (int i = 0; i < list.Count; i++)
            {
                var n = list[i] != null ? list[i].npcInstance : null;
                if (n == null) continue;
                var on = n.objectsToActivateOnDeathIfAllFriendsAreDead; var off = n.objectsToDeactivateOnDeathIfAllFriendsAreDead;
                if ((on == null || on.Count == 0) && (off == null || off.Count == 0)) continue;
                var friends = new List<string>();
                if (n.friends != null) for (int k = 0; k < n.friends.Count; k++) if (n.friends[k] != null) friends.Add(NpcId(n.friends[k]));
                var a = new List<string>(); var d = new List<string>();
                if (on != null) for (int k = 0; k < on.Count; k++) if (on[k] != null) a.Add(on[k].name + "=" + on[k].activeSelf);
                if (off != null) for (int k = 0; k < off.Count; k++) if (off[k] != null) d.Add(off[k].name + "=" + off[k].activeSelf);
                rows.Add(new Dictionary<string, object> { ["id"] = NpcId(n), ["dead"] = SafeIsDead(n), ["friends"] = friends, ["activate"] = a, ["deactivate"] = d });
            }
            return new Dictionary<string, object> { ["rows"] = rows };
        }

        // enemystats [reset=1]: enemy sync counters (host: packets/bytes sent; client: received/stale/unknown + clock)
        private static Dictionary<string, object> CmdEnemyStats(Args args)
        {
            var r = new Dictionary<string, object>
            {
                ["host"] = Sync.EnemyHost.StatsLine, ["client"] = Sync.EnemySync.ClientStatsLine,
                ["pkts"] = Sync.EnemyHost.Packets, ["bytes"] = Sync.EnemyHost.Bytes, ["entries"] = Sync.EnemyHost.Entries,
                ["maxPkt"] = Sync.EnemyHost.MaxPacketSeen, ["wallMs"] = WallMs(), ["kills"] = Player.instance != null ? Player.instance.GetKills() : -1,
                ["messages"] = CoopNet.MessagesSent,
                ["enemyMessages"] = Sync.EnemyHost.Packets + Sync.EnemyHost.RosterPackets + Sync.EnemyHost.EventPackets,
            };
            if (args.Has("streamdead")) Sync.EnemyHost.StreamSettled = args.Bool("streamdead", false); // bandwidth as if all were alive
            if (args.Has("delay")) Sync.EnemyTimeline.DelayMs = args.Int("delay", 100);
            if (args.Bool("reset", false)) { Sync.EnemyHost.ResetStats(); Sync.EnemySync.RxBatches = Sync.EnemySync.RxStale = Sync.EnemySync.RxUnknownId = 0; }
            return r;
        }

        private static Dictionary<string, object> CmdEmDie(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            string mode = args.Str("mode", "die");
            if (mode == "damage") return CmdDamage(args);
            if (CoopNet.IsClient) throw new InvalidOperationException("emdie mode=die is host/none only; use mode=damage on a client");
            npc.Die();
            return new Dictionary<string, object> { ["id"] = NpcId(npc), ["dead"] = SafeIsDead(npc) };
        }

        // ---- rec: per-frame recorder on this instance --------------------------------------------

        private static Dictionary<string, object> CmdRec(Args args) => EnemyRec.Cmd(args);

        private static class EnemyRec
        {
            private static StreamWriter _w;
            private static string _file;
            private static float _hz;
            private static float _last = -1f;
            private static int _samples;
            private static bool _all;
            private static readonly List<string> _ids = new List<string>();

            private sealed class Rig
            {
                public List<(string Label, Transform T)> Bones = new List<(string, Transform)>();
                public List<(string Name, int Hash, AnimatorControllerParameterType Type)> Params = new List<(string, int, AnimatorControllerParameterType)>();
                public Animator Anim;
                public List<(string Label, Rigidbody Rb)> Rbs = new List<(string, Rigidbody)>();
            }
            private static readonly Dictionary<int, Rig> _rigs = new Dictionary<int, Rig>();

            private static readonly string[] BoneKeys = { "hips", "pelvis", "spine", "chest", "neck", "head", "hand", "foot", "toe", "shoulder", "upperarm", "forearm", "thigh", "calf", "knee", "elbow" };

            public static Dictionary<string, object> Cmd(Args args)
            {
                if (!args.ReqBool("on"))
                {
                    string f = _file; int n = _samples; Stop();
                    return new Dictionary<string, object> { ["recording"] = false, ["samples"] = n, ["file"] = f };
                }
                Stop();
                _hz = args.Float("hz", 0f);
                _all = args.Bool("all", false);
                _ids.Clear();
                string ids = args.Str("ids", null);
                if (!string.IsNullOrEmpty(ids)) foreach (var s in ids.Split(',')) if (s.Length > 0) _ids.Add(s);
                string file = args.Str("file", null);
                if (string.IsNullOrEmpty(file)) file = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, $"emrec-{Role()}.jsonl");
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                _w = new StreamWriter(file, false, new UTF8Encoding(false), 1 << 16);
                _file = file; _samples = 0; _last = -1f; _rigs.Clear();
                return new Dictionary<string, object> { ["recording"] = true, ["file"] = file, ["hz"] = F(_hz), ["tracking"] = _all ? "all" : string.Join(",", _ids) };
            }

            public static void Stop()
            {
                if (_w != null) { try { _w.Flush(); _w.Dispose(); } catch { } _w = null; }
                _file = null; _samples = 0; _rigs.Clear();
            }

            private static Rig GetRig(NPC npc)
            {
                int iid = npc.GetInstanceID();
                if (_rigs.TryGetValue(iid, out var rig)) return rig;
                rig = new Rig();
                var root = npc.transform;
                var a = npc.animator != null ? npc.animator : npc.GetComponentInChildren<Animator>(true);
                rig.Anim = a;
                if (a != null)
                {
                    for (int i = 0; i < a.parameterCount; i++) { var p = a.GetParameter(i); rig.Params.Add((p.name, p.nameHash, p.type)); }
                    try
                    {
                        if (a.isHuman)
                        {
                            (string, HumanBodyBones)[] hb = { ("hips", HumanBodyBones.Hips), ("spine", HumanBodyBones.Spine), ("head", HumanBodyBones.Head), ("lhand", HumanBodyBones.LeftHand), ("rhand", HumanBodyBones.RightHand), ("lfoot", HumanBodyBones.LeftFoot), ("rfoot", HumanBodyBones.RightFoot) };
                            foreach (var (lab, b) in hb) { var t = a.GetBoneTransform(b); if (t != null) rig.Bones.Add((lab, t)); }
                        }
                    }
                    catch { }
                }
                // Same set for every variant: the game's own body-part rigidbodies (hips, legs, spine, arms, head),
                // plus hands, feet and the head gib bone. Rig names differ per variant, so no fixed names.
                try
                {
                    var seen = new HashSet<int>();
                    var bp = npc.bodyPartRigidbodies;
                    if (bp != null)
                        for (int i = 0; i < bp.Count; i++)
                        {
                            var rb = bp[i];
                            if (rb != null && seen.Add(rb.transform.GetInstanceID())) rig.Bones.Add((rb.name, rb.transform));
                        }
                    var all = npc.GetComponentsInChildren<Transform>(true);
                    for (int i = 0; i < all.Length; i++)
                    {
                        string ln = all[i].name.ToLowerInvariant();
                        if (all[i].GetComponent<Renderer>() != null || ln.Contains("index") || ln.Contains("thumb") || ln.Contains("toe")) continue;
                        if ((ln.EndsWith("hand") || ln.EndsWith("foot") || ln.EndsWith("headtop_end")) && seen.Add(all[i].GetInstanceID())) rig.Bones.Add((all[i].name, all[i]));
                    }
                }
                catch { }
                try { if (npc.headGibBone != null) rig.Bones.Add(("headGibBone", npc.headGibBone)); } catch { }
                try
                {
                    var rbs = npc.GetComponentsInChildren<Rigidbody>(true);
                    for (int i = 0; i < rbs.Length && i < 24; i++) if (rbs[i].transform != root) rig.Rbs.Add((rbs[i].name, rbs[i]));
                }
                catch { }
                _rigs[iid] = rig;
                return rig;
            }

            private static object Q(Quaternion q) => new object[] { F(q.x), F(q.y), F(q.z), F(q.w) };

            public static void Tick()
            {
                if (_w == null) return;
                float now = Time.unscaledTime;
                if (_hz > 0f && _last >= 0f && now - _last < 1f / _hz) return;
                _last = now;

                EnumerateNpcs(_npcBuf);
                var rows = new List<object>();
                for (int i = 0; i < _npcBuf.Count; i++)
                {
                    var n = _npcBuf[i];
                    string id = NpcId(n);
                    if (!_all)
                    {
                        bool hit = false;
                        foreach (var p in _ids) if (id.StartsWith(p, StringComparison.OrdinalIgnoreCase)) { hit = true; break; }
                        if (!hit) continue;
                    }
                    try { rows.Add(Row(n, id)); } catch (Exception e) { rows.Add(new Dictionary<string, object> { ["id"] = id, ["err"] = e.Message }); }
                }
                var line = new Dictionary<string, object> { ["t"] = Math.Round(WallMs(), 2), ["f"] = Time.frameCount, ["n"] = rows };
                try { _w.WriteLine(JsonSerializer.Serialize(line)); _samples++; }
                catch (Exception e) { MelonLogger.Warning("[aitest] rec write failed: " + e.Message); Stop(); }
            }

            private static object Row(NPC n, string id)
            {
                var rig = GetRig(n);
                var tr = n.transform;
                var d = new Dictionary<string, object>
                {
                    ["id"] = id, ["dead"] = SafeIsDead(n), ["pos"] = V(tr.position), ["rot"] = Q(tr.rotation),
                    ["hp"] = F(n.health), ["alert"] = n.IsAlert, ["ams"] = F(n.animationMoveSpeed), ["atk"] = n.isAttackingPlayer,
                    ["stg"] = n.isStunned, ["fake"] = n.isFakingDeath, ["lay"] = n.gameObject.layer,
                };
                var ag = n.agent;
                if (ag != null && ag.enabled) d["vel"] = V(ag.velocity);
                if (n.rb != null) d["rbk"] = n.rb.isKinematic;
                var a = rig.Anim;
                if (a != null)
                {
                    d["aen"] = a.enabled; d["aspd"] = F(a.speed); d["arm"] = a.applyRootMotion;
                    var ls = new List<object>();
                    for (int l = 0; l < a.layerCount; l++)
                    {
                        var si = a.GetCurrentAnimatorStateInfo(l);
                        string clip = "";
                        try { var ci = a.GetCurrentAnimatorClipInfo(l); for (int c = 0; c < ci.Length; c++) clip += (c > 0 ? "|" : "") + ci[c].clip.name + ":" + Math.Round(ci[c].weight, 2); } catch { }
                        bool tr2 = a.IsInTransition(l);
                        object nxt = null;
                        if (tr2) { var nx = a.GetNextAnimatorStateInfo(l); nxt = nx.shortNameHash; }
                        ls.Add(new object[] { l, F(a.GetLayerWeight(l)), si.shortNameHash, F(si.normalizedTime), clip, tr2, nxt });
                    }
                    d["al"] = ls;
                    var ps = new Dictionary<string, object>();
                    foreach (var (name, hash, type) in rig.Params)
                    {
                        switch (type)
                        {
                            case AnimatorControllerParameterType.Float: ps[name] = F(a.GetFloat(hash)); break;
                            case AnimatorControllerParameterType.Int: ps[name] = a.GetInteger(hash); break;
                            default: ps[name] = a.GetBool(hash); break;
                        }
                    }
                    d["ap"] = ps;
                }
                var bones = new Dictionary<string, object>();
                foreach (var (lab, t) in rig.Bones)
                {
                    if (t == null) continue;
                    var p = t.position; var r = t.rotation;
                    bones[lab] = new object[] { F(p.x), F(p.y), F(p.z), F(r.x), F(r.y), F(r.z), F(r.w), t.gameObject.activeInHierarchy ? 1 : 0 };
                }
                d["b"] = bones;
                if (SafeIsDead(n) && rig.Rbs.Count > 0)
                {
                    var rbs = new Dictionary<string, object>();
                    foreach (var (lab, rb) in rig.Rbs)
                    {
                        if (rb == null) continue;
                        var p = rb.position;
                        rbs[lab] = new object[] { F(p.x), F(p.y), F(p.z), rb.IsSleeping() ? 1 : 0, rb.isKinematic ? 1 : 0 };
                    }
                    d["rbs"] = rbs;
                }
                return d;
            }
        }
    }
}
