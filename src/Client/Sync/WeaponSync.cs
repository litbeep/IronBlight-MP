using System;
using System.Collections.Generic;
using System.Text;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    internal enum WeaponClass : byte { None = 0, Pistol, Revolver, Smg, Rifle, Shotgun, Melee }

    internal sealed class WeaponDef
    {
        public byte Id;
        public string Name;            // GunHandler GameObject name == Attachment Grid Object/Guns/<Name>
        public WeaponClass Cls;
        public float Length;           // target world length of the doll's gun model (m)
        public float GripFwd;          // grip position along the barrel axis, fraction from the rear
        public float GripUp;           // grip height fraction from the bottom of the model
        // Gun-model axes come from the main mesh's own local axes ranked by extent (0 = longest). Signs/ranks are
        // per-weapon overrides when the auto pick (longest = barrel pointing +, 2nd = up pointing +) is wrong.
        public int FwdRank = 0, UpRank = 1;
        public float FwdSign = 1f, UpSign = 1f;
        public string[] SoundHints;    // substrings (lowercase) for picking the fire sound from AudioManager
        public bool TwoHanded => Cls == WeaponClass.Smg || Cls == WeaponClass.Rifle || Cls == WeaponClass.Shotgun;
    }

    /// <summary>
    /// Equipped-weapon sync. The local player's active weapon is read by POLLING the GunHandlers under the
    /// Player (no hooks), packed into a WeaponState packet (id, flags, attachments) and sent on change and
    /// every ~2 s. Remote state is stored per peer and consumed by each doll's DollWeaponRig.
    /// </summary>
    internal static class WeaponSync
    {
        // Flag bits (WeaponState packet)
        public const ushort FlagDrawn = 1, FlagAiming = 2, FlagReloading = 4, FlagHolstering = 8,
                            FlagMeleeAttacking = 16, FlagIsMelee = 32;
        // Attachment bits
        public const byte AttLaser = 1, AttScope = 2, AttRedDot = 4, AttExtBarrel = 8, AttExtMag = 16,
                          AttMuzzleBrake = 32, AttSilencer = 64;

        public struct State
        {
            public byte Id;
            public ushort Flags;
            public byte Attach;
            public bool Has(ushort f) => (Flags & f) != 0;
        }

        // Stable id table. 0 = none / unarmed / consumable. Append only.
        public static readonly WeaponDef[] Defs =
        {
            new WeaponDef { Id = 1,  Name = "TT-33",       Cls = WeaponClass.Pistol,  Length = 0.20f, GripFwd = 0.22f, GripUp = 0.30f, SoundHints = new[] { "7.62", "pistol" } },
            new WeaponDef { Id = 2,  Name = "MP5",         Cls = WeaponClass.Smg,     Length = 0.50f, GripFwd = 0.38f, GripUp = 0.35f, SoundHints = new[] { "9mm", "smg", "mp5" } },
            new WeaponDef { Id = 3,  Name = "TOZ-34",      Cls = WeaponClass.Shotgun, Length = 0.90f, GripFwd = 0.34f, GripUp = 0.40f, SoundHints = new[] { "double", "shotgun", "12" } },
            new WeaponDef { Id = 4,  Name = "OTs-48K",     Cls = WeaponClass.Rifle,   Length = 1.00f, GripFwd = 0.36f, GripUp = 0.35f, SoundHints = new[] { "rifle", "sniper", "7.62" } },
            new WeaponDef { Id = 5,  Name = "RMB-93",      Cls = WeaponClass.Shotgun, Length = 0.95f, GripFwd = 0.34f, GripUp = 0.40f, SoundHints = new[] { "pump", "shotgun", "12" } },
            new WeaponDef { Id = 6,  Name = "PP-91 Kedr",  Cls = WeaponClass.Smg,     Length = 0.32f, GripFwd = 0.40f, GripUp = 0.35f, SoundHints = new[] { "9mm", "smg", "kedr" } },
            new WeaponDef { Id = 7,  Name = "OTs-20 Gnom", Cls = WeaponClass.Revolver,Length = 0.30f, GripFwd = 0.22f, GripUp = 0.30f, SoundHints = new[] { "magnum", "revolver" } },
            new WeaponDef { Id = 8,  Name = "SR-3M",       Cls = WeaponClass.Rifle,   Length = 0.65f, GripFwd = 0.38f, GripUp = 0.35f, SoundHints = new[] { "9x39", "rifle", "smg" } },
            new WeaponDef { Id = 9,  Name = "Lead Pipe",   Cls = WeaponClass.Melee,   Length = 0.60f, GripFwd = 0.15f, GripUp = 0.50f, SoundHints = new string[0] },
            new WeaponDef { Id = 10, Name = "Club",        Cls = WeaponClass.Melee,   Length = 0.60f, GripFwd = 0.15f, GripUp = 0.50f, SoundHints = new string[0] },
            new WeaponDef { Id = 11, Name = "Spade",       Cls = WeaponClass.Melee,   Length = 0.95f, GripFwd = 0.20f, GripUp = 0.50f, SoundHints = new string[0] },
        };

        public static WeaponDef DefById(int id)
        {
            foreach (var d in Defs) if (d.Id == id) return d;
            return null;
        }

        internal static byte IdForName(string n)
        {
            if (string.IsNullOrEmpty(n)) return 0;
            foreach (var d in Defs)
                if (string.Equals(d.Name, n, StringComparison.OrdinalIgnoreCase)) return d.Id;
            return 0;
        }

        // ---------------------------------------------------------------- local state (polled)

        private static GunHandler[] _handlers;
        private static IntPtr _handlersFor;
        private static float _nextPoll, _lastSend;
        private static State _lastSent;
        private static bool _sentOnce;
        private static bool _loggedMeleeWearErr;
        private static byte _lastLoggedLocalId = 255;

        private static GunHandler[] Handlers()
        {
            var p = Player.instance;
            if (p == null) { _handlers = null; return null; }
            bool stale = _handlers == null || _handlersFor != p.Pointer;
            if (!stale)
                foreach (var h in _handlers) if (h == null) { stale = true; break; }
            if (stale)
            {
                try
                {
                    var arr = p.GetComponentsInChildren<GunHandler>(true);
                    var list = new List<GunHandler>();
                    foreach (var h in arr)
                        if (h != null && IdForName(h.gameObject.name) != 0) list.Add(h);
                    _handlers = list.ToArray();
                    _handlersFor = p.Pointer;
                    var sb = new StringBuilder();
                    foreach (var h in _handlers) sb.Append(h.gameObject.name).Append('|');
                    MelonLogger.Msg($"[weapon] local weapon handlers: {_handlers.Length} ({sb})");
                }
                catch (Exception e) { MelonLogger.Warning("[weapon] handler scan: " + e.Message); _handlers = new GunHandler[0]; _handlersFor = p.Pointer; }
            }
            return _handlers;
        }

        /// <summary>The local player's GunHandler for a weapon id (null if not found).</summary>
        public static GunHandler HandlerFor(byte id)
        {
            var hs = Handlers();
            if (hs == null) return null;
            foreach (var h in hs) if (h != null && IdForName(h.gameObject.name) == id) return h;
            return null;
        }

        private static State ReadLocal()
        {
            var st = new State();
            var hs = Handlers();
            if (hs == null) return st;
            // Prefer the selected handler; with none selected, keep the last sent weapon if it is still active,
            // else the first active one.
            GunHandler best = null, sticky = null, first = null;
            foreach (var h in hs)
            {
                if (h == null || !h.gameObject.activeInHierarchy) continue;
                if (h.isSelected) { best = h; break; }
                if (first == null) first = h;
                if (sticky == null && _sentOnce && _lastSent.Id != 0 && IdForName(h.gameObject.name) == _lastSent.Id) sticky = h;
            }
            if (best == null) best = sticky ?? first;
            if (best == null) return st;
            st.Id = IdForName(best.gameObject.name);
            ushort f = FlagDrawn;
            if (best.isAiming) f |= FlagAiming;
            if (best.isReloading) f |= FlagReloading;
            if (best.isHolstering) f |= FlagHolstering;
            if (best.isMeleeAttacking || (best.isMeleeWeapon && best.isAttacking)) f |= FlagMeleeAttacking;
            if (best.isMeleeWeapon) f |= FlagIsMelee;
            st.Flags = f;
            if (best.isMeleeWeapon)
            {
                byte wear = 0;
                try
                {
                    if (best.brokenMeleeModel != null && best.brokenMeleeModel.activeSelf) wear = 2;
                    else if (best.damagedMeleeModel != null && best.damagedMeleeModel.activeSelf) wear = 1;
                    else if (best.normalMeleeModel != null && best.normalMeleeModel.activeSelf) wear = 0;
                }
                catch (Exception e)
                {
                    if (!_loggedMeleeWearErr) { _loggedMeleeWearErr = true; MelonLogger.Warning("[weapon] melee wear read: " + e.Message); }
                }
                st.Attach = wear;
            }
            else
            {
                byte a = 0;
                if (best.hasLaserSight) a |= AttLaser;
                if (best.hasScope) a |= AttScope;
                if (best.hasRedDot) a |= AttRedDot;
                if (best.hasExtendedBarrel) a |= AttExtBarrel;
                if (best.hasExtendedMag) a |= AttExtMag;
                if (best.hasMuzzleBrake) a |= AttMuzzleBrake;
                if (best.hasSilencer) a |= AttSilencer;
                st.Attach = a;
            }
            return st;
        }

        /// <summary>Call right before sending a PlayerShot: re-reads the weapon and sends WeaponState now if it changed,
        /// so the peer never plays the shot with a stale gun (the regular poll lags up to 100 ms).</summary>
        public static void FlushBeforeShot()
        {
            try
            {
                if (!CoopNet.IsRunning || Player.instance == null || DemoOn) return;
                var st = ReadLocal();
                if (_sentOnce && st.Id == _lastSent.Id && st.Flags == _lastSent.Flags && st.Attach == _lastSent.Attach) return;
                _lastSend = Time.time; _lastSent = st; _sentOnce = true; _nextPoll = Time.time + 0.1f;
                CoopNet.SendWeaponState(st.Id, st.Flags, st.Attach);
            }
            catch (Exception e) { MelonLogger.Warning("[weapon] flush: " + e.Message); }
        }

        /// <summary>Poll + broadcast the local weapon state. Call every frame from OnUpdate.</summary>
        public static void Tick()
        {
            if (!CoopNet.IsRunning) return;
            if (Player.instance == null) return;
            float now = Time.time;
            State st;
            if (DemoOn) st = DemoState(now);
            else
            {
                if (now < _nextPoll) return;
                _nextPoll = now + 0.1f;
                st = ReadLocal();
            }

            FpAnimSync.SenderTick(DemoOn ? st : (_sentOnce ? _lastSent : st));

            bool changed = !_sentOnce || st.Id != _lastSent.Id || st.Flags != _lastSent.Flags || st.Attach != _lastSent.Attach;
            if (!changed && now - _lastSend < 2f) return;
            if (changed && !DemoOn && st.Id != _lastLoggedLocalId)
            {
                _lastLoggedLocalId = st.Id;
                var d = DefById(st.Id);
                MelonLogger.Msg($"[weapon] local -> {(d != null ? d.Name : "none")} flags={st.Flags} attach={st.Attach}");
            }
            _lastSend = now; _lastSent = st; _sentOnce = true;
            CoopNet.SendWeaponState(st.Id, st.Flags, st.Attach);
        }

        // ---------------------------------------------------------------- remote state

        private static readonly Dictionary<int, State> _remote = new Dictionary<int, State>();

        public static void ApplyRemote(int key, byte id, ushort flags, byte attach)
        {
            var st = new State { Id = id, Flags = flags, Attach = attach };
            bool had = _remote.TryGetValue(key, out State old);
            _remote[key] = st;
            if (!had || old.Id != id || old.Flags != flags || old.Attach != attach)
            {
                var d = DefById(id);
                MelonLogger.Msg($"[weapon] peer {key} -> {(d != null ? d.Name : "none")} flags={flags} [{FlagString(flags)}] attach={attach}");
            }
        }

        public static bool TryGetRemote(int key, out State st) => _remote.TryGetValue(key, out st);
        public static void Forget(int key) => _remote.Remove(key);
        public static void Reset() { _remote.Clear(); _sentOnce = false; }

        private static string FlagString(ushort f)
        {
            var sb = new StringBuilder();
            if ((f & FlagDrawn) != 0) sb.Append("drawn ");
            if ((f & FlagAiming) != 0) sb.Append("aim ");
            if ((f & FlagReloading) != 0) sb.Append("reload ");
            if ((f & FlagHolstering) != 0) sb.Append("holster ");
            if ((f & FlagMeleeAttacking) != 0) sb.Append("swing ");
            if ((f & FlagIsMelee) != 0) sb.Append("melee ");
            return sb.ToString().Trim();
        }

        // ---------------------------------------------------------------- demo (IBMP_DEMO_WEAPON=1)

        // Scripted cycle on the SENDER: per firearm holstered -> lowered -> aiming (fake shots) -> reloading,
        // then a melee phase. IBMP_DEMO_WEAPON_ONLY=<id> repeats a single weapon; IBMP_DEMO_WEAPON_PITCH=<deg>
        // sends a fixed look pitch.
        private static readonly bool DemoOn = Environment.GetEnvironmentVariable("IBMP_DEMO_WEAPON") == "1";
        public static bool DemoActive => DemoOn;
        private const float DemoPhaseSeconds = 4f;
        private static List<(byte Id, string Phase)> _demoPhases;
        private static int _demoPhaseIdx = -1;
        private static float _demoStart = -1f, _demoNextShot;
        private static int _demoShots;

        public static float DemoPitch()
        {
            string s = Environment.GetEnvironmentVariable("IBMP_DEMO_WEAPON_PITCH");
            return float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : 0f;
        }

        public static float DemoYaw()
        {
            string s = Environment.GetEnvironmentVariable("IBMP_DEMO_WEAPON_YAW");
            return float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : 0f;
        }

        private static State DemoState(float now)
        {
            if (_demoPhases == null)
            {
                _demoPhases = new List<(byte, string)>();
                var onlySet = new HashSet<int>();
                foreach (var part in (Environment.GetEnvironmentVariable("IBMP_DEMO_WEAPON_ONLY") ?? "").Split(','))
                    if (int.TryParse(part.Trim(), out int oi)) onlySet.Add(oi);
                int only = onlySet.Count;
                foreach (var d in Defs)
                {
                    if (only != 0 && !onlySet.Contains(d.Id)) continue;
                    if (d.Cls == WeaponClass.Melee)
                    {
                        if (d.Id != 9 && only == 0) continue; // one melee in the full cycle
                        _demoPhases.Add((d.Id, "holstered"));
                        _demoPhases.Add((d.Id, "lowered"));
                        _demoPhases.Add((d.Id, "swing"));
                        continue;
                    }
                    _demoPhases.Add((d.Id, "holstered"));
                    _demoPhases.Add((d.Id, "lowered"));
                    _demoPhases.Add((d.Id, "aiming"));
                    _demoPhases.Add((d.Id, "reloading"));
                }
                if (_demoPhases.Count == 0) _demoPhases.Add((1, "lowered"));
                _demoStart = now;
            }
            // The reload phase runs 2.5x longer so the scripted full reload (see FpAnimSync.DemoDrive) can finish.
            float total = 0f;
            foreach (var q in _demoPhases) total += q.Phase == "reloading" ? DemoPhaseSeconds * 2.5f : DemoPhaseSeconds;
            float tt = (now - _demoStart) % total, acc = 0f; int idx = 0;
            for (int qi = 0; qi < _demoPhases.Count; qi++)
            {
                acc += _demoPhases[qi].Phase == "reloading" ? DemoPhaseSeconds * 2.5f : DemoPhaseSeconds;
                if (tt < acc) { idx = qi; break; }
            }
            var ph = _demoPhases[idx];
            var def = DefById(ph.Id);
            if (idx != _demoPhaseIdx)
            {
                _demoPhaseIdx = idx;
                _demoNextShot = now + 0.8f;
                MelonLogger.Msg($"[demo-weapon] phase {idx} '{(def != null ? def.Name : "?")} {ph.Phase}'");
            }
            var st = new State { Id = ph.Id };
            bool melee = def != null && def.Cls == WeaponClass.Melee;
            ushort f = 0;
            switch (ph.Phase)
            {
                case "holstered": st.Id = 0; break;
                case "lowered": f = FlagDrawn; break;
                case "aiming": f = FlagDrawn | FlagAiming; break;
                case "reloading": f = FlagDrawn | FlagReloading; break;
                case "swing":
                    f = FlagDrawn | FlagIsMelee;
                    // pulse the attack flag every 1.5 s for 0.5 s
                    if (((now - _demoStart) % 1.5f) < 0.5f) f |= FlagMeleeAttacking;
                    break;
            }
            if (melee) f |= FlagIsMelee;
            st.Flags = f;
            // Aiming phase shows every attachment part the model has (exercises the name-based toggling).
            st.Attach = ph.Phase == "aiming" && Environment.GetEnvironmentVariable("IBMP_DEMO_WEAPON_ATTACH") == "1" ? (byte)127 : (byte)0;
            if (ph.Phase == "aiming" && now >= _demoNextShot)
            {
                _demoNextShot = now + 0.6f;
                CoopNet.ReportLocalShot(++_demoShots, true);
            }
            return st;
        }

        // ---------------------------------------------------------------- fire sound per weapon

        private static readonly Dictionary<int, string> _soundCache = new Dictionary<int, string>();
        private static HashSet<string> _soundNames;

        /// <summary>The weapon's fire sound: AudioManager.equipmentSounds has one entry named exactly like the weapon
        /// ("TT-33", "MP5", "44 Magnum" for the OTs-20...) plus "&lt;name&gt; Silenced" for suppressed shots. Null = melee /
        /// unknown, caller falls back.</summary>
        public static string GunshotSoundFor(byte id, byte attach)
        {
            var def = DefById(id);
            if (def == null || def.Cls == WeaponClass.Melee) return null;
            bool sil = (attach & AttSilencer) != 0;
            int ck = id * 2 + (sil ? 1 : 0);
            if (_soundCache.TryGetValue(ck, out string s)) return s;
            var am = AudioManager.instance;
            if (am == null) return null;
            if (_soundNames == null || _soundNames.Count == 0)
            {
                var names = new List<string>();
                AddNames(am.equipmentSounds, names);
                _soundNames = new HashSet<string>(names);
            }
            string pick = null;
            string[] candidates = def.Id == 7 ? new[] { "OTs-20 Gnom", "44 Magnum" } : new[] { def.Name };
            foreach (var c in candidates)
            {
                if (sil && _soundNames.Contains(c + " Silenced")) { pick = c + " Silenced"; break; }
                if (_soundNames.Contains(c)) { pick = c; break; }
            }
            if (pick != null) _soundCache[ck] = pick;   // misses are retried (AudioManager may still be filling)
            MelonLogger.Msg($"[weapon] fire sound for {def.Name}{(sil ? " (silenced)" : "")}: {(pick ?? "<none, using fallback>")}");
            return pick;
        }

        private static void AddNames(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Sound> arr, List<string> into)
        {
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
            {
                var s = arr[i];
                if (s != null && !string.IsNullOrEmpty(s.name)) into.Add(s.name);
            }
        }
    }
}
