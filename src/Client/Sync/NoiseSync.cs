using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Hooks;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using Object = UnityEngine.Object;

namespace IronBlightMP.Sync
{
    internal static class NoiseSync
    {
        internal static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_NOISE_SYNC") == "1";
        private const int PayloadSize = sizeof(int) + 5 * sizeof(float);
        private static readonly Queue<Dictionary<string, object>> _recent = new();
        private static int _seq, _errors;
        private static long _run, _sent, _received, _applied, _ignored, _silent, _dropped;

        private static bool Linked => CoopNet.IsRunning && CoopNet.HasPeer && SceneSync.SameScene
            && !SaveSync.LoadInFlight && !SceneSync.LoadingLocally;

        /// <summary>Every machine reports its own player's noise only; stand-ins count nowhere.</summary>
        internal static bool OwnNoiseOnly => !Disabled && NoiseDetours.Ready && Linked;

        internal static bool OnNoise(Vector3 pos, float radius, float mult, bool los, NoiseDetours.Scope scope)
        {
            if (OwnNoiseOnly)
            {
                if (scope == NoiseDetours.Scope.StandIn)
                {
                    _ignored++;
                    Record(pos, radius, mult, los, "ignored");
                    return true;
                }
                if (CoopNet.IsClient && !los && scope != NoiseDetours.Scope.Debris)
                {
                    var player = Player.instance;
                    var noclip = NoClipController.instance;
                    if (radius * mult <= 0f || player == null || player.IsDead || DownedState.IsDowned
                        || player.isInSaveRoom || (noclip != null && noclip.isInvisible))
                    {
                        _silent++;
                        Record(pos, radius, mult, los, "silent");
                        return true;
                    }

                    var w = new NetDataWriter();
                    w.Put((byte)PacketType.Noise);
                    w.Put(SaveSync.WorldRound);
                    w.Put(pos.x);
                    w.Put(pos.y);
                    w.Put(pos.z);
                    w.Put(radius);
                    w.Put(mult);
                    CoopNet.SendReliable(w);
                    _sent++;
                    Record(pos, radius, mult, los, "sent");
                    return true;
                }
            }

            _run++;
            Record(pos, radius, mult, los, "run");
            return false;
        }

        internal static void OnPacket(NetDataReader r)
        {
            if (!CoopNet.IsHost) return;
            _received++;
            Vector3 pos = default;
            float radius = 0f, mult = 0f;
            string why;
            try
            {
                if (r.AvailableBytes != PayloadSize) why = "size";
                else
                {
                    int round = r.GetInt();
                    pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                    radius = r.GetFloat();
                    mult = r.GetFloat();
                    if (Disabled) why = "disabled";
                    else if (!Linked) why = "unlinked";
                    else if (SaveSync.IsStaleClientWorld(round)) why = "stale";
                    else if (!float.IsFinite(pos.x) || !float.IsFinite(pos.y) || !float.IsFinite(pos.z)
                        || !float.IsFinite(radius) || radius <= 0f || radius > 200f
                        || !float.IsFinite(mult) || mult <= 0f || mult > 10f) why = "range";
                    else if (!NoiseDetours.StartRoutine(pos, radius, mult)) why = "routine";
                    else
                    {
                        _applied++;
                        Record(pos, radius, mult, false, "applied");
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                Warn("receive", e);
                why = "error";
            }
            _dropped++;
            Record(pos, radius, mult, false, "dropped", why);
        }

        private static void Record(Vector3 pos, float radius, float mult, bool los, string act, string why = null)
        {
            try
            {
                var me = Player.instance;
                float distance = me != null ? Vector3.Distance(me.transform.position, pos) : -1f;
                var row = new Dictionary<string, object>
                {
                    ["seq"] = ++_seq, ["t"] = Time.realtimeSinceStartup, ["pos"] = $"{pos.x:F2},{pos.y:F2},{pos.z:F2}",
                    ["radius"] = float.IsFinite(radius) ? radius : 0f, ["mult"] = float.IsFinite(mult) ? mult : 0f,
                    ["los"] = los, ["me"] = float.IsFinite(distance) ? distance : -1f, ["act"] = act,
                };
                if (why != null) row["why"] = why;
                _recent.Enqueue(row);
                if (_recent.Count > 60) _recent.Dequeue();
            }
            catch (Exception e) { Warn("record", e); }
        }

        private static void Warn(string action, Exception e)
        {
            if (_errors++ < 5) MelonLogger.Warning($"[noise] {action} failed: {e.Message}");
        }

        internal static Dictionary<string, object> Bench()
        {
            var d = Distraction.instance;
            var bushes = new List<object>(); var props = new Dictionary<string, object>();
            foreach (var b in Object.FindObjectsOfType<MultiTagSFXTrigger>())
            {
                var tags = new List<string>(); for (int i = 0; b.targetTags != null && i < b.targetTags.Count; i++) tags.Add(b.targetTags[i]);
                var p = b.transform.position;
                bushes.Add($"{p.x:F2},{p.y:F2},{p.z:F2}|{b.isDistract}|{b.distractionRange}|{b.gameObject.layer}|{string.Join("/", tags)}");
            }
            foreach (var c in Resources.FindObjectsOfTypeAll<CollisionSFX>())
            {
                string key = (c.gameObject.scene.IsValid() ? "scene " : "asset ") + c.sfxName + " L" + c.gameObject.layer;
                props[key] = props.TryGetValue(key, out var n) ? (int)n + 1 : 1;
                if (c.gameObject.scene.IsValid() && c.gameObject.activeInHierarchy && props.Count < 90)
                { var p = c.transform.position; props[$"{c.name}#{c.GetInstanceID()}"] = $"{p.x:F2},{p.y:F2},{p.z:F2}"; }
            }
            var objs = new List<object>();
            foreach (var o in Object.FindObjectsOfType<InteractionObject>())
                if (o.isDistracting) { var p = o.transform.position; objs.Add($"{o.name}|{o.objectType}|{o.distractionRange}|{p.x:F2},{p.y:F2},{p.z:F2}|{o.objectStateSave?.GetGuid()}"); }
            int bodies = 0, bodiesOn = 0;
            foreach (var c in Resources.FindObjectsOfTypeAll<NPCDeadBodyDistraction>())
                if (c.gameObject.scene.IsValid()) { bodies++; if (c.isActiveAndEnabled) bodiesOn++; }
            return new Dictionary<string, object>
            {
                ["seq"] = _seq, ["recent"] = new List<object>(_recent), ["bushes"] = bushes, ["props"] = props, ["objects"] = objs,
                ["occlusion"] = d != null ? ((int)d.occlusionLayers).ToString("X8") : null, ["noDoor"] = d != null ? ((int)d.occlusionLayersNoDoor).ToString("X8") : null,
                ["npcLayer"] = d != null ? ((int)d.npcLayer).ToString("X8") : null, ["at"] = d != null ? d.transform.position.ToString() + " " + d.transform.root.name : null,
                ["hitLayer"] = PlayerSync.HitLayer, ["bodies"] = $"{bodiesOn}/{bodies}",
                ["disabled"] = Disabled, ["linked"] = Linked, ["ready"] = NoiseDetours.Ready,
                ["run"] = _run, ["sent"] = _sent, ["received"] = _received, ["applied"] = _applied,
                ["ignored"] = _ignored, ["silent"] = _silent, ["dropped"] = _dropped,
            };
        }
    }
}
