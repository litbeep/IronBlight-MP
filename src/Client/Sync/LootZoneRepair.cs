using System;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;

// Works around bug 1 in docs/game-bugs.md. After a game update, check "Our workaround" there.
// If the game fixes it, delete this file and its one call in LootZoneSync.Refresh.
namespace IronBlightMP.Sync
{
    internal static class LootZoneRepair
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_LOOTZONE_REPAIR") == "1";

        internal static bool Enabled => !Disabled && !SaveSync.Disabled;

        internal static int Run(List<ItemSpawnTrigger> zones, Func<ItemSpawnTrigger, bool> used, bool afterLoad)
        {
            if (!Enabled) return 0;

            int on = 0;
            foreach (var zone in zones)
                if (zone != null && zone.gameObject.activeSelf) on++;
            if (on > 0 && afterLoad && SaveSystem.IsThereSave())
                MelonLogger.Warning($"[lootzone] the game left {on} zone(s) on after loading a save: its bug may be fixed, see docs/game-bugs.md");

            int repaired = 0;
            foreach (var zone in zones)
            {
                if (zone == null || zone.gameObject.activeSelf || used(zone)) continue;
                zone.gameObject.SetActive(true);
                repaired++;
            }
            return repaired;
        }
    }
}
