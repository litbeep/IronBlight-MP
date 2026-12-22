using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Sync;
using UnityEngine;

namespace IronBlightMP.Debugging
{
    /// <summary>"Kill Zombies" zone bench: list the zones and the state of the run.</summary>
    internal static unsafe partial class AiTest
    {
        // killzones [vanilla=1]: optionally run the game's kill-all before reporting zones and KillZoneSync.
        private static Dictionary<string, object> CmdKillZones(Args args)
        {
            if (args.Int("vanilla", 0) != 0 && NPCManager.instance != null)
                KillZoneSync.RunVanilla(NPCManager.instance);
            var zones = new List<object>();
            var me = Player.instance?.GetComponent<CharacterController>();
            foreach (var z in SceneAll<TriggerObjectActivator>())
            {
                if (!z.isKillAllZombies) continue;
                var box = z.GetComponent<Collider>();
                zones.Add(new Dictionary<string, object>
                {
                    ["name"] = z.name, ["pos"] = EV(z.transform.position), ["awake"] = z.gameObject.activeInHierarchy,
                    ["inside"] = me != null && box != null && box.bounds.Intersects(me.bounds),
                });
            }
            return new Dictionary<string, object> { ["n"] = zones.Count, ["zones"] = zones, ["sync"] = KillZoneSync.Bench() };
        }
    }
}
