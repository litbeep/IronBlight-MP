using System;
using System.Collections.Generic;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Shared clock + per-enemy snapshot buffer for the client side of enemy sync.
    /// The host stamps every batch with its own monotonic millisecond clock (<see cref="HostClock.Now"/>).
    /// The client estimates "host time now" from the fastest recent batch (min of recv - hostMs over a
    /// sliding window, so jitter never makes time run backwards and clock drift is tracked) and plays
    /// every enemy a fixed <see cref="DelayMs"/> behind that estimate. Pure logic, no Unity object access,
    /// so it can be reasoned about and unit-checked on its own.
    /// </summary>
    internal static class HostClock
    {
        private static readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        /// <summary>Milliseconds since this process started (monotonic, fractional).</summary>
        public static double NowD => _sw.Elapsed.TotalMilliseconds;
        /// <summary>Wire form of the host clock (wraps after ~49 days; compare with signed deltas).</summary>
        public static uint Now => unchecked((uint)(long)NowD);
    }

    internal static class EnemyTimeline
    {
        /// <summary>Playback delay behind the estimated host time. About 1.5 batches at the bench's real
        /// send spacing (33-66 ms at the 30 fps cap) plus jitter headroom. See docs/ai-test-bench.md.</summary>
        public static double DelayMs = 100.0;
        public const double MaxExtrapolateMs = 100.0;
        private const double WindowMs = 6000.0;    // min over 6 s: tracks real clock drift yet is steady against jitter
        private const double RecentMs = 1500.0;    // a latency step shows here first
        private const double FastSlewPerMs = 0.03, FastSlewAboveMs = 25.0, UrgentSlewPerMs = 0.15, UrgentAboveMs = 100.0;
        private const double SlewPerMs = 0.005;   // after warm-up the offset moves at most 0.5% of elapsed time toward its target
        private const double WarmupMs = 3000.0, WarmupSlew = 0.05;
        private static double _firstBatch = -1;

        private struct OffSample { public double Recv; public double Off; }
        private static readonly List<OffSample> _offs = new List<OffSample>();
        private static double _applied;
        private static double _lastRender = -1;
        private static bool _valid;

        public static bool Valid => _valid;
        public static long LatencySteps { get; private set; }
        public static double AppliedOffset => _applied;
        public static double LastBatchHostMs { get; private set; }
        public static bool HaveBatch { get; private set; }
        public static uint LastSeq { get; private set; }

        public static void Reset()
        {
            _offs.Clear(); _seen.Clear(); _valid = false; _lastRender = -1; HaveBatch = false; LastBatchHostMs = 0; _firstBatch = -1;
        }

        private static readonly Dictionary<long, uint> _seen = new Dictionary<long, uint>();   // host ms -> parts received
        private static readonly List<long> _old = new List<long>();
        private static uint Low(double v) => unchecked((uint)(long)v);

        /// <summary>Returns false for a duplicate, or a batch too old to matter. A late batch that the buffers can still
        /// use (split batches under reordering) is accepted; <paramref name="ms"/> is its unwrapped host time.</summary>
        public static bool OnBatch(uint hostMs, uint seq, byte part, double recvNow, out double ms)
        {
            if (HaveBatch)
            {
                int delta = unchecked((int)(hostMs - Low(LastBatchHostMs)));
                ms = LastBatchHostMs + delta;
                if (delta < -(DelayMs + 200.0)) return false;
                if (delta > 0) LastBatchHostMs = ms;
            }
            else { LastBatchHostMs = hostMs; ms = hostMs; }
            long key = (long)ms;
            uint bit = 1u << (part & 31);
            _seen.TryGetValue(key, out uint mask);
            if ((mask & bit) != 0) return false;
            _seen[key] = mask | bit;
            if (_seen.Count > 64)
            {
                _old.Clear();
                foreach (var k in _seen.Keys) if (LastBatchHostMs - k > 1000.0) _old.Add(k);
                foreach (var k in _old) _seen.Remove(k);
            }
            HaveBatch = true; if (ms >= LastBatchHostMs) LastSeq = seq;
            double off = recvNow - ms;
            _offs.Add(new OffSample { Recv = recvNow, Off = off });
            for (int i = 0; i < _offs.Count; )
            {
                if (recvNow - _offs[i].Recv > WindowMs) _offs.RemoveAt(i); else i++;
            }
            double min = double.MaxValue, recent = double.MaxValue; int recentCount = 0;
            for (int i = 0; i < _offs.Count; i++)
            {
                var o = _offs[i];
                if (o.Off < min) min = o.Off;
                if (recvNow - o.Recv <= RecentMs) { recentCount++; if (o.Off < recent) recent = o.Off; }
            }
            // A step up in latency: even the fastest packet of the last RecentMs is far later than the window's best.
            // Forget the older packets, so the minimum itself moves and the target cannot flip back to it.
            if (_valid && recentCount >= 3 && recvNow - _offs[0].Recv > RecentMs && recent - min > 0.5 * DelayMs)
            {
                _offs.RemoveAll(o => recvNow - o.Recv > RecentMs);
                min = recent;
                LatencySteps++;
            }
            _target = min;
            if (!_valid) { _applied = min; _valid = true; _firstBatch = recvNow; }
            return true;
        }
        private static double _target;

        /// <summary>Host time (ms, unwrapped like LastBatchHostMs) that should be on screen right now.</summary>
        public static double RenderHostMs(double now)
        {
            if (!_valid) return 0;
            double dt = _lastRender < 0 ? 0 : Math.Max(0, now - _lastRender);
            _lastRender = now;
            double d = _target - _applied;
            double slew = Math.Abs(d) > UrgentAboveMs ? UrgentSlewPerMs : Math.Abs(d) > FastSlewAboveMs ? FastSlewPerMs : SlewPerMs;
            if (_firstBatch >= 0 && now - _firstBatch < WarmupMs) slew = Math.Max(slew, WarmupSlew);
            double lim = dt * slew;
            _applied += Math.Max(-lim, Math.Min(lim, d));
            return now - _applied - DelayMs;
        }

        /// <summary>Unwrap a wire timestamp relative to the newest batch time.</summary>
        public static double Unwrap(uint hostMs)
        {
            if (!HaveBatch) return hostMs;
            return LastBatchHostMs + unchecked((int)(hostMs - Low(LastBatchHostMs)));
        }
    }

    internal struct EnemySample
    {
        public double Ms;
        public Vector3 Pos;
        public float Yaw;
        public Quaternion Rot;
        public bool HasRot;
        public float Speed;
        public byte Flags;
        public bool Teleport;   // the move from the previous sample must not be interpolated
        public bool Death;      // synthetic sample at the host death instant
        public AnimSample Anim;
    }

    /// <summary>Time-ordered sample buffer for one enemy.</summary>
    internal sealed class SampleBuffer
    {
        public readonly List<EnemySample> S = new List<EnemySample>();
        private const float TeleportSpeed = 25f;   // m/s: no enemy runs this fast, so it is a warp
        private const float TeleportMin = 2.0f;

        public void Clear() { S.Clear(); }

        public void Add(EnemySample s)
        {
            // keep sorted by Ms; ignore duplicates (reordered / repeated)
            int i = S.Count;
            while (i > 0 && S[i - 1].Ms > s.Ms) i--;
            if (i > 0 && S[i - 1].Ms == s.Ms)
            {
                s.Death |= S[i - 1].Death; s.Teleport |= S[i - 1].Teleport;   // the death instant stays the death instant
                S[i - 1] = s; return;
            }
            if (i > 0)
            {
                var p = S[i - 1];
                float dist = Vector3.Distance(p.Pos, s.Pos);
                double dt = Math.Max(1.0, s.Ms - p.Ms) / 1000.0;
                if (dist > TeleportMin && dist / dt > TeleportSpeed) s.Teleport = true;
            }
            S.Insert(i, s);
            if (i + 1 < S.Count) // a late sample inserted in the middle: re-evaluate the next one's teleport flag
            {
                var n = S[i + 1];
                float dist = Vector3.Distance(s.Pos, n.Pos);
                double dt = Math.Max(1.0, n.Ms - s.Ms) / 1000.0;
                n.Teleport = dist > TeleportMin && dist / dt > TeleportSpeed;
                S[i + 1] = n;
            }
            if (S.Count > 64) S.RemoveRange(0, S.Count - 64);   // bounded even for a copy nothing ever plays
        }

        public void Trim(double renderMs)
        {
            // keep one sample at/older than renderMs - 400 so interpolation always has a left neighbour
            int keepFrom = 0;
            for (int i = 0; i < S.Count - 1; i++) { if (S[i + 1].Ms < renderMs - 400.0) keepFrom = i + 1; else break; }
            if (keepFrom > 0) S.RemoveRange(0, keepFrom);
            if (S.Count > 64) S.RemoveRange(0, S.Count - 64);
        }

        /// <summary>Pose at host time t. Holds before the first sample, interpolates between samples (never across a
        /// teleport), extrapolates at most MaxExtrapolateMs past the newest, then holds.</summary>
        public bool Eval(double t, out EnemySample r)
        {
            r = default;
            int n = S.Count;
            if (n == 0) return false;
            if (t <= S[0].Ms) { r = S[0]; return true; }
            int i = 0;
            while (i + 1 < n && S[i + 1].Ms <= t) i++;
            var a = S[i];
            if (i == n - 1)
            {
                r = a;
                if (n >= 2 && !a.Death)
                {
                    var p = S[n - 2];
                    double span = a.Ms - p.Ms;
                    if (span > 1.0 && !a.Teleport)
                    {
                        double ext = Math.Min(t - a.Ms, EnemyTimeline.MaxExtrapolateMs);
                        float k = (float)(ext / span);
                        r.Pos = a.Pos + (a.Pos - p.Pos) * k;
                        r.Yaw = a.Yaw + Mathf.DeltaAngle(p.Yaw, a.Yaw) * k;
                    }
                }
                return true;
            }
            var b = S[i + 1];
            if (b.Teleport) { r = a; return true; } // hold until the render clock reaches the new spot, then jump
            float f = (float)((t - a.Ms) / Math.Max(1.0, b.Ms - a.Ms));
            r = a;
            r.Pos = Vector3.Lerp(a.Pos, b.Pos, f);
            r.Yaw = Mathf.LerpAngle(a.Yaw, b.Yaw, f);
            r.Speed = Mathf.Lerp(a.Speed, b.Speed, f);
            if (a.HasRot && b.HasRot) r.Rot = Quaternion.Slerp(a.Rot, b.Rot, f);
            r.Death = false;
            return true;
        }

        /// <summary>The two samples around host time t (the same one twice outside the buffer) and how far between.</summary>
        public bool Around(double t, out EnemySample a, out EnemySample b, out float f)
        {
            a = b = default; f = 0f;
            int n = S.Count;
            if (n == 0) return false;
            int i = 0;
            while (i + 1 < n && S[i + 1].Ms <= t) i++;
            a = b = S[i];
            if (t > a.Ms && i + 1 < n)
            {
                b = S[i + 1];
                f = (float)((t - a.Ms) / Math.Max(1.0, b.Ms - a.Ms));
            }
            return true;
        }

        /// <summary>Teleport awareness for hold: if the NEXT sample is a teleport and t has passed it, Eval returns it.</summary>
        public EnemySample Newest => S[S.Count - 1];
    }
}
