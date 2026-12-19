using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Doll arm IK for the open 3D journal (root C of DollInventory). While the peer has the journal open
    /// and is not downed, solves the left doll arm so its middle knuckle lands on the cloned Arms_Rig
    /// Middle_L.001, orients the palm from the wrist-to-middle and Index1-to-Pinky1 knuckle line, and
    /// bends all 3 segments of Index/Middle/Ring/Pinky as pure twist-free hinges from the doll's rest
    /// pose (plus twist-free 3-segment direction matching for the thumb), blended over ~0.2 s.
    /// Kill-switch: IBMP_NO_JOURNAL_HANDS=1.
    /// </summary>
    internal sealed partial class DollWeaponRig
    {
        internal static readonly bool JournalHandsDisabled =
            Environment.GetEnvironmentVariable("IBMP_NO_JOURNAL_HANDS") == "1";

        private const float JournalBlendSeconds = 0.2f;
        // Hand placement against the board, metres (IBMP_JOURNAL_HAND="back,up,thumb out,reach degrees,thumb up,tip degrees" overrides while tuning).
        private static readonly float JournalPalmBack = JournalTune(0, 0.012f), JournalPalmUp = JournalTune(1, 0.004f), JournalThumbOut = JournalTune(2, 0.3f),
            JournalReach = JournalTune(3, 40f), JournalThumbUp = JournalTune(4, 1.6f), JournalTipOpen = JournalTune(5, 32f);
        private static float JournalTune(int i, float def)
        {
            var p = (Environment.GetEnvironmentVariable("IBMP_JOURNAL_HAND") ?? "").Split(',');
            return i < p.Length && float.TryParse(p[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : def;
        }

        // Fixed 5-slot finger order matching DollInventory.JournalArms.FingL/FingR
        private static readonly string[] JournalDollFingerNames = { "Thumb", "Index", "Middle", "Ring", "Pinky" };

        private bool _jBonesInit;
        private Transform[][] _jDollFingL;
        private readonly Quaternion[] _jAnimScratch = new Quaternion[3];
        private readonly Quaternion[] _jIkScratch = new Quaternion[3];

        // Fallback cache if JournalArms.FingL lacks Index/Pinkie (invalidated whenever HandL changes or dies)
        private Transform _jCachedHandL;
        private Transform _jCachedFIndex1;
        private Transform _jCachedFPinky1;

        // Pre-allocated blend-out snapshot (pure doll-bone local rotations; never holds journal Transforms)
        private Transform[] _jSnapBones;
        private Quaternion[] _jSnapLocal;
        private bool _jHasSnap;
        private float _jSnapW;
        private float _journalW;
        private bool _jLogged;   // knuckle + fingertip error logged once per opening

        private void EnsureJournalBones()
        {
            if (_jBonesInit) return;
            _jBonesInit = true;

            _jDollFingL = BuildDollFingerChains("Left");

            // Order parent-before-child so blend-out writes local rotations cleanly down each chain.
            var snap = new List<Transform>(18);
            AddSnapSide(snap, _lArm, _lFore, _lHand, _jDollFingL);
            _jSnapBones = snap.ToArray();
            _jSnapLocal = new Quaternion[_jSnapBones.Length];
        }

        private Transform[][] BuildDollFingerChains(string dollSide)
        {
            var chains = new Transform[JournalDollFingerNames.Length][];
            for (int f = 0; f < JournalDollFingerNames.Length; f++)
            {
                var list = new List<Transform>(4);
                string prefix = $"mixamorig:{dollSide}Hand{JournalDollFingerNames[f]}";
                for (int i = 1; i <= 4; i++)
                {
                    var db = B(prefix + i);
                    if (db != null) list.Add(db);
                }
                if (list.Count >= 2) chains[f] = list.ToArray();
            }
            return chains;
        }

        private static void AddSnapSide(List<Transform> snap, Transform upper, Transform fore, Transform hand, Transform[][] fingers)
        {
            if (upper != null) snap.Add(upper);
            if (fore != null) snap.Add(fore);
            if (hand != null) snap.Add(hand);
            if (fingers == null) return;
            for (int c = 0; c < fingers.Length; c++)
            {
                var dc = fingers[c];
                if (dc == null || dc.Length < 2) continue;
                int segs = Mathf.Min(3, dc.Length - 1);
                for (int i = 0; i < segs; i++)
                {
                    if (dc[i] != null) snap.Add(dc[i]);
                }
            }
        }

        private void ClearJournalFpCache()
        {
            _jCachedHandL = null;
            _jCachedFIndex1 = null;
            _jCachedFPinky1 = null;
        }

        private void ResolveFpKnuckles(DollInventory.JournalArms arms, out Transform fIndex1, out Transform fPinky1)
        {
            fIndex1 = (arms.FingL != null && arms.FingL.Length > 1 && arms.FingL[1] != null && arms.FingL[1].Length > 0)
                ? arms.FingL[1][0] : null;
            fPinky1 = (arms.FingL != null && arms.FingL.Length > 4 && arms.FingL[4] != null && arms.FingL[4].Length > 0)
                ? arms.FingL[4][0] : null;
            if (fIndex1 != null && fPinky1 != null) return;

            Transform handL = arms.HandL;
            if (handL == null) return;
            if (_jCachedHandL == null || _jCachedHandL != handL)
            {
                _jCachedHandL = handL;
                _jCachedFIndex1 = null;
                _jCachedFPinky1 = null;
                int cnt = handL.childCount;
                for (int i = 0; i < cnt; i++)
                {
                    var ch = handL.GetChild(i);
                    if (ch == null) continue;
                    string nm = ch.name;
                    if (nm == "Index_L.001") _jCachedFIndex1 = ch;
                    else if (nm == "Pinkie_L.001" || nm == "Pinky_L.001") _jCachedFPinky1 = ch;
                }
            }
            if (fIndex1 == null) fIndex1 = _jCachedFIndex1;
            if (fPinky1 == null) fPinky1 = _jCachedFPinky1;
        }

        /// <summary>
        /// Build an orthonormal palm frame (up = wrist->middle1, across = Index1->Pinky1 projected perp to up,
        /// curl = Cross(up, across) pointing into the finger-curl direction on both FP and doll left hands).
        /// </summary>
        private static bool TryBuildPalmFrame(
            Transform hand, Transform mid1, Transform index1, Transform pinky1,
            out Vector3 up, out Vector3 across, out Vector3 curl)
        {
            up = across = curl = Vector3.zero;
            if (hand == null || mid1 == null || index1 == null || pinky1 == null) return false;
            Vector3 midVec = mid1.position - hand.position;
            if (midVec.sqrMagnitude < 1e-8f) return false;
            up = midVec.normalized;

            Vector3 knuckleVec = Vector3.ProjectOnPlane(pinky1.position - index1.position, up);
            if (knuckleVec.sqrMagnitude < 1e-8f) return false;
            across = knuckleVec.normalized;

            Vector3 c = Vector3.Cross(up, across);
            if (c.sqrMagnitude < 1e-8f) return false;
            curl = c.normalized;
            return true;
        }

        /// <summary>
        /// Solve the doll's left arm, palm, and 5 fingers onto the journal's cloned Arms_Rig left hand.
        /// Places the wrist so the doll's middle knuckle lands on Middle_L.001, orients the hand via the
        /// knuckle-line palm frame, hinges Index/Middle/Ring/Pinky cleanly across all 3 segments from the
        /// rest pose, and direction-matches the thumb without twist.
        /// </summary>
        private bool SolveJournalLeftArm(
            DollInventory.JournalArms arms, float weight,
            out float knuckleErr, out float maxTipDirErr)
        {
            knuckleErr = 0f;
            maxTipDirErr = 0f;
            float w = Mathf.Clamp01(weight);
            if (w <= 0f) return false;
            if (_lArm == null || _lFore == null || _lHand == null || _lMid == null
                || arms.UpperL == null || arms.ForeL == null || arms.HandL == null || arms.MidL == null)
                return false;

            ResolveFpKnuckles(arms, out Transform fIndex1, out Transform fPinky1);
            Transform dIndex1 = (_jDollFingL != null && _jDollFingL[1] != null && _jDollFingL[1].Length > 0) ? _jDollFingL[1][0] : null;
            Transform dPinky1 = (_jDollFingL != null && _jDollFingL[4] != null && _jDollFingL[4].Length > 0) ? _jDollFingL[4][0] : null;

            if (!TryBuildPalmFrame(arms.HandL, arms.MidL, fIndex1, fPinky1, out Vector3 fUp, out Vector3 fAcross, out Vector3 fCurl)
                || dIndex1 == null || dPinky1 == null)
            {
                // Graceful fallback if knuckle bones are unavailable.
                FpArm(true, arms.UpperL, arms.ForeL, arms.HandL, arms.MidL, arms.ThumbL,
                    FpNoFingers ? null : arms.FingL, FpNoFingers ? null : _jDollFingL, w);
                knuckleErr = Vector3.Distance(_lMid.position, arms.MidL.position);
                return true;
            }

            // 1. Shift wrist target down along -fUp by the doll's own wrist->middle1 length so middle knuckles coincide.
            float dMidLen = (_lMid.position - _lHand.position).magnitude;
            if (dMidLen < 1e-4f) return false;
            // The doll's palm is thicker than the first-person one: keep it off the back of the board.
            Vector3 knuckleTarget = arms.MidL.position - fCurl * JournalPalmBack + fUp * JournalPalmUp;
            Vector3 wristTarget = knuckleTarget - fUp * dMidLen;

            // Keep elbow pole behind/below the board, matching the FP arm plane.
            Vector3 pole = arms.ForeL.position - Vector3.Lerp(arms.UpperL.position, arms.HandL.position, 0.5f);
            if (pole.sqrMagnitude < 1e-8f) pole = Vector3.down;

            Quaternion animUp = _lArm.rotation;
            Quaternion animForeLocal = _lFore.localRotation;
            if (!SolveArm(_lArm, _lFore, _lHand, wristTarget, pole)) return false;
            if (w < 0.999f)
            {
                Quaternion ikUp = _lArm.rotation;
                Quaternion ikForeLocal = _lFore.localRotation;
                Rot(_lArm, Quaternion.Slerp(animUp, ikUp, w));
                Quaternion foreLocal = Quaternion.Slerp(animForeLocal, ikForeLocal, w);
                Rot(_lFore, _lFore.parent != null ? _lFore.parent.rotation * foreLocal : foreLocal);
            }

            // 2. Orient the doll's hand from the knuckle-line palm frame (consistent on both FP and doll hands).
            if (TryBuildPalmFrame(_lHand, _lMid, dIndex1, dPinky1, out Vector3 dUp, out Vector3 dAcross, out Vector3 dCurl))
            {
                Quaternion qFp = Quaternion.LookRotation(fCurl, fUp);
                Quaternion qDoll = Quaternion.LookRotation(dCurl, dUp);
                Quaternion targetHandRot = qFp * Quaternion.Inverse(qDoll) * _lHand.rotation;
                Rot(_lHand, w < 0.999f ? Quaternion.Slerp(_lHand.rotation, targetHandRot, w) : targetHandRot);
            }

            knuckleErr = Vector3.Distance(_lMid.position, knuckleTarget);

            // 3. Solve all 5 fingers starting from the doll's rest pose (independent of body animation).
            if (!FpNoFingers && arms.FingL != null && _jDollFingL != null
                && TryBuildPalmFrame(_lHand, _lMid, dIndex1, dPinky1, out Vector3 hUp, out Vector3 hAcross, out Vector3 hCurl))
            {
                // Positive angle around hingeAxis = -hAcross curls hUp toward hCurl in Unity's left-handed frame.
                Vector3 hingeAxis = -hAcross;
                int count = Mathf.Min(arms.FingL.Length, _jDollFingL.Length);
                for (int f = 0; f < count; f++)
                {
                    var fc = arms.FingL[f];
                    var dc = _jDollFingL[f];
                    if (fc == null || dc == null || fc.Length < 2 || dc.Length < 2) continue;

                    int joints = Mathf.Min(3, dc.Length - 1);

                    // Save Animator local rotations, then temporarily reset to rest pose to compute twist-free IK locals.
                    for (int k = 0; k < joints; k++)
                    {
                        if (dc[k] == null) { joints = k; break; }
                        _jAnimScratch[k] = dc[k].localRotation;
                    }
                    if (joints == 0) continue;
                    for (int k = 0; k < joints; k++)
                        dc[k].localRotation = Quaternion.identity;   // the Mixamo rest pose of every finger joint

                    int solved = 0;
                    if (f == 0)
                    {
                        // Thumb: twist-free 3-segment swing matching FP bone +Y directions in the palm frame.
                        for (int k = 0; k < joints; k++)
                        {
                            int fi = Mathf.Min(k, fc.Length - 1);
                            if (fc[fi] == null || dc[k + 1] == null) break;
                            Vector3 fDir = fc[fi].rotation * Vector3.up;
                            if (fDir.sqrMagnitude < 1e-10f) break;
                            fDir.Normalize();

                            Vector3 want = hUp * (Vector3.Dot(fDir, fUp) + JournalThumbUp)
                                         + hAcross * Vector3.Dot(fDir, fAcross)
                                         - hCurl * JournalThumbOut;   // flat behind the board, never through it
                            Vector3 have = dc[k + 1].position - dc[k].position;
                            if (want.sqrMagnitude < 1e-10f || have.sqrMagnitude < 1e-10f) break;
                            want.Normalize();
                            have.Normalize();

                            dc[k].rotation = Quaternion.FromToRotation(have, want) * dc[k].rotation;
                            _jIkScratch[k] = dc[k].localRotation;
                            solved++;
                        }
                    }
                    else
                    {
                        // Index/Middle/Ring/Pinky: pure hinge around knuckle axis for all 3 segments (zero twist).
                        float prevFpAng = 0f;
                        for (int k = 0; k < joints; k++)
                        {
                            int fi = Mathf.Min(k, fc.Length - 1);
                            if (fc[fi] == null || dc[k + 1] == null) break;
                            Vector3 fDir = fc[fi].rotation * Vector3.up;
                            if (fDir.sqrMagnitude < 1e-10f) break;
                            fDir.Normalize();

                            float fu = Vector3.Dot(fDir, fUp);
                            float fcComp = Vector3.Dot(fDir, fCurl);
                            float fpAng = Mathf.Atan2(fcComp, fu) * Mathf.Rad2Deg;
                            if (k > 0) fpAng = prevFpAng + Mathf.DeltaAngle(prevFpAng, fpAng);
                            prevFpAng = fpAng;
                            // Shorter finger bones and a thicker palm: the middle joint reaches across the edge before the tip curls down.
                            if (k == 1) fpAng -= JournalReach; else if (k == 2) fpAng -= JournalTipOpen;

                            Vector3 dDir = dc[k + 1].position - dc[k].position;
                            if (dDir.sqrMagnitude < 1e-10f) break;
                            dDir.Normalize();
                            float curAng = Mathf.Atan2(Vector3.Dot(dDir, hCurl), Vector3.Dot(dDir, hUp)) * Mathf.Rad2Deg;
                            float bend = Mathf.DeltaAngle(curAng, fpAng);

                            dc[k].rotation = Quaternion.AngleAxis(bend, hingeAxis) * dc[k].rotation;
                            _jIkScratch[k] = dc[k].localRotation;
                            solved++;
                        }
                    }

                    // Restore Animator local rotations, then write final blended pose through Rot() so _touched undo is exact.
                    for (int k = 0; k < joints; k++)
                        dc[k].localRotation = _jAnimScratch[k];
                    for (int k = 0; k < solved; k++)
                    {
                        Quaternion wantLocal = w < 0.999f
                            ? Quaternion.Slerp(_jAnimScratch[k], _jIkScratch[k], w)
                            : _jIkScratch[k];
                        Transform par = dc[k].parent;
                        Rot(dc[k], par != null ? par.rotation * wantLocal : wantLocal);
                    }

                    // Measure final distal fingertip-direction error against the 3rd FP bone (+Y).
                    if (solved > 0)
                    {
                        int tipDollIdx = solved - 1;
                        int tipFpIdx = Mathf.Min(tipDollIdx, fc.Length - 1);
                        if (fc[tipFpIdx] != null && dc[tipDollIdx] != null && dc[tipDollIdx + 1] != null)
                        {
                            Vector3 dTipDir = dc[tipDollIdx + 1].position - dc[tipDollIdx].position;
                            Vector3 fTipDir = fc[tipFpIdx].rotation * Vector3.up;
                            if (dTipDir.sqrMagnitude > 1e-10f && fTipDir.sqrMagnitude > 1e-10f)
                            {
                                float tipErr = Vector3.Angle(dTipDir.normalized, fTipDir.normalized);
                                if (tipErr > maxTipDirErr) maxTipDirErr = tipErr;
                            }
                        }
                    }
                }
            }

            return true;
        }

        private void HideWeaponsForJournal()
        {
            if (_fpActive && _fpCur != null && _fpCur.Go != null)
            {
                _fpCur.Go.SetActive(false);
                // Reactivating the FP rig resets its Animator: force the next FpApplyAnim to re-push params/state.
                _fpCur.AppliedSeq = -1;
                _fpCur.ReloadShown = -1;
            }
            _fpActive = false;
            if (_pivot != null && !_wasHidden)
            {
                _pivot.SetActive(false);
                _wasHidden = true;
            }
            _w = 0f;
            _aim = 0f;
            _reload = 0f;
            _kick = 0f;
            _swingT = -1f;
        }

        private void CaptureJournalSnapshot(float weight)
        {
            for (int i = 0; i < _jSnapBones.Length; i++)
            {
                var b = _jSnapBones[i];
                if (b != null) _jSnapLocal[i] = b.localRotation;
            }
            _jSnapW = weight;
            _jHasSnap = true;
        }

        /// <summary>
        /// Drive the doll's arms onto the cloned journal rig while open.
        /// Returns true while the journal weight is above 0 (journal owns the arms and suppresses weapons).
        /// </summary>
        private bool JournalTick(float dt, bool downed)
        {
            if (JournalHandsDisabled) return false;

            if (downed)
            {
                _journalW = 0f;
                _jHasSnap = false;
                _jSnapW = 0f;
                _jLogged = false;
                ClearJournalFpCache();
                return false;
            }

            bool haveArms = InventorySync.TryGetJournalArms(_key, out var arms);
            float targetW = haveArms ? 1f : 0f;
            _journalW = Mathf.MoveTowards(_journalW, targetW, dt / JournalBlendSeconds);

            if (_journalW <= 0.001f)
            {
                _journalW = 0f;
                _jHasSnap = false;
                _jSnapW = 0f;
                _jLogged = false;
                ClearJournalFpCache();
                return false;
            }

            // While journal weight > 0, the journal owns the arms; keep any held weapon hidden.
            HideWeaponsForJournal();

            try
            {
                EnsureJournalBones();
                if (haveArms && arms != null)
                {
                    float knuckleErr = 0f;
                    float maxTipDirErr = 0f;
                    if (arms.HasLeft)
                    {
                        SolveJournalLeftArm(arms, _journalW, out knuckleErr, out maxTipDirErr);
                    }
                    // Only the left hand holds the board. The game's one journal clip parks the right hand behind the camera,
                    // so the doll's right arm keeps its body animation.
                    CaptureJournalSnapshot(_journalW);
                    if (_journalW >= 1f && !_jLogged && _lArm != null && _lFore != null && _lHand != null)
                    {
                        _jLogged = true;
                        MelonLogger.Msg($"[journal] peer {_key}: hands on the journal, knuckle error {knuckleErr:F3} m, max fingertip dir error {maxTipDirErr:F1} deg, arm {Vector3.Distance(_lArm.position, _lFore.position):F3}+{Vector3.Distance(_lFore.position, _lHand.position):F3} m, shoulder to wrist {Vector3.Distance(_lArm.position, _lHand.position):F3} m");
                    }
                }
                else if (_jHasSnap && _jSnapW > 1e-4f)
                {
                    // Smooth blend-out using cached local rotations on the doll's own bones (no stale journal Transforms).
                    float t = Mathf.Clamp01(_journalW / _jSnapW);
                    for (int i = 0; i < _jSnapBones.Length; i++)
                    {
                        var b = _jSnapBones[i];
                        if (b == null) continue;
                        Quaternion blendedLocal = Quaternion.Slerp(b.localRotation, _jSnapLocal[i], t);
                        Rot(b, b.parent != null ? b.parent.rotation * blendedLocal : blendedLocal);
                    }
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[journal] arm pose failed: " + e.Message);
            }

            return true;
        }
    }
}
