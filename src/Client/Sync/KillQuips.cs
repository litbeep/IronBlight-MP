using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// The line a player sometimes says after a kill. The game picks it inside NPC.Die (7.5%), on every machine that runs the death;
    /// only whoever made the kill says it. Kill switch: IBMP_NO_QUIP_SYNC=1.
    /// </summary>
    internal static class KillQuips
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_QUIP_SYNC") == "1";

        private static NPC _others;   // the enemy whose death is running for another player's kill

        private static int _said, _muted;
        private static string _lastSaid, _lastMuted;

        /// <summary>Host: a teammate's hit.</summary>
        internal static void Hit(NPC npc, EnemyHost.Rec rec, byte player, float amount)
        {
            if (rec != null) rec.Killer = player;
            var before = _others;
            _others = npc;
            try { npc.TakeDamage(amount); }
            finally
            {
                _others = before;
                if (rec != null && !npc.GetIsDead()) rec.Killer = 0;
            }
        }

        /// <summary>Client: replays a death.</summary>
        internal static void Die(NPC npc, bool startDead, bool playSound, bool killAll, byte killer)
        {
            var before = _others;
            if (killer != CoopNet.MyPlayerId) _others = npc;
            try { npc.Die(startDead, playSound, killAll); }
            finally { _others = before; }
        }

        /// <summary>Every PlayerTalk.SaySentence: false = leave this one out.</summary>
        internal static bool Allow(string text)
        {
            if (!Disabled && _others != null && IsDeathLine(_others, text))
            {
                _muted++; _lastMuted = text;
                return false;
            }
            _said++; _lastSaid = text;
            return true;
        }

        // other lines a death sets off (story triggers, notices) are not in this list
        private static bool IsDeathLine(NPC npc, string text)
        {
            var lines = npc.deathLines;
            var lm = Il2CppLocalization.LocalizationManager.instance;
            if (lines == null || lm == null) return false;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line != null && lm.GetText(line) == text) return true;
            }
            return false;
        }

        internal static Dictionary<string, object> Bench() => new Dictionary<string, object>
        {
            ["disabled"] = Disabled, ["said"] = _said, ["muted"] = _muted, ["lastSaid"] = _lastSaid, ["lastMuted"] = _lastMuted,
        };
    }
}
