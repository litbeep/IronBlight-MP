using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;

namespace IronBlightMP.Debugging
{
    /// <summary>Bench commands for hit, gib and blood tests.</summary>
    internal static unsafe partial class AiTest
    {
        // gun [ready=1] [damage=N]: the held gun's state. ready=1 refills and un-jams it so a shot cannot silently do
        // nothing; damage=N overrides its damage (N >= 100 makes a head or arm hit always burst). Bench only.
        private static Dictionary<string, object> CmdGun(Args args)
        {
            var gh = GunHandler.instance ?? throw new InvalidOperationException("no gun drawn");
            var g = gh.currentGun ?? throw new InvalidOperationException("no current gun");
            if (args.Has("ready"))
            {
                if (!g.isMelee) g.ammoCount = Mathf.Max(g.baseAmmoCount, 1);
                g.isJammed = false; gh.isCocked = true; gh.canFire = true; gh.isReloading = false;
            }
            if (args.TryFloat("damage", out float dmg)) g.damage = dmg;
            if (args.Bool("shoot", false)) gh.TryShoot();   // the game's own shot, without the input
            if (args.Has("meleegib"))   // a random seed whose next roll passes the game's "> 0.9" melee head burst
            {
                Hooks.GibDetours.ForceMeleeSeed = 0;
                if (args.Bool("meleegib", true))
                    // the hit's own effects take rolls before the game's burst check: pass for any of the first four
                    for (int seed = 1; seed < 200000; seed++)
                    {
                        UnityEngine.Random.InitState(seed);
                        int k = 0; while (k < 4 && UnityEngine.Random.value > 0.91f) k++;
                        if (k == 4) { Hooks.GibDetours.ForceMeleeSeed = seed; break; }
                    }
                UnityEngine.Random.InitState((int)DateTime.UtcNow.Ticks);
            }
            return new Dictionary<string, object>
            {
                ["gun"] = g.name, ["ammo"] = g.ammoCount, ["damage"] = g.damage, ["pellets"] = g.projectilesPerShot, ["melee"] = g.isMelee,
                ["jammed"] = g.isJammed, ["cocked"] = gh.isCocked, ["canFire"] = gh.canFire, ["reloading"] = gh.isReloading, ["attacking"] = gh.isAttacking,
            };
        }

        // aim id=<id> part=head|larm|rarm|body: look at the middle of that part's collider on this peer's copy.
        private static Dictionary<string, object> CmdAim(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            string part = args.Str("part") ?? "body";
            string want = part == "head" ? "Head" : part == "larm" ? "LeftForeArm" : part == "rarm" ? "RightForeArm" : "Spine";
            Collider hit = null;
            foreach (var c in npc.GetComponentsInChildren<Collider>(true))
            {
                if (c == null || !c.enabled || c.isTrigger || !c.name.Contains(want)) continue;
                hit = c; break;
            }
            if (hit == null) throw new InvalidOperationException("no collider for part " + part);
            var cam = GetCamTransform() ?? throw new InvalidOperationException("no camera");
            Vector3 d = hit.bounds.center + Vector3.up * args.Float("dy", 0f) - cam.position;   // dy: the melee sphere cast hits the chest first
            float yaw = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg; if (yaw < 0f) yaw += 360f;
            float pitch = -Mathf.Atan2(d.y, Mathf.Sqrt(d.x * d.x + d.z * d.z)) * Mathf.Rad2Deg;
            ApplyLook(yaw, pitch);
            string first = null; bool onTarget = false;
            if (Physics.Raycast(cam.position, d.normalized, out var rh, d.magnitude + 0.5f, ~((1 << 10) | (1 << 2) | (1 << Sync.PlayerSync.HitLayer)), QueryTriggerInteraction.Ignore) && rh.collider != null)
            {
                first = rh.collider.name;
                var owner = rh.collider.GetComponentInParent<NPC>();
                onTarget = owner != null && owner.Pointer == npc.Pointer;
            }
            return new Dictionary<string, object> { ["collider"] = hit.name, ["dist"] = F(d.magnitude), ["yaw"] = F(yaw), ["pitch"] = F(pitch), ["rayHits"] = first, ["onTarget"] = onTarget, ["damageable"] = hit.GetComponent<DamageableObject>() != null, ["tag"] = hit.tag };
        }

        private static readonly HashSet<int> _gibOld = new HashSet<int>();

        // gibs [mark=1]: what is really in this peer's scene, independent of the sync code's own bookkeeping: enemies
        // lacking a part, and (since the last mark) gib chunks, blood effects and blood decals.
        private static Dictionary<string, object> CmdGibs(Args args)
        {
            bool mark = args.Has("mark");
            if (mark) _gibOld.Clear();
            var missing = new List<object>();
            EnumerateNpcs(_npcBuf);
            foreach (var n in _npcBuf)
            {
                var gone = "";
                for (int part = 0; part < 3; part++)
                {
                    var b = Sync.GibSync.PartBone(n, part);
                    if (b != null && b.localScale.magnitude < 0.1f) gone += part == 0 ? "head " : part == 1 ? "larm " : "rarm ";
                }
                if (gone.Length > 0) missing.Add(NpcId(n) + " " + gone.Trim());
            }
            var chunks = new List<object>();
            foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
            {
                var root = rb.transform.root;
                if (root.GetComponentInChildren<ExplosionPushForce>(true) == null || !root.name.EndsWith("(Clone)")) continue;
                if (mark) { _gibOld.Add(rb.GetInstanceID()); continue; }
                if (_gibOld.Contains(rb.GetInstanceID())) continue;
                var p = rb.transform.position; var q = rb.transform.rotation;
                chunks.Add(new Dictionary<string, object> { ["type"] = root.name, ["name"] = rb.name, ["pos"] = V(p), ["rot"] = new object[] { F(q.x), F(q.y), F(q.z), F(q.w) }, ["still"] = rb.isKinematic });
            }
            var decals = new List<object>();
            foreach (var d in UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.Universal.DecalProjector>())
            {
                var root = d.transform.root;
                if (!root.name.StartsWith("Blood")) continue;
                if (mark) { _gibOld.Add(d.GetInstanceID()); continue; }
                if (!_gibOld.Contains(d.GetInstanceID())) decals.Add(new Dictionary<string, object> { ["type"] = root.name, ["pos"] = V(root.position) });
            }
            var fx = new List<object>(); var seen = new HashSet<int>();
            foreach (var c in UnityEngine.Object.FindObjectsOfType<ParticleCollisionCallback>())
            {
                var t = c.transform;
                while (t.parent != null && !t.name.EndsWith("(Clone)") && !t.name.StartsWith("BloodSprayFX - Neck")) t = t.parent;
                if (t.root.GetComponentInChildren<ExplosionPushForce>(true) != null && t.root.name.EndsWith("(Clone)")) continue;   // part of a gib
                if (!seen.Add(t.GetInstanceID())) continue;
                if (mark) { _gibOld.Add(t.GetInstanceID()); continue; }
                if (!_gibOld.Contains(t.GetInstanceID())) fx.Add(new Dictionary<string, object> { ["type"] = t.name, ["on"] = t.parent != null ? t.parent.name : "", ["pos"] = V(t.position) });
            }
            return new Dictionary<string, object> { ["missing"] = missing, ["chunks"] = chunks, ["decals"] = decals, ["fx"] = fx };
        }

        private static Dictionary<string, object> CmdDifficulty(Args args)
        {
            var p = Player.instance;
            if (args.Has("v") && p != null) { int v = (int)args.Float("v", 0f); p.isEasyMode = (v & 1) != 0; p.isHardcoreMode = (v & 2) != 0; }
            if (args.Has("bits") && p != null) Sync.DifficultySync.WritePlayerBits(p, (ushort)(int)args.Float("bits", 0f));
            return new Dictionary<string, object>
            {
                ["local"] = (int)Sync.GibSync.LocalDifficulty(),
                ["host"] = (int)Sync.GibSync.HostDifficulty,
                ["flags"] = (int)Sync.DifficultySync.ReadPlayerBits(p),
                ["ironManFile"] = Sync.SaveSync.IsIronMan(),
                ["sync"] = Sync.DifficultySync.Describe(),
            };
        }

        private static Dictionary<string, object> CmdHp(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            npc.health = args.Float("v", 1000f);
            return new Dictionary<string, object> { ["health"] = F(npc.health) };
        }

        // animspeed id=<id> v=N: run one enemy's animator faster on this peer (to age a finished death clip quickly).
        private static Dictionary<string, object> CmdAnimSpeed(Args args)
        {
            var a = Sync.AnimWire.AnimatorOf(ResolveNpc(args.ReqStr("id"))) ?? throw new InvalidOperationException("no animator");
            if (args.TryFloat("v", out float v)) a.speed = v;
            var st = a.GetCurrentAnimatorStateInfo(0);
            return new Dictionary<string, object> { ["speed"] = a.speed, ["time"] = st.normalizedTime, ["loop"] = st.loop, ["hash"] = st.fullPathHash };
        }

        // gibinfo id=<id>: what the game spawns for a burst, and the parts of one enemy it hides.
        private static Dictionary<string, object> CmdGibInfo(Args args)
        {
            var d = new Dictionary<string, object>();
            var gh = GunHandler.instance;
            if (gh != null)
                foreach (var (label, go) in new[] { ("headGib", gh.headGib), ("leftArmGib", gh.leftArmGib), ("rightArmGib", gh.rightArmGib), ("bloodSpray", gh.bloodSpray), ("fleshDecalMeaty", gh.fleshDecalMeaty) })
                    d[label] = go == null ? null : Tree(go.transform, go.transform);
            var npc = ResolveNpc(args.ReqStr("id"));
            if (args.Has("rva"))
            {
                long mod = 0;
                foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules) if (m.ModuleName == "GameAssembly.dll") mod = (long)m.BaseAddress;
                foreach (var t in new[] { typeof(ParticleCollisionCallback), typeof(MeshCollisionSpawner), typeof(ExplosionPushForce) })
                    foreach (var mi in t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
                    {
                        if (mi.IsSpecialName) continue;
                        IntPtr ptr = Net.NativeHooks.ResolveNative(mi, t.Name + "." + mi.Name);
                        if (ptr != IntPtr.Zero) d["rva " + t.Name + "." + mi.Name] = ((long)ptr - mod).ToString("X");
                    }
            }
            d["headGibBone"] = npc.headGibBone == null ? null : npc.headGibBone.name + " scale=" + npc.headGibBone.localScale.x;
            d["gibBlood"] = npc.gibBlood == null ? null : npc.gibBlood.name + " parent=" + npc.gibBlood.transform.parent.name + " active=" + npc.gibBlood.activeSelf;
            var cols = new List<object>();
            foreach (var c in npc.GetComponentsInChildren<Collider>(true))
            {
                var bone = c.GetComponent<DamageableObject>();
                cols.Add(c.name + " layer=" + c.gameObject.layer + " tag=" + c.tag + (bone != null ? " dmg" : "") + " scale=" + c.transform.localScale.x);
            }
            d["colliders"] = cols;
            return d;
        }

        private static List<object> Tree(Transform t, Transform root)
        {
            var rows = new List<object>();
            foreach (var x in root.GetComponentsInChildren<Transform>(true))
            {
                var names = new List<string>();
                foreach (var c in x.GetComponents<Component>()) if (c != null) names.Add(c.GetIl2CppType().Name);
                rows.Add((x == root ? "." : x.name) + " a=" + (x.gameObject.activeSelf ? 1 : 0) + " [" + string.Join(",", names) + "]");
            }
            return rows;
        }
    }
}
