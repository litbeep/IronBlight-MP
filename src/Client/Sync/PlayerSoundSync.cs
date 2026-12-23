using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Hooks;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    internal static class PlayerSoundSync
    {
        internal const byte Play = 0, Stop = 1, Renew = 2;
        private const int PayloadSize = 2 * sizeof(byte) + 2 * sizeof(float) + sizeof(int);
        internal static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_PLAYER_SOUNDS") == "1";

        /// <summary>Full volume up to Near, silent from Range on (metres). Range 0 = the event's own 3D fade.</summary>
        internal readonly record struct Def(string Name, float Range, bool Loop = false, float Near = 1.5f)
        {
            internal bool Feet => Range == 0f;
            internal bool Voice => Name is "Cough" or "Player Damaged" or "Bitten" or "Out of Breath" or "Scared Breathe"
                or "Pills" or "Eat Food" or "Drink";
        }

        internal static readonly Def[] Defs =
        {
            new("Feet", 0),
            new("Feet Rug", 0),
            new("Feet Metal", 0),
            new("Feet Ceramic", 0),
            new("Feet Wood", 0),
            new("Feet Mud", 0),
            new("Feet Dirt", 0),
            new("Feet Leaves", 0),
            new("Kick", 25),
            new("Cough", 25),
            new("Player Damaged", 25),
            new("Bitten", 25),
            new("Pipe Land", 25),
            new("Pipe Broken", 25),
            new("Club Land", 25),
            new("Club Broken", 25),
            new("Spade Land", 25),
            new("Spade Broken", 25),
            new("Kick Swing", 18),
            new("Pipe Swing", 18),
            new("Pipe Swing Fast", 18),
            new("Jammed", 18),
            new("Empty Gun", 18),
            new("OTs-48K Empty", 18),
            new("OTs-20 Gnom Cylinder", 18),
            new("OTs-20 Gnom Mag Open", 18),
            new("44 Magnum Reload 1", 18),
            new("44 Magnum Reload 2", 18),
            new("44 Magnum Reload 3", 18),
            new("Pills", 12),
            new("Morphine", 12),
            new("Eat Food", 12),
            new("Drink", 12),
            new("Pipe Ready", 12),
            new("Reload Hand Movement", 12),
            new("Inventory Open", 12),
            new("Inventory Close", 12),
            new("Belt Open", 12),
            new("Belt Close", 12),
            new("Paper Rustle", 12),
            new("Clipboard", 12),
            new("Flashlight", 12),
            new("OTs-48K Reload 1", 18), new("OTs-48K Reload 2", 18), new("OTs-48K Reload 3", 18),
            new("TOZ-34 Reload 1", 18), new("TOZ-34 Reload 2", 18), new("TOZ-34 Reload 3", 18),
            new("TT-33 Reload 1", 18), new("TT-33 Reload 2", 18), new("TT-33 Reload 3", 18),
            new("MP5 Reload 0", 18), new("MP5 Reload 1", 18), new("MP5 Reload 2", 18), new("MP5 Reload 3", 18),
            new("RMB-93 Reload 1", 18), new("RMB-93 Reload 2", 18), new("RMB-93 Reload 3", 18),
            new("PP-91 Kedr Reload 1", 18), new("PP-91 Kedr Reload 2", 18), new("PP-91 Kedr Reload 3", 18),
            new("OTs-20 Gnom Reload 1", 18), new("OTs-20 Gnom Reload 2", 18), new("OTs-20 Gnom Reload 3", 18),
            new("SR-3M Reload 1", 18), new("SR-3M Reload 2", 18), new("SR-3M Reload 3", 18),
            new("OTs-48K Cock", 18),
            new("TT-33 Cock", 18),
            new("MP5 Cock", 18),
            new("RMB-93 Cock", 18),
            new("PP-91 Kedr Cock", 18),
            new("OTs-20 Gnom Cock", 18),
            new("SR-3M Cock", 18),
            new("Out of Breath", 18, true),
            new("Scared Breathe", 18, true),
            new("OTs-48K Select", 12), new("OTs-48K Holster", 12),
            new("TOZ-34 Select", 12), new("TOZ-34 Holster", 12),
            new("TT-33 Select", 12), new("TT-33 Holster", 12),
            new("MP5 Select", 12), new("MP5 Holster", 12),
            new("RMB-93 Select", 12), new("RMB-93 Holster", 12),
            new("PP-91 Kedr Select", 12), new("PP-91 Kedr Holster", 12),
            new("OTs-20 Gnom Select", 12), new("OTs-20 Gnom Holster", 12),
            new("SR-3M Select", 12), new("SR-3M Holster", 12),
            new("Lead Pipe Select", 12), new("Lead Pipe Holster", 12),
        };

        private sealed class SentSound
        {
            public float LastPlay = float.NegativeInfinity;
            public float LastSend, Pitch, Volume;
            public bool Active;
        }

        private static readonly Dictionary<string, byte> _indices = new(StringComparer.Ordinal);
        private static readonly SentSound[] _outgoing = new SentSound[Defs.Length];
        private static readonly Queue<Dictionary<string, object>> _recent = new();
        private static readonly bool BenchOn = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IBMP_AITEST_PORT"));
        private static int _seq, _errors;
        private static long _sent, _stops, _renewed, _received, _local, _played, _stopped, _dropped;

        static PlayerSoundSync()
        {
            for (byte i = 0; i < Defs.Length; i++) _indices.Add(Defs[i].Name, i);
        }

        internal static bool Linked => CoopNet.IsRunning && CoopNet.HasPeer && SceneSync.SameScene
            && !SaveSync.LoadInFlight && !SceneSync.LoadingLocally;

        private static bool CanSend => !Disabled && Linked && Player.instance != null;

        private static bool Valid(float pitch, float volume) =>
            float.IsFinite(pitch) && pitch >= 0.1f && pitch <= 4f
            && float.IsFinite(volume) && volume >= 0f && volume <= 2f;

        internal static void OnLocal(string name, float pitch, float volume, bool feetOnly = false)
        {
            string why;
            if (name == null || !_indices.TryGetValue(name, out byte id) || feetOnly && !Defs[id].Feet) why = "unlisted";
            else if (!CanSend) why = Disabled ? "disabled" : "unlinked";
            else if (!Valid(pitch, volume)) why = "range";
            else if (Defs[id].Loop && !PlayerSoundDetours.Ready) why = "hooks";   // without the Stop hook it would never end over there
            else
            {
                var state = _outgoing[id] ??= new SentSound();
                float now = Time.unscaledTime;
                if (now - state.LastPlay >= 0.04f)
                {
                    CoopNet.SendPlayerSound(id, Play, pitch, volume);
                    state.LastPlay = state.LastSend = now;
                    state.Pitch = pitch;
                    state.Volume = volume;
                    state.Active = true;
                    Record(name, "sent", pitch, volume);
                    return;
                }
                why = "rate";
            }
            Record(name, "local", pitch, volume, why);
        }

        /// <summary>Something sent may still be playing. The game calls Stop all the time, mostly for sounds that are not on.</summary>
        internal static bool CanStop
        {
            get
            {
                foreach (var state in _outgoing) if (state != null && state.Active) return true;
                return false;
            }
        }

        internal static void OnLocalStop(string name)
        {
            if (name == null || !_indices.TryGetValue(name, out byte id) || !CanSend) return;
            var state = _outgoing[id];
            if (state == null || !state.Active) return;
            CoopNet.SendPlayerSound(id, Stop, state.Pitch, state.Volume);
            state.Active = false;
            Record(name, "stop", state.Pitch, state.Volume);
        }

        internal static void Tick()
        {
            if (!CanSend)
            {
                Array.Clear(_outgoing, 0, _outgoing.Length);
                return;
            }
            float now = Time.unscaledTime;
            for (byte id = 0; id < Defs.Length; id++)
            {
                var state = _outgoing[id];
                if (state == null || !state.Active) continue;
                if (!Defs[id].Loop)
                {
                    if (now - state.LastPlay > 5f) state.Active = false;
                    continue;
                }
                if (now - state.LastSend < 2f) continue;
                CoopNet.SendPlayerSound(id, Renew, state.Pitch, state.Volume);
                state.LastSend = now;
                _renewed++;
                Record(Defs[id].Name, "sent", state.Pitch, state.Volume, "renew");
            }
        }

        internal static void OnSessionEnded()
        {
            Array.Clear(_outgoing, 0, _outgoing.Length);
            PeerAudio.StopAll();
        }

        internal static void OnPacket(NetDataReader reader, int peerId, bool isHost)
        {
            _received++;
            string name = null;
            float pitch = 0f, volume = 0f;
            string why;
            try
            {
                if (reader.AvailableBytes != PayloadSize) why = "size";
                else
                {
                    byte id = reader.GetByte(), op = reader.GetByte();
                    pitch = reader.GetFloat();
                    volume = reader.GetFloat();
                    int sourceKey = reader.GetInt();
                    if (id >= Defs.Length) why = "index";
                    else
                    {
                        var def = Defs[id];
                        name = def.Name;
                        if (op > Renew || op == Renew && !def.Loop) why = "op";
                        else if (!Valid(pitch, volume)) why = "range";
                        else if (Disabled) why = "disabled";
                        else
                        {
                            int key = !isHost && sourceKey >= 0 ? sourceKey : peerId;
                            if (isHost) CoopNet.SendPlayerSound(id, op, pitch, volume, key, peerId);
                            bool linked = Linked;
                            var avatar = linked ? PlayerSync.FindAvatar(key) : null;
                            if (!linked) why = "unlinked";
                            else if (avatar == null) why = "avatar";
                            else if (op == Stop)
                            {
                                PeerAudio.Stop(key, name);
                                Record(name, "stopped", pitch, volume);
                                return;
                            }
                            else
                            {
                                if (op == Play)
                                {
                                    switch (name)
                                    {
                                        case "Kick Swing": PlayerSync.ShowKick(key); break;
                                        case "Pills":
                                        case "Eat Food":
                                        case "Drink": PlayerSync.ShowHeal(key, true); break;
                                        case "Morphine": PlayerSync.ShowHeal(key, false); break;
                                    }
                                }
                                why = PeerAudio.Play(key, avatar, def, avatar.transform.position, pitch, volume, out bool started);
                                if (why == null)
                                {
                                    if (started) Record(name, "played", pitch, volume);
                                    return;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Warn("receive", e);
                why = "error";
            }
            Record(name, "dropped", pitch, volume, why);
        }

        private static void Record(string name, string act, float pitch, float volume, string why = null)
        {
            switch (act)
            {
                case "sent": _sent++; break;
                case "stop": _stops++; break;
                case "local": _local++; break;
                case "played": _played++; break;
                case "stopped": _stopped++; break;
                case "dropped": _dropped++; break;
            }
            if (!BenchOn) return;
            _recent.Enqueue(new Dictionary<string, object>
            {
                ["seq"] = ++_seq, ["t"] = Time.realtimeSinceStartup, ["name"] = name, ["act"] = act, ["why"] = why,
                ["pitch"] = float.IsFinite(pitch) ? pitch : 0f, ["volume"] = float.IsFinite(volume) ? volume : 0f,
            });
            if (_recent.Count > 60) _recent.Dequeue();
        }

        internal static void Warn(string action, Exception e)
        {
            if (_errors++ < 5) MelonLogger.Warning($"[player sound] {action}: {e.Message}");
        }

        internal static Dictionary<string, object> Bench()
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var manager = AudioManager.instance;
            var sounds = manager != null ? manager.combinedArray : null;
            for (int i = 0; sounds != null && i < sounds.Length; i++)
                if (sounds[i] != null) names.Add(sounds[i].name);
            var unknown = new List<string>();
            foreach (var def in Defs)
                if (!names.Contains(def.Name)) unknown.Add(def.Name);
            return new Dictionary<string, object>
            {
                ["seq"] = _seq, ["recent"] = _recent.ToArray(), ["live"] = PeerAudio.Bench(),
                ["doll"] = PlayerSync.SoundDollBench(), ["unknown"] = unknown,
                ["disabled"] = Disabled, ["linked"] = Linked, ["ready"] = PlayerSoundDetours.Ready,
                ["sent"] = _sent, ["stop"] = _stops, ["renewed"] = _renewed, ["received"] = _received,
                ["local"] = _local, ["played"] = _played, ["stopped"] = _stopped, ["dropped"] = _dropped,
                ["errors"] = _errors, ["shimErrors"] = PlayerSoundDetours.Errors,
            };
        }
    }
}
