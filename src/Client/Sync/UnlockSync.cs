using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Net;
using MelonLoader;
using UnityEngine;
using UnitySceneManager = UnityEngine.SceneManagement.SceneManager;

namespace IronBlightMP.Sync
{
    /// <summary>Shared attachments and cures. The game owns the local pickup; we observe its layer change.</summary>
    internal static class UnlockSync
    {
        internal static bool IsDisabled { get; } = Environment.GetEnvironmentVariable("IBMP_NO_UNLOCK_SYNC") == "1";
        internal const byte AttachmentKind = 1, CureKind = 2;
        internal const int MaxSetValues = 64;
        private const int PickupLayer = 22, MaxAimed = 4;
        private const float AimLifetime = 5f, TickInterval = 0.25f, SettleSeconds = 4f;

        private sealed class Aim
        {
            public InteractionObject Item;
            public string Guid, Name;
            public byte Kind;
            public int Value, Layer;
            public float LastAim;
        }

        private sealed class Pending
        {
            public int Epoch, Route, ExceptPeer = -1, ReplyPeer = -1;
            public string Guid, Name, HideScene;
            public byte Kind;
            public int Value;
            public HashSet<int> Attachments, Cures;
            public bool IsSet => Attachments != null;
        }

        private static readonly List<Aim> _candidates = new List<Aim>(MaxAimed);
        private static readonly List<Pending> _pending = new List<Pending>();
        private static readonly HashSet<string> _taken = new HashSet<string>();
        // Host: own pickups while a client's catch-up round is open. That client ignores live packets until its release.
        private static readonly List<Aim> _afterRound = new List<Aim>();
        private static readonly Dictionary<string, GameObject> _absorbing = new Dictionary<string, GameObject>();
        private static HashSet<int> _knownAttachments = new HashSet<int>(), _knownCures = new HashSet<int>();
        private static HashSet<int> _endingCures = new HashSet<int>();
        private static Aim _aimed;
        private static IntPtr _aimPointer, _playerPointer;
        private static string _scene;
        private static float _nextTick, _settleAt;
        private static bool _loading, _wasLinked, _sendSet;
        private static int _localPickups, _remotePickups, _setsSent, _setsReceived, _granted, _hidden, _dropped;

        private static bool Linked => CoopNet.HasPeer && SaveSync.CampaignMatch;

        internal static void OnCampaignEpoch(int epoch)
        {
            if (IsDisabled) return;
            if (_pending.Count > 0)
                MelonLogger.Msg($"[unlock] campaign epoch {epoch}: dropped {_pending.Count} queued change(s)");
            ClearPending();
            ClearAim();
            _endingCures.Clear();
            Rebase(Time.unscaledTime);
        }

        internal static void OnLoadStarted(bool reloadsWorld)
        {
            if (IsDisabled) return;
            _loading = true;
            ClearPending();
            _endingCures.Clear();
            // A host catch-up keeps its world: the aimed items and taken GUIDs still count, for the replay.
            if (reloadsWorld) { ClearAim(); _taken.Clear(); _afterRound.Clear(); }
        }

        internal static void OnSessionEnded()
        {
            ClearPending();
            ClearAim();
            _taken.Clear();
            _afterRound.Clear();
            _absorbing.Clear();
            _knownAttachments.Clear();
            _knownCures.Clear();
            _endingCures.Clear();
            _playerPointer = IntPtr.Zero;
            _scene = null;
            _loading = _wasLinked = _sendSet = false;
            _nextTick = _settleAt = 0f;
            _localPickups = _remotePickups = _setsSent = _setsReceived = _granted = _hidden = _dropped = 0;
        }

        internal static void OnSceneInitialized()
        {
            if (IsDisabled || !CoopNet.IsRunning) return;
            ClearAim();
            _taken.Clear();
            _afterRound.Clear();
            _absorbing.Clear();
            Rebase(Time.unscaledTime);
        }

        internal static void FinishHidesBeforeHostSave()
        {
            if (IsDisabled || !CoopNet.IsHost) return;
            DrainPending();   // also inside the settle window: a game that saves has loaded its lists
            if (_absorbing.Count == 0) return;
            // SaveGame captures ownership and world state together, even during the cosmetic flight.
            foreach (var go in new List<GameObject>(_absorbing.Values))
                if (go != null) PickupAbsorb.Finish(go);
        }

        private static void ClearPending()
        {
            _dropped += _pending.Count;
            _pending.Clear();
        }

        private static void ClearAim()
        {
            _candidates.Clear();
            _aimed = null;
            _aimPointer = IntPtr.Zero;
        }

        private static bool CanObserve()
        {
            if (IsDisabled || !CoopNet.IsRunning) return false;
            if (!SaveSync.Loading) return true;
            if (!_loading) OnLoadStarted(reloadsWorld: true);
            return false;
        }

        /// <summary>The host's world runs on while a client loads into it: its own pickups still count.</summary>
        private static bool HostCatchUp => CoopNet.IsHost && SaveSync.Loading && !SaveSync.LocalLoading;

        private static void Rebase(float now)
        {
            _settleAt = now + SettleSeconds;
            _nextTick = now;
            _knownAttachments.Clear();
            _knownCures.Clear();
            _sendSet = true;
        }

        private static void WatchWorld(Player player, float now)
        {
            string scene = UnitySceneManager.GetActiveScene().name;
            IntPtr pointer = player != null ? player.Pointer : IntPtr.Zero;
            if (!_loading && pointer == _playerPointer && scene == _scene) return;
            if (scene != _scene) _taken.Clear();
            if (pointer != _playerPointer || scene != _scene) ClearAim();
            _loading = false;
            _playerPointer = pointer;
            _scene = scene;
            Rebase(now);
        }

        internal static void Tick()
        {
            if (!CanObserve())
            {
                if (IsDisabled || !CoopNet.IsRunning || !HostCatchUp || Player.instance == null) return;
                try { WatchAim(Time.unscaledTime); ObservePickups(Time.unscaledTime, false); }
                catch (Exception e) { MelonLogger.Warning("[unlock] catch-up tick threw: " + e.Message); }
                return;
            }
            try
            {
                float now = Time.unscaledTime;
                var player = Player.instance;
                WatchWorld(player, now);
                bool linked = Linked;
                if (linked != _wasLinked)
                {
                    _wasLinked = linked;
                    if (linked) _sendSet = true;
                    else ClearPending();
                }
                if (player == null) return;

                if (_afterRound.Count > 0)
                {
                    if (linked) foreach (var a in _afterRound) CoopNet.SendUnlockPickup(a.Guid, a.Kind, a.Value, a.Name);
                    _afterRound.Clear();
                }
                WatchAim(now);
                ObservePickups(now, linked);
                if (now < _nextTick || now < _settleAt || player.attachments == null || player.obtainedCures == null) return;
                _nextTick = now + TickInterval;

                var attachments = Snapshot(player.attachments);
                var cures = Snapshot(player.obtainedCures);
                _sendSet |= !attachments.IsSubsetOf(_knownAttachments) || !cures.IsSubsetOf(_knownCures);
                if (linked && _pending.Count > 0) ApplyPending(player, attachments, cures);
                _knownAttachments = attachments;
                _knownCures = cures;
                _endingCures = new HashSet<int>(cures);
                if (linked && _sendSet)
                {
                    SendSet(attachments, cures);
                    _sendSet = false;
                }
            }
            catch (Exception e) { MelonLogger.Warning("[unlock] tick threw: " + e.Message); }
        }

        internal static void OnInteract()
        {
            bool observe = CanObserve();
            if (!observe && (IsDisabled || !CoopNet.IsRunning || !HostCatchUp)) return;
            var player = Player.instance;
            if (player == null) return;
            float now = Time.unscaledTime;
            if (observe) WatchWorld(player, now);
            WatchAim(now);
        }

        private static void WatchAim(float now)
        {
            var interaction = Interaction.instance;
            var go = interaction != null ? interaction.interactGO : null;
            IntPtr pointer = go != null ? go.Pointer : IntPtr.Zero;
            if (pointer != _aimPointer)
            {
                _aimPointer = pointer;
                _aimed = null;
                if (go != null)
                {
                    var io = go.GetComponent<InteractionObject>() ?? go.GetComponentInParent<InteractionObject>();
                    if (io != null && io.gameObject.layer != PickupLayer && TryDescribe(io, out byte kind, out int value))
                    {
                        foreach (var candidate in _candidates)
                            if (candidate.Item != null && candidate.Item.Pointer == io.Pointer) { _aimed = candidate; break; }
                        if (_aimed == null)
                        {
                            _aimed = new Aim
                            {
                                Item = io, Guid = LootSync.GuidOf(io.gameObject), Name = ItemName(io, kind, value),
                                Kind = kind, Value = value, Layer = io.gameObject.layer,
                            };
                            if (_candidates.Count == MaxAimed)
                            {
                                int oldest = 0;
                                for (int i = 1; i < _candidates.Count; i++)
                                    if (_candidates[i].LastAim < _candidates[oldest].LastAim) oldest = i;
                                _candidates.RemoveAt(oldest);
                            }
                            _candidates.Add(_aimed);
                        }
                    }
                }
            }
            if (_aimed != null) _aimed.LastAim = now;
        }

        private static void ObservePickups(float now, bool linked)
        {
            for (int i = _candidates.Count - 1; i >= 0; i--)
            {
                var aim = _candidates[i];
                var io = aim.Item;
                bool expired = io == null || now - aim.LastAim > AimLifetime;
                bool picked = !expired && aim.Layer != PickupLayer && io.gameObject.layer == PickupLayer;
                if (!expired && !picked) continue;
                _candidates.RemoveAt(i);
                if (aim == _aimed) _aimed = null;
                if (!picked) continue;

                _localPickups++;
                if (string.IsNullOrEmpty(aim.Guid)) continue; // Set growth still carries the unlock.
                if (CoopNet.IsHost) _taken.Add(aim.Guid);
                MelonLogger.Msg($"[unlock] local pickup '{aim.Name}' {EnumName(aim.Kind, aim.Value)} guid={aim.Guid}");
                if (HostCatchUp) _afterRound.Add(aim);
                else if (linked) CoopNet.SendUnlockPickup(aim.Guid, aim.Kind, aim.Value, aim.Name);
            }
        }

        private static bool Accept(int world)
        {
            if (!CanObserve() || !Linked) return false;
            if (!SaveSync.IsStaleClientWorld(world)) return true;
            _dropped++;
            return false;
        }

        internal static void OnPickup(int world, int routeOrSrc, string guid, byte kind, int value, string name, int exceptPeer)
        {
            if (!Accept(world) || string.IsNullOrEmpty(guid) || !Valid(kind, value)) return;
            _pending.Add(new Pending
            {
                Epoch = SaveSync.CampaignEpoch, Route = routeOrSrc, ExceptPeer = exceptPeer,
                Guid = guid, Kind = kind, Value = value, Name = name,
                HideScene = SceneSync.SameScene ? SceneSync.LocalScene : null,
            });
            _remotePickups++;
        }

        internal static void OnSet(int world, int peerId, List<int> attachments, List<int> cures, bool fromHost)
        {
            if (!Accept(world)) return;
            _pending.Add(new Pending
            {
                Epoch = SaveSync.CampaignEpoch, ReplyPeer = fromHost ? -1 : peerId,
                Attachments = new HashSet<int>(attachments.FindAll(value => Valid(AttachmentKind, value))),
                Cures = new HashSet<int>(cures.FindAll(value => Valid(CureKind, value))),
            });
            _setsReceived++;
        }

        private static void ApplyPending(Player player, HashSet<int> attachments, HashSet<int> cures)
        {
            var replies = new HashSet<int>();
            bool refreshAttachments = false, refreshCures = false;
            foreach (var pending in _pending)
            {
                if (pending.Epoch != SaveSync.CampaignEpoch) continue;
                int added = 0;
                if (pending.IsSet)
                {
                    foreach (int value in pending.Attachments)
                        if (Grant(player, AttachmentKind, value, attachments)) { added++; refreshAttachments = true; }
                    foreach (int value in pending.Cures)
                        if (Grant(player, CureKind, value, cures)) { added++; refreshCures = true; }
                    if (added > 0) CoopMessages.Push($"Your team shared {added} {(added == 1 ? "unlock" : "unlocks")}");
                    if (pending.ReplyPeer >= 0 && (!attachments.IsSubsetOf(pending.Attachments) || !cures.IsSubsetOf(pending.Cures)))
                        replies.Add(pending.ReplyPeer);
                }
                else
                {
                    bool isAttachment = pending.Kind == AttachmentKind;
                    bool gained = Grant(player, pending.Kind, pending.Value, isAttachment ? attachments : cures);
                    string name = HideCopy(pending);
                    if (CoopNet.IsHost)
                    {
                        _taken.Add(pending.Guid);
                        CoopNet.SendUnlockPickup(pending.Guid, pending.Kind, pending.Value, name, pending.Route, pending.ExceptPeer);
                    }
                    if (gained)
                    {
                        added++;
                        refreshAttachments |= isAttachment;
                        refreshCures |= !isAttachment;
                        MelonLogger.Msg($"[unlock] granted {EnumName(pending.Kind, pending.Value)} from a teammate's pickup guid={pending.Guid}");
                        CoopMessages.Push($"{PlayerSync.PeerName(pending.Route, "Your teammate")} found {name} - you have it too");
                    }
                }
                _granted += added;
                if (added > 0 && CoopNet.IsHost) _sendSet = true;
            }
            _pending.Clear();
            Refresh(player, refreshAttachments, refreshCures);
            if (!_sendSet)
                foreach (int peer in replies) SendSet(attachments, cures, peer);
        }

        private static void SendSet(HashSet<int> attachments, HashSet<int> cures, int peer = -1)
        {
            CoopNet.SendUnlockSet(attachments, cures, peer);
            _setsSent++;
        }

        private static bool Grant(Player player, byte kind, int value, HashSet<int> owned)
        {
            if (owned.Contains(value)) return false;
            if (kind == AttachmentKind) player.attachments.Add((Gun.Attachment)value);
            else player.obtainedCures.Add((InteractionObject.CureType)value);
            owned.Add(value);
            return true;
        }

        private static void Refresh(Player player, bool attachments, bool cures)
        {
            if (cures)
            {
                try { player.ActivateCureItems(); }
                catch (Exception e) { MelonLogger.Warning("[unlock] refresh cures threw: " + e.Message); }
            }
            if (attachments)
            {
                try
                {
                    foreach (var button in UnityEngine.Object.FindObjectsOfType<AttachmentSelectorButton>())
                        if (button != null && button.gameObject.activeInHierarchy) button.SetState();
                }
                catch (Exception e) { MelonLogger.Warning("[unlock] refresh attachments threw: " + e.Message); }
            }
        }

        private static string HideCopy(Pending pending)
        {
            string name = KeyItemSync.Localize(pending.Name) ?? FallbackName(pending.Kind, pending.Value);
            if (pending.HideScene == null || pending.HideScene != _scene) return name;
            try
            {
                var io = FindCopy(pending);
                if (io == null) return name;
                name = ItemName(io, pending.Kind, pending.Value);
                var go = io.gameObject;
                if (!go.activeSelf || go.layer == PickupLayer
                    || (_absorbing.TryGetValue(pending.Guid, out var moving) && moving != null)) return name;

                GameObject lateIcon = null;
                try
                {
                    var icon = io.mapIcon;
                    if (icon != null)
                    {
                        var iconTransform = icon.transform;
                        if (iconTransform == go.transform || go.transform.IsChildOf(iconTransform)) lateIcon = icon.gameObject;
                        else icon.gameObject.SetActive(false);
                    }
                }
                catch (Exception e) { MelonLogger.Warning("[unlock] map icon hide threw: " + e.Message); }

                _absorbing[pending.Guid] = go;
                PickupAbsorb.Begin(go, pending.Route, () =>
                {
                    _absorbing.Remove(pending.Guid);
                    if (go == null) return;
                    go.SetActive(false);
                    if (lateIcon != null) lateIcon.SetActive(false);
                    _hidden++;
                });
            }
            catch (Exception e) { MelonLogger.Warning("[unlock] world hide threw: " + e.Message); }
            return name;
        }

        private static InteractionObject FindCopy(Pending pending)
        {
            InteractionObject inactive = null;
            foreach (var oss in UnityEngine.Object.FindObjectsOfType<ObjectStateSave>(true))
            {
                if (oss == null || oss.gameObject.scene.name != pending.HideScene || oss.GetGuid() != pending.Guid) continue;
                var io = oss.GetComponent<InteractionObject>() ?? oss.GetComponentInChildren<InteractionObject>(true)
                    ?? oss.GetComponentInParent<InteractionObject>();
                if (io == null || !TryDescribe(io, out byte kind, out int value) || kind != pending.Kind || value != pending.Value) continue;
                if (io.gameObject.activeInHierarchy) return io;
                if (inactive == null || (!inactive.gameObject.activeSelf && io.gameObject.activeSelf)) inactive = io;
            }
            return inactive;
        }

        internal static void AddHideEntries(List<ChangeLog.Entry> entries)
        {
            if (IsDisabled || !CoopNet.IsHost || _scene != UnitySceneManager.GetActiveScene().name) return;
            foreach (string guid in _taken)
                entries.Add(new ChangeLog.Entry { Type = ChangeLog.TypeHide, Key = guid, Kind = ChangeLog.HideItem });
        }

        /// <summary>Apply what still waits for the next tick now, while its world is up (before a save or a level exit).</summary>
        private static void DrainPending()
        {
            if (_pending.Count == 0 || !CanObserve() || !Linked) return;
            var player = Player.instance;
            if (player == null || player.attachments == null || player.obtainedCures == null) return;
            ApplyPending(player, Snapshot(player.attachments), Snapshot(player.obtainedCures));
        }

        /// <summary>This level is about to be left (before the exit save).</summary>
        internal static void OnLevelExit()
        {
            if (!CanObserve()) return;
            try
            {
                DrainPending();
                var player = Player.instance;
                if (player != null && player.obtainedCures != null) _endingCures = Snapshot(player.obtainedCures);
            }
            catch (Exception e) { MelonLogger.Warning("[unlock] level exit threw: " + e.Message); }
        }

        internal static HashSet<int> EndingCures()
        {
            var cures = new HashSet<int>();
            if (!CanObserve()) return cures;
            cures.UnionWith(_endingCures);
            if (Linked)
                foreach (var pending in _pending)
                {
                    if (pending.Epoch != SaveSync.CampaignEpoch) continue;
                    if (pending.IsSet) cures.UnionWith(pending.Cures);
                    else if (pending.Kind == CureKind) cures.Add(pending.Value);
                }
            return cures;
        }

        private static HashSet<int> Snapshot<T>(Il2CppSystem.Collections.Generic.List<T> list) where T : struct, Enum
        {
            var values = new HashSet<int>();
            for (int i = 0; list != null && i < list.Count; i++)
            {
                T value = list[i];
                if (Enum.IsDefined(typeof(T), value)) values.Add(Convert.ToInt32(value));
            }
            return values;
        }

        private static Type ValueType(byte kind) => kind == AttachmentKind ? typeof(Gun.Attachment) : typeof(InteractionObject.CureType);
        private static bool Valid(byte kind, int value) =>
            (kind == AttachmentKind || kind == CureKind) && Enum.IsDefined(ValueType(kind), value);

        internal static bool TryDescribe(InteractionObject io, out byte kind, out int value)
        {
            kind = 0;
            value = 0;
            switch (io.objectType)
            {
                case InteractionObject.ObjectType.Attachment: kind = AttachmentKind; value = (int)io.attachment; break;
                case InteractionObject.ObjectType.cureItem: kind = CureKind; value = (int)io.cureType; break;
            }
            return Valid(kind, value);
        }

        internal static string EnumName(byte kind, int value) => Enum.GetName(ValueType(kind), value) ?? value.ToString();
        private static string FallbackName(byte kind, int value) => KeyItemSync.Humanize(EnumName(kind, value)).Replace('_', ' ');
        internal static string ItemName(InteractionObject io, byte kind, int value) =>
            KeyItemSync.Localize(io.nameText?.Trim()) ?? FallbackName(kind, value);

        internal static Dictionary<string, object> BenchState()
        {
            var player = Player.instance;
            return new Dictionary<string, object>
            {
                ["attachments"] = Names(AttachmentKind, Snapshot(player?.attachments)),
                ["cures"] = Names(CureKind, Snapshot(player?.obtainedCures)),
                ["activeAttachments"] = Names(AttachmentKind, Snapshot(player?.activeAttachments)),
                ["pending"] = _pending.Count, ["taken"] = _taken.Count, ["disabled"] = IsDisabled,
                ["localPickups"] = _localPickups, ["remotePickups"] = _remotePickups, ["setsSent"] = _setsSent,
                ["setsReceived"] = _setsReceived, ["granted"] = _granted, ["hidden"] = _hidden, ["dropped"] = _dropped,
            };
        }

        private static List<string> Names(byte kind, HashSet<int> values) =>
            new List<int>(values).ConvertAll(value => EnumName(kind, value));

        internal static bool BenchGive(byte kind, string spec)
        {
            if ((kind != AttachmentKind && kind != CureKind)
                || !Enum.TryParse(ValueType(kind), spec, ignoreCase: true, out object parsed) || !Valid(kind, Convert.ToInt32(parsed)))
                throw new ArgumentException("expected kind=1|2 and a defined attachment or cure value");
            var player = Player.instance;
            if (player == null || player.attachments == null || player.obtainedCures == null)
                throw new InvalidOperationException("player unlock lists are unavailable");
            bool attachment = kind == AttachmentKind;
            var owned = attachment ? Snapshot(player.attachments) : Snapshot(player.obtainedCures);
            if (!Grant(player, kind, Convert.ToInt32(parsed), owned)) return false;
            Refresh(player, attachment, !attachment);
            return true;
        }
    }
}
