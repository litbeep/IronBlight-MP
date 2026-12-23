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
            // argument, so it's available before the original runs.
            private static void Prefix(GameObject obj, AbstractInventoryItem item, int ammoCount, bool isDropMelee)
            {
                if (Suppress || obj == null) return;
                // Swapping a melee weapon before any weapon was drawn: the game throws in DropMelee and the item stays.
                if (isDropMelee && GunHandler.instance == null && InBag(item)) return;
                if (!DropSync.IsDisabled && CoopNet.IsRunning && ammoCount == 0)
                {
                    try { ClearEmptyDropAmmo(obj, item); }
                    catch (System.Exception e) { MelonLogger.Warning("[loot] empty drop ammo fix threw: " + e.Message); }
                }
                string guid = GuidOf(obj);
                if (string.IsNullOrEmpty(guid)) return; // e.g. a dropped/runtime item with no save id
                DropSync.NoteTaken(guid);
                EnemyLoot.NoteTaken(guid);
                CoopNet.SendItemPickup(guid);
                MelonLogger.Msg($"[loot] local pickup '{obj.name}' ({item?.itemName}) guid={guid} → broadcast");
            }
        }

        private static bool InBag(AbstractInventoryItem item)
        {
            var items = PlayerInventory.instance?.items;
            for (int i = 0; items != null && item != null && i < items.Count; i++)
                if (items[i]?.Pointer == item.Pointer) return true;
            return false;
        }

        private static void ClearEmptyDropAmmo(GameObject obj, AbstractInventoryItem item)
        {
            var gun = item?.TryCast<Gun>();
            if (gun == null || gun.isMelee || gun.gunType == Ammo.Type.melee) return;
            var io = obj.GetComponent<InteractionObject>() ?? obj.GetComponentInChildren<InteractionObject>(true);
            if (io == null || !io.isPlayerDropped || io.ammoCount != 0) return;
            if (InBag(gun)) return;

            // TryAddItem leaves the shared gun asset's magazine alone when ammoCount is zero.
            gun.ammoCount = 0;
        }

        /// <summary>The peer took a world item — remove our copy so it can't be picked up twice.</summary>
        public static void ApplyRemotePickup(string guid, int peerKey = 0)
        {
            LootZoneSync.NoteTaken(guid);
            DropSync.NoteTaken(guid);
            EnemyLoot.NoteTaken(guid);
            var go = FindCopy(guid, oss => oss.transform)?.gameObject;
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

        /// <summary>
        /// Our copy of a world item. Each machine streams areas in and out around its own player, so the copy can be
        /// asleep here (parent off, itself still on) and would be back once the area wakes. An awake copy wins; one that is
        /// switched off itself is already gone and never returned. Only the scene we play in counts, not one still loading behind it.
        /// </summary>
        internal static T FindCopy<T>(string guid, System.Func<ObjectStateSave, T> pick) where T : Component
        {
            T asleep = null;
            foreach (var oss in UnityEngine.Object.FindObjectsOfType<ObjectStateSave>(true))
            {
                if (oss == null || oss.gameObject.scene.name != SceneSync.LocalScene || oss.GetGuid() != guid) continue;
                T copy = pick(oss);
                if (copy == null) continue;
                if (copy.gameObject.activeInHierarchy) return copy;
                if (asleep == null && copy.gameObject.activeSelf) asleep = copy;
            }
            return asleep;
        }

        internal static InteractionObject InteractionOf(ObjectStateSave oss) =>
            oss.GetComponent<InteractionObject>() ?? oss.GetComponentInChildren<InteractionObject>(true);

        internal static InteractionObject FindInteractionCopy(string guid) => FindCopy(guid, InteractionOf);
    }
}
