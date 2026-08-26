using System;
using System.Text;
using UnityEngine;
using Il2Cpp;
using MelonLoader;

// Phase 1 runtime probe: dumps the live Player hierarchy, live PlayerMovement stance/speed fields,
// and live NPC_Soldier_Rifle visual hierarchy + Animator + SkinnedMeshRenderer details.
// Enabled when IBMP_PROBE=1 (or triggered via hotkeys/autoload).

namespace IronBlightMP.Sync
{
    internal static class PlayerModelProbe
    {
        private static readonly bool AutoProbe =
            Environment.GetEnvironmentVariable("IBMP_PROBE") == "1";
        private static bool _playerDumped;
        private static bool _npcDumped;
        private static float _playerSeenAt = -1f;

        public static void Tick()
        {
            if (!AutoProbe) return;

            if (!_playerDumped && Player.instance != null && PlayerMovement.instance != null)
            {
                if (_playerSeenAt < 0f) _playerSeenAt = Time.time;
                if (Time.time - _playerSeenAt >= 3f)
                {
                    _playerDumped = true;
                    DumpLocalPlayerAndMovement();
                }
            }

            if (!_npcDumped)
            {
                var mgr = NPCManager.instance;
                if (mgr != null)
                {
                    // Check live spawned npcs or manager prefab list
                    NPC soldier = null;
                    if (mgr.npcs != null)
                    {
                        for (int i = 0; i < mgr.npcs.Count; i++)
                        {
                            var n = mgr.npcs[i];
                            if (n != null && n.name.Contains("Soldier", StringComparison.OrdinalIgnoreCase))
                            {
                                soldier = n;
                                break;
                            }
                        }
                    }

                    if (soldier != null && soldier.gameObject != null)
                    {
                        _npcDumped = true;
                        DumpSoldierNpc(soldier.gameObject, "Live Spawned NPC");
                    }
                    else if (mgr.prefabs != null && mgr.prefabs.Count > 0)
                    {
                        for (int i = 0; i < mgr.prefabs.Count; i++)
                        {
                            var p = mgr.prefabs[i];
                            if (p != null && p.gameObject != null && p.name.Contains("Soldier", StringComparison.OrdinalIgnoreCase))
                            {
                                _npcDumped = true;
                                DumpSoldierNpc(p.gameObject, "NPCManager Prefab List");
                                break;
                            }
                        }
                    }
                }

                if (!_npcDumped)
                {
                    _npcDumped = true;
                    var allObjs = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<GameObject>());
                    if (allObjs != null)
                    {
                        for (int i = 0; i < allObjs.Length; i++)
                        {
                            var go = allObjs[i].TryCast<GameObject>();
                            if (go == null) continue;
                            string gname = go.name;
                            if (gname == "NPC_Police" || gname == "NPC_Goon" || gname == "NPC_Goon_B" || gname == "NPC_Fast" || gname == "NPC_Ranged" || gname.Contains("Soldier", StringComparison.OrdinalIgnoreCase))
                            {
                                DumpSoldierNpc(go, $"Loaded Prefab: '{gname}'");
                            }
                        }
                    }
                }
            }
        }

        public static void DumpLocalPlayerAndMovement()
        {
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            if (p == null) return;

            MelonLogger.Msg("===============================================================");
            MelonLogger.Msg("[probe] ===== 1. LIVE PLAYER HIERARCHY & SKINNED MESHES =====");
            MelonLogger.Msg("===============================================================");
            var sb = new StringBuilder();
            WalkHierarchy(p.transform, 0, sb);
            MelonLogger.Msg(sb.ToString());

            MelonLogger.Msg("[probe] Usable SkinnedMeshRenderers under Player:");
            foreach (var smr in p.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var mesh = smr.sharedMesh;
                var mat = smr.sharedMaterial;
                var mats = smr.sharedMaterials;
                MelonLogger.Msg($"[probe]   Path='{GetPath(smr.transform, p.transform)}' " +
                                $"mesh={(mesh != null ? mesh.name : "<null>")} " +
                                $"verts={(mesh != null ? mesh.vertexCount : 0)} " +
                                $"submeshes={(mesh != null ? mesh.subMeshCount : 0)} " +
                                $"bones={(smr.bones != null ? smr.bones.Length : 0)} " +
                                $"rootBone={(smr.rootBone != null ? smr.rootBone.name : "<null>")} " +
                                $"mat={(mat != null ? mat.name : "<null>")} " +
                                $"mats=[{FormatMaterials(mats)}]");
            }

            if (pm != null)
            {
                MelonLogger.Msg("===============================================================");
                MelonLogger.Msg("[probe] ===== 2. LIVE PLAYERMOVEMENT STANCE / SPEED FIELDS =====");
                MelonLogger.Msg("===============================================================");
                MelonLogger.Msg($"[probe]   canMove = {pm.canMove}");
                MelonLogger.Msg($"[probe]   isGrounded = {pm.isGrounded}");
                MelonLogger.Msg($"[probe]   isCrouch = {pm.isCrouch}");
                MelonLogger.Msg($"[probe]   isSprinting = {pm.isSprinting}");
                MelonLogger.Msg($"[probe]   isMoving = {pm.isMoving}");
                MelonLogger.Msg($"[probe]   forwardCurrSpeed = {pm.forwardCurrSpeed}");
                MelonLogger.Msg($"[probe]   forwardDefaultSpeed = {pm.forwardDefaultSpeed}");
                MelonLogger.Msg($"[probe]   sprintMultCurrent = {pm.sprintMultCurrent}");
                MelonLogger.Msg($"[probe]   sprintMultMax = {pm.sprintMultMax}");
                MelonLogger.Msg($"[probe]   crouchMoveMult = {pm.crouchMoveMult}");
                MelonLogger.Msg($"[probe]   lastMoveState = '{pm.lastMoveState}'");
                MelonLogger.Msg($"[probe]   walkTime = {pm.walkTime}");
                MelonLogger.Msg($"[probe]   moveVector = {pm.moveVector}");
                MelonLogger.Msg($"[probe]   moveVelocity = {pm.moveVelocity}");

                var anim = pm.animator;
                if (anim != null)
                {
                    var ctrl = anim.runtimeAnimatorController;
                    var av = anim.avatar;
                    MelonLogger.Msg($"[probe]   Player Animator: ctrl={(ctrl != null ? ctrl.name : "<null>")}, " +
                                    $"avatar={(av != null ? av.name : "<null>")}, isHuman={(av != null && av.isHuman)}, isValid={(av != null && av.isValid)}");
                    DumpAnimatorParameters(anim, "Player Animator");
                }
            }
        }

        public static void DumpSoldierNpc(GameObject go, string sourceDesc)
        {
            if (go == null) return;

            MelonLogger.Msg("===============================================================");
            MelonLogger.Msg($"[probe] ===== 3. SOLDIER NPC ({sourceDesc}): '{go.name}' =====");
            MelonLogger.Msg("===============================================================");
            MelonLogger.Msg($"[probe] Root GameObject: layer={go.layer}, tag='{go.tag}', active={go.activeSelf}");

            var sb = new StringBuilder();
            WalkHierarchy(go.transform, 0, sb);
            MelonLogger.Msg(sb.ToString());

            MelonLogger.Msg("[probe] SkinnedMeshRenderers on Soldier:");
            foreach (var smr in go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var mesh = smr.sharedMesh;
                var mat = smr.sharedMaterial;
                var mats = smr.sharedMaterials;
                MelonLogger.Msg($"[probe]   Path='{GetPath(smr.transform, go.transform)}' " +
                                $"layer={smr.gameObject.layer} " +
                                $"mesh={(mesh != null ? mesh.name : "<null>")} " +
                                $"verts={(mesh != null ? mesh.vertexCount : 0)} " +
                                $"submeshes={(mesh != null ? mesh.subMeshCount : 0)} " +
                                $"bones={(smr.bones != null ? smr.bones.Length : 0)} " +
                                $"rootBone={(smr.rootBone != null ? smr.rootBone.name : "<null>")} " +
                                $"mat={(mat != null ? mat.name : "<null>")} " +
                                $"mats=[{FormatMaterials(mats)}]");
            }

            MelonLogger.Msg("[probe] Animators on Soldier:");
            foreach (var anim in go.GetComponentsInChildren<Animator>(true))
            {
                var ctrl = anim.runtimeAnimatorController;
                var av = anim.avatar;
                string animPath = GetPath(anim.transform, go.transform);
                MelonLogger.Msg($"[probe]   Animator at Path='{animPath}' ctrl={(ctrl != null ? ctrl.name : "<null>")}, " +
                                $"avatar={(av != null ? av.name : "<null>")}, isHuman={(av != null && av.isHuman)}, isValid={(av != null && av.isValid)}");
                DumpAnimatorParameters(anim, $"Soldier ({animPath})");
            }
        }

        private static void DumpAnimatorParameters(Animator anim, string label)
        {
            if (anim == null) return;
            int count = anim.parameterCount;
            MelonLogger.Msg($"[probe]   Parameters for {label} ({count} total):");
            for (int i = 0; i < count; i++)
            {
                try
                {
                    var p = anim.GetParameter(i);
                    string def = p.type switch
                    {
                        AnimatorControllerParameterType.Float => $"default={p.defaultFloat:F3}",
                        AnimatorControllerParameterType.Int => $"default={p.defaultInt}",
                        AnimatorControllerParameterType.Bool => $"default={p.defaultBool}",
                        _ => "(trigger)"
                    };
                    MelonLogger.Msg($"[probe]     [{i}] '{p.name}' ({p.type}) {def}");
                }
                catch (Exception e)
                {
                    MelonLogger.Warning($"[probe]     [{i}] read threw: {e.Message}");
                }
            }
        }

        private static string FormatMaterials(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Material> mats)
        {
            if (mats == null || mats.Length == 0) return "<none>";
            var list = new System.Collections.Generic.List<string>();
            foreach (var m in mats) list.Add(m != null ? m.name : "<null>");
            return string.Join(", ", list.ToArray());
        }

        private static string GetPath(Transform t, Transform root)
        {
            var parts = new System.Collections.Generic.List<string>();
            while (t != null && t != root)
            {
                parts.Insert(0, t.name);
                t = t.parent;
            }
            return string.Join("/", parts.ToArray());
        }

        private static void WalkHierarchy(Transform t, int depth, StringBuilder sb)
        {
            if (t == null || depth > 8) return;
            var pad = new string(' ', depth * 2);
            var go = t.gameObject;

            var comps = new StringBuilder();
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) continue;
                comps.Append(c.GetIl2CppType().Name).Append(' ');
            }

            sb.Append(pad).Append(t.name)
              .Append("  [layer=").Append(go.layer)
              .Append(" active=").Append(go.activeSelf)
              .Append("]  {").Append(comps.ToString().TrimEnd()).Append('}')
              .AppendLine();

            for (int i = 0; i < t.childCount; i++)
                WalkHierarchy(t.GetChild(i), depth + 1, sb);
        }
    }
}
