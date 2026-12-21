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
    /// Key items (door keys) and tools (puzzle keys) never go through PlayerInventory.TryAddItem, so
    /// LootSync misses them. Pure polling, no hooks: remember the key/tool object the local player is
    /// aiming at (Interaction.interactGO), and when the owned set (Player.collectedKeys /
    /// PuzzleKeyHandler.ownedKeyTypes) grows for that kind+value, broadcast the object's GUID. The peer
    /// hides the world object (and its map icon) and shows a notice. Every owned-set change also feeds a
    /// shared pool: the host's own inventory IS the pool (clients send deltas, the host broadcasts
    /// KeyPoolState, clients reconcile to it). Cassette tapes (kind 3, Player.cassetteCount) join the pool
    /// too; a native detour on Player.UseCassette (CassetteDetours) flags a tape spent at a recorder; the matching
    /// cassette-count drop then makes a client send a kind-4 "tape save" delta, and the host spends a pool
    /// tape and runs SaveGame(false) for them (deferred until the host can save).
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

        private static Dictionary<(byte, int), int> _owned = new Dictionary<(byte, int), int>();
        private static bool _haveBaseline;
        private static int _tapeUses;   // Player.UseCassette successes not yet matched to a cassette-count drop
        private static bool _savePending;
        private static float _saveSince;
        private static IntPtr _lastPlayer, _lastHandler;
        private static string _lastScene;
        private static float _lastWarn = -100f;
        private static float _nextTick;
        private const float TickInterval = 0.1f;   // 10 Hz: the owned-set snapshot allocates; aim lasts far longer

        private static readonly HashSet<string> _removed = new HashSet<string>();

        // ---- shared pool state (the host's own owned set is the pool) ----
        private const int MaxCount = 99;
        private const float BroadcastInterval = 10f;
        private const float AnnounceWindow = 10f;
        private const int MaxPendingDeltas = 256;

        private static readonly int _token = MakeToken();
        private static int _seq, _lastSentSeq;
        private static bool _wasConnected;
        private static bool _needReq;

        // Host: per-client-token last applied seq; deltas received before our Player/handler exist.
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
            if (!_wasConnected && _acks.Count == 0 && _pending.Count == 0 && _snapEntries == null
                && _outstanding.Count == 0 && _useReq == null) return;
            _wasConnected = false;
            ResetUse();
            _acks.Clear(); _pending.Clear();
            _snapEntries = null; _snapAcks = null; _snapFresh = false;
            _dirty = false; _needReq = false; _lastSentSeq = 0;
            _savePending = false; _tapeUses = 0;
            _announced.Clear();
        }

        /// <summary>Bench only (IBMP_KEYUSE_ALL_SINGLE=1): arbitrate every key like a single-use one, to test the
        /// gate on scenes whose locks only take tools.</summary>
        private static readonly bool BenchAllSingleUse =
            Environment.GetEnvironmentVariable("IBMP_KEYUSE_ALL_SINGLE") == "1";

        public static void Tick()
        {
            if (Disabled) return;
            if (!CoopNet.IsRunning) { ResetSession(); return; }
            float t = UnityEngine.Time.unscaledTime;
            if (t < _nextTick) return;
            _nextTick = t + TickInterval;
            try
            {
                bool connected = CoopNet.HasPeer;
                if (connected != _wasConnected)
                {
                    _wasConnected = connected;
                    ResetUse();
                    if (connected)
                    {
                        _lastSentSeq = 0;   // nothing outstanding on a fresh link
                        _needReq = true;
                        _dirty = true;
                    }
                }

                if (CoopNet.IsHost) TryRestoreTapes();
                var player = Player.instance;
                var handler = PuzzleKeyHandler.instance;
                if (player == null || handler == null) return;

                TrackAim();

                string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                IntPtr pp = player.Pointer, hp = handler.Pointer;
                bool rebase = !_haveBaseline || pp != _lastPlayer || hp != _lastHandler || scene != _lastScene;
                // A (re)loaded scene restores its objects from the save: forget earlier removals so the
                // same GUID can sync again.
                if (scene != _lastScene) _removed.Clear();
                _lastPlayer = pp; _lastHandler = hp; _lastScene = scene;

                var snap = Snapshot(player, handler);
                foreach (var k in snap.Keys) _everHeld.Add(k);
                if (rebase)
                {
                    _owned = snap;
                    _haveBaseline = true;
                    _hasCand = false;
                    _tapeUses = 0;
                    if (CoopNet.IsHost) _dirty = true;
                    else { _needReq = true; _snapFresh = _snapEntries != null; }
                }
                else
                {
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
                }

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

        private static void TrackAim()
        {
            var inter = Interaction.instance;
            var go = inter != null ? inter.interactGO : null;
            if (go == null) return;
            var io = go.GetComponent<InteractionObject>() ?? go.GetComponentInParent<InteractionObject>();
            if (io == null) return;

            byte kind; int value;
            if (io.objectType == InteractionObject.ObjectType.Key) { kind = 1; value = (int)io.doorKey; }
            else if (io.objectType == InteractionObject.ObjectType.puzzleKey) { kind = 2; value = (int)io.puzzleKeyType; }
            else if (io.objectType == InteractionObject.ObjectType.casette) { kind = KindCassette; value = 0; }
            else return;

            string guid = LootSync.GuidOf(io.gameObject);
            if (string.IsNullOrEmpty(guid)) return;

            _cand = new Candidate
            {
                Guid = guid, Kind = kind, Value = value,
                Name = DisplayName(io, kind, value), Time = UnityEngine.Time.time,
            };
            _hasCand = true;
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
                    var key = ((byte)2, (int)tools[i]);
                    d.TryGetValue(key, out int c); d[key] = c + 1;
                }
            }
            int tapes = player.cassetteCount;
            if (tapes > 0) d[(KindCassette, 0)] = tapes;
            return d;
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
            if (delta > 0 && !OnGained(kind, value))
                MelonLogger.Msg($"[keypool] local gain {HumanizeKey(kind, value)} x{delta} without a world pickup (script/cutscene) -> pool");
            else if (delta < 0)
                MelonLogger.Msg($"[keypool] local loss {HumanizeKey(kind, value)} x{-delta} -> pool");

            int saves = 0;
            if (kind == KindCassette && delta < 0)
            {
                saves = Math.Min(_tapeUses, -delta);
                _tapeUses -= saves;
            }
            bool recorder = saves > 0;
            if (CoopNet.IsHost) { _dirty = true; return; }
            if (!CoopNet.HasPeer) return;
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
            if (_hasCand && _cand.Kind == kind && _cand.Value == value
                && UnityEngine.Time.time - _cand.Time < CandidateWindow
                && !string.IsNullOrEmpty(_cand.Guid))
            {
                var c = _cand;
                _hasCand = false;
                _removed.Add(c.Guid);
                CoopNet.SendKeyItemPickup(c.Guid, c.Kind, c.Value, c.Name);
                _names[(kind, value)] = c.Name;
                MelonLogger.Msg($"[keyitem] local pickup '{c.Name}' kind={c.Kind} value={c.Value} guid={c.Guid} -> broadcast");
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

        /// <summary>Grant (+) or remove (-) one item of kind/value from the local inventory. No SetKeyStates,
        /// no baseline update: callers do both. Returns true if the inventory changed.</summary>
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
            if (add) { list.Add(kt); return true; }
            return list.Remove(kt);
        }

        private static void RefreshTools(PuzzleKeyHandler handler)
        {
            try { handler.SetKeyStates(); }
            catch (Exception e) { MelonLogger.Warning("[keypool] SetKeyStates threw: " + e.Message); }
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
            if (_pending.Count >= MaxPendingDeltas) _pending.Dequeue();
            _pending.Enqueue((token, seq, kind, value, delta));
        }

        /// <summary>Host: a client (re)baselined and wants the pool.</summary>
        public static void OnPoolReq()
        {
            if (Disabled) return;
            _dirty = true;
        }

        private static void HostTick(float t, Player player, PuzzleKeyHandler handler)
        {
            bool toolsChanged = false, changed = false, cassettesChanged = false;
            PurgeOutstanding(t);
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
            while (_pending.Count > 0)
            {
                var d = _pending.Dequeue();
                _acks.TryGetValue(d.token, out int last);
                if (d.seq <= last) continue;   // duplicate
                _acks[d.token] = d.seq;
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
                if (!ValidEntry(d.kind, d.value) || d.delta == 0) continue;
                if (d.kind == 2 && d.delta < 0) ReleaseOutstanding(d.token, d.value, "used");
                int n = Math.Min(Math.Abs(d.delta), MaxCount);
                for (int i = 0; i < n; i++)
                {
                    if (ApplyOne(player, handler, d.kind, d.value, d.delta > 0))
                    {
                        changed = true;
                        if (d.kind == 2) toolsChanged = true;
                        if (d.kind == KindCassette) cassettesChanged = true;
                    }
                    else if (d.kind == 1 || d.delta < 0) break;
                }
                MelonLogger.Msg($"[keypool] applied client delta {HumanizeKey(d.kind, d.value)} {d.delta:+#;-#} (seq {d.seq})");
                _dirty = true;
            }
            if (changed)
            {
                if (toolsChanged) RefreshTools(handler);
                if (cassettesChanged) RefreshCassettes(player);
                _owned = Snapshot(player, handler);   // don't echo what the clients just told us
            }

            if (!CoopNet.HasPeer) return;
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
            w.Put(_owned.Count);
            foreach (var e in _owned) { w.Put(e.Key.Item1); w.Put(e.Key.Item2); w.Put(e.Value); }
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
                    if (!ValidEntry(kind, value) || count < 1 || count > MaxCount) continue;
                    entries[(kind, value)] = kind == 1 ? 1 : count;
                }
                _snapEntries = entries; _snapAcks = acks; _snapFresh = true;
            }
            catch (Exception e) { MelonLogger.Warning("[keypool] bad state packet: " + e.Message); }
        }

        private static void ClientTick(Player player, PuzzleKeyHandler handler)
        {
            if (_useReq != null && UnityEngine.Time.unscaledTime - _useReq.SentAt > UseReqTimeout)
            {
                MelonLogger.Msg($"[keyuse] client req {_useReq.ReqId} timed out -> dropped");
                _useReq = null;
            }
            if (_needReq && CoopNet.HasPeer)
            {
                _needReq = false;
                CoopNet.SendKeyPoolReq();
            }
            if (_snapFresh && _snapEntries != null) Reconcile(player, handler);
        }

        private static void Reconcile(Player player, PuzzleKeyHandler handler)
        {
            // Unacknowledged local deltas: this snapshot may predate them. Wait for a newer one.
            int ack = 0;
            if (_snapAcks != null) _snapAcks.TryGetValue(_token, out ack);
            if (ack < _lastSentSeq) return;
            _snapFresh = false;

            var have = Snapshot(player, handler);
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
            if (toolsChanged) RefreshTools(handler);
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

        // ---- single-use key arbitration (host decides who may use a single-use key) ----

        private const float GrantTtl = 20f;
        private const float UseReqTimeout = 3f;

        private sealed class Grant { public int Token; public int Type; public float ExpireAt; }
        private sealed class UseReq
        {
            public int ReqId, Type; public float SentAt; public IntPtr Self, Mi;
            public CoopPauseInputBlock.CtxHandlerDel Orig;
        }

        // Host: grants handed out and not yet consumed (the requester's -1 delta releases one).
        private static readonly List<Grant> _outstanding = new List<Grant>();
        // Client: the one request in flight.
        private static UseReq _useReq;
        private static int _useReqSeq;
        private static IntPtr _replayBuf;

        /// <summary>Last GateUse decision (bench: usekeyreq reports it).</summary>
        internal static string LastDecision = "none";

        private static void ResetUse()
        {
            if (_outstanding.Count > 0) MelonLogger.Msg($"[keyuse] session reset: {_outstanding.Count} outstanding grant(s) dropped");
            _outstanding.Clear();
            _useReq = null;
        }

        private static void PurgeOutstanding(float t)
        {
            for (int i = _outstanding.Count - 1; i >= 0; i--)
            {
                if (_outstanding[i].ExpireAt > t) continue;
                MelonLogger.Msg($"[keyuse] host grant expired: {UseName(_outstanding[i].Type)} (token {_outstanding[i].Token}) never used");
                _outstanding.RemoveAt(i);
            }
        }

        private static void ReleaseOutstanding(int token, int type, string why)
        {
            for (int i = 0; i < _outstanding.Count; i++)
            {
                var g = _outstanding[i];
                if (g.Token != token || g.Type != type) continue;
                _outstanding.RemoveAt(i);
                MelonLogger.Msg($"[keyuse] host release: {UseName(type)} ({why}, token {token})");
                return;
            }
        }

        private static int OutstandingCount(int type)
        {
            int n = 0;
            foreach (var g in _outstanding) if (g.Type == type) n++;
            return n;
        }

        private static string UseName(int type)
        {
            try { return HumanizeKey(2, type); } catch { return "key " + type; }
        }

        private static int OwnedCount(PuzzleKeyHandler handler, int type)
        {
            var tools = handler.ownedKeyTypes;
            if (tools == null) return 0;
            int c = 0, n = tools.Count;
            for (int i = 0; i < n; i++) if ((int)tools[i] == type) c++;
            return c;
        }

        /// <summary>Called from the PuzzleKeyHandler.UseCurrentKey detour (main thread). True = swallow the press.</summary>
        internal static bool GateUse(IntPtr self, IntPtr mi, CoopPauseInputBlock.CtxHandlerDel orig)
        {
            if (Disabled || !CoopNet.IsRunning || !CoopNet.HasPeer) { LastDecision = "pass:no-session"; return false; }
            var handler = PuzzleKeyHandler.instance;
            if (handler == null || handler.Pointer != self) { LastDecision = "pass:other-handler"; return false; }

            int type = (int)handler.currentKeyType;
            PuzzleKey key = null;
            var keys = handler.puzzleKeys;
            if (keys != null)
                foreach (var k in keys) if (k != null && (int)k.keyType == type) { key = k; break; }
            if (key == null || (key.usage != PuzzleKey.Usage.SingleUse && !BenchAllSingleUse)) { LastDecision = "pass:not-single-use"; return false; }
            var lk = handler.FindPuzzleLock(key);
            if (lk == null || lk.isUnlocked) { LastDecision = "pass:no-lock"; return false; }
            if (OwnedCount(handler, type) <= 0) { LastDecision = "pass:not-owned"; return false; }

            string name = UseName(type);
            float t = UnityEngine.Time.unscaledTime;
            if (CoopNet.IsHost)
            {
                PurgeOutstanding(t);
                int avail = OwnedCount(handler, type) - OutstandingCount(type);
                if (avail > 0) { LastDecision = "host-run"; MelonLogger.Msg($"[keyuse] host press {name}: available {avail} -> run"); return false; }
                LastDecision = "swallow:host-reserved";
                MelonLogger.Msg($"[keyuse] host press {name}: swallowed (reserved by teammate)");
                CoopMessages.Push($"Your teammate is using the {name}");
                return true;
            }

            if (_useReq != null && t - _useReq.SentAt <= UseReqTimeout && _useReq.Type == type)
            {
                LastDecision = "swallow:pending";
                MelonLogger.Msg($"[keyuse] client press {name}: swallowed (request {_useReq.ReqId} pending)");
                return true;
            }
            int reqId = ++_useReqSeq;
            _useReq = new UseReq { ReqId = reqId, Type = type, SentAt = t, Self = self, Mi = mi, Orig = orig };
            CoopNet.SendKeyUseReq(_token, reqId, type);
            LastDecision = "swallow:requested";
            MelonLogger.Msg($"[keyuse] client req {reqId} {name} sent");
            return true;
        }

        /// <summary>Host: a client wants to use a single-use key. True = granted.</summary>
        public static bool OnUseReq(int token, int type)
        {
            if (Disabled || token == 0 || !Enum.IsDefined(typeof(PuzzleKey.KeyType), type)) return false;
            string name = UseName(type);
            var handler = PuzzleKeyHandler.instance;
            if (handler == null) return false;
            float t = UnityEngine.Time.unscaledTime;
            PurgeOutstanding(t);
            // The same player asking again (loud-key warning press, failed attempt, a second lock) keeps the
            // grant it already holds: renew it instead of counting it against them.
            for (int i = 0; i < _outstanding.Count; i++)
            {
                if (_outstanding[i].Token != token || _outstanding[i].Type != type) continue;
                var g = _outstanding[i]; g.ExpireAt = t + GrantTtl; _outstanding[i] = g;
                MelonLogger.Msg($"[keyuse] host renew {name} (token {token}), outstanding {OutstandingCount(type)}");
                return true;
            }
            int avail = OwnedCount(handler, type) - OutstandingCount(type);
            if (avail <= 0)
            {
                MelonLogger.Msg($"[keyuse] host deny {name} (token {token}): none available");
                return false;
            }
            _outstanding.Add(new Grant { Token = token, Type = type, ExpireAt = t + GrantTtl });
            MelonLogger.Msg($"[keyuse] host grant {name} (token {token}), outstanding now {OutstandingCount(type)}");
            return true;
        }

        /// <summary>Client: the host answered our request.</summary>
        public static void OnUseResp(int reqId, bool granted, int type)
        {
            if (Disabled) return;
            var req = _useReq;
            if (req == null || req.ReqId != reqId)
            {
                MelonLogger.Msg($"[keyuse] client resp {reqId} ignored (stale or dropped)");
                return;
            }
            _useReq = null;
            string name = UseName(req.Type);
            if (!granted)
            {
                MelonLogger.Msg($"[keyuse] client req {reqId} {name} denied");
                CoopMessages.Push($"Your teammate already used the {name}");
                return;
            }
            var handler = PuzzleKeyHandler.instance;
            if (handler == null || handler.Pointer != req.Self)
            {
                MelonLogger.Msg($"[keyuse] client req {reqId} granted but handler changed -> replay dropped");
                return;
            }
            if (CoopPauseInputBlock.IsSuppressed(false))
            {
                MelonLogger.Msg($"[keyuse] client req {reqId} granted but pause/debug menu active -> replay dropped");
                return;
            }
            try
            {
                if (_replayBuf == IntPtr.Zero)
                {
                    _replayBuf = Marshal.AllocHGlobal(64);
                    for (int i = 0; i < 64; i += 8) Marshal.WriteInt64(_replayBuf, i, 0L);
                }
                MelonLogger.Msg($"[keyuse] client req {reqId} {name} granted -> replay");
                req.Orig(req.Self, _replayBuf, req.Mi);
            }
            catch (Exception e) { MelonLogger.Warning("[keyuse] replay threw: " + e.Message); }
        }

        /// <summary>Bench (AiTest usekeyreq): press the key through the real native entry (so the detour and gate run).</summary>
        internal static Dictionary<string, object> BenchUseReq(int type)
        {
            var h = PuzzleKeyHandler.instance ?? throw new InvalidOperationException("no PuzzleKeyHandler");
            var mi = HarmonyLib.AccessTools.Method(typeof(PuzzleKeyHandler), "UseCurrentKey");
            IntPtr ptr = mi != null ? NativeHooks.ResolveNative(mi, "PuzzleKeyHandler.UseCurrentKey") : IntPtr.Zero;
            if (ptr == IntPtr.Zero) throw new InvalidOperationException("UseCurrentKey native pointer unresolved");
            if (_replayBuf == IntPtr.Zero)
            {
                _replayBuf = Marshal.AllocHGlobal(64);
                for (int i = 0; i < 64; i += 8) Marshal.WriteInt64(_replayBuf, i, 0L);
            }
            h.currentKeyType = (PuzzleKey.KeyType)type;
            LastDecision = "none (detour not reached)";
            var fn = Marshal.GetDelegateForFunctionPointer<CoopPauseInputBlock.CtxHandlerDel>(ptr);
            fn(h.Pointer, _replayBuf, IntPtr.Zero);
            string d = LastDecision;
            return new Dictionary<string, object>
            {
                ["type"] = type, ["decision"] = d, ["swallowed"] = d.StartsWith("swallow"),
                ["outstanding"] = _outstanding.Count, ["ownedCount"] = OwnedCount(h, type),
            };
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
                    if (kind == 2) RefreshTools(handler);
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
            if (string.IsNullOrEmpty(guid) || !_removed.Add(guid))
            {
                // Repeat packet (or a pickup we already handled): ignore entirely.
                return;
            }

            string shown = name;
            _announced[(kind, value)] = UnityEngine.Time.time;
            InteractionObject io = FindByGuid(guid);
            if (io != null)
            {
                try
                {
                    string local = Localize(io.nameText?.Trim());
                    if (!string.IsNullOrEmpty(local)) shown = local;
                }
                catch { }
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
                MelonLogger.Msg($"[keyitem] remote pickup {guid} — no active copy here (already gone, or another scene)");
            }

            if (string.IsNullOrWhiteSpace(shown) || Localize(shown) == null) shown = HumanizeKey(kind, value);
            _names[(kind, value)] = shown;
            CoopMessages.Push($"{PlayerSync.PeerName(srcKey, "Your teammate")} picked up the {shown}");
        }

        private static InteractionObject FindByGuid(string guid)
        {
            foreach (var oss in UnityEngine.Object.FindObjectsOfType<ObjectStateSave>())
            {
                if (oss == null || oss.GetGuid() != guid) continue;
                var io = oss.GetComponent<InteractionObject>() ?? oss.GetComponentInChildren<InteractionObject>(true);
                if (io != null) return io;
            }
            return null;
        }
    }
}
