using System;
using System.Collections.Generic;
using System.Text;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Faithful bullet impact sync: captures the actual impact prefabs the game spawns on local shots
    /// (WFX_BImpact Concrete/Metal and BigSplash for water) and replays them on peers with sound and parenting.
    /// The game never calls Surface.CreateBulletHole, so crosshair raycasting missed pellets, spread, and penetration.
    /// </summary>
    internal static class ImpactSync
    {
        public const byte KindConcrete = 0;
        public const byte KindMetal = 1;
        public const byte KindWater = 2;
        public const int MaxBatch = 16;

        public struct Entry
        {
            public byte Kind;
            public Vector3 Pos;
            public Quaternion Rot;
        }

        private const float MaxDistSq = 120f * 120f;
        private const float ConeCos = 0.9063078f; // cos(25 deg)
        private const float MuzzleRayRadiusSq = 2f * 2f;
        private const float BaselineInterval = 0.5f;
        private const int MaxActiveImpacts = 300;
        private const int MaxSoundsPerPacket = 3;

        private static readonly HashSet<int> _baseline = new HashSet<int>();
        private static readonly HashSet<int> _seenThisScan = new HashSet<int>();
        private static readonly List<Entry> _batch = new List<Entry>(MaxBatch);
        private static readonly Queue<GameObject> _spawnedImpacts = new Queue<GameObject>();
        // Captured impacts wait one frame: the game culls most of a shotgun blast's impacts right after spawning them
        // (8 pellets -> 2 survive), so only the survivors are sent and both screens keep the same ones.
        private static readonly List<(byte Kind, Transform Root)> _pending = new List<(byte, Transform)>();
        private static int _pendingFrame = -1;

        private static bool _baselineInit;
        private static float _nextBaselineTime;
        private static int _scanFramesLeft;
        private static Vector3 _shotCamPos;
        private static Vector3 _shotCamFwd;
        private static Vector3 _shotMuzzlePos;
        private static bool _hasShotMuzzle;

        private static readonly GameObject[] _prefabs = new GameObject[3];
        private static bool _prefabsResolved;
        private static bool _isApplyingRemote;

        // One-shot failure log guards
        private static readonly bool[] _loggedMissing = new bool[3];
        private static bool _loggedScanErr;
        private static bool _loggedApplyErr;
        private static bool _loggedSoundErr;
        private static bool _loggedResolveErr;

        private static int _parentIgnoreMask;
        private static bool _parentMaskInit;

        public static bool IsApplyingRemote => _isApplyingRemote;

        public static void ClearOnSceneLoad()
        {
            _spawnedImpacts.Clear();
            _baseline.Clear();
            _pending.Clear();
            _seenThisScan.Clear();
            _baselineInit = false;
            _nextBaselineTime = 0f;
            _scanFramesLeft = 0;
            _prefabs[0] = null;
            _prefabs[1] = null;
            _prefabs[2] = null;
            _prefabsResolved = false;
            _parentMaskInit = false;
            _loggedMissing[0] = false;
            _loggedMissing[1] = false;
            _loggedMissing[2] = false;
            _loggedScanErr = false;
            _loggedApplyErr = false;
            _loggedSoundErr = false;
            _loggedResolveErr = false;
        }

        public static void OnLocalShot(GunHandler gh)
        {
            if (gh == null || !CoopNet.IsRunning || SceneSync.Apart) return;
            var cam = Camera.main;
            if (cam == null) return;

            _shotCamPos = cam.transform.position;
            _shotCamFwd = cam.transform.forward;
            _hasShotMuzzle = gh.muzzle != null;
            _shotMuzzlePos = _hasShotMuzzle ? gh.muzzle.position : _shotCamPos;

            // Scan on this frame (Tick runs right after LocalShotTick) and the next frame.
            _scanFramesLeft = 2;
        }

        public static void Tick()
        {
            if (!CoopNet.IsRunning || SceneSync.Apart) return;
            if (_isApplyingRemote) return;

            try
            {
                FlushPending();
                if (!_baselineInit)
                {
                    RefreshBaseline();
                    _baselineInit = true;
                    _nextBaselineTime = Time.unscaledTime + BaselineInterval;
                    return;
                }

                if (_scanFramesLeft > 0)
                {
                    _scanFramesLeft--;
                    CaptureNewImpacts();
                    _nextBaselineTime = Time.unscaledTime + BaselineInterval;
                    return;
                }

                // Skip periodic baseline refresh while a shot scan is pending (handled above).
                if (Time.unscaledTime >= _nextBaselineTime)
                {
                    RefreshBaseline();
                    _nextBaselineTime = Time.unscaledTime + BaselineInterval;
                }
            }
            catch (Exception ex)
            {
                if (!_loggedScanErr)
                {
                    _loggedScanErr = true;
                    MelonLogger.Warning($"[impact] Tick error: {ex.Message}");
                }
            }
        }

        /// <summary>Nearest ancestor (or self) named BigSplash(Clone); the splash is parented under whatever it hit.</summary>
        private static Transform SplashRoot(Transform t)
        {
            for (var x = t; x != null; x = x.parent)
                if (x.name.StartsWith("BigSplash(Clone)", StringComparison.Ordinal)) return x;
            return null;
        }

        private static void RefreshBaseline()
        {
            _baseline.Clear();
            foreach (var dp in UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.Universal.DecalProjector>())
            {
                if (dp == null) continue;
                var t = dp.transform;
                if (t == null) continue;
                var parent = t.parent;
                if (parent == null || !parent.name.StartsWith("WFX_BImpact", StringComparison.Ordinal)) continue;
                _baseline.Add(parent.gameObject.GetInstanceID());
            }
            foreach (var ps in UnityEngine.Object.FindObjectsOfType<ParticleSystem>())
            {
                if (ps == null) continue;
                var t = ps.transform;
                if (t == null) continue;
                var root = SplashRoot(t);
                if (root != null) _baseline.Add(root.gameObject.GetInstanceID());
            }
        }

        private static void CaptureNewImpacts()
        {
            _seenThisScan.Clear();
            _batch.Clear();

            foreach (var dp in UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.Universal.DecalProjector>())
            {
                if (dp == null) continue;
                var t = dp.transform;
                if (t == null) continue;
                var parent = t.parent;
                if (parent == null || !parent.name.StartsWith("WFX_BImpact", StringComparison.Ordinal)) continue;
                var root = parent;   // the impact clone; it is parented under whatever it hit, so never use transform.root
                var rootGo = root.gameObject;
                int id = rootGo.GetInstanceID();
                if (!_seenThisScan.Add(id)) continue;
                if (_baseline.Contains(id)) continue;
                _baseline.Add(id);

                byte kind = root.name.IndexOf("Metal", StringComparison.OrdinalIgnoreCase) >= 0 ? KindMetal : KindConcrete;
                ConsiderImpact(kind, root, _batch);
            }

            foreach (var ps in UnityEngine.Object.FindObjectsOfType<ParticleSystem>())
            {
                if (ps == null) continue;
                var t = ps.transform;
                if (t == null) continue;
                var root = SplashRoot(t);
                if (root == null) continue;
                var rootGo = root.gameObject;
                int id = rootGo.GetInstanceID();
                if (!_seenThisScan.Add(id)) continue;
                if (_baseline.Contains(id)) continue;
                _baseline.Add(id);

                ConsiderImpact(KindWater, root, _batch);
            }

        }

        private static void ConsiderImpact(byte kind, Transform root, List<Entry> batch)
        {
            if (batch.Count >= MaxBatch) return;

            Vector3 pos = root.position;
            Vector3 toImpact = pos - _shotCamPos;
            float distSq = toImpact.sqrMagnitude;
            if (distSq > MaxDistSq) return;

            bool inCone = false;
            if (distSq > 0.0001f)
            {
                float dot = Vector3.Dot(toImpact.normalized, _shotCamFwd);
                if (dot >= ConeCos) inCone = true;
            }
            else
            {
                inCone = true;
            }

            if (!inCone && _hasShotMuzzle)
            {
                Vector3 toMuzzle = pos - _shotMuzzlePos;
                float proj = Vector3.Dot(toMuzzle, _shotCamFwd);
                if (proj >= -0.5f)
                {
                    Vector3 perp = toMuzzle - _shotCamFwd * proj;
                    if (perp.sqrMagnitude <= MuzzleRayRadiusSq) inCone = true;
                }
            }

            if (!inCone) return;

            if (_pending.Count >= MaxBatch) return;
            _pending.Add((kind, root));
            _pendingFrame = Time.frameCount;
        }

        /// <summary>Sends the queued impacts that are still alive one frame after capture.</summary>
        private static void FlushPending()
        {
            if (_pending.Count == 0 || Time.frameCount <= _pendingFrame) return;
            _batch.Clear();
            foreach (var p in _pending)
            {
                if (p.Root == null || !p.Root.gameObject.activeInHierarchy) continue;
                _batch.Add(new Entry { Kind = p.Kind, Pos = p.Root.position, Rot = p.Root.rotation });
            }
            int captured = _pending.Count;
            _pending.Clear();
            if (_batch.Count == 0) return;
            CoopNet.SendBulletImpacts(_batch);
            var sb = new StringBuilder(_batch.Count * 2);
            for (int i = 0; i < _batch.Count; i++) { if (i > 0) sb.Append(','); sb.Append(_batch[i].Kind); }
            MelonLogger.Msg($"[impact] sent n={_batch.Count}/{captured} kinds={sb}");
        }

        private static int GetParentMask()
        {
            if (_parentMaskInit) return _parentIgnoreMask;
            _parentMaskInit = true;

            int exclude = 0;
            exclude |= (1 << 6);  // NPC
            exclude |= (1 << 10); // PlayerBody
            exclude |= (1 << 2);  // Ignore Raycast
            exclude |= (1 << PlayerSync.HitLayer);

            int lNpc = LayerMask.NameToLayer("NPC");
            if (lNpc >= 0) exclude |= (1 << lNpc);
            int lPlayer = LayerMask.NameToLayer("PlayerBody");
            if (lPlayer >= 0) exclude |= (1 << lPlayer);
            int lIgnore = LayerMask.NameToLayer("Ignore Raycast");
            if (lIgnore >= 0) exclude |= (1 << lIgnore);
            int lHit = 31;
            if (lHit >= 0) exclude |= (1 << lHit);

            _parentIgnoreMask = ~exclude;
            return _parentIgnoreMask;
        }

        private static void ResolvePrefabs()
        {
            if (_prefabsResolved) return;
            try
            {
                var gh = GunHandler.instance;
                if (gh != null)
                {
                    if (_prefabs[KindConcrete] == null && gh.decal != null) _prefabs[KindConcrete] = gh.decal;
                    if (_prefabs[KindMetal] == null && gh.metalDecal != null) _prefabs[KindMetal] = gh.metalDecal;
                    if (_prefabs[KindWater] == null && gh.waterDecal != null) _prefabs[KindWater] = gh.waterDecal;
                }

                if (_prefabs[KindConcrete] == null || _prefabs[KindMetal] == null || _prefabs[KindWater] == null)
                {
                    foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>())
                    {
                        if (go == null) continue;
                        string n = go.name;
                        if (n.IndexOf("(Clone)", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        try
                        {
                            var rt = go.transform.root;
                            if (rt != null && rt.name.StartsWith("IBMP_", StringComparison.Ordinal)) continue;
                        }
                        catch { continue; }

                        if (_prefabs[KindConcrete] == null && n.Equals("WFX_BImpact Concrete", StringComparison.Ordinal))
                            _prefabs[KindConcrete] = go;
                        else if (_prefabs[KindMetal] == null && n.Equals("WFX_BImpact Metal", StringComparison.Ordinal))
                            _prefabs[KindMetal] = go;
                        else if (_prefabs[KindWater] == null && n.Equals("BigSplash", StringComparison.Ordinal))
                            _prefabs[KindWater] = go;

                        if (_prefabs[KindConcrete] != null && _prefabs[KindMetal] != null && _prefabs[KindWater] != null)
                            break;
                    }
                }
                _prefabsResolved = true;
            }
            catch (Exception ex)
            {
                if (!_loggedResolveErr)
                {
                    _loggedResolveErr = true;
                    MelonLogger.Warning($"[impact] ResolvePrefabs error: {ex.Message}");
                }
            }
        }

        private static Transform FindParentCollider(Vector3 pos, Quaternion rot)
        {
            int mask = GetParentMask();
            var cols = Physics.OverlapSphere(pos, 0.05f, mask, QueryTriggerInteraction.Ignore);
            if (cols != null && cols.Length > 0)
            {
                for (int i = 0; i < cols.Length; i++)
                {
                    var c = cols[i];
                    if (c == null) continue;
                    return c.transform;
                }
            }

            Vector3 back = -(rot * Vector3.forward);
            if (back.sqrMagnitude > 0.001f && Physics.Raycast(pos + back * -0.05f, back.normalized, out RaycastHit hit, 0.15f, mask, QueryTriggerInteraction.Ignore))
            {
                if (hit.collider != null) return hit.collider.transform;
            }

            return null;
        }

        private static string SoundForKind(byte kind)
        {
            switch (kind)
            {
                case KindMetal: return "Bullet Decal Metal";
                case KindWater: return "Bullet Decal Water";
                default: return "Bullet Decal";
            }
        }

        private static void TrackImpact(GameObject go)
        {
            if (go == null) return;
            _spawnedImpacts.Enqueue(go);
            while (_spawnedImpacts.Count > MaxActiveImpacts)
            {
                var old = _spawnedImpacts.Dequeue();
                if (old != null) UnityEngine.Object.Destroy(old);
            }
        }

        /// <summary>Replay: switch off every particle system that is not part of the decal projector's own object.</summary>
        private static void MuteImpact(GameObject go)
        {
            try
            {
                foreach (var ps in go.GetComponentsInChildren<ParticleSystem>(true))
                {
                    if (ps == null) continue;
                    var pg = ps.gameObject;
                    if (pg.GetComponentInChildren<UnityEngine.Rendering.Universal.DecalProjector>(true) != null) continue;   // never hide the mark
                    pg.SetActive(false);
                }
            }
            catch (Exception ex) { MelonLogger.Warning("[visreplay] mute impact threw: " + ex.Message); }
        }

        public static void ApplyRemoteImpacts(int peerKey, Entry[] entries, int count)
        {
            if (entries == null || count <= 0) return;
            if (!SceneSync.SameScene || SceneSync.Apart) return;

            _isApplyingRemote = true;
            int applied = 0;
            int soundsPlayed = 0;
            bool silent = VisualHistory.Replaying;   // rejoin replay: keep the decal, drop smoke/debris FX and sound
            try
            {
                ResolvePrefabs();

                int limit = count > MaxBatch ? MaxBatch : count;
                for (int i = 0; i < limit; i++)
                {
                    var e = entries[i];
                    byte kind = e.Kind > 2 ? KindConcrete : e.Kind;
                    if (silent && kind == KindWater) continue;   // a splash leaves no mark
                    var template = _prefabs[kind];
                    if (template == null)
                    {
                        if (!_loggedMissing[kind])
                        {
                            _loggedMissing[kind] = true;
                            MelonLogger.Warning($"[impact] missing prefab for kind={kind}");
                        }
                        continue;
                    }

                    var go = UnityEngine.Object.Instantiate(template, e.Pos, e.Rot);
                    if (go == null) continue;

                    // Prevent our own capture from ever re-broadcasting receiver-spawned impacts.
                    _baseline.Add(go.GetInstanceID());

                    var parentCol = FindParentCollider(e.Pos, e.Rot);
                    if (parentCol != null)
                        go.transform.SetParent(parentCol, true);

                    go.SetActive(true);
                    if (silent) MuteImpact(go);
                    TrackImpact(go);
                    applied++;

                    if (!silent && soundsPlayed < MaxSoundsPerPacket && AudioManager.instance != null)
                    {
                        try
                        {
                            AudioManager.instance.PlayAtLocationVaried(
                                e.Pos,
                                SoundForKind(kind),
                                1f,
                                UnityEngine.Random.Range(0.95f, 1.05f),
                                true,
                                null);
                            soundsPlayed++;
                        }
                        catch (Exception sx)
                        {
                            if (!_loggedSoundErr)
                            {
                                _loggedSoundErr = true;
                                MelonLogger.Warning($"[impact] sound error: {sx.Message}");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_loggedApplyErr)
                {
                    _loggedApplyErr = true;
                    MelonLogger.Warning($"[impact] ApplyRemoteImpacts error: {ex.Message}");
                }
            }
            finally
            {
                _isApplyingRemote = false;
            }

            if (applied > 0)
            {
                MelonLogger.Msg($"[impact] applied n={applied}");
            }
        }
    }
}
