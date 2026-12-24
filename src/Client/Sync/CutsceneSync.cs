using HarmonyLib;
using UnityEngine;
using IronBlightMP.Hooks;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;
using System.Collections.Generic;
using System.Runtime.InteropServices;

// Cutscene sync (docs/coop-sync-design.md §11): shared story beats. When one player's cutscene
// plays, the other plays it too; when one stops/skips, the other stops too — so nobody is left
// watching (or left behind) in the linear campaign.
//
// There's ONE CutsceneManager per scene (a singleton, no GUID), and we keep players co-located, so
// no cutscene id is needed — we just replicate play/stop on the peer's CutsceneManager.instance.
// A skip and a natural end both route through StopCurrentCutscene, so broadcasting "stop" covers
// both. Any level transition at a cutscene's end is additionally caught by the follow logic
// ([[SceneSync]]).

namespace IronBlightMP.Sync
{
    internal static class CutsceneSync
    {
        // True while replaying a received play/stop, so our own patches don't rebroadcast it.
        internal static bool Suppress;

        // Broadcast side lives in Hooks/CutsceneDetours.cs: native detours on CutsceneManager.PlayCutscene(bool)
        // and StopCurrentCutscene(bool) (bool args crash Harmony/Il2CppInterop with il2cpp_value_box).
        // Applying a received play/stop calls the native pointers directly via CutsceneDetours.CallPlay/CallStop.
        // action: 0 = play, 1 = stop.

        // A received PLAY whose manager was inactive: we activated it and wait a couple of frames —
        // if its own OnEnable/Start began the cutscene we leave it, otherwise we play it ourselves.
        private static CutsceneManager _pendingMgr;
        private static int _pendingIdx, _pendingFrames; private static string _pendingName;

        // Find the scene's CutsceneManager, INCLUDING inactive ones (FindObjectOfType skips those, and the
        // static .instance isn't reliably set). Skips prefab/asset instances that aren't in a loaded scene.
        private static CutsceneManager FindManager(string name, bool forStop, bool log)
        {
            CutsceneManager byName = null, active = null, inactive = null;
            int n = 0;
            var all = UnityEngine.Resources.FindObjectsOfTypeAll<CutsceneManager>();
            if (all != null)
                foreach (var m in all)
                {
                    if (m == null) continue;
                    var go = m.gameObject;
                    if (go == null || !go.scene.IsValid() || !go.scene.isLoaded) continue;
                    n++;
                    if (log) MelonLogger.Msg($"[cut]   mgr '{go.name}' activeInHierarchy={go.activeInHierarchy} " +
                        $"enabled={m.enabled} playing={m.IsCutscenePlaying} idx={m.cutsceneIDX} cutscenes={m.cutscenes?.Count ?? -1}");
                    if (!string.IsNullOrEmpty(name) && go.name == name) { if (byName == null) byName = m; }
                    if (go.activeInHierarchy && m.enabled) { if (active == null) active = m; }
                    else if (inactive == null) inactive = m;
                }
            if (log) MelonLogger.Msg($"[cut]   {n} manager(s) in loaded scenes; instance set={(CutsceneManager.instance != null)}; " +
                $"match '{name}'={(byName != null)}");
            if (byName != null) return byName;
            // Name not found: a STOP must not end some other cutscene that happens to play here. For a PLAY only fall
            // back when the scene has a single manager — guessing replays the wrong cutscene.
            return !forStop && n == 1 ? (active ?? inactive) : null;
        }

        // The manager we just activated to replay a teammate's cutscene: its own OnEnable/Start may call
        // PlayCutscene outside our Suppress window, which would echo the play back to the teammate.
        private static System.IntPtr _replayPtr;
        private static float _replayUntil;
        internal static bool IsReplayEcho(System.IntPtr self) =>
            self == _replayPtr && UnityEngine.Time.realtimeSinceStartup < _replayUntil;

        public static void ApplyRemote(byte action, int idx, string name)
        {
            MelonLogger.Msg($"[cut] received {(action == 0 ? "PLAY" : "STOP")} '{name}' idx={idx}");
            if (CutsceneDetours.Disabled) { MelonLogger.Msg("[cut]   ignored: IBMP_NO_CUTSCENE_SYNC"); return; }
            if (action == 0)
            {
                // The host's PLAY for a level intro we were holding back during the coordinated load: it supersedes
                // our own held copy (the normal replay below starts it), so don't also play it from the fallback.
                for (int i = _held.Count - 1; i >= 0; i--)
                    if (_held[i].Name == name) { MelonLogger.Msg($"[cut] host PLAY '{name}' matches our deferred copy - replaying via the normal path"); _held.RemoveAt(i); }
                float now = UnityEngine.Time.realtimeSinceStartup;
                _ended.Remove(name);
                var rec = new HostCut { Name = name, Idx = idx, RecvAt = now, FirstAt = now };
                _host[name] = rec;
                // Our scene doesn't have that manager (we're still loading / in the previous scene): keep it as a
                // pending host cutscene - our own auto-start (or a replay) catches up to the host's timeline.
                if (!HasManagerNamed(name)) { rec.Missed = true; MelonLogger.Msg($"[cut]   no manager '{name}' here yet - kept as pending host cutscene"); }
                if (TryGather(name, idx)) return;
                DoPlay(name, idx);
                return;
            }
            _gatherActive = false;
            _host.Remove(name);
            var mgr = FindManager(name, forStop: true, log: true);
            if (mgr == null) { _ended[name] = UnityEngine.Time.realtimeSinceStartup; MelonLogger.Msg($"[cut]   no matching CutsceneManager '{name}' here: remembered as already ended (our copy will be skipped)"); return; }
            Suppress = true;
            try
            {
                _pendingMgr = null;
                // Mirror the teammate's canonical terminate (skip or natural end). This is the
                // same call their StopCurrentCutscene made, so both sides end identically.
                if (!mgr.IsCutscenePlaying) { _ended[name] = UnityEngine.Time.realtimeSinceStartup; MelonLogger.Msg("[cut]   nothing playing here: remembered as already ended"); return; }
                MelonLogger.Msg("[cut] stopping/skipping cutscene (teammate skipped/ended)");
                CutsceneDetours.CallStop(mgr.Pointer, true);
            }
            catch (System.Exception e) { MelonLogger.Warning("[cut] apply threw: " + e); }
            finally { Suppress = false; }
        }

        // Diagnostics for "the manager got destroyed right after we activated it": which scene trigger owns this
        // cutscene object, and what would it do (destroyOnExit / isDestroyObjectsTrigger / triggerOnce)?
        private static void LogOwnerTrigger(GameObject go)
        {
            try
            {
                MelonLogger.Msg($"[cut]   diag: '{go.name}' parent='{go.transform.parent?.name}' pos=({go.transform.position.x:F0},{go.transform.position.y:F0},{go.transform.position.z:F0})");
                var all = UnityEngine.Resources.FindObjectsOfTypeAll<TriggerObjectActivator>();
                if (all == null) return;
                foreach (var t in all)
                {
                    if (t == null || t.gameObject == null || !t.gameObject.scene.IsValid() || !t.gameObject.scene.isLoaded) continue;
                    var list = t.objectsToActivate;
                    bool owns = false;
                    if (list != null) for (int i = 0; i < list.Count; i++) if (list[i] != null && list[i].Pointer == go.Pointer) { owns = true; break; }
                    if (!owns) continue;
                    var tp = t.transform.position;
                    MelonLogger.Msg($"[cut]   diag: owner trigger '{t.gameObject.name}' at ({tp.x:F0},{tp.y:F0},{tp.z:F0}) triggerOnce={t.triggerOnce} hasTriggered={t.hasTriggered} " +
                        $"destroyOnExit={t.destroyOnExit} isDestroyObjectsTrigger={t.isDestroyObjectsTrigger} activateOnEnter={t.activateOnEnter} deactivateOnExit={t.deactivateOnExit} requireTag={t.requireTag}");
                }
            }
            catch (System.Exception e) { MelonLogger.Msg("[cut]   diag failed: " + e.Message); }
        }

        private static void DoPlay(string name, int idx)
        {
            var mgr = FindManager(name, forStop: false, log: true);
            // None at all = an interaction-spawned cutscene the peer never triggered (e.g. the car).
            // Those don't replay - known limitation.
            if (mgr == null) { MelonLogger.Msg($"[cut]   ignored: no matching CutsceneManager '{name}' in this scene"); return; }
            Suppress = true;
            try
            {
                if (mgr.IsCutscenePlaying) { MelonLogger.Msg("[cut]   ignored: a cutscene is already playing here"); return; }
                mgr.cutsceneIDX = idx;     // select the SAME cutscene the teammate played
                _replayPtr = mgr.Pointer; _replayUntil = UnityEngine.Time.realtimeSinceStartup + 2f;
                var go = mgr.gameObject;
                if (!go.activeInHierarchy || !mgr.enabled)
                {
                    if (!MakeRoom(mgr))
                    {
                        MelonLogger.Msg($"[cut]   not started: '{OtherActive(mgr)?.gameObject.name}' is running here");
                        if (_host.TryGetValue(name, out var rec)) { rec.Missed = true; rec.Handled = false; rec.SeenMgrAt = -1f; }   // client: TickCatchup starts it when there is room
                        return;
                    }
                    // A coroutine can't start on an inactive object: activate it, then play next frames.
                    mgr.enabled = true;
                    LogOwnerTrigger(go);
                    go.SetActive(true);
                    MelonLogger.Msg($"[cut]   manager was inactive -> activated (activeInHierarchy now {go.activeInHierarchy}); deferring play");
                    _pendingMgr = mgr; _pendingIdx = idx; _pendingFrames = 0; _pendingName = name;
                    return;
                }
                CutsceneDetours.CallPlay(mgr.Pointer, false);
                MelonLogger.Msg($"[cut] played idx={idx} (teammate started it)");
            }
            catch (System.Exception e) { MelonLogger.Warning("[cut] apply threw: " + e); }
            finally { Suppress = false; }
        }

        // ---- one manager at a time ----
        // CutsceneManager.OnEnable destroys its own object, for good, while another manager is active. The game switches
        // the running one off first, and so must we.

        private static CutsceneManager OtherActive(CutsceneManager mgr)
        {
            foreach (var m in UnityEngine.Resources.FindObjectsOfTypeAll<CutsceneManager>())
            {
                if (m == null || m.Pointer == mgr.Pointer) continue;
                var go = m.gameObject;
                if (go != null && go.scene.IsValid() && go.scene.isLoaded && go.activeInHierarchy) return m;
            }
            return null;
        }

        /// <summary>The buttons of a choice screen (the endings). Each does two things, in this order: the manager that runs
        /// behind the screen off, the option's own one on.</summary>
        private static List<(UnityEngine.UI.Button button, CutsceneManager behind, CutsceneManager option)> ChoiceButtons()
        {
            var list = new List<(UnityEngine.UI.Button, CutsceneManager, CutsceneManager)>();
            foreach (var b in UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.UI.Button>())
            {
                if (b == null || !b.gameObject.scene.IsValid() || !b.gameObject.scene.isLoaded) continue;
                var click = b.onClick;
                CutsceneManager behind = null, option = null;
                for (int i = 0, n = click.GetPersistentEventCount(); i < n; i++)
                {
                    var target = click.GetPersistentTarget(i);
                    var go = target != null ? target.TryCast<GameObject>() : null;
                    var m = go != null ? go.GetComponent<CutsceneManager>() : null;
                    if (m == null) continue;
                    if (behind == null) behind = m; else option = m;
                }
                if (option != null) list.Add((b, behind, option));
            }
            return list;
        }

        private static CutsceneManager ChoiceBehind(CutsceneManager option)
        {
            foreach (var c in ChoiceButtons()) if (c.option.Pointer == option.Pointer) return c.behind;
            return null;
        }

        private static bool HasRoom(CutsceneManager mgr, out CutsceneManager running, out bool rivalPick)
        {
            rivalPick = false;
            running = OtherActive(mgr);
            if (running == null) return true;
            var choice = ChoiceBehind(mgr);
            if (choice == null) return false;
            if (choice.Pointer == running.Pointer) return true;
            // Both players picked at almost the same time: the host's pick counts.
            rivalPick = CoopNet.IsClient && ChoiceBehind(running)?.Pointer == choice.Pointer;
            return rivalPick;
        }

        /// <summary>Switch off what runs here if the teammate's cutscene replaces it. False = something else runs, leave it alone.</summary>
        private static bool MakeRoom(CutsceneManager mgr)
        {
            if (!HasRoom(mgr, out var running, out bool rivalPick)) return false;
            if (running == null) return true;
            MelonLogger.Msg($"[cut]   '{running.gameObject.name}' switched off for the teammate's pick '{mgr.gameObject.name}'" + (rivalPick ? " (both picked, the host's counts)" : ""));
            // The screen fades for a moment. A click on it now would leave the game without a current manager while the ending
            // plays (the newcomer destroys itself, and its OnDisable clears CutsceneManager.instance).
            foreach (var c in ChoiceButtons()) c.button.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
            if (rivalPick) Abandon(running, mgr);
            running.gameObject.SetActive(false);
            return true;
        }

        // End a cutscene without what its end does (StopCurrentCutscene would load the main menu after an ending), and take
        // back what its first moments changed: the network delay is all the time it had.
        private static void Abandon(CutsceneManager m, CutsceneManager next)
        {
            float elapsed = _curMgr == m.Pointer && _curIter != System.IntPtr.Zero && Marshal.ReadInt32(_curIter, 16) == 3 ? ReadF(_curIter, 80) : -1f;
            var routine = m.currentRoutine;   // runs on the Player, so it outlives the manager's object
            if (routine != null && Player.instance != null) Player.instance.StopCoroutine(routine);
            m.currentRoutine = null;
            m._IsCutscenePlaying_k__BackingField = false;
            var c = CutOf(m);
            if (c == null) return;
            if (c.cutsceneObject != null) c.cutsceneObject.SetActive(false);
            if (!string.IsNullOrEmpty(c.sfxName)) AudioManager.instance?.Stop(c.sfxName);

            var same = new HashSet<System.IntPtr>();   // what the next one switches the same way at its start stays as it is
            var ne = CutOf(next)?.objectEvents;
            for (int i = 0; ne != null && i < ne.Count; i++)
                if (ne[i].targetObject != null && ne[i].startTime <= 0f && ne[i].setActive == ne[i].targetObject.activeSelf) same.Add(ne[i].targetObject.Pointer);
            for (int i = 0; c.objectEvents != null && i < c.objectEvents.Count; i++)
            {
                var e = c.objectEvents[i];
                if (e.startTime <= elapsed && e.targetObject != null && !same.Contains(e.targetObject.Pointer)) e.targetObject.SetActive(!e.setActive);
            }
            bool spoke = false;
            for (int i = 0; c.playerTalkEvents != null && i < c.playerTalkEvents.Count; i++) spoke |= c.playerTalkEvents[i].startTime <= elapsed;
            var talk = PlayerTalk.instance;
            if (!spoke || talk == null) return;
            talk.StopAllCoroutines();
            if (talk.typewriterEffect != null) talk.typewriterEffect.StopAllCoroutines();
            if (talk.talkGUI != null) talk.talkGUI.alpha = 0f;
        }

        private static CutsceneManager.Cutscene CutOf(CutsceneManager m) =>
            m.cutscenes != null && m.cutsceneIDX >= 0 && m.cutsceneIDX < m.cutscenes.Count ? m.cutscenes[m.cutsceneIDX] : null;

        // ---- gather: a story cutscene is a shared beat, so we join the player who triggered it ----
        private const float GatherMinDist = 5f;
        private static string _gatherName; private static int _gatherIdx, _gatherFrames; private static bool _gatherActive;

        private static bool TryGather(string name, int idx)
        {
            if (!ModEntry.CutsceneGather) return false;
            try
            {
                if (SaveSync.Loading) return false;
                foreach (var h in _held) if (h.Name == name) return false;
                if (!SceneSync.SameScene) { MelonLogger.Msg("[cut]   gather skipped: teammate is in another scene"); return false; }
                var p = Player.instance;
                if (p == null) return false;
                if (!PlayerSync.TryGetNearestAvatarPos(p.transform.position, out Vector3 feet)) { MelonLogger.Msg("[cut]   gather skipped: no teammate avatar"); return false; }
                float dist = (feet - p.transform.position).magnitude;
                if (dist < GatherMinDist) return false;
                var cc = p.GetComponent<CharacterController>();
                float yOff = 0.1f;
                if (cc != null) yOff += -(cc.center.y - cc.height * 0.5f) * p.transform.lossyScale.y;   // transform sits at the CC centre
                Vector3 target = feet + new Vector3(0.8f, yOff, 0f);
                bool wasEnabled = cc != null && cc.enabled;
                if (wasEnabled) cc.enabled = false;
                p.transform.position = target;
                if (wasEnabled) cc.enabled = true;
                MelonLogger.Msg($"[cut] gather: teleported {dist:F0} m to the teammate at ({feet.x:F1}, {feet.y:F1}, {feet.z:F1}) before replaying '{name}'");
                _gatherName = name; _gatherIdx = idx; _gatherFrames = 0; _gatherActive = true;
                return true;
            }
            catch (System.Exception e) { MelonLogger.Warning("[cut] gather threw (playing without it): " + e.Message); return false; }
        }

        // ---- level-intro deferral during a coordinated load (see SaveSync.LoadInFlight) ----
        private sealed class Held { public string Name; public int Idx; public byte Arg; }
        private static readonly System.Collections.Generic.List<Held> _held = new System.Collections.Generic.List<Held>();
        private static float _fallbackAt;

        /// <summary>PlayCutscene detour: while a coordinated load is in flight, hold the call back (skip the original,
        /// no broadcast) so both machines start the level intro together at release. True = held.</summary>
        internal static bool TryHold(System.IntPtr self, byte arg)
        {
            if (!SaveSync.LoadInFlight) return false;
            try
            {
                var m = new CutsceneManager(self);
                string name = m.gameObject.name; int idx = m.cutsceneIDX;
                foreach (var h in _held) if (h.Name == name) return true;   // duplicate call
                _held.Add(new Held { Name = name, Idx = idx, Arg = arg });
                MelonLogger.Msg($"[cut] deferred '{name}' until load release");
                return true;
            }
            catch (System.Exception e) { MelonLogger.Warning("[cut] hold failed (running it now): " + e.Message); return false; }
        }

        public static void OnLoadStarted() { _host.Clear(); _ended.Clear(); _held.Clear(); _gatherActive = false; _pendingMgr = null; _fallbackAt = 0f; }

        /// <summary>A level change starts here. "The host already finished it" is about the level we leave: the next one can have a
        /// cutscene of the same name ("Cutscene - Intro"), and a second visit has the same ones.</summary>
        internal static void OnLevelChange() => _ended.Clear();

        public static void OnLoadEnded(bool isHost)
        {
            if (_held.Count == 0) return;
            if (!isHost) { _fallbackAt = UnityEngine.Time.realtimeSinceStartup + 2.5f; return; }   // wait for the host's PLAY
            foreach (var h in _held.ToArray())
            {
                var mgr = FindManager(h.Name, false, false);
                if (mgr == null) { MelonLogger.Msg($"[cut] deferred '{h.Name}' has no manager any more - dropped"); continue; }
                MelonLogger.Msg($"[cut] releasing deferred '{h.Name}'");
                CutsceneDetours.CallPlay(mgr.Pointer, h.Arg != 0, broadcast: true);   // detour -> broadcast + original
            }
            _held.Clear();
        }


        // ================= timeline catch-up (host heartbeat -> client seek) =================
        // What the game does (GameAssembly _PlayCutsceneRoutine_d__29.MoveNext, decompiled): state 0 sets
        // IsCutscenePlaying, waits cutscene.startDelay, activates cutsceneObject + plays sfx, waits startAnimDelay (state 2),
        // enables the cutscene Animator, sorts the 4 event lists and zeroes elapsed + 4 indexes; then (state 3, every frame):
        // fires every material/talk/object/fade event with startTime <= elapsed (index-walk), elapsed += Time.deltaTime, yield null;
        // when elapsed >= duration -> StopCurrentCutscene(false). So the timeline is ONE float, and seeking = writing it
        // (the next MoveNext burst-applies the past material/object/fade events) + advancing animator/sfx by the same amount.
        // Iterator layout (il2cpp): state@16 this@32 cutscene@40 talkList@56 elapsed@80(f32) matIdx@84 talkIdx@88 objIdx@92 fadeIdx@96.
        internal static bool CatchupDisabled => System.Environment.GetEnvironmentVariable("IBMP_NO_CUTSCENE_CATCHUP") == "1";
        private const float DriftThreshold = 0.25f;
        private static readonly bool Verbose = System.Environment.GetEnvironmentVariable("IBMP_CUTSCENE_DEBUG") == "1";
        private static float _lastVerbose;

        private sealed class HostCut
        {
            public string Name; public int Idx; public float Elapsed; public float Rate = 1f;
            public float RecvAt, FirstAt, SeenMgrAt = -1f;
            public bool HasTime;    // a heartbeat from the host's timeline loop arrived (Elapsed is meaningful)
            public bool Missed;     // the PLAY arrived while we had no such manager
            public bool Handled;    // Missed replay resolved (own auto-start seen, or replayed)
        }
        private static readonly Dictionary<string, HostCut> _host = new Dictionary<string, HostCut>();
        private static readonly Dictionary<string, float> _ended = new Dictionary<string, float>();   // name -> when the host's STOP arrived with nothing to stop
        private const float EndedTtl = 120f;

        internal static int BeatsSent;   // bench
        private static System.IntPtr _curIter, _curMgr; private static string _curName; private static int _curIdx;
        private static float _lastSeek = -99f, _lastHb = -99f, _lastAheadLog = -99f;

        private static float ReadF(System.IntPtr o, int off) => System.BitConverter.Int32BitsToSingle(Marshal.ReadInt32(o, off));

        private static bool HasManagerNamed(string name)
        {
            var all = UnityEngine.Resources.FindObjectsOfTypeAll<CutsceneManager>();
            if (all == null) return false;
            foreach (var m in all)
            {
                if (m == null) continue;
                var go = m.gameObject;
                if (go != null && go.scene.IsValid() && go.scene.isLoaded && go.name == name) return true;
            }
            return false;
        }

        public static void ApplyRemoteTime(string name, int idx, float elapsed, float rate)
        {
            if (CatchupDisabled || CutsceneDetours.Disabled) return;
            if (_ended.ContainsKey(name)) return;   // host already finished it; a late heartbeat must not revive it
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (!_host.TryGetValue(name, out var rec)) { rec = new HostCut { Name = name, Idx = idx, FirstAt = now, Handled = true }; _host[name] = rec; }
            rec.Idx = idx; rec.Elapsed = elapsed; rec.Rate = rate; rec.RecvAt = now; rec.HasTime = true;
        }

        /// <summary>Called from the MoveNext detour BEFORE the original, every frame a cutscene timeline runs.
        /// Returns true if we ended the cutscene here (the original must then not run).</summary>
        internal static bool OnMoveNext(System.IntPtr self)
        {
            if (CatchupDisabled || CutsceneDetours.Disabled) return false;
            int state = Marshal.ReadInt32(self, 16);
            float now = UnityEngine.Time.realtimeSinceStartup;
            // A choice screen's routine runs on behind the picked ending (in the game too): only the current manager's counts.
            if (self != _curIter && state != 0 && CutsceneManager.instance?.Pointer != Marshal.ReadIntPtr(self, 32)) return false;
            if (self != _curIter || state == 0)   // new iterator (state 0 = first MoveNext; also covers address reuse)
            {
                _curIter = self; _lastSeek = -99f; _lastHb = -99f;
                _curMgr = Marshal.ReadIntPtr(self, 32); _curName = ""; _curIdx = 0;
                if (_curMgr != System.IntPtr.Zero)
                {
                    var m = new CutsceneManager(_curMgr);
                    _curName = m.gameObject.name; _curIdx = m.cutsceneIDX;
                }
                if (!CoopNet.IsHost && _ended.TryGetValue(_curName, out float t))
                {
                    _ended.Remove(_curName);
                    if (now - t < EndedTtl)
                    {
                        MelonLogger.Msg($"[cut] '{_curName}' started here but the host already finished it ({now - t:F1}s ago) - skipping");
                        Suppress = true;
                        try { CutsceneDetours.CallStop(_curMgr, true); }
                        finally { Suppress = false; }
                        return true;
                    }
                }
            }
            if (state != 3) return false;   // still in the start delays / setup: elapsed isn't running yet

            if (CoopNet.IsHost)
            {
                if (now - _lastHb >= 1f)
                {
                    _lastHb = now;
                    BeatsSent++; CoopNet.SendCutsceneTime(_curName, _curIdx, ReadF(self, 80), UnityEngine.Time.timeScale);
                }
                return false;
            }
            if (!CoopNet.IsClient || !_host.TryGetValue(_curName, out var rec) || !rec.HasTime || rec.Idx != _curIdx) return false;
            if (now - rec.RecvAt > 5f) return false;   // host heartbeats stopped; don't extrapolate blindly
            rec.Handled = true;
            float cur = ReadF(self, 80);
            float target = rec.Elapsed + (now - rec.RecvAt) * rec.Rate;
            float diff = target - cur;
            if (Verbose && now - _lastVerbose > 4f) { _lastVerbose = now; MelonLogger.Msg($"[cut] sync '{_curName}': client t={cur:F2} host t~{target:F2} drift={-diff:+0.00;-0.00}s"); }
            if (diff > DriftThreshold && now - _lastSeek > 0.5f) { _lastSeek = now; Seek(self, cur, target); }
            else if (diff < -DriftThreshold && now - _lastAheadLog > 5f)
            {
                _lastAheadLog = now;
                MelonLogger.Msg($"[cut] '{_curName}' we are {-diff:F2}s AHEAD of the host (t={cur:F2} host={target:F2}) - not rewinding (will realign by waiting)");
            }
            return false;
        }

        private static void Seek(System.IntPtr self, float cur, float target)
        {
            try
            {
                var it = new CutsceneManager._PlayCutsceneRoutine_d__29(self);
                var cs = it.cutscene;
                if (cs == null) return;
                if (target > cs.duration - 0.05f) target = cs.duration - 0.05f;
                float delta = target - cur;
                if (delta <= 0f) return;
                // 1. timeline position (the next MoveNext burst-applies past material/object/fade events)
                Marshal.WriteInt32(self, 80, System.BitConverter.SingleToInt32Bits(target));
                // 2. subtitles/voice lines already past: skip, don't burst-play them
                int skipped = 0;
                var talks = it._talkEvents_5__3;
                if (talks != null)
                {
                    int i = it._talkIndex_5__8;
                    while (i < talks.Count && talks[i].startTime <= target) { i++; skipped++; }
                    it._talkIndex_5__8 = i;
                }
                // 3. animators of the cutscene advance by the same amount
                int anims = 0;
                var seen = new HashSet<System.IntPtr>();
                void Adv(Animator a)
                {
                    if (a == null || !a.enabled || !seen.Add(a.Pointer)) return;
                    a.Update(delta); anims++;
                }
                Adv(cs.cutsceneAnimator);
                if (cs.cutsceneObject != null)
                    foreach (var a in cs.cutsceneObject.GetComponentsInChildren<Animator>(false)) Adv(a);
                // 4. the cutscene's sfx / music clip
                int clips = SeekAudio(cs.sfxName, delta);
                MelonLogger.Msg($"[cut] catch-up '{_curName}': client t={cur:F2} host t={target:F2} -> seek +{delta:F2}s " +
                                $"(skipped {skipped} talk event(s), advanced {anims} animator(s), {clips} audio source(s))");
            }
            catch (System.Exception e) { MelonLogger.Warning("[cut] seek threw: " + e); }
        }

        // Shift the playing AudioSource(s) whose clip matches the cutscene's sfxName forward by delta.
        private static int SeekAudio(string sfx, float delta)
        {
            if (string.IsNullOrEmpty(sfx)) return 0;
            int n = 0;
            var srcs = UnityEngine.Object.FindObjectsOfType<AudioSource>();
            if (srcs == null) return 0;
            foreach (var s in srcs)
            {
                if (s == null || !s.isPlaying || s.clip == null) continue;
                string cn = s.clip.name ?? "";
                if (Verbose) MelonLogger.Msg($"[cut]   playing source clip '{cn}' t={s.time:F1}/{s.clip.length:F1} (sfxName '{sfx}')");
                if (cn.IndexOf(sfx, System.StringComparison.OrdinalIgnoreCase) < 0 && sfx.IndexOf(cn, System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                float len = s.clip.length;
                MelonLogger.Msg($"[cut]   audio '{cn}' t={s.time:F1}/{len:F1} matches sfx '{sfx}'");
                float t = s.time + delta;
                if (t >= len - 0.05f) continue;   // would run off the end: leave it
                s.time = t; n++;
            }
            return n;
        }

        // Missed-PLAY replay + housekeeping + dev self-test. Called from Tick (main thread).
        private static float _nextScan, _selfTestAt = -1f; private static bool _selfTestDone;
        private static void TickCatchup()
        {
            if (CatchupDisabled || CutsceneDetours.Disabled) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            SelfTest(now);
            SceneSync.TickDelayed();
            if (now < _nextScan) return;
            _nextScan = now + 0.25f;
            List<string> drop = null;
            foreach (var kv in _host)
            {
                var r = kv.Value;
                if (now - r.RecvAt > EndedTtl) { (drop ??= new List<string>()).Add(kv.Key); continue; }
                if (!r.Missed || r.Handled || !r.HasTime || now - r.RecvAt > 3f) continue;   // only while the host is demonstrably still in it
                if (SaveSync.Loading || SaveSync.LoadInFlight) continue;
                if (!HasManagerNamed(r.Name)) continue;
                if (r.SeenMgrAt < 0f) r.SeenMgrAt = now;
                var mgr = FindManager(r.Name, forStop: false, log: false);
                if (mgr != null && mgr.IsCutscenePlaying) { r.Handled = true; continue; }   // own auto-start: the seek takes over
                if (mgr != null && !HasRoom(mgr, out _, out _)) { r.SeenMgrAt = -1f; continue; }   // another cutscene runs here: after it
                if (now - r.SeenMgrAt < 1.5f) continue;                                      // give the level's own start a chance
                r.Handled = true;
                MelonLogger.Msg($"[cut] replaying missed host cutscene '{r.Name}' (host is at t~{r.Elapsed + (now - r.RecvAt) * r.Rate:F1}s)");
                if (!TryGather(r.Name, r.Idx)) DoPlay(r.Name, r.Idx);
            }
            if (drop != null) foreach (var k in drop) _host.Remove(k);
            if (_ended.Count > 0)
                foreach (var k in new List<string>(_ended.Keys)) if (now - _ended[k] > EndedTtl) _ended.Remove(k);
        }

        // IBMP_CUTSCENE_SELFTEST=<scene> (host only; "1" = Prasnova): 12 s after both players share a gameplay scene,
        // load that level so the host starts its intro while the client is still loading (the late-client repro).
        private static void SelfTest(float now)
        {
            if (_selfTestDone || !CoopNet.IsHost) return;
            string v = System.Environment.GetEnvironmentVariable("IBMP_CUTSCENE_SELFTEST");
            if (string.IsNullOrEmpty(v) || v == "0") { _selfTestDone = true; return; }
            if (!SceneSync.SameScene || SceneSync.LocalScene == "MainMenu" || SaveSync.Loading || SaveSync.LoadInFlight || Player.instance == null) { _selfTestAt = -1f; return; }
            if (_selfTestAt < 0f) { _selfTestAt = now + 12f; return; }
            if (now < _selfTestAt) return;
            _selfTestDone = true;
            string scene = v == "1" ? "Prasnova" : v;
            MelonLogger.Msg($"[cut] SELFTEST: host loading '{scene}' from '{SceneSync.LocalScene}'");
            MainMenu.instance?.OnLoadLevel(scene);
        }

        // Per-frame (main thread).
        public static void Tick()
        {
            TickCatchup();
            if (_gatherActive && ++_gatherFrames >= 2)
            {
                _gatherActive = false;
                DoPlay(_gatherName, _gatherIdx);
            }
            if (_held.Count > 0 && _fallbackAt > 0f && UnityEngine.Time.realtimeSinceStartup >= _fallbackAt && !SaveSync.LoadInFlight)
            {
                _fallbackAt = 0f;
                foreach (var h in _held.ToArray())
                {
                    var mgr = FindManager(h.Name, false, false);
                    if (mgr == null) { MelonLogger.Msg($"[cut] deferred '{h.Name}' has no manager any more - dropped"); continue; }
                    MelonLogger.Msg($"[cut] releasing deferred '{h.Name}' (host sent no PLAY - playing locally)");
                    Suppress = true;
                    try { CutsceneDetours.CallPlay(mgr.Pointer, h.Arg != 0, broadcast: false); }
                    finally { Suppress = false; }
                }
                _held.Clear();
            }
            TickPending();
        }

        // finish a deferred PLAY on a just-activated manager
        private static void TickPending()
        {
            if (_pendingMgr is null) return;   // not "== null": Unity says that of a destroyed manager too, which is reported below
            var mgr = _pendingMgr;
            try
            {
                if (mgr == null || mgr.gameObject == null)
                {
                    MelonLogger.Warning($"[cut] deferred play of '{_pendingName}' DROPPED: the manager was destroyed {_pendingFrames} frame(s) after activation (scene '{SceneSync.LocalScene}')");
                    _pendingMgr = null; return;
                }
                if (mgr.IsCutscenePlaying)
                {
                    MelonLogger.Msg($"[cut] idx={_pendingIdx} started by the manager's own activation");
                    _pendingMgr = null; return;
                }
                if (++_pendingFrames < 2) return;
                _pendingMgr = null;
                if (!mgr.gameObject.activeInHierarchy)
                {
                    MelonLogger.Warning($"[cut] deferred play of '{_pendingName}' aborted: manager still inactive (a parent is disabled)");
                    return;
                }
                mgr.cutsceneIDX = _pendingIdx;
                Suppress = true;
                try { CutsceneDetours.CallPlay(mgr.Pointer, false); }
                finally { Suppress = false; }
                MelonLogger.Msg($"[cut] played idx={_pendingIdx} (deferred, teammate started it)");
            }
            catch (System.Exception e) { _pendingMgr = null; MelonLogger.Warning("[cut] deferred play threw: " + e); }
        }
    }
}
