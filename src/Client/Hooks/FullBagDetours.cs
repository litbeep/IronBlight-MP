using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

namespace IronBlightMP.Hooks
{
    // NATIVE DETOUR on PlayerInventory.CanAddItem(Ammo, int) (returns il2cpp bool). The game asks it before picking
    // up an item and passes a null ammo for anything that is not ammo, so a full bag also refuses a gun the player
    // already owns, although taking it would only add its rounds and use no slot. The answer becomes yes only in
    // that co-op case, and only if the rounds fit in the boxes already carried, so nothing is lost and no box is
    // added. Fails open. Opt-out: IBMP_NO_FULLBAG_GUNS=1.
    internal static unsafe class FullBagDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte CanAddItemDel(IntPtr self, IntPtr ammo, int ammoCount, IntPtr mi);

        private static CanAddItemDel _orig;
        private static bool _done;

        public static void TryInstall()
        {
            if (_done) return;
            if (Environment.GetEnvironmentVariable("IBMP_NO_FULLBAG_GUNS") == "1") { _done = true; return; }
            _done = NativeHooks.Install(typeof(PlayerInventory), "CanAddItem", new[] { typeof(Ammo), typeof(int) }, CanAddItemDetour, ref _orig);
        }

        private static byte CanAddItemDetour(IntPtr self, IntPtr ammo, int ammoCount, IntPtr mi)
        {
            byte r = _orig != null ? _orig(self, ammo, ammoCount, mi) : (byte)0;
            if (r != 0 || ammo != IntPtr.Zero || !CoopNet.IsRunning) return r;
            try { return AimedGunFitsAsAmmo(self) ? (byte)1 : r; }
            catch (Exception e) { MelonLogger.Warning("[fullbag] CanAddItem shim threw: " + e.Message); return r; }
        }

        // True when the item under the crosshair is a gun the player owns and all its rounds fit.
        private static bool AimedGunFitsAsAmmo(IntPtr self)
        {
            var inter = Interaction.instance;
            var go = inter != null ? inter.interactGO : null;
            if (go == null) return false;
            var io = go.GetComponent<InteractionObject>() ?? go.GetComponentInParent<InteractionObject>();
            if (io == null || io.objectType != InteractionObject.ObjectType.item) return false;
            var gun = io.item?.TryCast<Gun>();
            if (gun == null || gun.isMelee || gun.gunType == Ammo.Type.melee || gun.baseAmmoCount <= 0) return false;

            var inv = new PlayerInventory(self);
            var items = inv.items;
            bool owned = false;
            int boxes = 0;
            for (int i = 0; items != null && i < items.Count; i++)
            {
                var item = items[i];
                if (item == null) continue;
                var g = item.TryCast<Gun>();
                if (g != null && g.itemName == gun.itemName) owned = true;
                var a = item.TryCast<Ammo>();
                if (a != null && a.ammoType == gun.gunType) boxes++;
            }
            if (!owned || boxes == 0) return false;

            // Read the fields: the game's getters take an enum, and calling those from here crashes.
            int count, max;
            switch (gun.gunType)
            {
                case Ammo.Type.pistol: count = inv.pistolAmmoCount; max = inv.pistolAmmoMax; break;
                case Ammo.Type.shotgun: count = inv.shotgunAmmoCount; max = inv.shotgunAmmoMax; break;
                case Ammo.Type.smg: count = inv.smgAmmoCount; max = inv.smgAmmoMax; break;
                case Ammo.Type.rifle: count = inv.rifleAmmoCount; max = inv.rifleAmmoMax; break;
                case Ammo.Type.revolver: count = inv.revolverAmmoCount; max = inv.revolverAmmoMax; break;
                case Ammo.Type.assaultRifle: count = inv.assaultRifleAmmoCount; max = inv.assaultRifleAmmoMax; break;
                default: return false;
            }
            if (max * boxes - count < gun.baseAmmoCount) return false;

            MelonLogger.Msg($"[fullbag] bag full, '{gun.itemName}' becomes {gun.baseAmmoCount} rounds");
            return true;
        }
    }
}
