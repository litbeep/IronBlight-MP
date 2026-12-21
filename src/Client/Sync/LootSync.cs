using HarmonyLib;
using UnityEngine;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// Loot / world-item pickup sync (docs/coop-sync-design.md §8). Inventories are PER-PLAYER
// (PlayerInventory is a singleton — each instance has its own bag), so we do NOT sync inventory
// contents. What must sync is WORLD LOOT: when one player picks up a world item, it has to vanish
// for the other player too (classic co-op dupe-prevention). Because both instances load the same
// save, world items are restored deterministically with matching ObjectStateSave GUIDs — the same
// keying we use for doors ([[WorldSync]]).
//
// Confirmed 2026-08-25: world loot items carry an ObjectStateSave GUID, and the SAME item has the
// SAME GUID on both instances (both load the shared save). So a pickup broadcasts the item's GUID
// and the peer deactivates that world item — first-come-first-served dupe prevention.

namespace IronBlightMP.Sync
{
    internal static class LootSync
    {
        // True while we're removing an item because the PEER took it, so we don't re-broadcast.
        internal static bool Suppress;

        internal static string GuidOf(GameObject go)
        {
            if (go == null) return null;
            var oss = go.GetComponent<ObjectStateSave>()
                   ?? go.GetComponentInParent<ObjectStateSave>()
                   ?? go.GetComponentInChildren<ObjectStateSave>(true);
            return oss != null ? oss.GetGuid() : null;
        }

        // Local player picked up a world item → tell the peer to remove it.
        [HarmonyPatch(typeof(PlayerInventory), nameof(PlayerInventory.TryAddItem))]
        private static class TryAddItem_Broadcast
        {
            // PREFIX (postfix trampolines AV on Iron Blight 1.01). The item GameObject is the call
            // argument, so it's available before the original runs; behavior is unchanged.
            private static void Prefix(GameObject obj, AbstractInventoryItem item, int ammoCount)
            {
                if (Suppress || obj == null) return;
                string guid = GuidOf(obj);
                if (string.IsNullOrEmpty(guid)) return; // e.g. a dropped/runtime item with no save id
                CoopNet.SendItemPickup(guid);
                MelonLogger.Msg($"[loot] local pickup '{obj.name}' ({item?.itemName}) guid={guid} → broadcast");
            }
        }

        /// <summary>The peer took a world item — remove our copy so it can't be picked up twice.</summary>
        public static void ApplyRemotePickup(string guid, int peerKey = 0)
        {
            var go = FindByGuid(guid);
            if (go == null)
            {
                MelonLogger.Msg($"[loot] remote pickup {guid} — item already gone here");
                return;
            }
            PickupAbsorb.Begin(go, peerKey, () =>
            {
                Suppress = true;
                try { go.SetActive(false); MelonLogger.Msg($"[loot] removed '{go.name}' ({guid}) — teammate took it"); }
                catch (System.Exception e) { MelonLogger.Warning("[loot] remove threw: " + e.Message); }
                finally { Suppress = false; }
            });
        }

        private static GameObject FindByGuid(string guid)
        {
            var all = UnityEngine.Object.FindObjectsOfType<ObjectStateSave>();
            foreach (var oss in all)
            {
                if (oss == null) continue;
                if (oss.GetGuid() == guid) return oss.gameObject;
            }
            return null;
        }
    }
}
