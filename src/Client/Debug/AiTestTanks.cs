using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Hooks;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using UnityEngine;

namespace IronBlightMP.Debugging
{
    internal static unsafe partial class AiTest
    {
        private static Dictionary<string, object> CmdTanks(Args args)
        {
            var rows = new List<object>();
            TankZombie first = null;
            var list = new List<(TankZombie Tank, NPC Npc)>();
            if (TankSync.Disabled) foreach (var t in SceneAll<TankZombie>()) list.Add((t, t.GetComponent<NPC>()));
            else foreach (var (_, t, n) in TankSync.All()) list.Add((t, n));
            foreach (var (tank, npc) in list)
            {
                var music = npc != null ? npc.alertMusic : null;
                var agent = npc != null ? npc.agent : null;
                bool alive = tank != null, active = npc.gameObject.activeInHierarchy;
                if (first == null && active && alive) first = tank;
                rows.Add(new Dictionary<string, object>
                {
                    ["guid"] = EnemySync.GetNpcGuid(npc, out _), ["active"] = active,
                    ["pos"] = EV(npc.transform.position), ["health"] = npc != null ? (float?)npc.health : null,
                    ["dead"] = SafeIsDead(npc), ["alert"] = npc != null && npc.IsAlert,
                    ["soundMeter"] = npc != null ? (float?)npc.soundMeter : null, ["sprintTimer"] = alive ? tank.sprintTimer : 0f,
                    ["isFlee"] = alive && tank.isFlee, ["huntPlayer"] = alive && tank.huntPlayer, ["player"] = alive ? TankPlayer(tank.player) : "dead",
                    ["music"] = music != null && music.activeSelf, ["agentOn"] = agent != null && agent.enabled,
                });
            }

            var result = new Dictionary<string, object> { ["tanks"] = rows };
            if (args.Bool("bias", false))
            {
                var pm = PlayerMovement.instance;
                var player = Player.instance;
                bool ran = false;
                bool? restored = null;
                if (first != null && pm != null && player != null)
                {
                    bool sprint = pm.isSprinting, kick = player.isKicking;
                    var move = pm.move;
                    ran = TankDetours.BenchBias(first);
                    if (ran) restored = sprint == pm.isSprinting && kick == player.isKicking && SameMoveBits(move, pm.move);
                }
                result["biasRan"] = ran;
                result["biasRestored"] = restored;
            }
            result["noiseOverrides"] = TankSync.NoiseOverrides;
            result["soundsSent"] = TankSync.SoundsSent;
            result["soundsReceived"] = TankSync.SoundsReceived;
            result["soundsDropped"] = TankSync.SoundsDropped;
            result["slowsSent"] = TankSync.SlowsSent;
            result["slowsReceived"] = TankSync.SlowsReceived;
            result["slowsApplied"] = TankSync.SlowsApplied;
            result["slowsSkipped"] = TankSync.SlowsSkipped;
            result["lastSoundName"] = TankSync.LastSoundName;
            return result;
        }

        private static bool SameMoveBits(Vector3 a, Vector3 b) =>
            BitConverter.SingleToInt32Bits(a.x) == BitConverter.SingleToInt32Bits(b.x)
            && BitConverter.SingleToInt32Bits(a.y) == BitConverter.SingleToInt32Bits(b.y)
            && BitConverter.SingleToInt32Bits(a.z) == BitConverter.SingleToInt32Bits(b.z);

        private static string TankPlayer(Transform target)
        {
            if (ReferenceEquals(target, null)) return "none";
            if (target == null) return "gone";
            var local = Player.instance;
            if (local != null && target == local.transform) return CoopNet.IsHost ? "host" : "local";
            return PlayerSync.TryGetAvatarPeer(target, out _) ? "teammate" : "gone";
        }
    }
}
