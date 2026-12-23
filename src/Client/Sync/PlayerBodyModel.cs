using System;
using System.Collections.Generic;
using UnityEngine;
using Il2Cpp;
using MelonLoader;

// Third-person doll built from the game's OWN first-person player body (Player/Body/Body Parent/
// Body Model/ViewModelRigged): a full low-poly human on the mixamorig skeleton with the `Player` animator
// controller. First person hides its head/arms (Neck/Shoulder bones inactive + scale 0), which the clone
// restores. See docs/sync-gotchas.md "Remote avatar (doll)". Used by PlayerSync (visible doll) and
// LocalShadowSync (ShadowsOnly caster). The enemy-soldier path stays as the fallback.
//
// Hard rules honoured here: the clip assets are SHARED with the local player, so we never touch
// clip.events (animator.fireEvents = false instead); all Animator access uses hash overloads (the
// string-keyed ones crash on this interop); stripping happens while the clone is inactive.

namespace IronBlightMP.Sync
{
    internal static class PlayerBodyModel
    {
        private const float TargetHeight = 1.8f; // standing height the doll is scaled to (matches the hit capsule)

        private static readonly int HashMoveX = Animator.StringToHash("moveX");
        private static readonly int HashMoveZ = Animator.StringToHash("moveZ");
        private static readonly int HashHalf = Animator.StringToHash("half");
        private static readonly int HashRotation = Animator.StringToHash("Rotation");
        private static readonly int HashIsMoving = Animator.StringToHash("IsMoving");
        private static readonly int HashIsSprinting = Animator.StringToHash("IsSprinting");
        private static readonly int HashIsCrouch = Animator.StringToHash("IsCrouch");

        private static bool _loggedMeasure;

        private static readonly string[] FootBoneNames =
        {
            "mixamorig:LeftToe_End", "mixamorig:RightToe_End", "mixamorig:LeftToeBase", "mixamorig:RightToeBase",
            "mixamorig:LeftFoot", "mixamorig:RightFoot",
        };

        private static Transform FindSource()
        {
            var p = Player.instance;
            if (p == null) return null;
            var t = p.transform;
            var direct = t.Find("Body/Body Parent/Body Model/ViewModelRigged");
            if (direct != null) return direct;
            foreach (var c in t.GetComponentsInChildren<Transform>(true))
                if (c != null && c.name == "ViewModelRigged") return c;
            return null;
        }

        private static bool IsKeptType(string n) =>
            n == "Transform" || n == "Animator" || n == "SkinnedMeshRenderer" || n == "MeshRenderer" || n == "MeshFilter";

        /// <summary>Clone the local player's body under <paramref name="parent"/>. Returns null (with
        /// <paramref name="fail"/> set) if anything is missing; caller falls back to the soldier.</summary>
        public static GameObject TryBuild(Transform parent, out Animator animator, out string fail)
        {
            animator = null;
            fail = null;
            GameObject holder = null;
            GameObject clone = null;
            try
            {
                var src = FindSource();
                if (src == null) { fail = Player.instance == null ? "Player.instance null" : "ViewModelRigged not found under Player"; return null; }

                // INACTIVE holder: the copy never gets Awake/OnEnable on the game's scripts.
                holder = new GameObject("IBMP_PlayerBodyHolder");
                holder.SetActive(false);
                clone = UnityEngine.Object.Instantiate(src.gameObject, holder.transform);
                clone.name = "IBMP_PlayerBody";

                // Strip every non-rendering component. Scripts first, then colliders, then rigidbodies
                // (KickTrigger etc. may require them).
                var comps = clone.GetComponentsInChildren<Component>(true);
                int removed = 0;
                for (int pass = 0; pass < 3; pass++)
                {
                    foreach (var comp in comps)
                    {
                        if (comp == null) continue;
                        string n = comp.GetIl2CppType().Name;
                        if (IsKeptType(n)) continue;
                        bool isCol = n.EndsWith("Collider", StringComparison.Ordinal);
                        bool isRb = n == "Rigidbody";
                        int myPass = isRb ? 2 : (isCol ? 1 : 0);
                        if (myPass != pass) continue;
                        UnityEngine.Object.DestroyImmediate(comp);
                        removed++;
                    }
                }

                // Re-show what first person hides.
                var bones = new Dictionary<string, Transform>();
                foreach (var t in clone.GetComponentsInChildren<Transform>(true))
                    if (t != null && !bones.ContainsKey(t.name)) bones[t.name] = t;
                foreach (var bn in new[] { "mixamorig:Neck", "mixamorig:LeftShoulder", "mixamorig:RightShoulder" })
                {
                    if (bones.TryGetValue(bn, out var b))
                    {
                        b.gameObject.SetActive(true);
                        b.localScale = Vector3.one;
                    }
                }

                animator = clone.GetComponent<Animator>();
                if (animator == null) animator = clone.GetComponentInChildren<Animator>(true);
                if (animator == null) { fail = "no Animator in clone"; return Discard(holder, clone); }
                if (animator.runtimeAnimatorController == null) { fail = "clone Animator has no controller"; return Discard(holder, clone); }

                animator.applyRootMotion = false;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                try { animator.fireEvents = false; } catch (Exception) { }

                foreach (var r in clone.GetComponentsInChildren<Renderer>(true))
                {
                    r.enabled = true;
                    r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                    r.receiveShadows = true;
                }
                foreach (var smr in clone.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                    smr.updateWhenOffscreen = true;

                // Move under the real parent (still inactive), reset local transform, then activate.
                clone.SetActive(false);
                clone.transform.SetParent(parent, false);
                clone.transform.localPosition = Vector3.zero;
                clone.transform.localRotation = Quaternion.identity;
                clone.transform.localScale = Vector3.one;
                SetLayerRecursively(clone, parent.gameObject.layer);
                UnityEngine.Object.Destroy(holder);
                holder = null;

                clone.SetActive(true);
                foreach (var smr in clone.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                    for (var t = smr.transform; t != null && t != parent; t = t.parent)
                        t.gameObject.SetActive(true);
                for (var t = animator.transform; t != null && t != parent; t = t.parent)
                    t.gameObject.SetActive(true);
                animator.enabled = true;
                animator.speed = 1f;
                animator.Rebind();
                animator.Update(0f);

                int pc = animator.parameterCount;
                if (pc <= 0) { fail = "parameterCount == 0 after Rebind"; return Discard(holder, clone); }

                FitToHeight(clone, parent, bones);
                string shader = "?";
                try { var smr0 = clone.GetComponentInChildren<SkinnedMeshRenderer>(true); if (smr0 != null && smr0.sharedMaterial != null) shader = smr0.sharedMaterial.shader.name; } catch (Exception) { }
                MelonLogger.Msg($"[doll] player-body clone built: ctrl={animator.runtimeAnimatorController.name} params={pc} layers={animator.layerCount} stripped={removed} shader={shader}");
                return clone;
            }
            catch (Exception e)
            {
                fail = "exception: " + e.Message;
                animator = null;
                return Discard(holder, clone);
            }
        }

        private static GameObject Discard(GameObject holder, GameObject clone)
        {
            try { if (clone != null) UnityEngine.Object.Destroy(clone); } catch (Exception) { }
            try { if (holder != null) UnityEngine.Object.Destroy(holder); } catch (Exception) { }
            return null;
        }

        // Scale so the standing pose is TargetHeight tall, feet on the doll root, hips centred on it.
        private static void FitToHeight(GameObject clone, Transform parent, Dictionary<string, Transform> bones)
        {
            float rootY = parent.position.y;
            bool Measure(out float top, out float low)
            {
                top = float.MinValue; low = float.MaxValue;
                if (bones.TryGetValue("mixamorig:HeadTop_End", out var h) && h != null) top = h.position.y;
                foreach (var tn in FootBoneNames)
                    if (bones.TryGetValue(tn, out var f) && f != null) low = Mathf.Min(low, f.position.y);
                if (top == float.MinValue || low == float.MaxValue)
                {
                    // Fallback: the main mesh bounds.
                    var smr = clone.GetComponentInChildren<SkinnedMeshRenderer>(true);
                    if (smr == null) return false;
                    var bd = smr.bounds;
                    top = bd.max.y; low = bd.min.y;
                }
                return top - low > 0.05f;
            }

            if (!Measure(out float t0, out float l0)) { MelonLogger.Warning("[doll] could not measure player-body height; leaving scale 1"); return; }
            float h0 = t0 - l0;
            float k = TargetHeight / h0;
            if (k < 0.05f || k > 20f) { MelonLogger.Warning($"[doll] implausible measured height {h0:F3} m; leaving scale 1"); return; }
            clone.transform.localScale = Vector3.one * k;

            // Re-measure, then drop the feet onto the root and centre the hips.
            if (Measure(out float t1, out float l1))
            {
                float dy = l1 - rootY;
                var lp = clone.transform.localPosition;
                lp.y -= dy / Mathf.Max(0.0001f, parent.lossyScale.y);
                if (bones.TryGetValue("mixamorig:Hips", out var hips) && hips != null)
                {
                    Vector3 dxz = hips.position - parent.position; dxz.y = 0f;
                    Vector3 local = parent.InverseTransformVector(dxz);
                    lp.x -= local.x; lp.z -= local.z;
                }
                clone.transform.localPosition = lp;
            }
            if (!_loggedMeasure)
            {
                _loggedMeasure = true;
                MelonLogger.Msg($"[doll] player-body measured height {h0:F3} m -> scale {k:F4} (target {TargetHeight} m)");
            }
        }

        private static void SetLayerRecursively(GameObject go, int layer)
        {
            go.layer = layer;
            for (int i = 0; i < go.transform.childCount; i++)
            {
                var c = go.transform.GetChild(i);
                if (c != null) SetLayerRecursively(c.gameObject, layer);
            }
        }

        /// <summary>Feeds the `Player` controller from observed motion (no protocol change).</summary>
        public sealed class Driver
        {
            private readonly Animator _anim;
            private readonly HashSet<int> _params = new HashSet<int>();
            private bool _paramsKnown;
            private readonly bool _hasCrouchLayer, _hasSprintLayer;
            private Vector3 _vel;                       // smoothed doll-local velocity (x right, z fwd)
            private Vector2 _dir = new Vector2(0f, 1f); // last valid movement direction
            private float _mx, _mz, _half = 0.5f, _rot;
            private float _wCrouch, _wSprint;
            private float _prevYaw;
            private bool _init;

            /// <summary>Forces the crouch pose (downed teammate).</summary>
            public bool Downed
            {
                get => _downed;
                set
                {
                    _downed = value;
                    if (value) LandKick();
                }
            }
            private bool _downed, _kickPending;
            private float _kickTime;
            private static readonly int HashKick = Animator.StringToHash("Kick");
            private static readonly int HashKickLand = Animator.StringToHash("KickLand");

            public void Kick()
            {
                if (Downed || _kickPending || _anim == null || _anim.layerCount <= 4
                    || !Has(HashKick) || !Has(HashKickLand)) return;
                _anim.SetLayerWeight(4, 1f);
                _anim.ResetTrigger(HashKickLand);
                _anim.SetTrigger(HashKick);
                _kickTime = 0.93f;   // the game's own time in the kick state
                _kickPending = true;
            }

            private void LandKick()
            {
                if (!_kickPending) return;
                _kickPending = false;
                if (_anim != null) _anim.SetTrigger(HashKickLand);
            }

            public Driver(Animator anim)
            {
                _anim = anim;
                try
                {
                    int n = anim.parameterCount;
                    for (int i = 0; i < n; i++) _params.Add(anim.GetParameter(i).nameHash);
                    _paramsKnown = _params.Count > 0;
                }
                catch (Exception) { _paramsKnown = false; }
                _hasCrouchLayer = anim.layerCount > 2;
                _hasSprintLayer = anim.layerCount > 3;

                // Every Player clip carries scale curves that zero the head/arm bones (that's how first
                // person hides them), so the Animator re-hides them each frame. Cache the skeleton and
                // undo the scale in LateUpdate (RestoreBoneScale), after the Animator has evaluated.
                foreach (var t in anim.GetComponentsInChildren<Transform>(true))
                    if (t != null && t.name == "mixamorig:Hips")
                    {
                        _bones = t.GetComponentsInChildren<Transform>(true);
                        break;
                    }

                // Same foot bones FitToHeight grounds on (standing pose => error 0).
                var feet = new List<Transform>();
                if (_bones != null)
                    foreach (var b in _bones)
                        if (b != null && Array.IndexOf(FootBoneNames, b.name) >= 0) feet.Add(b);
                _feet = feet.ToArray();
                _model = anim.transform;
                _relaxed = new DollRelaxedArms(anim, _bones);
            }

            private readonly Transform[] _bones;
            private readonly Transform[] _feet;
            private readonly Transform _model;
            private bool _haveBaseY;
            private float _baseLocalY;

            /// <summary>Call from LateUpdate after RestoreBoneScale. The crouch clips bend the knees but keep the
            /// hips at standing height (first person lowers the body elsewhere), so the doll floated. Shift the
            /// model so its lowest foot bone sits on the doll root (= synced feet), smoothed against the step cycle.</summary>
            public void GroundFeet(float dt)
            {
                if (_feet == null || _feet.Length == 0 || _model == null) return;
                var root = _model.parent;
                if (root == null) return;
                var lp = _model.localPosition;
                if (!_haveBaseY) { _haveBaseY = true; _baseLocalY = lp.y; }

                float low = float.MaxValue;
                foreach (var f in _feet) if (f != null) low = Mathf.Min(low, f.position.y);
                if (low == float.MaxValue) return;
                float sy = Mathf.Max(0.0001f, Mathf.Abs(root.lossyScale.y));
                float errLocal = (low - root.position.y) / sy;          // >0: floating
                float k = dt > 0f ? 1f - Mathf.Exp(-12f * dt) : 1f;
                float target = Mathf.Clamp(lp.y - errLocal, _baseLocalY - 1.0f / sy, _baseLocalY + 0.15f / sy);
                lp.y = Mathf.Lerp(lp.y, target, k);
                _model.localPosition = lp;
            }

            /// <summary>Put the model back at its own height (a rider is not grounded on its feet).</summary>
            public void ResetGround()
            {
                if (!_haveBaseY || _model == null) return;
                var lp = _model.localPosition;
                lp.y = _baseLocalY;
                _model.localPosition = lp;
            }

            private const float HangSpineDeg = 12f, HangNeckDeg = 22f, HangHeadDeg = 28f, HangSeconds = 0.4f;
            private static readonly string[] HangBoneNames = { "mixamorig:Spine2", "mixamorig:Neck", "mixamorig:Head" };
            private static readonly float[] HangDegrees = { HangSpineDeg, HangNeckDeg, HangHeadDeg };
            private Transform[] _hangBones;
            private readonly Quaternion[] _hangBase = new Quaternion[3], _hangWrote = new Quaternion[3];
            private readonly bool[] _hangWritten = new bool[3];
            private float _hang;

            public float Hang => _hang;
            public float CrouchWeight => _wCrouch;

            /// <summary>Call from LateUpdate, after everything else that poses the spine: drops the head while downed.</summary>
            public void HangHead(float dt, bool off)
            {
                if (_bones == null || _model == null) return;
                if (_hangBones == null)
                {
                    _hangBones = new Transform[HangBoneNames.Length];
                    foreach (var b in _bones)
                    {
                        if (b == null) continue;
                        int i = Array.IndexOf(HangBoneNames, b.name);
                        if (i >= 0) _hangBones[i] = b;
                    }
                }
                // A bone the animator did not rewrite still holds last frame's bend: take it off before adding again.
                for (int i = 0; i < _hangBones.Length; i++)
                {
                    var b = _hangBones[i];
                    if (_hangWritten[i] && b != null && b.localRotation == _hangWrote[i]) b.localRotation = _hangBase[i];
                    _hangWritten[i] = false;
                }
                _hang = Mathf.MoveTowards(_hang, Downed && !off ? 1f : 0f, dt / HangSeconds);
                if (_hang <= 0f || _model.parent == null) return;

                float w = Mathf.SmoothStep(0f, 1f, _hang);
                Vector3 right = _model.parent.right;
                for (int i = 0; i < _hangBones.Length; i++)
                {
                    var b = _hangBones[i];
                    if (b == null) continue;
                    _hangBase[i] = b.localRotation;
                    b.rotation = Quaternion.AngleAxis(HangDegrees[i] * w, right) * b.rotation;
                    _hangWrote[i] = b.localRotation;
                    _hangWritten[i] = true;
                }
            }

            private static readonly int HashWalkBack = Animator.StringToHash("Standard Walk Back");
            private readonly DollRelaxedArms _relaxed;
            private bool _moving;

            /// <summary>Call from LateUpdate after GroundFeet, before the weapon rig. The backward and crouch clips hold an
            /// invisible rifle; swap in relaxed arms while one of them shows.</summary>
            /// <param name="armsBusy">0-1: how far a held weapon or the journal has taken over the arms</param>
            public void RelaxArms(float armsBusy)
            {
                if (_relaxed == null || _anim == null || _anim.layerCount < 2) return;
                // Share of the backward clip in the pose right now, followed through the animator's own cross-fade.
                float back = _anim.GetCurrentAnimatorStateInfo(1).shortNameHash == HashWalkBack ? 1f : 0f;
                if (_anim.IsInTransition(1))
                    back = Mathf.Lerp(back, _anim.GetNextAnimatorStateInfo(1).shortNameHash == HashWalkBack ? 1f : 0f,
                        _anim.GetAnimatorTransitionInfo(1).normalizedTime);
                _relaxed.Apply(Time.deltaTime, Mathf.Max(back, _wCrouch) * (1f - _wSprint), _wCrouch, _moving ? 1f - armsBusy : 0f);
            }

            private static readonly string[] StateNames =
            {
                "Idle", "Standard Walk", "Right Walk", "Left Walk", "Standard Walk Back", "Diagonal Left",
                "Diagonal Right", "Diagonal Left Back", "Diagonal Right Back", "Left Turn", "Right Turn",
            };
            private static Dictionary<int, string> _stateByHash;
            private static readonly string[] LayerNames = { "Base", "Walk", "Crouch", "Sprint", "Kick" };

            /// <summary>Dev logging (IBMP_DOLL_STATE_LOG=1): driven params + current state and weight per
            /// locomotion layer.</summary>
            public string Describe()
            {
                if (_stateByHash == null)
                {
                    _stateByHash = new Dictionary<int, string>();
                    foreach (var n in StateNames) _stateByHash[Animator.StringToHash(n)] = n;
                }
                var sb = new System.Text.StringBuilder();
                float dy = 0f;
                try { if (_haveBaseY && _model != null && _model.parent != null) dy = (_model.localPosition.y - _baseLocalY) * _model.parent.lossyScale.y; } catch (Exception) { }
                sb.Append($"mx={_mx:F2} mz={_mz:F2} half={_half:F2} rot={_rot:F2} dy={dy:F2} | ");
                for (int l = 1; l <= 3 && l < _anim.layerCount; l++)
                {
                    string st = "?";
                    try
                    {
                        var info = _anim.GetCurrentAnimatorStateInfo(l);
                        if (!_stateByHash.TryGetValue(info.shortNameHash, out st)) st = "#" + info.shortNameHash;
                    }
                    catch (Exception e) { st = "err:" + e.GetType().Name; }
                    float w = l == 1 ? 1f : (l == 2 ? _wCrouch : _wSprint);
                    sb.Append($"{LayerNames[l]}({w:F2})={st}");
                    if (l == 3)
                    {
                        try
                        {
                            var ci = _anim.GetCurrentAnimatorClipInfo(3);
                            if (ci != null && ci.Length > 0 && ci[0].clip != null)
                                sb.Append('[').Append(ci[0].clip.name).Append(']');
                        }
                        catch (Exception) { }
                    }
                    sb.Append("  ");
                }
                DescribeArm(sb, "L"); DescribeArm(sb, "R");
                return sb.ToString();
            }

            // Wrist relative to its shoulder in the doll's frame (outward, up, forward; metres) and the elbow bend.
            private void DescribeArm(System.Text.StringBuilder sb, string side)
            {
                if (_bones == null || _model == null || _model.parent == null) return;
                Transform up = null, fore = null, hand = null;
                string p = side == "L" ? "mixamorig:Left" : "mixamorig:Right";
                foreach (var b in _bones)
                {
                    if (b == null) continue;
                    if (b.name == p + "Arm") up = b; else if (b.name == p + "ForeArm") fore = b; else if (b.name == p + "Hand") hand = b;
                }
                if (up == null || fore == null || hand == null) return;
                Vector3 d = Quaternion.Inverse(_model.parent.rotation) * (hand.position - up.position);
                if (side == "L") d.x = -d.x;
                sb.Append($"arm{side}=({d.x:F2},{d.y:F2},{d.z:F2}) elbow={Vector3.Angle(fore.position - up.position, hand.position - fore.position):F0}  ");
            }

            /// <summary>Call from LateUpdate: mixamo bones rest at scale 1; the clips' scale-0 keys are undone.</summary>
            public void RestoreBoneScale()
            {
                if (_bones == null) return;
                var one = Vector3.one;
                foreach (var b in _bones)
                    if (b != null && b.localScale != one) b.localScale = one;
            }

            private bool Has(int h) => !_paramsKnown || _params.Contains(h);
            private void F(int h, float v) { if (Has(h)) _anim.SetFloat(h, v); }
            private void B(int h, bool v) { if (Has(h)) _anim.SetBool(h, v); }

            /// <param name="worldVel">horizontal world velocity of the doll</param>
            /// <param name="yaw">doll heading in degrees</param>
            public void Update(float dt, Vector3 worldVel, float yaw, bool moving, bool sprint, bool crouch)
            {
                if (_anim == null || dt <= 0f) return;
                if (_anim.runtimeAnimatorController == null) return;
                if (_kickPending && (_kickTime -= dt) <= 0f) LandKick();
                if (!_init) { _init = true; _prevYaw = yaw; }
                crouch |= Downed;

                float yawRate = Mathf.DeltaAngle(_prevYaw, yaw) / dt;
                _prevYaw = yaw;

                worldVel.y = 0f;
                Vector3 lv = Quaternion.Inverse(Quaternion.Euler(0f, yaw, 0f)) * worldVel;
                _vel = Vector3.Lerp(_vel, lv, 1f - Mathf.Exp(-8f * dt));
                float sp = new Vector2(_vel.x, _vel.z).magnitude;
                bool isMoving = moving || sp > 0.3f;
                _moving = isMoving;
                if (sp > 0.2f) _dir = new Vector2(_vel.x / sp, _vel.z / sp);

                float k = 1f - Mathf.Exp(-10f * dt);
                if (isMoving)
                {
                    float tx = _dir.x, tz = _dir.y;
                    if (Mathf.Abs(tx) < 0.3f) tx = 0f;
                    if (Mathf.Abs(tz) < 0.3f) tz = 0f;
                    float ax = Mathf.Abs(tx), az = Mathf.Abs(tz);
                    float th = (ax > 0f && az > 0f) ? az / (ax + az) : 0.5f;
                    _mx = Mathf.Lerp(_mx, tx, k);
                    _mz = Mathf.Lerp(_mz, tz, k);
                    _half = Mathf.Lerp(_half, th, k);
                    _rot = 0f;
                }
                else
                {
                    _mx = 0f; _mz = 0f; _half = 0.5f;
                    float tr = Mathf.Clamp(yawRate / 180f, -1f, 1f);
                    if (Mathf.Abs(tr) < 0.12f) tr = 0f;
                    _rot = Mathf.Lerp(_rot, tr, k);
                    if (Mathf.Abs(_rot) < 0.05f) _rot = 0f;
                }

                try
                {
                    F(HashMoveX, _mx);
                    F(HashMoveZ, _mz);
                    F(HashHalf, _half);
                    F(HashRotation, _rot);
                    bool effSprint = sprint && isMoving && _dir.y > 0.3f;
                    B(HashIsMoving, isMoving);
                    B(HashIsSprinting, effSprint);
                    B(HashIsCrouch, crouch);

                    float step = dt / 0.15f;
                    _wCrouch = Mathf.MoveTowards(_wCrouch, (crouch && !effSprint) ? 1f : 0f, step);
                    _wSprint = Mathf.MoveTowards(_wSprint, effSprint ? 1f : 0f, step);
                    if (_hasCrouchLayer) _anim.SetLayerWeight(2, _wCrouch);
                    if (_hasSprintLayer) _anim.SetLayerWeight(3, _wSprint);
                }
                catch (Exception) { }
            }
        }
    }
}
