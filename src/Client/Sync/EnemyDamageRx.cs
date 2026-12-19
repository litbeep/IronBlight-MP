using Il2Cpp;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>Client side of the PlayerDamage packet (damage + sickness + flags from the host).</summary>
    internal static class EnemyDamageRx
    {
        private static float _lastDie = -10f;

        public static void Apply(float amount, float sickness, int flags)
        {
            var lp = Player.instance;
            if (lp == null) return;
            bool enemy = (flags & CoopNet.PdEnemy) != 0;
            // A downed or god-mode client takes no enemy damage and no enemy sickness (being downed leaves health at 1,
            // so a health test cannot tell). Friendly fire / debug damage (no enemy flag) keeps its existing rules.
            if (enemy && (DownedState.IsDowned || Debugging.DebugMenu.GodMode)) return;

            if (amount > 0f) lp.TakeDamage(amount);

            if (!lp.isSicknessMode) return; // the game zeroes sickness every frame with the mode off
            if (sickness != 0f)
            {
                float s = lp.currentSicknessPercent + sickness;
                lp.currentSicknessPercent = (flags & CoopNet.PdClamp) != 0 ? Mathf.Clamp01(s) : s;
            }
            // EndBite (after a finished / missed bite, or after a landed punch's push) kills at sickness >= 1.0.
            if ((flags & CoopNet.PdDieCheck) != 0 && enemy && lp.currentSicknessPercent >= 1f
                && !DownedState.IsDowned && Time.time - _lastDie > 1f)
            {
                _lastDie = Time.time;
                lp.Die();
            }
        }
    }
}
