using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Plays a rider's positions back on the sender's clock, a little late. The usual easing toward the newest position
    /// speeds up and slows down with every packet; a passenger's camera sits on it, so that would shake the whole picture.
    /// </summary>
    internal sealed class RideTrack
    {
        private struct Sample { public float T; public Vector3 Pos; public Quaternion Rot; }

        private const int Size = 24;
        private const float Delay = 0.12f, MaxAhead = 0.1f;

        private readonly Sample[] _s = new Sample[Size];
        private int _count;
        private float _offset, _play;
        private bool _playing;
        private int _playedFrame;

        public void Clear()
        {
            _count = 0;
            _playing = false;
        }

        public void Add(float sent, Vector3 pos, Quaternion rot)
        {
            float offset = Time.time - sent;
            if (_count > 0)
            {
                var last = _s[_count - 1];
                bool restarted = sent < last.T - 1f || sent > last.T + 2f || (pos - last.Pos).sqrMagnitude > 25f;
                if (restarted) Clear();
                else if (sent <= last.T) return;   // late or twice
            }
            // the fastest packets show the true clock difference; a slow drift may raise it again
            _offset = _count == 0 || offset < _offset ? offset : Mathf.Lerp(_offset, offset, 0.01f);
            if (_count == Size)
            {
                System.Array.Copy(_s, 1, _s, 0, Size - 1);
                _count--;
            }
            _s[_count++] = new Sample { T = sent, Pos = pos, Rot = rot };
        }

        /// <summary>Once per frame.</summary>
        public bool Play(float dt, out Vector3 pos, out Quaternion rot)
        {
            pos = Vector3.zero;
            rot = Quaternion.identity;
            if (_count == 0) return false;
            float wanted = Time.time - _offset - Delay;
            if (!_playing || Time.frameCount - _playedFrame > 1 || Mathf.Abs(wanted - _play) > 0.3f) _play = wanted;
            else _play = Mathf.Max(_play, Mathf.Lerp(_play + dt, wanted, 1f - Mathf.Exp(-2f * dt)));
            _playing = true;
            _playedFrame = Time.frameCount;

            int hi = 0;
            while (hi < _count && _s[hi].T < _play) hi++;
            if (hi == 0 || _count == 1)
            {
                var only = _s[hi == 0 ? 0 : _count - 1];
                pos = only.Pos;
                rot = only.Rot;
                return true;
            }
            if (hi == _count)
            {
                var last = _s[_count - 1];
                pos = last.Pos + Velocity(_count - 1) * Mathf.Min(_play - last.T, MaxAhead);
                rot = last.Rot;
                return true;
            }
            var a = _s[hi - 1];
            var b = _s[hi];
            float span = b.T - a.T, u = (_play - a.T) / span, u2 = u * u, u3 = u2 * u;
            pos = (2f * u3 - 3f * u2 + 1f) * a.Pos + (u3 - 2f * u2 + u) * span * Velocity(hi - 1)
                + (3f * u2 - 2f * u3) * b.Pos + (u3 - u2) * span * Velocity(hi);
            rot = Quaternion.Slerp(a.Rot, b.Rot, u);
            return true;
        }

        private Vector3 Velocity(int i)
        {
            int from = Mathf.Max(0, i - 1), to = Mathf.Min(_count - 1, i + 1);
            float span = _s[to].T - _s[from].T;
            return span > 0.001f ? (_s[to].Pos - _s[from].Pos) / span : Vector3.zero;
        }
    }
}
