using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using Il2Cpp;
using MelonLoader;

namespace IronBlightMP.Debugging
{
    /// <summary>
    /// Dev harness (IBMP_DEMO_INPUT=1): drives the SENDER's real game input by queueing Input System DELTA state events
    /// (key / mouse-button bits) so the real first-person animators run, instead of the demo ghost. Script (env
    /// IBMP_DEMO_INPUT_SCRIPT, ';' separated):
    ///   w&lt;sec&gt;          wait
    ///   t&lt;Action&gt;       tap (0.15 s) the first control bound to a game action, e.g. tSelectEquipmentSlot1, tReload
    ///   d&lt;Action&gt; / u&lt;Action&gt;   hold / release an action's control (dActivateAim, dReload, dUse)
    ///   cap&lt;tag&gt;       logs "[demo-input] CAP tag" (the capture script reacts to it)
    ///   say&lt;text&gt;      log a line, also dumps the equipped weapon
    ///   probe           dump inventory, quick slots and action bindings
    /// Presets: IBMP_DEMO_INPUT_PRESET=probe|cycle (default probe). See docs/sync-gotchas.md "Held weapon".
    /// </summary>
    internal static class DemoInput
    {
        public static readonly bool On = Environment.GetEnvironmentVariable("IBMP_DEMO_INPUT") == "1";
        /// <summary>Receiver side (IBMP_DEMO_NEAR_RX=1): park remote dolls in front of our camera like IBMP_DEMO_WEAPON does.</summary>
        public static readonly bool NearRx = Environment.GetEnvironmentVariable("IBMP_DEMO_NEAR_RX") == "1";

        private struct Step { public string Op, Arg; public float Wait; }
        private static List<Step> _steps;
        private static int _idx;
        private static float _next = -1f, _releaseAt = -1f;
        private static string _releaseAction;
        private static float _playerSince = -1f;
        private static bool _settingsDone;
        private static readonly Dictionary<long, byte> _shadow = new Dictionary<long, byte>();
        private static InputActionAsset _asset;

        public static void Tick()
        {
            if (!On || !Net.CoopNet.IsRunning) return;
            var p = Player.instance;
            if (p == null) { _playerSince = -1f; return; }
            float now = Time.time;
            if (_playerSince < 0f) _playerSince = now;
            if (now - _playerSince < float.Parse(Environment.GetEnvironmentVariable("IBMP_DEMO_INPUT_DELAY") ?? "40")) return;
            EnsureIgnoreFocus();
            if (_steps == null) { _steps = Parse(Script()); _next = now; MelonLogger.Msg($"[demo-input] script: {_steps.Count} steps"); }
            ReleaseTick();
            Sync.InventoryProbe.TrackTick();
            if (_idx >= _steps.Count || now < _next) return;
            var s = _steps[_idx++];
            try { Run(s); } catch (Exception e) { MelonLogger.Warning($"[demo-input] step {s.Op}{s.Arg}: {e}"); }
            _next = now + s.Wait;
        }

        internal static void EnsureIgnoreFocus()
        {
            if (_settingsDone) return;
            _settingsDone = true;
            try { InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus; MelonLogger.Msg("[demo-input] backgroundBehavior=IgnoreFocus"); }
            catch (Exception e) { MelonLogger.Warning("[demo-input] settings: " + e.Message); }
        }

        /// <summary>Complete pending tap releases and verification logs; safe to call when On is false.</summary>
        internal static void ReleaseTick()
        {
            Verify();
            if (_releaseAt > 0f && Time.time >= _releaseAt) { SetAction(_releaseAction, false); _releaseAt = -1f; }
        }

        /// <summary>Parse and immediately run a DemoInput step string for external dev drivers.</summary>
        internal static void RunStep(string step)
        {
            EnsureIgnoreFocus();
            var steps = Parse(step ?? "");
            for (int i = 0; i < steps.Count; i++) Run(steps[i]);
        }

        private static string Script()
        {
            string s = Environment.GetEnvironmentVariable("IBMP_DEMO_INPUT_SCRIPT");
            if (!string.IsNullOrEmpty(s)) return s;
            return "grant;w1;probe;tSelectEquipmentSlot1;w3;sayslot1;tSelectEquipmentSlot2;w3;sayslot2;tSelectEquipmentSlot3;w3;sayslot3;tSelectEquipmentSlot4;w3;sayslot4;tSelectEquipmentSlot5;w3;sayslot5;tSelectEquipmentSlot6;w3;sayslot6;eq2;w3;sayeq2;dActivateAim;w2;sayaim;uActivateAim;tActivateCurrentItem;w1;sayfire;tReload;w6;sayreload;dReload;w1.5;sayhold;uReload;w3;sayend";
        }

        private static List<Step> Parse(string script)
        {
            var l = new List<Step>();
            foreach (var raw in script.Split(';'))
            {
                string t = raw.Trim(); if (t.Length == 0) continue;
                var s = new Step();
                if (t[0] == 'w' && float.TryParse(t.Substring(1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float w)) { s.Op = "w"; s.Wait = w; }
                else if (t.StartsWith("cap")) { s.Op = "cap"; s.Arg = t.Substring(3); s.Wait = 0.05f; }
                else if (t.StartsWith("say")) { s.Op = "say"; s.Arg = t.Substring(3); s.Wait = 0.05f; }
                else if (t == "grant") { s.Op = "grant"; s.Wait = 0.5f; }
                else if (t.StartsWith("qs")) { s.Op = "qs"; s.Arg = t.Substring(2); s.Wait = 0.3f; }
                else if (t.StartsWith("snap")) { s.Op = "snap"; s.Arg = t.Substring(4); s.Wait = 0.05f; }
                else if (t == "addrs") { s.Op = "addrs"; s.Wait = 0.1f; }
                else if (t == "menu" || t == "menuoff") { s.Op = t; s.Wait = 0.3f; }
                else if (t == "holster") { s.Op = "holster"; s.Wait = 0.1f; }
                else if (t.StartsWith("eb")) { s.Op = "eb"; s.Arg = t.Substring(2); s.Wait = 0.1f; }
                else if (t.StartsWith("eq")) { s.Op = "eq"; s.Arg = t.Substring(2); s.Wait = 0.1f; }
                else if (t.StartsWith("btn")) { s.Op = "btn"; s.Arg = t.Substring(3); s.Wait = 0.3f; }
                else if (t == "keys" || t == "rmitem" || t == "pages" || t == "jmats" || t == "hands" || t == "nextpage") { s.Op = t; s.Wait = 0.3f; }
                else if (t.StartsWith("track")) { s.Op = "track"; s.Arg = t.Substring(5); s.Wait = 0.05f; }
                else if (t.StartsWith("look")) { s.Op = "look"; s.Arg = t.Substring(4); s.Wait = 0.05f; }
                else if (t.StartsWith("fill")) { s.Op = "fill"; s.Arg = t.Substring(4); s.Wait = 0.5f; }
                else if (t.StartsWith("invt")) { s.Op = "invt"; s.Arg = t.Substring(4); s.Wait = 0.1f; }
                else if (t.StartsWith("inv")) { s.Op = "inv"; s.Arg = t.Substring(3); s.Wait = 0.1f; }
                else if (t == "probe") { s.Op = "probe"; s.Wait = 0.1f; }
                else if (t[0] == 't' || t[0] == 'd' || t[0] == 'u') { s.Op = t.Substring(0, 1); s.Arg = t.Substring(1); s.Wait = t[0] == 't' ? 0.3f : 0.05f; }
                else { MelonLogger.Warning("[demo-input] bad step '" + t + "'"); continue; }
                l.Add(s);
            }
            return l;
        }

        private static void GiveKeys(int max)
        {
            var pkh = PuzzleKeyHandler.instance;
            for (int i = 0; i < pkh.puzzleKeys.Count && max > 0; i++)
            {
                var k = pkh.puzzleKeys[i];
                if (k == null || pkh.ownedKeyTypes.Contains(k.keyType)) continue;
                pkh.ownedKeyTypes.Add(k.keyType); max--;
                MelonLogger.Msg($"[demo-input] key {k.keyType}");
            }
        }

        private static void Run(Step s)
        {
            switch (s.Op)
            {
                case "w": break;
                case "cap": MelonLogger.Msg($"[demo-input] CAP {s.Arg}"); break;
                case "say": MelonLogger.Msg($"[demo-input] ---- {s.Arg} ----"); Dump(); break;
                case "probe": Probe(); break;
                case "btn": Sync.InventoryProbe.PressTab(s.Arg); break;   // inventory header tab: btnAttachments / btnPuzzle Keys / btnInventory / btnJournal
                case "pages": { var rs = ReadableSwapper.instance; for (int i = 0; i < rs.allReadables.Count && i < 3; i++) rs.ownedReadables.Add(rs.allReadables[i]); MelonLogger.Msg($"[demo-input] journal pages owned={rs.ownedReadables.Count} of {rs.allReadables.Count}"); break; }
                case "track": Sync.InventoryProbe.Track(float.Parse(s.Arg, System.Globalization.CultureInfo.InvariantCulture)); break;   // log piece positions for N s
                case "look": { var a = s.Arg.Split(':'); Look(float.Parse(a[0]), float.Parse(a[1])); break; }   // look<dx>:<dy> mouse counts
                case "hands": Sync.InventoryProbe.DumpHands(); break;
                case "jmats": Sync.InventoryProbe.DumpJournalMats(); break;
                case "nextpage": ReadableSwapper.instance.NextReadable(); break;
                case "keys": GiveKeys(8); break;   // only keys with a PuzzleKey asset: the debug menu's "all" makes the Tools page throw
                case "rmitem": PlayerInventory.instance.items.RemoveAt(0); InventoryUI.instance.ResetSlots(); break;   // live slot change while open
                case "fill": Fill(s.Arg); break;   // fill[small|medium|large]: pack size + one of each loose item
                case "inv": Sync.InventoryProbe.Dump(s.Arg, false); break;      // 3D inventory state + slots
                case "invt": Sync.InventoryProbe.Dump(s.Arg, true); break;      // ... plus the full hierarchy
                case "grant": GrantAll(); break;
                case "qs": { var a = s.Arg.Split(':'); QuickSlot(int.Parse(a[0]), int.Parse(a[1])); break; }
                case "addrs": Addrs(); break;
                case "snap": Snap(s.Arg); break;
                case "menu": DebugMenu.SetOpen(true); break;
                case "menuoff": DebugMenu.SetOpen(false); break;
                case "holster": Player.instance.HolsterWeapon(); MelonLogger.Msg("[demo-input] HolsterWeapon()"); break;
                case "eq": Equip(int.Parse(s.Arg)); break;
                case "eb": EquipBypass(int.Parse(s.Arg)); break;
                case "t": SetAction(s.Arg, true); _releaseAction = s.Arg; _releaseAt = Time.time + 0.15f; break;
                case "d": SetAction(s.Arg, true); break;
                case "u": SetAction(s.Arg, false); break;
            }
        }

        private static void Dump()
        {
            var sb = new StringBuilder("[demo-input] state:");
            try
            {
                var pl = Player.instance;
                sb.Append($" noGuns={pl.isNoGuns} holsterDraw={pl.isHolsterDraw} ts={Time.timeScale} equipParent={(pl.equipmentParent != null ? pl.equipmentParent.activeSelf.ToString() : "null")}");
                foreach (var h in Player.instance.GetComponentsInChildren<GunHandler>(true))
                {
                    if (h == null || !h.gameObject.activeInHierarchy) continue;
                    sb.Append($" [{h.gameObject.name} sel={h.isSelected} aim={h.isAiming} rel={h.isReloading} holst={h.isHolstering} chk={h.isCheckingAmmo}/{h.isCheckAnimPlaying}]");
                }
            }
            catch (Exception e) { sb.Append(" err " + e.Message); }
            MelonLogger.Msg(sb.ToString());
            if (Environment.GetEnvironmentVariable("IBMP_DEMO_INPUT_VERBOSE") == "1") DumpWeapons();
        }

        private static void DumpBools(object o, string label)
        {
            var sb = new StringBuilder("[demo-input] bools " + label + ":");
            foreach (var pr in o.GetType().GetProperties())
                try { if (pr.PropertyType == typeof(bool) && pr.GetIndexParameters().Length == 0 && pr.CanRead) sb.Append(' ').Append(pr.Name).Append('=').Append(((bool)pr.GetValue(o)) ? "T" : "f"); } catch { }
            MelonLogger.Msg(sb.ToString());
        }

        private static void DumpSingletons()
        {
            var sb = new StringBuilder("[demo-input] singletons with true bools:");
            foreach (var t in typeof(Player).Assembly.GetTypes())
            {
                try
                {
                    var ip = t.GetProperty("instance", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                    if (ip == null) continue;
                    var o = ip.GetValue(null); if (o == null) continue;
                    var tr = new StringBuilder();
                    foreach (var pr in t.GetProperties())
                        try { if (pr.PropertyType == typeof(bool) && pr.GetIndexParameters().Length == 0 && pr.CanRead && pr.DeclaringType == t && (bool)pr.GetValue(o)) tr.Append(' ').Append(pr.Name); } catch { }
                    if (tr.Length > 0) sb.Append("\n   ").Append(t.Name).Append(':').Append(tr);
                }
                catch { }
            }
            MelonLogger.Msg(sb.ToString());
        }

        private static void DumpPlayerOffsets()
        {
            var pl = Player.instance;
            var sb = new StringBuilder("[demo-input] Player bool fields with offsets:");
            foreach (var pr in typeof(Player).GetProperties())
            {
                try
                {
                    if (pr.PropertyType != typeof(bool) || pr.DeclaringType != typeof(Player)) continue;
                    var f = Il2CppInterop.Runtime.IL2CPP.GetIl2CppField(Il2CppInterop.Runtime.Il2CppClassPointerStore<Player>.NativeClassPtr, pr.Name);
                    if (f == IntPtr.Zero) continue;
                    uint off = Il2CppInterop.Runtime.IL2CPP.il2cpp_field_get_offset(f);
                    sb.Append($" {pr.Name}@{off}={(((bool)pr.GetValue(pl)) ? "T" : "f")}");
                }
                catch { }
            }
            MelonLogger.Msg(sb.ToString());
        }

        private static void DumpWeapons()
        {
            DumpPlayerOffsets();
            DumpSingletons();
            DumpBools(Player.instance, "Player");
            try { DumpBools(InventoryUI.instance, "InventoryUI"); } catch { }
            try { DumpBools(BeltUI.instance, "BeltUI"); } catch { }
            try { DumpBools(MainMenu.instance, "MainMenu"); } catch { }
            var pl = Player.instance;
            var sb = new StringBuilder("[demo-input] weapons:");
            for (int i = 0; i < pl.weapons.Count; i++)
            {
                var w = pl.weapons[i]; if (w == null) continue;
                var gh = w.GetComponent<GunHandler>();
                var chain = new StringBuilder();
                for (var t = w.transform.parent; t != null && t != pl.transform; t = t.parent) chain.Append(t.name).Append(t.gameObject.activeSelf ? "+" : "-").Append('/');
                sb.Append($"\n   {w.name} self={w.activeSelf} hier={w.activeInHierarchy} sel={(gh != null ? gh.isSelected.ToString() : "?")} parents={chain}");
            }
            MelonLogger.Msg(sb.ToString());
        }

        // ---------------------------------------------------------------- weapons

        private static readonly string[] GunKeys = { null, "pistol", "smg", "doubleBarrel", "boltAction", "pumpAction", "pp91", "revolver", "sr3m" };   // by WeaponSync id

        private static void GrantAll()
        {
            var cam = PlayerCamera.instance; var pm = PlayerMovement.instance;
            MelonLogger.Msg($"[demo-input] before: cam.isActive={cam?.isActive} cam.enabled={cam?.enabled} pm.canMove={pm?.canMove} pm.enabled={pm?.enabled} timeScale={Time.timeScale} cursor={Cursor.lockState}");
            // same unlock the F1 menu does on close (the real player regains control then)
            if (cam != null) { cam.isActive = true; cam.enabled = true; }
            if (pm != null) { pm.canMove = true; pm.enabled = true; }
            Cursor.lockState = CursorLockMode.Locked;
            DemoGrantAll();
            try { InventoryUI.instance.SetWeaponSlots(); } catch (Exception e) { MelonLogger.Warning("[demo-input] SetWeaponSlots: " + e.Message); }
            var inv = PlayerInventory.instance;
            var sbq = new StringBuilder("[demo-input] granted all weapons + ammo; quickSlotGuns:");
            for (int i = 0; i < inv.quickSlotGuns.Length; i++) sbq.Append(' ').Append(inv.quickSlotGuns[i] != null ? inv.quickSlotGuns[i].name : "<null>");
            MelonLogger.Msg(sbq.ToString());
        }

        private static void Fill(string size)
        {
            var inv = PlayerInventory.instance;
            inv.backpackType = size == "large" ? PlayerInventory.Backpack.large : size == "medium" ? PlayerInventory.Backpack.medium : PlayerInventory.Backpack.small;
            inv.items.Clear();
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<AbstractInventoryItem>()))
            {
                var it = o.TryCast<AbstractInventoryItem>();
                if (it == null || it.inventorySlotObject == null) continue;
                MelonLogger.Msg($"[demo-input] item asset '{it.name}' type={it.GetIl2CppType().Name} slotObj={it.inventorySlotObject.name}");
                if (it.TryCast<Gun>() == null && inv.items.Count < 5) inv.items.Add(it);
            }
            DebugMenu.GrantAllWeapons();
            MelonLogger.Msg($"[demo-input] filled pack '{inv.backpackType}' with {inv.items.Count} items");
        }

        private static void DemoGrantAll() { DebugMenu.GrantAllWeapons(); }

        /// <summary>Put a firearm (WeaponSync id) into quick slot N (0-based) like dropping it on the slot in the inventory UI.</summary>
        private static void QuickSlot(int slot, int id)
        {
            var g = DebugMenu.ResolveGun(GunKeys[id]);
            PlayerInventory.instance.AssignGunToQuickSlot(g, slot);
            var inv = PlayerInventory.instance;
            var sb = new StringBuilder($"[demo-input] AssignGunToQuickSlot({g.name},{slot}); quickSlotGuns:");
            for (int i = 0; i < inv.quickSlotGuns.Length; i++) sb.Append(' ').Append(inv.quickSlotGuns[i] != null ? inv.quickSlotGuns[i].name : "<null>");
            MelonLogger.Msg(sb.ToString());
        }

        /// <summary>Harness fallback when Player.ActivateWeapon silently refuses (some game-state gate we could not identify): enable the
        /// weapon's GameObject under the equipment parent directly and disable the others.</summary>
        private static void EquipBypass(int id)
        {
            var pl = Player.instance;
            if (pl.equipmentParent != null && !pl.equipmentParent.activeSelf) pl.equipmentParent.SetActive(true);
            string want = Sync.WeaponSync.DefById((byte)id).Name;
            for (int i = 0; i < pl.weapons.Count; i++)
            {
                var w = pl.weapons[i]; if (w == null) continue;
                w.SetActive(w.name == want);
            }
            MelonLogger.Msg($"[demo-input] bypass-equip {want}");
        }

        /// <summary>Equip a firearm by WeaponSync id the way the debug menu does (Player.ActivateWeapon): a direct swap, no holster.</summary>
        private static void Equip(int id)
        {
            var g = DebugMenu.ResolveGun(GunKeys[id]);
            if (g == null) { MelonLogger.Warning("[demo-input] no gun for id " + id); return; }
            var pl = Player.instance;
            if (pl.equipmentParent != null && !pl.equipmentParent.activeSelf) { pl.equipmentParent.SetActive(true); MelonLogger.Msg("[demo-input] equipmentParent was inactive: activated"); }
            var sbw = new StringBuilder("[demo-input] Player.weapons:");
            for (int i = 0; i < pl.weapons.Count; i++) sbw.Append(' ').Append(pl.weapons[i] != null ? pl.weapons[i].name + (pl.weapons[i].activeSelf ? "(on)" : "") : "<null>");
            MelonLogger.Msg(sbw.ToString());
            DebugMenu.EquipWeapon(g, GunKeys[id]);
            MelonLogger.Msg($"[demo-input] ActivateWeapon({g.itemNameID ?? g.name}) id={id}");
        }

        /// <summary>Logs every renderer (and the active flag of its GameObject chain) under the selected handler, for diffing idle vs a state.</summary>
        private static void Snap(string label)
        {
            foreach (var h in Player.instance.GetComponentsInChildren<GunHandler>(false))
            {
                if (h == null || !h.gameObject.activeInHierarchy) continue;
                var sb = new StringBuilder($"[snap {label}] {h.gameObject.name}\n");
                foreach (var r in h.GetComponentsInChildren<Renderer>(true))
                {
                    if (r == null) continue;
                    var path = new StringBuilder(r.name);
                    for (var q = r.transform.parent; q != null && q != h.transform; q = q.parent) path.Insert(0, q.name + "/");
                    sb.Append($"  R {path} en={r.enabled} act={r.gameObject.activeInHierarchy} lp={r.transform.localPosition.ToString("F2")}\n");
                }
                MelonLogger.Msg(sb.ToString());
                return;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetModuleHandleA(string name);

        /// <summary>Logs IDA addresses (imagebase 0x180000000) of game methods, for decompiling in GameAssembly.dll.i64.</summary>
        private static void Addrs()
        {
            long b = GetModuleHandleA("GameAssembly.dll").ToInt64();
            foreach (var (t, n) in new[] { (typeof(InventoryUI), "GunToQuickSlot1"), (typeof(Player), "ActivateWeapon"), (typeof(Player), "HolsterWeapon"), (typeof(GunHandler), "CheckAmmo"),
                (typeof(GunHandler), "OnReloadPerformed"), (typeof(GunHandler), "OnReloadCanceled"), (typeof(GunHandler), "PlayCheckAmmoRoutine"), (typeof(GunHandler), "ReloadGun"),
                (typeof(GunHandler), "HolsterGun"), (typeof(GunHandler), "OnEnable"), (typeof(GunHandler), "Update"), (typeof(GunHandler), "ToggleAim"), (typeof(GunHandler), "DropMagAmmo"), (typeof(GunHandler), "EjectMagazine") })
            {
                try
                {
                    var m = HarmonyLib.AccessTools.Method(t, n);
                    IntPtr p = Net.NativeHooks.ResolveNative(m, t.Name + "." + n);
                    MelonLogger.Msg($"[demo-input] ADDR {t.Name}.{n} = 0x{(p.ToInt64() - b + 0x180000000):X}");
                }
                catch (Exception e) { MelonLogger.Msg($"[demo-input] ADDR {t.Name}.{n} err {e.Message}"); }
            }
        }

        // ---------------------------------------------------------------- probe

        private static void Probe()
        {
            var sb = new StringBuilder("[demo-input] PROBE\n");
            try
            {
                var inv = PlayerInventory.instance;
                if (inv != null)
                {
                    sb.Append("  inventory items: ");
                    for (int i = 0; i < inv.items.Count; i++) { var it = inv.items[i]; if (it != null) sb.Append(it.itemName).Append(" | "); }
                    sb.Append("\n  quickSlotGuns: ");
                    for (int i = 0; i < inv.quickSlotGuns.Length; i++) sb.Append(i).Append('=').Append(inv.quickSlotGuns[i] != null ? inv.quickSlotGuns[i].itemName : "<null>").Append(' ');
                    sb.Append("\n  guns: ");
                    void G(string n, Gun g) { sb.Append(n).Append('=').Append(g != null ? g.name : "<null>").Append(' '); }
                    G("pistol", inv.pistol); G("doubleBarrel", inv.doubleBarrel); G("smg", inv.smg); G("boltAction", inv.boltAction); G("revolver", inv.revolver);
                    G("pumpAction", inv.pumpAction); G("pp91", inv.pp91); G("sr3m", inv.sr3m);
                    sb.Append('\n');
                }
            }
            catch (Exception e) { sb.Append("  inventory err " + e.Message + "\n"); }
            try
            {
                var asset = Asset();
                foreach (var name in new[] { "SelectEquipmentSlot1", "SelectEquipmentSlot2", "SelectEquipmentSlot3", "SelectEquipmentSlot4", "SelectEquipmentSlot5", "SelectEquipmentSlot6", "HolsterEquipment", "Reload", "ActivateAim", "ActivateCurrentItem", "NextItem", "PreviousItem" })
                {
                    var a = FindAction(name);
                    sb.Append("  action ").Append(name).Append(": ");
                    if (a == null) { sb.Append("<null>\n"); continue; }
                    sb.Append("enabled=").Append(a.enabled).Append(" display='").Append(a.GetBindingDisplayString()).Append("' controls=");
                    var cs = a.controls;
                    for (int i = 0; i < cs.Count; i++) sb.Append(cs[i].path).Append(' ');
                    sb.Append('\n');
                }
            }
            catch (Exception e) { sb.Append("  bindings err " + e + "\n"); }
            try
            {
                foreach (var h in Player.instance.GetComponentsInChildren<GunHandler>(true))
                {
                    if (h == null || h.gameObject.name != "MP5") continue;
                    foreach (var kv in new[] { ("use", h.useStartedSub), ("aimToggle", h.aimToggleSub), ("aimRelease", h.aimReleaseSub), ("reloadPerf", h.reloadPerformedSub), ("reloadCancel", h.reloadCanceledSub), ("cock", h.cockGunSub) })
                    {
                        var a = kv.Item2?.action;
                        sb.Append("  MP5 sub ").Append(kv.Item1).Append(": ").Append(a != null ? a.name + " '" + a.GetBindingDisplayString() + "' " : "<null>");
                        if (a != null) { var cs = a.controls; for (int i = 0; i < cs.Count; i++) sb.Append(cs[i].path).Append(' '); }
                        sb.Append('\n');
                    }
                }
            }
            catch (Exception e) { sb.Append("  subs err " + e.Message + "\n"); }
            try
            {
                var asset = Asset();
                var maps = asset.actionMaps;
                for (int m = 0; m < maps.Count; m++)
                {
                    sb.Append("  map ").Append(maps[m].name).Append(": ");
                    var acts = maps[m].actions;
                    for (int i = 0; i < acts.Count; i++) { var a = acts[i]; sb.Append(a.name).Append("[").Append(a.GetBindingDisplayString()).Append("] "); }
                    sb.Append('\n');
                }
            }
            catch (Exception e) { sb.Append("  maps err " + e.Message + "\n"); }
            try
            {
                var subs = Il2Cpp.InputManager.activeSubscriptions;
                sb.Append("  activeSubscriptions=").Append(subs.Count).Append('\n');
                for (int i = 0; i < subs.Count; i++)
                {
                    var sub = subs[i]; if (sub == null || sub.action == null) continue;
                    string hn = "?"; try { hn = sub.handler.Method.DeclaringType.Name + "." + sub.handler.Method.Name; } catch { }
                    sb.Append("    sub ").Append(sub.action.actionMap.name).Append('/').Append(sub.action.name).Append(" type=").Append(sub.type.ToString()).Append(" en=").Append(sub.action.enabled).Append(" -> ").Append(hn).Append('\n');
                }
                var im = asset0();
                sb.Append("  itemMap enabled=").Append(im.FindActionMap("Item").enabled).Append(" playerMap=").Append(im.FindActionMap("Player").enabled).Append('\n');
            }
            catch (Exception e) { sb.Append("  subs2 err " + e.Message + "\n"); }
            try { sb.Append("  Keyboard=" + (Keyboard.current != null) + " Mouse=" + (Mouse.current != null) + " focused=" + Application.isFocused + "\n"); } catch { }
            MelonLogger.Msg(sb.ToString());
        }

        // ---------------------------------------------------------------- injection

        private static InputActionAsset asset0() => Asset();
        private static InputActionAsset Asset()
        {
            if (_asset != null) return _asset;
            var im = Il2Cpp.InputManager.InputMaster;
            _asset = im != null ? im.asset : null;
            return _asset;
        }

        private static InputAction FindAction(string name)
        {
            if (name == "@inv") return InventoryUI.instance?.inventorySub?.action;   // open/close the 3D inventory
            if (name == "@kick") return Player.instance?.kickSub?.action;
            if (name == "@swapl") return InventoryUI.instance?.swapLeftSub?.action;
            if (name == "@swap") return InventoryUI.instance?.swapRightSub?.action;  // next inventory menu page
            if (name == "@use" || name == "@act")   // the player's Interaction: use (doors, pickups) / activate
            {
                var it = UnityEngine.Object.FindObjectOfType<Interaction>();
                return it == null ? null : (name == "@use" ? it.usePerformedSub : it.activatePerformedSub)?.action;
            }
            if (name.StartsWith("@"))
            {
                GunHandler sel = null;
                foreach (var h in Player.instance.GetComponentsInChildren<GunHandler>(true))
                    if (h != null && h.gameObject.activeInHierarchy && h.isSelected) { sel = h; break; }
                if (sel == null) return null;
                switch (name)
                {
                    case "@fire": return sel.useStartedSub?.action;
                    case "@aim": return sel.aimToggleSub?.action;
                    case "@reload": return sel.reloadPerformedSub?.action;
                    case "@cock": return sel.cockGunSub?.action;
                }
                return null;
            }
            var asset = Asset();
            if (asset == null) return null;
            string want = name.Replace(" ", "");
            foreach (var mapName in new[] { "Item", "Player", "Inventory" })
            {
                var map = asset.FindActionMap(mapName);
                if (map == null) continue;
                var acts = map.actions;
                for (int i = 0; i < acts.Count; i++) if (acts[i].name.Replace(" ", "") == want) return acts[i];
            }
            return null;
        }

        private static void SetAction(string name, bool down)
        {
            var a = FindAction(name);
            if (a == null) { MelonLogger.Warning("[demo-input] no action " + name); return; }
            var cs = a.controls;
            if (cs.Count == 0) { MelonLogger.Warning("[demo-input] action has no controls " + name); return; }
            var c = cs[0];
            SetControl(c, down);
            _verify = c; _verifyAt = Time.frameCount + 2; _verifyLabel = $"{name} {(down ? "DOWN" : "UP")}";
        }

        private static InputControl _verify; private static int _verifyAt; private static string _verifyLabel;

        private static void Verify()
        {
            if (_verify == null || Time.frameCount < _verifyAt) return;
            var c = _verify; _verify = null;
            var b = c.TryCast<UnityEngine.InputSystem.Controls.ButtonControl>();
            var sb = c.stateBlock;
            MelonLogger.Msg($"[demo-input] verify {_verifyLabel} via {c.path}: isPressed={(b != null ? b.isPressed.ToString() : "?")} dev={c.device.name}#{c.device.deviceId} byteOff={sb.m_ByteOffset} devOff={c.device.stateBlock.m_ByteOffset} bit={sb._bitOffset_k__BackingField} bits={sb._sizeInBits_k__BackingField}");
        }

        private static unsafe void Look(float dx, float dy)
        {
            var dev = Mouse.current; var c = dev.delta;
            IntPtr mem = Marshal.AllocHGlobal(40);
            try
            {
                byte* b = (byte*)mem;
                for (int i = 0; i < 40; i++) b[i] = 0;
                *(int*)(b + 0) = ('D' << 24) | ('L' << 16) | ('T' << 8) | 'A';
                *(ushort*)(b + 4) = 36;
                *(ushort*)(b + 6) = (ushort)dev.deviceId;
                *(double*)(b + 8) = Time.realtimeSinceStartupAsDouble;
                *(int*)(b + 20) = (int)dev.stateBlock.format;
                *(uint*)(b + 24) = c.stateBlock.m_ByteOffset - dev.stateBlock.m_ByteOffset;
                *(float*)(b + 28) = dx; *(float*)(b + 32) = dy;
                InputSystem.QueueEvent(new InputEventPtr((InputEvent*)mem));
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        internal static unsafe void SetControl(InputControl c, bool down)
        {
            var dev = c.device;
            var sb = c.stateBlock;
            int absBit = (int)sb._bitOffset_k__BackingField;   // keyboard keys: bitOffset runs past 7 (byte 0 + bit 41)
            uint byteOff = sb.m_ByteOffset - dev.stateBlock.m_ByteOffset + (uint)(absBit / 8);
            int bit = absBit % 8;
            long key = ((long)dev.deviceId << 32) | byteOff;
            _shadow.TryGetValue(key, out byte cur);
            if (down) cur = (byte)(cur | (1 << bit)); else cur = (byte)(cur & ~(1 << bit));
            _shadow[key] = cur;

            const int size = 29;
            IntPtr mem = Marshal.AllocHGlobal(32);
            try
            {
                byte* b = (byte*)mem;
                for (int i = 0; i < 32; i++) b[i] = 0;
                *(int*)(b + 0) = ('D' << 24) | ('L' << 16) | ('T' << 8) | 'A';   // FourCC DLTA
                *(ushort*)(b + 4) = size;
                *(ushort*)(b + 6) = (ushort)dev.deviceId;
                *(double*)(b + 8) = Time.realtimeSinceStartupAsDouble;
                *(int*)(b + 16) = 0;
                *(int*)(b + 20) = (int)dev.stateBlock.format;                      // device state format
                *(uint*)(b + 24) = byteOff;
                b[28] = cur;
                InputSystem.QueueEvent(new InputEventPtr((InputEvent*)b));
            }
            finally { Marshal.FreeHGlobal(mem); }
        }
    }
}
