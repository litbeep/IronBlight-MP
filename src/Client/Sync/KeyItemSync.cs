using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using Il2Cpp;
using MelonLoader;
using System.Runtime.InteropServices;
using IronBlightMP.Hooks;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Polls inventory after the restore hook takes a baseline. A gain matching the player's aim
    /// broadcasts a pickup so peers can hide the object and show a notice. Door keys and single-use
    /// tools have one owner. The host tracks holdings, resolves duplicates and inherits leavers' items.
    /// The host's inventory is the shared pool of reusable tools and tapes. Clients send deltas and
    /// reconcile to the host's pool. A tape spent at a recorder asks the host to spend a tape and save.
    /// Kill switch: IBMP_NO_KEYITEM_SYNC=1.
    /// </summary>
    internal static class KeyItemSync
    {
        private static readonly bool Disabled =
            Environment.GetEnvironmentVariable("IBMP_NO_KEYITEM_SYNC") == "1";
        internal static bool IsDisabled => Disabled;

        private const float CandidateWindow = 5f;

        private const byte KindDoorKey = 1, KindTool = 2, KindCassette = 3;
        /// <summary>Delta-only marker (never in Snapshot/state): a tape spent at a recorder -> host saves.</summary>
        private const byte KindTapeSave = 4;
        private const float WarnInterval = 5f;

        // True while we're removing an object because a peer took it.
        internal static bool Suppress;

        private struct Candidate
        {
            public string Guid; public byte Kind; public int Value; public string Name; public float Time;
        }

        private static Candidate _cand;
        private static bool _hasCand;
        private static Candidate? _pressed;   // what the use key was pressed on: the aim can move on before the next tick sees the gain

        private static Dictionary<(byte, int), int> _owned = new Dictionary<(byte, int), int>();
        private static bool _haveBaseline;
        private static int _tapeUses;   // Player.UseCassette successes not yet matched to a cassette-count drop
        private static bool _savePending;
        private static float _saveSince;
        private static int _basePlayer, _baseHandler;
        private static (int player, int handler, float since)? _baselineWait;
        private static bool _extraTools;
        private static bool _carrying;
        private static readonly HashSet<int> _carry = new HashSet<int>();
        private static float _lastWarn = -100f;
        private static float _nextTick;
        private const float TickInterval = 0.1f;   // 10 Hz: the owned-set snapshot allocates; aim lasts far longer

        private static readonly HashSet<(string, byte, int)> _removed = new HashSet<(string, byte, int)>();

        internal static bool IsPunchCard(byte kind, int value) =>
            kind == KindTool && value == (int)PuzzleKey.KeyType.PunchCard;

        // ---- shared pool state (the host's own owned set is the pool) ----
        private const int MaxCount = 99;
        private const float BroadcastInterval = 10f;
        private const float AnnounceWindow = 10f;
        private const int MaxPendingDeltas = 256;

        private static readonly int _token = MakeToken();
        private static int _seq, _lastSentSeq;
        private static bool _wasConnected;
        private static bool _resyncOnEpoch;

        /// <summary>SaveSync: our or the teammate's campaign just changed. Runs synchronously (inside the packet or tick that
        /// changed it), so the old epoch's deltas, snapshot and holdings go BEFORE anything of the new epoch is accepted;
        /// a delta or holdings packet arriving right after the change is kept.</summary>
        internal static void OnCampaignEpoch(int epoch)
        {
            if (Disabled) return;
            MelonLogger.Msg($"[keypool] campaign epoch -> {epoch}: dropped {_pending.Count} queued delta(s) and the cached pool snapshot");
            _pending.Clear();
            _carrying = false;
            _carry.Clear();
            _snapEntries = null; _snapAcks = null; _snapFresh = false;
            ResetHoldings();
            _resyncOnEpoch = true;   // fresh-link resync once linked in the new epoch
        }
        private static bool _needReq;
        /// <summary>A peer is connected AND in the same campaign's world: only then are holdings / pool traffic exchanged.</summary>
        private static bool Linked => CoopNet.HasPeer && SaveSync.CampaignMatch;

        // Host: last acknowledged sequence per client token and deltas waiting for inventory.
        private static readonly Dictionary<int, int> _acks = new Dictionary<int, int>();
        private static readonly Queue<(int token, int seq, byte kind, int value, int delta)> _pending =
            new Queue<(int, int, byte, int, int)>();
        private static bool _dirty;
        private static float _nextBroadcast;
        private static int _hostSeq;

        // Client: last snapshot received from the host.
        private static Dictionary<(byte, int), int> _snapEntries;
        private static Dictionary<int, int> _snapAcks;
        private static bool _snapFresh;

        // Remembered names / recent pickup notices (per kind+value).
        private static readonly Dictionary<(byte, int), string> _names = new Dictionary<(byte, int), string>();
        private static readonly Dictionary<(byte, int), float> _announced = new Dictionary<(byte, int), float>();
        // Every key/tool this player has already held (process lifetime): a reload or reconnect that only
        // gives back what they had is not news, so the "Shared from your team" notice skips it.
        private static readonly HashSet<(byte, int)> _everHeld = new HashSet<(byte, int)>();

        // Held-tape count stamped into the host's save (vanilla never saves it); restored after a host load.
        private static int _pendingTapes = -1;
        private static float _pendingTapesUntil;

        internal static void SetPendingTapes(int n)
        {
            if (Disabled) return;
            _pendingTapes = n; _pendingTapesUntil = 0f;
            MelonLogger.Msg(n >= 0
                ? $"[keypool] save holds {n} held tape(s); restoring after the load"
                : "[keypool] no held-tape count in this save");
        }

        internal static void OnHostLoadEnded()
        {
            if (Disabled || _pendingTapes < 0) return;
            _pendingTapesUntil = UnityEngine.Time.unscaledTime + 10f;
            TryRestoreTapes();
        }

        private static void TryRestoreTapes()
        {
            if (_pendingTapes < 0 || _pendingTapesUntil == 0f) return;
            var player = Player.instance;
            if (player == null)
            {
                if (UnityEngine.Time.unscaledTime > _pendingTapesUntil)
                {
                    MelonLogger.Warning("[keypool] no Player after the load; giving up restoring held tapes");
                    _pendingTapes = -1; _pendingTapesUntil = 0f;
                }
                return;
            }
            int n = _pendingTapes;
            player.cassetteCount = n;
            if (_haveBaseline && player.GetInstanceID() == _basePlayer)
            {
                if (n > 0) _owned[(KindCassette, 0)] = n;
                else _owned.Remove((KindCassette, 0));
            }
            RefreshCassettes(player);
            MelonLogger.Msg($"[keypool] restored {n} held tape(s) from the save");
            _pendingTapes = -1; _pendingTapesUntil = 0f;
            _dirty = true;
        }

        private static int MakeToken()
        {
            int v;
            do { v = new System.Random(Guid.NewGuid().GetHashCode()).Next(); } while (v == 0);
            return v;
        }

        private static void ResetSession()
        {
            _baselineWait = null;
            _carrying = false;
            _carry.Clear();
            _pendingTapes = -1; _pendingTapesUntil = 0f;   // a session stopped mid-load never reaches the restore, and HostTick waits for it
            if (!_wasConnected && _acks.Count == 0 && _pending.Count == 0 && _snapEntries == null
                && _registry.Count == 0 && _holders.Count == 0 && _migrations.Count == 0) return;
            _wasConnected = false;
            ResetHoldings(true);
            _acks.Clear(); _pending.Clear();
            _snapEntries = null; _snapAcks = null; _snapFresh = false;
            _dirty = false; _needReq = false; _lastSentSeq = 0;
            _savePending = false; _tapeUses = 0;
            _announced.Clear();
        }

        public static void Tick()
        {
            if (Disabled) return;
            if (!CoopNet.IsRunning) { ResetSession(); return; }
            float t = UnityEngine.Time.unscaledTime;
            if (t < _nextTick) return;
            _nextTick = t + TickInterval;
            try
            {
                bool connected = Linked;
                if (connected != _wasConnected)
                {
                    _wasConnected = connected;
                    MelonLogger.Msg($"[keypool] {(connected ? "same-campaign teammate linked: resyncing pool and holdings" : "no same-campaign teammate: key sync paused")}");
                    if (!connected)
                    {
                        ResetHoldings();
                        MelonLogger.Msg($"[keypool] link lost: dropped {_pending.Count} queued delta(s) and the cached pool snapshot");
                        if (CoopNet.IsHost && !CoopNet.HasPeer)
                        {
                            foreach (var d in _pending)
                            {
                                if (d.kind != KindTool || IsSingleUse(d.value) || !ValidEntry(d.kind, d.value)) continue;
                                if (d.delta > 0) _carry.Add(d.value); else _carry.Remove(d.value);
                            }
                        }
                        _pending.Clear();
                        _snapEntries = null; _snapAcks = null; _snapFresh = false;
                    }
                    if (connected)
                    {
                        _lastSentSeq = 0;   // nothing outstanding on a fresh link
                        _needReq = true;
                        _dirty = true;
                        _holdersDirty = true;
                        _holdingsDirty = true;
                    }
                }
                if (_resyncOnEpoch && connected)
                {
                    _resyncOnEpoch = false;
                    _lastSentSeq = 0;
                    _needReq = true;
                    _dirty = true;
                    _holdersDirty = true;
                    _holdingsDirty = true;
                }

                if (CoopNet.IsHost) TryRestoreTapes();
                if (SaveSync.LocalLoading)
                {
                    _baselineWait = null;
                    return;
                }
                var player = Player.instance;
                var handler = PuzzleKeyHandler.instance;
                if (player == null || handler == null) { _baselineWait = null; return; }

                TrackAim();

                int playerId = player.GetInstanceID(), handlerId = handler.GetInstanceID();
                if (!_haveBaseline || playerId != _basePlayer || handlerId != _baseHandler)
                {
                    if (!_baselineWait.HasValue || _baselineWait.Value.player != playerId || _baselineWait.Value.handler != handlerId)
                        _baselineWait = (playerId, handlerId, t);
                    if (t - _baselineWait.Value.since < 10f) return;
                    Rebase(player, handler, restored: false);
                    MelonLogger.Warning("[keypool] inventory restore hook timed out; baseline taken");
                }

                if (_extraTools) TrimExtraTools(handler);
                var snap = Snapshot(player, handler);
                foreach (var k in snap.Keys) _everHeld.Add(k);
                var keys = new HashSet<(byte, int)>(snap.Keys);
                foreach (var k in _owned.Keys) keys.Add(k);
                foreach (var key in keys)
                {
                    snap.TryGetValue(key, out int now);
                    _owned.TryGetValue(key, out int before);
                    if (now == before) continue;
                    OnLocalChange(key.Item1, key.Item2, now - before);
                }
                _owned = snap;
                _tapeUses = 0;   // the detour and the count drop land in the same frame: nothing carries over

                if (CoopNet.IsHost) HostTick(t, player, handler);
                else ClientTick(player, handler);
            }
            catch (Exception e)
            {
                float now = UnityEngine.Time.time;
                if (now - _lastWarn > WarnInterval)
                {
                    _lastWarn = now;
                    MelonLogger.Warning("[keyitem] tick error: " + e.Message);
                }
            }
        }

        internal static void OnLoadStarted(bool catchUp)
        {
            if (Disabled) return;
            if (CoopNet.IsHost)
            {
                foreach (var d in _pending) Acknowledge(d.token, d.seq);
                _pending.Clear();
                _savePending = false;
                _carrying = false;
                _carry.Clear();
            }
            else if (CoopNet.IsClient && !catchUp)
            {
                _drops.Clear();
            }
        }

        /// <summary>Host: a joining client has loaded. A report it sent before that describes what it held then, not what its
        /// profile brought back, so its next report is the one to check for duplicates.</summary>
        internal static void OnPeerRestored(int peerKey)
        {
            if (_registry.TryGetValue(peerKey, out var hold)) hold.Resolved = false;
        }

        internal static void OnLevelExit()
        {
            if (!Disabled && CoopNet.IsHost && !SaveSync.LocalLoading) _carrying = true;
        }

        internal static void OnInventoryRestored(Player player)
        {
            if (Disabled || player == null) return;
            var handler = PuzzleKeyHandler.instance;
            if (handler == null) return;

            Rebase(player, handler, restored: true);
            int types = 0;
            foreach (var key in _owned.Keys)
                if (key.Item1 == KindTool) types++;
            MelonLogger.Msg($"[keypool] inventory restored: {types} tool type(s), baseline taken");
        }

        private static void Rebase(Player player, PuzzleKeyHandler handler, bool restored)
        {
            bool loading = SaveSync.LocalLoading;
            bool host = CoopNet.IsHost;
            if (loading || !host) _carry.Clear();
            else if (_carrying)
                foreach (var key in _owned.Keys)
                    if (key.Item1 == KindTool && !IsSingleUse(key.Item2)) _carry.Add(key.Item2);
            if (loading || restored) _carrying = false;

            _owned = Snapshot(player, handler);
            foreach (var key in _owned.Keys) _everHeld.Add(key);
            _basePlayer = player.GetInstanceID();
            _baseHandler = handler.GetInstanceID();
            _haveBaseline = true;
            _baselineWait = null;
            _hasCand = false;
            _pressed = null;
            _tapeUses = 0;

            if (host)
            {
                _dirty = true;
                _holdersDirty = true;
            }
            else
            {
                _needReq = true;
                _snapEntries = null; _snapAcks = null; _snapFresh = false;
                _holdingsDirty = true;
            }
        }

        /// <summary>A loaded scene restores its objects from the save, the same level again included: the same GUID can be taken again.</summary>
        internal static void OnWorldReset() => _removed.Clear();

        /// <summary>The local player uses what they aim at. A quick look-and-press can fall between two ticks.</summary>
        internal static void NotePress()
        {
            _pressed = AimedItem() ?? _pressed;
        }

        private static void TrackAim()
        {
            var aimed = AimedItem();
            if (aimed == null) return;
            _cand = aimed.Value;
            _hasCand = true;
        }

        internal static bool TryGetItem(InteractionObject io, out byte kind, out int value)
        {
            kind = 0;
            value = 0;
            if (io == null) return false;

            switch (io.objectType)
            {
                case InteractionObject.ObjectType.Key:
                    kind = KindDoorKey;
                    value = (int)io.doorKey;
                    return true;
                case InteractionObject.ObjectType.puzzleKey:
                    kind = KindTool;
                    value = (int)io.puzzleKeyType;
                    return true;
                case InteractionObject.ObjectType.casette:
                    kind = KindCassette;
                    return true;
                default:
                    return false;
            }
        }

        private static Candidate? AimedItem()
        {
            var inter = Interaction.instance;
            var go = inter != null ? inter.interactGO : null;
            if (go == null) return null;
            var io = go.GetComponent<InteractionObject>() ?? go.GetComponentInParent<InteractionObject>();
            if (!TryGetItem(io, out byte kind, out int value)) return null;

            string guid = LootSync.GuidOf(io.gameObject);
            if (string.IsNullOrEmpty(guid)) return null;

            return new Candidate
            {
                Guid = guid, Kind = kind, Value = value,
                Name = DisplayName(io, kind, value), Time = UnityEngine.Time.time,
            };
        }

        private static Dictionary<(byte, int), int> Snapshot(Player player, PuzzleKeyHandler handler)
        {
            var d = new Dictionary<(byte, int), int>();
            var keys = player.collectedKeys;
            if (keys != null)
            {
                foreach (var k in keys)
                {
                    var key = ((byte)1, (int)k);
                    d.TryGetValue(key, out int c); d[key] = c + 1;
                }
            }
            var tools = handler.ownedKeyTypes;
            if (tools != null)
            {
                int n = tools.Count;
                for (int i = 0; i < n; i++)
                {
                    var key = (KindTool, (int)tools[i]);
                    d.TryGetValue(key, out int c);
                    if (c > 0 && !IsSingleUse(key.Item2)) _extraTools = true;
                    else d[key] = c + 1;
                }
            }
            int tapes = player.cassetteCount;
            if (tapes > 0) d[(KindCassette, 0)] = tapes;
            return d;
        }

        private static void TrimExtraTools(PuzzleKeyHandler handler)
        {
            var tools = handler.ownedKeyTypes;
            if (tools != null)
            {
                var seen = new HashSet<int>();
                var removed = new Dictionary<int, int>();
                for (int i = 0; i < tools.Count; i++)
                {
                    int type = (int)tools[i];
                    if (IsSingleUse(type) || seen.Add(type)) continue;
                    tools.RemoveAt(i);
                    i--;
                    removed.TryGetValue(type, out int count);
                    removed[type] = count + 1;
                }
                foreach (var e in removed)
                    MelonLogger.Msg($"[keypool] removed {e.Value} duplicate(s) of {HumanizeKey(KindTool, e.Key)}");
            }
            _extraTools = false;
        }

        /// <summary>Player.UseCassette detour: a tape was spent at a tape recorder (main thread).</summary>
        internal static void OnTapeUsed()
        {
            if (Disabled) return;
            _tapeUses++;
            MelonLogger.Msg("[tapesave] local tape used at a tape recorder");
        }

        /// <summary>The local owned multiset changed by <paramref name="delta"/> (not caused by the pool).</summary>
        private static void OnLocalChange(byte kind, int value, int delta)
        {
            string tag = IsKeyItem(kind, value) ? "keyitem" : "keypool";
            string dest = IsKeyItem(kind, value) ? "holdings" : "pool";
            if (delta > 0 && !OnGained(kind, value))
                MelonLogger.Msg($"[{tag}] local gain {HumanizeKey(kind, value)} x{delta} without a world pickup (script/cutscene) -> {dest}");
            else if (delta < 0)
                MelonLogger.Msg($"[{tag}] local loss {HumanizeKey(kind, value)} x{-delta} -> {dest}");

            if (IsKeyItem(kind, value))
            {
                // Single-owner items: no pool delta. The host re-derives the table; a client reports its holdings.
                if (CoopNet.IsHost) { _holdersDirty = true; _dirty = true; }
                else _holdingsDirty = true;
                return;
            }

            int saves = 0;
            if (kind == KindCassette && delta < 0)
            {
                saves = Math.Min(_tapeUses, -delta);
                _tapeUses -= saves;
            }
            bool recorder = saves > 0;
            if (CoopNet.IsHost) { _dirty = true; return; }
            if (!Linked) return;
            if (recorder)
            {
                for (int i = 0; i < saves; i++)
                {
                    _seq++;
                    _lastSentSeq = _seq;
                    CoopNet.SendKeyPoolDelta(_token, _seq, KindTapeSave, 0, -1);
                }
                int rest = -delta - saves;
                if (rest > 0)
                {
                    _seq++;
                    _lastSentSeq = _seq;
                    CoopNet.SendKeyPoolDelta(_token, _seq, KindCassette, 0, -rest);
                }
                return;
            }
            _seq++;
            _lastSentSeq = _seq;
            CoopNet.SendKeyPoolDelta(_token, _seq, kind, value, delta);
        }

        private static bool OnGained(byte kind, int value)
        {
            bool Fits(Candidate x) => x.Kind == kind && x.Value == value && UnityEngine.Time.time - x.Time < CandidateWindow;
            bool pressed = _pressed.HasValue && Fits(_pressed.Value);
            if (pressed || (_hasCand && Fits(_cand)))
            {
                var c = pressed ? _pressed.Value : _cand;
                _pressed = null;
                _hasCand = false;
                if (!IsPunchCard(kind, value)) _removed.Add((c.Guid, kind, value));
                if (Linked) CoopNet.SendKeyItemPickup(c.Guid, c.Kind, c.Value, c.Name);
                else if (!IsPunchCard(kind, value)) ChangeLog.RecordHide(c.Guid, ChangeLog.HideItem);   // host alone: for the client that comes back
                _names[(kind, value)] = c.Name;
                MelonLogger.Msg($"[keyitem] local pickup '{c.Name}' kind={c.Kind} value={c.Value} guid={c.Guid} -> {(Linked ? "broadcast" : "not shared (teammate in another campaign's world)")}");
                return true;
            }
            return false;
        }

        // ---- pool: apply / reconcile ----

        private static bool ValidEntry(byte kind, int value)
        {
            try
            {
                if (kind == 1) return Enum.IsDefined(typeof(InteractionObject.DoorKey), value);
                if (kind == 2) return Enum.IsDefined(typeof(PuzzleKey.KeyType), value);
                if (kind == KindCassette) return value == 0;
            }
            catch { }
            return false;
        }

        /// <summary>Grant or remove an item, treating reusable tools as a set.
        /// Callers refresh the game and update the baseline. Returns true if inventory changed.</summary>
        private static bool ApplyOne(Player player, PuzzleKeyHandler handler, byte kind, int value, bool add)
        {
            if (kind == KindCassette)
            {
                if (add) { player.cassetteCount += 1; return true; }
                if (player.cassetteCount <= 0) return false;
                player.cassetteCount -= 1;
                return true;
            }
            if (kind == 1)
            {
                var set = player.collectedKeys;
                if (set == null) return false;
                var dk = (InteractionObject.DoorKey)value;
                return add ? set.Add(dk) : set.Remove(dk);
            }
            var list = handler.ownedKeyTypes;
            if (list == null)
            {
                if (!add) return false;
                list = new Il2CppSystem.Collections.Generic.List<PuzzleKey.KeyType>();
                handler.ownedKeyTypes = list;
            }
            var kt = (PuzzleKey.KeyType)value;
            bool reusable = !IsSingleUse(value);
            if (add)
            {
                if (reusable && list.Contains(kt)) return false;
                list.Add(kt);
                return true;
            }
            if (!list.Remove(kt)) return false;
            if (reusable)
                while (list.Remove(kt)) { }
            return true;
        }

        /// <summary>The owned tools changed. The tool page fills itself when it opens, so only an open one is redrawn. Never
        /// PuzzleKeyHandler.SetKeyStates: that is "take the selected tool in hand" and toggles the inventory.</summary>
        private static void RefreshTools()
        {
            try
            {
                var ui = InventoryUI.instance;
                if (ui != null && ui.isBackpackToggled && ui.isPuzzleMode) ui.ResetSlots();
            }
            catch (Exception e) { MelonLogger.Warning("[keypool] tool page refresh threw: " + e.Message); }
        }

        private static void RefreshCassettes(Player player)
        {
            try { player.UpdateCassettes(); }
            catch (Exception e) { MelonLogger.Warning("[keypool] UpdateCassettes threw: " + e.Message); }
        }

        // ---- host side ----

        /// <summary>Host: a client's owned set changed.</summary>
        public static void OnPoolDelta(int token, int seq, byte kind, int value, int delta)
        {
            if (Disabled || token == 0) return;
            if (CoopNet.IsHost && SaveSync.LocalLoading)
            {
                Acknowledge(token, seq);
                return;
            }
            if (_pending.Count >= MaxPendingDeltas) _pending.Dequeue();
            _pending.Enqueue((token, seq, kind, value, delta));
        }

        /// <summary>Host: a client (re)baselined and wants the pool.</summary>
        public static void OnPoolReq()
        {
            if (Disabled) return;
            _dirty = true;
        }

        private static bool Acknowledge(int token, int seq)
        {
            _acks.TryGetValue(token, out int last);
            if (seq <= last) return false;
            _acks[token] = seq;
            return true;
        }

        private static void HostTick(float t, Player player, PuzzleKeyHandler handler)
        {
            if (_pendingTapes >= 0) return;
            bool toolsChanged = false, changed = false, cassettesChanged = false;
            if (_savePending)
            {
                if (SaveSync.CanHostSave())
                {
                    _savePending = false;
                    MelonLogger.Msg("[tapesave] host SaveGame(false) for a teammate's tape");
                    SaveDetours.CallSaveGame(false);
                }
                else if (t - _saveSince > 30f)
                {
                    _savePending = false;
                    MelonLogger.Warning("[tapesave] host could not save within 30 s; dropped");
                }
            }
            foreach (int tool in _carry)
            {
                if (ApplyOne(player, handler, KindTool, tool, true)) toolsChanged = true;
            }
            _carry.Clear();
            if (toolsChanged) changed = _dirty = true;

            while (_pending.Count > 0 && Linked)   // unlinked: stay queued, the epoch check clears them
            {
                var d = _pending.Dequeue();
                if (!Acknowledge(d.token, d.seq)) continue;
                if (d.kind == KindTapeSave)
                {
                    if (d.value != 0 || d.delta != -1) continue;
                    if (ApplyOne(player, handler, KindCassette, 0, false))
                    {
                        changed = true; cassettesChanged = true;
                        RequestHostSave(t);
                        CoopMessages.Push("Your teammate saved the game at a tape recorder");
                    }
                    else MelonLogger.Msg("[tapesave] refused: pool has no tape");
                    _dirty = true;
                    continue;
                }
                if (!IsPooled(d.kind, d.value) || !ValidEntry(d.kind, d.value) || d.delta == 0) continue;   // per-player key items are not pooled
                int n = Math.Min(Math.Abs(d.delta), MaxCount);
                for (int i = 0; i < n; i++)
                {
                    if (ApplyOne(player, handler, d.kind, d.value, d.delta > 0))
                    {
                        changed = true;
                        if (d.kind == 2) toolsChanged = true;
                        if (d.kind == KindCassette) cassettesChanged = true;
                    }
                    else break;
                }
                MelonLogger.Msg($"[keypool] applied client delta {HumanizeKey(d.kind, d.value)} {d.delta:+#;-#} (seq {d.seq})");
                _dirty = true;
            }
            if (changed)
            {
                if (toolsChanged) RefreshTools();
                if (cassettesChanged) RefreshCassettes(player);
                _owned = Snapshot(player, handler);   // don't echo what the clients just told us
            }

            HostKeyItems(player, handler);

            if (!Linked) return;
            if (!_dirty && t < _nextBroadcast) return;
            _dirty = false;
            _nextBroadcast = t + BroadcastInterval;
            BroadcastState();
        }

        private static void RequestHostSave(float t)
        {
            if (!_savePending) _saveSince = t;
            _savePending = true;
        }

        private static void BroadcastState()
        {
            var w = new LiteNetLib.Utils.NetDataWriter();
            w.Put((byte)PacketType.KeyPoolState);
            w.Put(++_hostSeq);
            w.Put(_acks.Count);
            foreach (var a in _acks) { w.Put(a.Key); w.Put(a.Value); }
            var pooled = new List<KeyValuePair<(byte, int), int>>();
            foreach (var e in _owned) if (e.Value > 0 && IsPooled(e.Key.Item1, e.Key.Item2)) pooled.Add(e);
            w.Put(pooled.Count);
            foreach (var e in pooled) { w.Put(e.Key.Item1); w.Put(e.Key.Item2); w.Put(Math.Min(e.Value, MaxCount)); }
            CoopNet.SendKeyPoolState(w);
        }

        // ---- client side ----

        /// <summary>Client: store the host's pool snapshot; applied on the next tick.</summary>
        public static void OnPoolState(LiteNetLib.Utils.NetDataReader r)
        {
            if (Disabled) return;
            try
            {
                r.GetInt();   // hostSeq (informational)
                int na = r.GetInt();
                if (na < 0 || na > 64) return;
                var acks = new Dictionary<int, int>();
                for (int i = 0; i < na; i++) { int k = r.GetInt(); acks[k] = r.GetInt(); }
                int ne = r.GetInt();
                if (ne < 0 || ne > 256) return;
                var entries = new Dictionary<(byte, int), int>();
                for (int i = 0; i < ne; i++)
                {
                    byte kind = r.GetByte(); int value = r.GetInt(); int count = r.GetInt();
                    if (!IsPooled(kind, value) || !ValidEntry(kind, value) || count < 1 || count > MaxCount) continue;   // pool = tapes + reusable tools
                    entries[(kind, value)] = kind == KindTool ? 1 : count;
                }
                _snapEntries = entries; _snapAcks = acks; _snapFresh = true;
            }
            catch (Exception e) { MelonLogger.Warning("[keypool] bad state packet: " + e.Message); }
        }

        private static void ClientTick(Player player, PuzzleKeyHandler handler)
        {
            if (_drops.Count > 0 && Linked) ApplyDrops(player, handler);
            if (_holdingsDirty && Linked)
            {
                _holdingsDirty = false;
                SendHoldings();
            }
            if (_needReq && Linked)
            {
                _needReq = false;
                CoopNet.SendKeyPoolReq();
            }
            if (_snapFresh && _snapEntries != null && Linked) Reconcile(player, handler);
        }

        private static void Reconcile(Player player, PuzzleKeyHandler handler)
        {
            // Unacknowledged local deltas: this snapshot may predate them. Wait for a newer one.
            int ack = 0;
            if (_snapAcks != null) _snapAcks.TryGetValue(_token, out ack);
            if (ack < _lastSentSeq) return;
            _snapFresh = false;

            var have = new Dictionary<(byte, int), int>();
            foreach (var e in Snapshot(player, handler)) if (IsPooled(e.Key.Item1, e.Key.Item2)) have[e.Key] = e.Value;
            var keys = new HashSet<(byte, int)>(have.Keys);
            foreach (var k in _snapEntries.Keys) keys.Add(k);
            var added = new List<(byte, int)>();
            bool toolsChanged = false, cassettesChanged = false;
            foreach (var key in keys)
            {
                have.TryGetValue(key, out int h);
                _snapEntries.TryGetValue(key, out int want);
                if (want == h) continue;
                bool add = want > h;
                int n = Math.Abs(want - h);
                for (int i = 0; i < n; i++)
                {
                    if (!ApplyOne(player, handler, key.Item1, key.Item2, add)) break;
                    if (key.Item1 == 2) toolsChanged = true;
                    if (key.Item1 == KindCassette) cassettesChanged = true;
                }
                MelonLogger.Msg($"[keypool] reconcile {(add ? "+" : "-")}{n} {HumanizeKey(key.Item1, key.Item2)}");
                if (add) added.Add(key);
            }
            if (toolsChanged) RefreshTools();
            if (cassettesChanged) RefreshCassettes(player);
            _owned = Snapshot(player, handler);   // baseline now includes pool changes: no echo
            if (added.Count > 0) NoticeShared(added);
        }

        private static void NoticeShared(List<(byte, int)> added)
        {
            float now = UnityEngine.Time.time;
            var names = new List<string>();
            foreach (var key in added)
            {
                if (!_everHeld.Add(key)) continue;
                if (_announced.TryGetValue(key, out float at) && now - at < AnnounceWindow) continue;
                names.Add(_names.TryGetValue(key, out string n) && !string.IsNullOrEmpty(n) ? n : HumanizeKey(key.Item1, key.Item2));
            }
            if (names.Count == 0) return;
            const int Max = 4;
            string text = string.Join(", ", names.GetRange(0, Math.Min(Max, names.Count)));
            if (names.Count > Max) text += $" +{names.Count - Max} more";
            CoopMessages.Push("Shared from your team: " + text);
        }

        // ---- single-owner key items (kinds 1/2): holdings registry, holders table, drops, migration ----

        private sealed class PeerHold
        {
            public string Name = "A teammate";
            public Dictionary<(byte, int), int> Items = new Dictionary<(byte, int), int>();
            /// <summary>First report after (re)joining checked for duplicates. Only that one is: the world can hold several
            /// copies of a tool type (lockpicks), so a later matching pickup is a real second copy, not a duplicate.</summary>
            public bool Resolved;
        }

        private struct Holder { public byte Kind; public int Value; public int Key; public string Name; }

        private const int HostHolderKey = -1;
        private const int MaxHolders = 256;

        // Host: peerKey -> what that client reports holding (duplicates already removed).
        private static readonly Dictionary<int, PeerHold> _registry = new Dictionary<int, PeerHold>();
        // Host: latest KeyHoldings packet per peer, processed on the next HostTick.
        private static readonly Dictionary<int, List<(byte kind, int value, int count)>> _incoming =
            new Dictionary<int, List<(byte, int, int)>>();
        // Host: check unresolved reports against live holdings when migrating.
        private static readonly List<(string name, List<(byte kind, int value, int count)> items, bool unresolved)> _migrations =
            new List<(string, List<(byte, int, int)>, bool)>();
        // Both: who holds what (host builds it, clients receive it).
        private static List<Holder> _holders = new List<Holder>();
        private static bool _holdersDirty;
        private static float _nextHolders;
        // Client: report our holdings to the host on the next tick; drops received from the host.
        private static bool _holdingsDirty;
        private static readonly List<(byte kind, int value, int count, string holder)> _drops =
            new List<(byte, int, int, string)>();
        private static readonly Dictionary<int, float> _lockNoticeAt = new Dictionary<int, float>();
        private const float LockNoticeInterval = 4f;

        private static void ResetHoldings(bool full = false)
        {
            // Migrations survive a plain disconnect: the leaver's items still have to reach the host.
            if (full) _migrations.Clear();
            _registry.Clear(); _incoming.Clear(); _drops.Clear();
            _holders = new List<Holder>();
            _holdersDirty = false; _holdingsDirty = false;
        }

        /// <summary>Per-player (single-owner) key items: door keys and SINGLE-USE tools (PuzzleKey.usage).</summary>
        private static bool IsKeyItem(byte kind, int value) => kind == KindDoorKey || (kind == KindTool && IsSingleUse(value));
        /// <summary>Shared pool: tapes and reusable tools.</summary>
        private static bool IsPooled(byte kind, int value) => kind == KindCassette || (kind == KindTool && !IsSingleUse(value));

        // The game's own flag (PuzzleKey.usage on PuzzleKeyHandler.puzzleKeys), cached once read; until the handler exists
        // the known v1.08 single-use set is used (same answer, checked 2026-12-20).
        private static readonly HashSet<int> KnownSingleUse = new HashSet<int>
        {
            (int)PuzzleKey.KeyType.CarBattery, (int)PuzzleKey.KeyType.CircuitBoard, (int)PuzzleKey.KeyType.PumpGauge,
            (int)PuzzleKey.KeyType.ConnectorKey, (int)PuzzleKey.KeyType.MidtownKey, (int)PuzzleKey.KeyType.WorkshopAlleyKey,
            (int)PuzzleKey.KeyType.PunchCard,
        };
        private static HashSet<int> _singleUse;
        private static bool IsSingleUse(int type)
        {
            if (_singleUse == null)
            {
                try
                {
                    var keys = PuzzleKeyHandler.instance != null ? PuzzleKeyHandler.instance.puzzleKeys : null;
                    if (keys != null && keys.Count > 0)
                    {
                        var set = new HashSet<int>();
                        foreach (var k in keys) if (k != null && k.usage == PuzzleKey.Usage.SingleUse) set.Add((int)k.keyType);
                        _singleUse = set;
                        MelonLogger.Msg($"[keyitem] single-use key items from the game: {set.Count} type(s)");
                    }
                }
                catch (Exception e) { MelonLogger.Warning("[keyitem] reading PuzzleKey.usage threw: " + e.Message); }
            }
            return (_singleUse ?? KnownSingleUse).Contains(type);
        }

        /// <summary>A PuzzleKey.KeyType name as the save writes it: is that tool single-use?</summary>
        internal static bool IsSingleUseName(string name) =>
            Enum.TryParse<PuzzleKey.KeyType>(name, out var type) && IsSingleUse((int)type);

        private static void RefreshKeys(Player player)
        {
            try { player.SetKeys(); }
            catch (Exception e) { MelonLogger.Warning("[keyitem] SetKeys threw: " + e.Message); }
        }

        private static List<(byte kind, int value, int count)> LocalHoldings()
        {
            var l = new List<(byte, int, int)>();
            foreach (var e in _owned)
                if (IsKeyItem(e.Key.Item1, e.Key.Item2)) l.Add((e.Key.Item1, e.Key.Item2, e.Value));
            return l;
        }

        /// <summary>Client: report our key items to the host (full list).</summary>
        private static void SendHoldings()
        {
            var w = new LiteNetLib.Utils.NetDataWriter();
            w.Put((byte)PacketType.KeyHoldings);
            var l = LocalHoldings();
            w.Put(l.Count);
            foreach (var e in l) { w.Put(e.kind); w.Put(e.value); w.Put(e.count); }
            CoopNet.SendKeyHoldings(w);
            MelonLogger.Msg($"[keyitem] reported {l.Count} key item(s) to the host");
        }

        /// <summary>Host: a client's full key-item list arrived.</summary>
        public static void OnHoldings(int peerKey, LiteNetLib.Utils.NetDataReader r)
        {
            if (Disabled) return;
            try
            {
                int n = r.GetInt();
                if (n < 0 || n > MaxHolders) return;
                var l = new List<(byte, int, int)>();
                for (int i = 0; i < n; i++)
                {
                    byte kind = r.GetByte(); int value = r.GetInt(); int count = r.GetInt();
                    if (!IsKeyItem(kind, value) || !ValidEntry(kind, value) || count < 1 || count > MaxCount) continue;
                    l.Add((kind, value, kind == 1 ? 1 : count));
                }
                _incoming[peerKey] = l;
            }
            catch (Exception e) { MelonLogger.Warning("[keyitem] bad holdings packet: " + e.Message); }
        }

        /// <summary>Host: a client's connection ended (call BEFORE PlayerSync.RemovePeer so the name is still known).
        /// Whatever they held moves to the host on the next tick.</summary>
        public static void HostOnPeerLeft(int peerKey)
        {
            if (Disabled) return;
            try
            {
                _incoming.TryGetValue(peerKey, out var items);
                _incoming.Remove(peerKey);
                _registry.TryGetValue(peerKey, out var hold);
                _registry.Remove(peerKey);
                if (hold != null) _holdersDirty = true;
                if (items == null && hold != null)
                {
                    items = new List<(byte, int, int)>();
                    foreach (var e in hold.Items) items.Add((e.Key.Item1, e.Key.Item2, e.Value));
                }
                if (items == null || items.Count == 0) return;
                string name = PlayerSync.PeerName(peerKey, hold?.Name ?? "A teammate");
                _migrations.Add((name, items, hold == null || !hold.Resolved));
                MelonLogger.Msg($"[keyitem] {name} left holding {items.Count} key item(s); migrating to the host");
            }
            catch (Exception e) { MelonLogger.Warning("[keyitem] peer-left handling threw: " + e.Message); }
        }

        private static bool HostOwns(byte kind, int value) => _owned.ContainsKey((kind, value));

        /// <summary>Host: migrate leavers' items, resolve incoming holdings and update the holders table.</summary>
        private static void HostKeyItems(Player player, PuzzleKeyHandler handler)
        {
            bool toolsChanged = false, keysChanged = false, hostChanged = false;

            // 1. Leavers' items move to the host.
            if (_migrations.Count > 0)
            {
                var migrated = new HashSet<(byte, int)>();
                foreach (var m in _migrations)
                {
                    var names = new List<string>();
                    foreach (var it in m.items)
                    {
                        if (!ValidEntry(it.kind, it.value)) continue;
                        var key = (it.kind, it.value);
                        if (it.kind == KindDoorKey && (HostOwns(it.kind, it.value) || migrated.Contains(key))) continue;
                        if (m.unresolved && (migrated.Contains(key) || HolderOtherThan(HostHolderKey, key) != null)) continue;
                        int n = it.kind == 1 ? 1 : it.count;
                        for (int i = 0; i < n; i++)
                        {
                            if (!ApplyOne(player, handler, it.kind, it.value, true)) break;
                            hostChanged = true;
                            migrated.Add(key);
                            if (it.kind == 1) keysChanged = true; else toolsChanged = true;
                        }
                        _everHeld.Add((it.kind, it.value));
                        names.Add(HumanizeKey(it.kind, it.value));
                    }
                    if (names.Count > 0)
                        CoopMessages.Push($"{m.name} left - you now carry the {string.Join(", ", names)}");
                }
                _migrations.Clear();
                if (hostChanged)
                {
                    if (keysChanged) RefreshKeys(player);
                    if (toolsChanged) RefreshTools();
                    _owned = Snapshot(player, handler);
                }
                _holdersDirty = true;
            }

            // 2. Incoming holdings: the host's own copy wins, then the first reporter.
            if (_incoming.Count > 0)
            {
                var keys = new List<int>(_incoming.Keys);
                foreach (int peer in keys)
                {
                    var list = _incoming[peer];
                    _incoming.Remove(peer);
                    var hold = GetHold(peer);
                    var items = new Dictionary<(byte, int), int>();
                    var drops = new List<(byte, int, int, string)>();
                    foreach (var e in list)
                    {
                        var k = (e.kind, e.value);
                        string other = hold.Resolved ? null : HolderOtherThan(peer, k);
                        if (other != null) drops.Add((e.kind, e.value, e.count, other));
                        else items[k] = e.count;
                    }
                    bool same = items.Count == hold.Items.Count;
                    if (same) foreach (var e in items) { if (!hold.Items.TryGetValue(e.Key, out int c) || c != e.Value) { same = false; break; } }
                    hold.Items = items;
                    if (!same) _holdersDirty = true;
                    if (drops.Count > 0) SendDrops(peer, drops);
                    hold.Resolved = true;
                }
            }

            // Old pooled saves / keys migrated on disconnect are settled by the first report above (host keeps).
            // No later duplicate rule: a pickup is hidden for everyone, so a later same-type gain is another copy.

            if (_holdersDirty || HostHoldersChanged()) RebuildHolders();
            if (Linked && (_holdersDirty || UnityEngine.Time.unscaledTime >= _nextHolders))
            {
                _holdersDirty = false;
                _nextHolders = UnityEngine.Time.unscaledTime + BroadcastInterval;
                BroadcastHolders();
            }
        }

        private static PeerHold GetHold(int peer)
        {
            if (!_registry.TryGetValue(peer, out var h)) _registry[peer] = h = new PeerHold();
            h.Name = PlayerSync.PeerName(peer, h.Name);
            return h;
        }

        /// <summary>Name of whoever else (host, or another peer) holds that key item; null if nobody.</summary>
        private static string HolderOtherThan(int peer, (byte, int) k)
        {
            if (HostOwns(k.Item1, k.Item2)) return PlayerSync.LocalPlayerName();
            foreach (var kv in _registry)
                if (kv.Key != peer && kv.Value.Items.ContainsKey(k)) return PlayerSync.PeerName(kv.Key, kv.Value.Name);
            return null;
        }

        private static bool HostHoldersChanged()
        {
            // The host's own inventory feeds the table: compare against the last build.
            int n = 0;
            foreach (var h in _holders) if (h.Key == HostHolderKey) n++;
            int mine = 0;
            foreach (var e in _owned) if (IsKeyItem(e.Key.Item1, e.Key.Item2)) mine++;
            return n != mine;
        }

        private static void RebuildHolders()
        {
            var l = new List<Holder>();
            string me = PlayerSync.LocalPlayerName();
            foreach (var e in _owned)
                if (IsKeyItem(e.Key.Item1, e.Key.Item2)) l.Add(new Holder { Kind = e.Key.Item1, Value = e.Key.Item2, Key = HostHolderKey, Name = me });
            foreach (var kv in _registry)
                foreach (var e in kv.Value.Items)
                    l.Add(new Holder { Kind = e.Key.Item1, Value = e.Key.Item2, Key = kv.Key, Name = PlayerSync.PeerName(kv.Key, kv.Value.Name) });
            _holders = l;
        }

        private static void BroadcastHolders()
        {
            var w = new LiteNetLib.Utils.NetDataWriter();
            w.Put((byte)PacketType.KeyHolders);
            int n = Math.Min(_holders.Count, MaxHolders);
            w.Put(n);
            for (int i = 0; i < n; i++)
            {
                var h = _holders[i];
                w.Put(h.Kind); w.Put(h.Value); w.Put(h.Key); w.Put(h.Name ?? "");
            }
            CoopNet.SendKeyHolders(w);
        }

        private static void SendDrops(int peer, List<(byte kind, int value, int count, string holder)> drops)
        {
            var w = new LiteNetLib.Utils.NetDataWriter();
            w.Put((byte)PacketType.KeyDrop);
            w.Put(drops.Count);
            foreach (var d in drops) { w.Put(d.kind); w.Put(d.value); w.Put(d.count); w.Put(d.holder ?? ""); }
            CoopNet.SendKeyDrop(peer, w);
            foreach (var d in drops)
                MelonLogger.Msg($"[keyitem] duplicate {HumanizeKey(d.kind, d.value)} from peer {peer}: {d.holder} keeps it -> KeyDrop");
        }

        /// <summary>Client: the host's holders table.</summary>
        public static void OnHolders(LiteNetLib.Utils.NetDataReader r)
        {
            if (Disabled) return;
            try
            {
                int n = r.GetInt();
                if (n < 0 || n > MaxHolders) return;
                var l = new List<Holder>();
                for (int i = 0; i < n; i++)
                {
                    byte kind = r.GetByte(); int value = r.GetInt(); int key = r.GetInt(); string name = r.GetString();
                    if (IsKeyItem(kind, value) && ValidEntry(kind, value)) l.Add(new Holder { Kind = kind, Value = value, Key = key, Name = name });
                }
                _holders = l;
            }
            catch (Exception e) { MelonLogger.Warning("[keyitem] bad holders packet: " + e.Message); }
        }

        /// <summary>Client: the host says a teammate already carries these; remove our copies on the next tick.</summary>
        public static void OnDrop(LiteNetLib.Utils.NetDataReader r)
        {
            if (Disabled) return;
            try
            {
                int n = r.GetInt();
                if (n < 0 || n > MaxHolders) return;
                for (int i = 0; i < n; i++)
                {
                    byte kind = r.GetByte(); int value = r.GetInt(); int count = r.GetInt(); string holder = r.GetString();
                    if (IsKeyItem(kind, value) && ValidEntry(kind, value)) _drops.Add((kind, value, count, holder));
                }
            }
            catch (Exception e) { MelonLogger.Warning("[keyitem] bad drop packet: " + e.Message); }
        }

        private static void ApplyDrops(Player player, PuzzleKeyHandler handler)
        {
            bool keysChanged = false, toolsChanged = false;
            foreach (var d in _drops)
            {
                bool removed = false;
                int n = d.kind == 1 ? 1 : Math.Min(d.count, MaxCount);
                for (int i = 0; i < n; i++)
                {
                    if (!ApplyOne(player, handler, d.kind, d.value, false)) break;
                    removed = true;
                }
                if (!removed) continue;
                if (d.kind == 1) keysChanged = true; else toolsChanged = true;
                string holder = string.IsNullOrEmpty(d.holder) ? "Your teammate" : d.holder;
                CoopMessages.Push($"{holder} already carries the {HumanizeKey(d.kind, d.value)}");
                MelonLogger.Msg($"[keyitem] dropped duplicate {HumanizeKey(d.kind, d.value)} ({holder} keeps it)");
            }
            _drops.Clear();
            if (keysChanged) RefreshKeys(player);
            if (toolsChanged) RefreshTools();
            _owned = Snapshot(player, handler);
            _holdingsDirty = true;
        }

        // ---- lock notice ----

        /// <summary>The notice for the lock this object is (null if none): a locked door or puzzle lock whose key
        /// item a teammate holds and the local player lacks.</summary>
        internal static string LockNoticeFor(GameObject go, out string why)
        {
            why = "no object";
            if (go == null) return null;
            var player = Player.instance; var handler = PuzzleKeyHandler.instance;
            if (player == null || handler == null) { why = "no player"; return null; }

            var wanted = new List<(byte kind, int value)>();
            var pl = go.GetComponent<PuzzleLock>() ?? go.GetComponentInParent<PuzzleLock>();
            if (pl != null && !pl.isUnlocked)
            {
                var kts = pl.keyTypes;
                if (kts != null)
                    for (int i = 0; i < kts.Count; i++)
                    {
                        var kv = kts[i];
                        if (kv == null) continue;
                        // Il2CppInterop misreads this generic class's fields; IDA shows the key int at +24.
                        int kt = Marshal.ReadInt32(kv.Pointer, 24);
                        if (kt != (int)PuzzleKey.KeyType.None && Enum.IsDefined(typeof(PuzzleKey.KeyType), kt)) wanted.Add((2, kt));
                    }
            }
            if (wanted.Count == 0)   // no PuzzleLock, an unlocked one, or one without key types: a key door?
            {
                var io = go.GetComponent<InteractionObject>() ?? go.GetComponentInParent<InteractionObject>();
                if (io == null) { why = "no interaction object"; return null; }
                int dk = (int)io.doorKey;
                if (io.isLocked && dk >= (int)InteractionObject.DoorKey.redKey && dk <= (int)InteractionObject.DoorKey.blackKey)
                    wanted.Add((1, dk));
                else if (io.isLocked && io.doorKey == InteractionObject.DoorKey.puzzleLocked
                    && io.puzzleKeyType != PuzzleKey.KeyType.None
                    && Enum.IsDefined(typeof(PuzzleKey.KeyType), (int)io.puzzleKeyType))
                    wanted.Add((2, (int)io.puzzleKeyType));
                if (wanted.Count == 0) { why = $"not a key lock (doorKey={io.doorKey}, locked={io.isLocked})"; return null; }
            }
            if (wanted.Count == 0) { why = "not a key lock"; return null; }

            foreach (var w in wanted)
                if (w.kind == 1 ? (player.collectedKeys != null && player.collectedKeys.Contains((InteractionObject.DoorKey)w.value))
                                : OwnedToolCount(handler, w.value) > 0)
                { why = "local player has it"; return null; }
            foreach (var w in wanted)
                foreach (var h in _holders)
                {
                    if (h.Kind != w.kind || h.Value != w.value) continue;
                    why = $"held by {h.Name}";
                    return $"{(string.IsNullOrEmpty(h.Name) ? "Your teammate" : h.Name)} has the {HumanizeKey(w.kind, w.value)}";
                }
            why = "nobody holds it (wants " + string.Join(", ", wanted.ConvertAll(w => w.kind + ":" + w.value)) + ")";
            return null;
        }

        private static int OwnedToolCount(PuzzleKeyHandler handler, int type)
        {
            var tools = handler.ownedKeyTypes;
            if (tools == null) return 0;
            int c = 0, n = tools.Count;
            for (int i = 0; i < n; i++) if ((int)tools[i] == type) c++;
            return c;
        }

        /// <summary>Interaction.Interact prefix: the player pressed use on whatever they aim at.</summary>
        internal static void OnInteract()
        {
            if (Disabled || !CoopNet.IsRunning) return;
            NotePress();
            if (!Linked) return;
            var go = Interaction.instance != null ? Interaction.instance.interactGO : null;
            if (go == null) return;
            string msg = LockNoticeFor(go, out _);
            if (msg == null) return;
            int id = go.GetInstanceID();
            float t = UnityEngine.Time.unscaledTime;
            if (_lockNoticeAt.TryGetValue(id, out float at) && t - at < LockNoticeInterval) return;
            _lockNoticeAt[id] = t;
            if (_lockNoticeAt.Count > 64) _lockNoticeAt.Clear();
            CoopMessages.Push(msg);
        }

        /// <summary>Bench (AiTest keyholders): the holders table (host: the registry-built one; client: the last received).</summary>
        internal static Dictionary<string, object> BenchHolders()
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var h in _holders)
                list.Add(new Dictionary<string, object>
                {
                    ["kind"] = (int)h.Kind, ["value"] = h.Value, ["item"] = HumanizeKey(h.Kind, h.Value),
                    ["holderKey"] = h.Key, ["holder"] = h.Name,
                });
            var reg = new List<Dictionary<string, object>>();
            foreach (var kv in _registry)
                reg.Add(new Dictionary<string, object> { ["peer"] = kv.Key, ["name"] = kv.Value.Name, ["items"] = kv.Value.Items.Count });
            return new Dictionary<string, object>
            {
                ["role"] = CoopNet.IsHost ? "host" : "client", ["holders"] = list, ["registry"] = reg,
                ["local"] = LocalHoldings().ConvertAll(e => (object)$"{e.kind}:{e.value}x{e.count}"),
            };
        }

        /// <summary>Bench (AiTest lockcheck): the notice this object would give (no throttle, nothing shown).</summary>
        internal static Dictionary<string, object> BenchLockCheck(GameObject go)
        {
            string msg = LockNoticeFor(go, out string why);
            return new Dictionary<string, object> { ["notice"] = msg, ["reason"] = why };
        }

        /// <summary>Bench (AiTest keypool): optionally grant/remove locally as if the game did it, then list
        /// the local owned multiset.</summary>
        internal static List<Dictionary<string, object>> BenchPool(string give, string remove)
        {
            var player = Player.instance ?? throw new InvalidOperationException("no local player");
            var handler = PuzzleKeyHandler.instance ?? throw new InvalidOperationException("no PuzzleKeyHandler");
            foreach (var (spec, add) in new[] { (give, true), (remove, false) })
            {
                if (string.IsNullOrEmpty(spec)) continue;
                var parts = spec.Split(':');
                if (parts.Length != 2 || !byte.TryParse(parts[0], out byte kind) || !int.TryParse(parts[1], out int value) || !ValidEntry(kind, value))
                    throw new ArgumentException("expected kind:value (kind 1 door key | 2 tool, value a defined enum value | 3 cassette tape, value 0): " + spec);
                if (ApplyOne(player, handler, kind, value, add))
                {
                    if (kind == 2) RefreshTools();
                    else if (kind == KindCassette) RefreshCassettes(player);
                }
            }
            var list = new List<Dictionary<string, object>>();
            foreach (var e in Snapshot(player, handler))
                list.Add(new Dictionary<string, object>
                {
                    ["kind"] = (int)e.Key.Item1, ["value"] = e.Key.Item2,
                    ["name"] = _names.TryGetValue(e.Key, out string n) && !string.IsNullOrEmpty(n) ? n : HumanizeKey(e.Key.Item1, e.Key.Item2),
                    ["count"] = e.Value,
                    ["raw"] = e.Key.Item1 == KindTool ? OwnedToolCount(handler, e.Key.Item2) : e.Value,
                });
            return list;
        }

        private static string HumanizeKey(byte kind, int value)
        {
            if (kind == KindCassette || kind == KindTapeSave) return "cassette tape";
            if (kind == 1) return Humanize(((InteractionObject.DoorKey)value).ToString());
            string e = ((PuzzleKey.KeyType)value).ToString();
            // The game's tool names follow PUZZLE_ITEM_<UPPER_SNAKE>_NAME (seen: PUZZLE_ITEM_LOCKPICK_NAME).
            // Util.GetPuzzleKeyLocalizationID has a value-type param, so build the ID instead of calling it.
            string loc = Localize("PUZZLE_ITEM_" + Humanize(e).Replace(' ', '_').ToUpperInvariant() + "_NAME");
            return !string.IsNullOrEmpty(loc) ? loc : Humanize(e);
        }

        private static string DisplayName(InteractionObject io, byte kind, int value)
        {
            string n = null;
            try { n = io.nameText; } catch { }
            n = Localize(n?.Trim());
            return !string.IsNullOrEmpty(n) ? n : HumanizeKey(kind, value);
        }

        /// <summary>nameText holds a localization ID (e.g. PUZZLE_ITEM_LOCKPICK_NAME): resolve it in the
        /// local player's language. Returns null if it can't be resolved, so callers fall back.</summary>
        internal static string Localize(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            try
            {
                var lm = Il2CppLocalization.LocalizationManager.instance;
                string t = lm != null ? lm.GetText(id)?.Trim() : null;
                if (!string.IsNullOrEmpty(t) && t != id) return t;
            }
            catch { }
            // Unresolved ID (ALL_CAPS_WITH_UNDERSCORES) is not fit to show.
            return id.Contains("_") && id == id.ToUpperInvariant() ? null : id;
        }

        /// <summary>"BoltCutter" -> "bolt cutter", "redKey" -> "red key".</summary>
        internal static string Humanize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "item";
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (i > 0 && char.IsUpper(ch) && !char.IsUpper(s[i - 1])) sb.Append(' ');
                sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        /// <summary>A peer took a key/tool: hide our copy (and its map icon) and show a notice.</summary>
        public static void ApplyRemote(int srcKey, string guid, byte kind, int value, string name)
        {
            if (Disabled) return;
            bool card = IsPunchCard(kind, value);
            if (string.IsNullOrEmpty(guid) || (!card && !_removed.Add((guid, kind, value))))
            {
                // Repeat packet (or a pickup we already handled): ignore entirely.
                return;
            }

            string shown = name;
            _announced[(kind, value)] = UnityEngine.Time.time;
            InteractionObject io = card && !PunchCardSync.MayHideCard() ? null : LootSync.FindCopy(guid, oss =>
            {
                var copy = LootSync.InteractionOf(oss);
                return TryGetItem(copy, out byte copyKind, out int copyValue) && copyKind == kind && copyValue == value
                    ? copy : null;
            });
            if (io != null)
            {
                try
                {
                    string local = Localize(io.nameText?.Trim());
                    if (!string.IsNullOrEmpty(local)) shown = local;
                }
                catch { }
                // At once, not when the absorb ends: a save in between must hold both.
                try { WorldSync.SwitchLinked(io); }
                catch (Exception e) { MelonLogger.Warning("[keyitem] linked objects threw: " + e.Message); }
                var ioGo = io.gameObject;
                // The map icon can live on the item itself or a parent: hiding it now would hide the item
                // before the absorb. Then it is hidden with the item when the absorb finishes.
                GameObject lateIcon = null;
                try
                {
                    var icon = io.mapIcon;
                    if (icon != null)
                    {
                        var it = icon.transform;
                        if (it == ioGo.transform || ioGo.transform.IsChildOf(it)) lateIcon = icon.gameObject;
                        else icon.gameObject.SetActive(false);
                    }
                }
                catch (Exception e) { MelonLogger.Warning("[keyitem] map icon hide threw: " + e.Message); }
                Sync.PickupAbsorb.Begin(ioGo, srcKey, () =>
                {
                    Suppress = true;
                    try
                    {
                        ioGo.SetActive(false);
                        if (lateIcon != null) lateIcon.SetActive(false);
                        MelonLogger.Msg($"[keyitem] removed '{ioGo.name}' ({guid}) — teammate took it");
                    }
                    catch (Exception e) { MelonLogger.Warning("[keyitem] remove threw: " + e.Message); }
                    finally { Suppress = false; }
                });
            }
            else
            {
                MelonLogger.Msg($"[keyitem] remote pickup {guid} — no copy here (already gone, or another scene)");
            }

            if (string.IsNullOrWhiteSpace(shown) || Localize(shown) == null) shown = HumanizeKey(kind, value);
            _names[(kind, value)] = shown;
            CoopMessages.Push($"{PlayerSync.PeerName(srcKey, "Your teammate")} picked up the {shown}");
        }
    }
}
