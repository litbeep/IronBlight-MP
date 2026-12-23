using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Hooks;
using MelonLoader;
using UnityEngine;
using static IronBlightMP.Sync.FmodSound;

namespace IronBlightMP.Sync
{
    internal static class PeerAudio
    {
        private const int PerPeerCap = 24, NoPeer = -1;
        private const string LowpassParameter = "LowpassAmount";

        private sealed class Playing
        {
            public int Peer;
            public PlayerSoundSync.Def Def;
            public GameObject Avatar;   // null: tied to its place, not to a stand-in
            public IntPtr Instance, Group;
            public bool Spatial, HasLowpass, Paused, SeenPlaying;
            public int WaitTicks;
            public float Started, Renewed, NextLos;
            public float Pitch, BaseVolume, Distance, Volume, Pan, Lowpass;
            public Vector3 Origin;

            public Vector3 Source() => Avatar == null || Def.Feet ? Origin
                : Avatar.transform.position + Vector3.up * (Def.Voice ? 1.6f : 0.9f);
        }

        private static readonly List<Playing> _live = new();
        private const int MaxFailures = 3;
        private static readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);

        /// <summary>A teammate's sound that stays where it was made. False: not handled here, the caller plays it its own way.</summary>
        internal static bool PlayAt(string name, Vector3 at, float near, float range, float pitch = 1f)
        {
            if (PlayerSoundSync.Disabled || !PlayerSoundSync.Linked) return false;
            string why = Play(NoPeer, null, new PlayerSoundSync.Def(name, range, Near: near), at, pitch, 1f, out _);
            return why == null || why == "distance";
        }

        internal static string Play(int peer, GameObject avatar, PlayerSoundSync.Def def, Vector3 origin, float pitch, float volume, out bool started)
        {
            started = false;
            if (Failures(def.Name) >= MaxFailures) return "fmod";
            float now = Time.unscaledTime;
            if (def.Loop)
            {
                for (int i = _live.Count - 1; i >= 0; i--)
                {
                    var existing = _live[i];
                    if (existing.Peer != peer || existing.Def.Name != def.Name) continue;
                    if (existing.Avatar == avatar)
                    {
                        existing.Renewed = now;
                        return null;
                    }
                    Remove(i, Immediate);
                }
            }

            var camera = PlayerCamera.instance;
            if (camera == null) return "listener";
            var listener = camera.transform;
            var sound = new Playing
            {
                Peer = peer, Def = def, Avatar = avatar, Origin = origin,
                Pitch = pitch, BaseVolume = volume, Started = now, Renewed = now,
            };
            var source = sound.Source();
            float distance = Vector3.Distance(source, listener.position);
            if (def.Range > 0f && distance >= def.Range) return "distance";

            try
            {
                if (!TryId(def.Name, out var guid, out bool soundsReady))
                {
                    if (!soundsReady) return "audio";
                    throw new InvalidOperationException("Event name missing from AudioManager");
                }
                Check(Find(guid, out var description), "find");
                Check(FMOD_Studio_EventDescription_Is3D(description, out int spatial), "is3D");
                sound.Spatial = spatial != 0;
                if (sound.Spatial)
                    Check(HasParameter(description, LowpassParameter, out sound.HasLowpass), "lowpass parameter");
                if (def.Range == 0f && sound.Spatial)
                {
                    Check(FMOD_Studio_EventDescription_GetMinMaxDistance(description, out _, out float max), "distance");
                    if (max > 0f && distance >= max) return "distance";
                }

                int count = 0, oldest = -1;
                for (int i = 0; i < _live.Count; i++)
                {
                    if (_live[i].Peer != peer) continue;
                    count++;
                    if (oldest < 0 && !_live[i].Def.Loop) oldest = i;
                }
                if (count >= PerPeerCap && oldest < 0) return "capacity";

                Check(Create(description, out var instance), "create");
                if (instance == IntPtr.Zero) throw new InvalidOperationException("No FMOD instance");
                sound.Instance = instance;
                Check(FMOD_Studio_EventInstance_SetPitch(sound.Instance, sound.Pitch), "pitch");
                Place(sound, source, listener, now);
                if (!sound.Spatial)
                {
                    Check(FMOD_Studio_EventInstance_SetPaused(sound.Instance, 1), "pause");
                    sound.Paused = true;
                }
                Check(FMOD_Studio_EventInstance_Start(sound.Instance), "start");
                if (count >= PerPeerCap) Remove(oldest, Immediate);
                _live.Add(sound);
                started = true;
                return null;
            }
            catch (Exception e)
            {
                Fail(def.Name, e);
                Release(sound, Immediate);
                return "fmod";
            }
        }

        internal static void Stop(int peer, string name)
        {
            for (int i = _live.Count - 1; i >= 0; i--)
                if (_live[i].Peer == peer && _live[i].Def.Name == name) Remove(i, Immediate);
        }

        internal static void StopAll()
        {
            for (int i = _live.Count - 1; i >= 0; i--) Remove(i, Immediate);
            _failures.Clear();
        }

        internal static void Tick()
        {
            if (_live.Count == 0) return;
            bool linked = !PlayerSoundSync.Disabled && PlayerSoundSync.Linked;
            var camera = PlayerCamera.instance;
            var listener = camera != null ? camera.transform : null;
            float now = Time.unscaledTime;
            for (int i = _live.Count - 1; i >= 0; i--)
            {
                var sound = _live[i];
                try
                {
                    if (!linked || listener == null
                        || sound.Peer != NoPeer && (sound.Avatar == null || PlayerSync.FindAvatar(sound.Peer) != sound.Avatar)
                        || sound.Def.Loop && now - sound.Renewed >= 5f)
                    {
                        Remove(i, Immediate);
                        continue;
                    }
                    Check(FMOD_Studio_EventInstance_GetPlaybackState(sound.Instance, out int state), "playback");
                    if (state == PlayingState || state == SustainingState) sound.SeenPlaying = true;
                    else if (state == StoppedState && (sound.SeenPlaying || now - sound.Started >= 0.5f))
                    {
                        Remove(i, null);
                        continue;
                    }

                    Place(sound, sound.Source(), listener, now);
                    if (sound.Paused)
                    {
                        // FMOD creates the channel group asynchronously after Start.
                        int result = FMOD_Studio_EventInstance_GetChannelGroup(sound.Instance, out var group);
                        if (result != NotReady && result != StudioNotLoaded) Check(result, "channel group");
                        if (result == 0 && group != IntPtr.Zero)
                        {
                            sound.Group = group;
                            Check(FMOD_ChannelGroup_SetPan(group, sound.Pan), "pan");
                        }
                        if (sound.Group != IntPtr.Zero || ++sound.WaitTicks >= 6)
                        {
                            Check(FMOD_Studio_EventInstance_SetPaused(sound.Instance, 0), "unpause");
                            sound.Paused = false;
                        }
                    }
                }
                catch (Exception e)
                {
                    Fail(sound.Def.Name, e);
                    Remove(i, Immediate);
                }
            }
        }

        private static void Place(Playing sound, Vector3 source, Transform listener, float now)
        {
            var destination = listener.position;
            Vector3 offset = source - destination;
            float distance = sound.Distance = offset.magnitude;
            float range = sound.Def.Range;
            float fade = range > 0f ? Mathf.Clamp01((range - distance) / (range - sound.Def.Near)) : 1f;
            bool refreshLos = sound.NextLos == 0f || sound.Def.Loop && now >= sound.NextLos;
            if (refreshLos)
            {
                sound.Lowpass = PlayerSoundDetours.Lowpass(source, destination);
                sound.NextLos = now + 0.5f;
            }

            sound.Volume = sound.BaseVolume * fade * fade;
            if (sound.Spatial)
            {
                var at = new Attributes3D { Position = source, Forward = Vector3.forward, Up = Vector3.up };
                Check(FMOD_Studio_EventInstance_Set3DAttributes(sound.Instance, ref at), "position");
                if (refreshLos && sound.HasLowpass)
                    Check(FMOD_Studio_EventInstance_SetParameterByName(sound.Instance, LowpassParameter, sound.Lowpass, 0), "lowpass");
            }
            else
            {
                sound.Volume *= Mathf.Lerp(1f, 0.45f, sound.Lowpass);
                sound.Pan = 0.8f * Vector3.Dot(listener.right, offset) / Mathf.Max(distance, 2f);
                if (sound.Group != IntPtr.Zero) Check(FMOD_ChannelGroup_SetPan(sound.Group, sound.Pan), "pan");
            }
            Check(FMOD_Studio_EventInstance_SetVolume(sound.Instance, sound.Volume), "volume");
        }

        private static void Remove(int index, int? mode)
        {
            var sound = _live[index];
            _live.RemoveAt(index);
            Release(sound, mode);
        }

        private static void Release(Playing sound, int? mode)
        {
            if (sound.Instance == IntPtr.Zero) return;
            try
            {
                if (mode.HasValue) Check(FMOD_Studio_EventInstance_Stop(sound.Instance, mode.Value), "stop");
            }
            catch (Exception e) { Fail(sound.Def.Name, e); }
            finally
            {
                try { Check(FMOD_Studio_EventInstance_Release(sound.Instance), "release"); }
                catch (Exception e) { Fail(sound.Def.Name, e); }
                sound.Instance = IntPtr.Zero;
            }
        }

        private static void Check(int result, string action)
        {
            if (result != 0) throw new InvalidOperationException($"{action}: FMOD result {result}");
        }

        private static int Failures(string name) => _failures.TryGetValue(name, out int n) ? n : 0;

        private static void Fail(string name, Exception error)
        {
            if ((_failures[name] = Failures(name) + 1) == MaxFailures)
                MelonLogger.Warning($"[player sound] {name} off for this session: {error.Message}");
        }

        internal static List<object> Bench()
        {
            var rows = new List<object>(_live.Count);
            foreach (var sound in _live)
                rows.Add(new Dictionary<string, object>
                {
                    ["peer"] = sound.Peer, ["name"] = sound.Def.Name, ["distance"] = sound.Distance,
                    ["volume"] = sound.Volume, ["pan"] = sound.Pan, ["loop"] = sound.Def.Loop,
                });
            return rows;
        }
    }
}
