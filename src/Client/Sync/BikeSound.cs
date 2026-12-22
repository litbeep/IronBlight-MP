using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Il2Cpp;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// A teammate's bike sounds as our own FMOD instances: AudioManager.Stop(name) stops every instance of a name,
    /// the local rider's included. Any failure is logged once and the sounds stay off.
    /// </summary>
    internal sealed class BikeSound
    {
        private const string Lib = "fmodstudio";
        private const int AllowFadeout = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct Attributes3D { public Vector3 Position, Velocity, Forward, Up; }

        [DllImport(Lib)] private static extern int FMOD_Studio_System_GetEventByID(IntPtr system, ref Guid id, out IntPtr description);
        [DllImport(Lib)] private static extern int FMOD_Studio_EventDescription_CreateInstance(IntPtr description, out IntPtr instance);
        [DllImport(Lib)] private static extern int FMOD_Studio_EventInstance_Set3DAttributes(IntPtr instance, ref Attributes3D attributes);
        [DllImport(Lib)] private static extern int FMOD_Studio_EventInstance_Start(IntPtr instance);
        [DllImport(Lib)] private static extern int FMOD_Studio_EventInstance_Stop(IntPtr instance, int mode);
        [DllImport(Lib)] private static extern int FMOD_Studio_EventInstance_Release(IntPtr instance);
        [DllImport(Lib)] private static extern int FMOD_Studio_EventInstance_SetVolume(IntPtr instance, float volume);
        [DllImport(Lib)] private static extern int FMOD_Studio_EventInstance_SetPitch(IntPtr instance, float pitch);

        private static readonly Dictionary<string, Guid> _ids = new Dictionary<string, Guid>();
        private static bool _broken;

        private IntPtr _roll, _pedal, _brake;
        private Vector3 _lastPos;
        private bool _havePos;
        private byte _crash;

        public void Update(float dt, Vector3 pos, Quaternion rot, in BikePose pose, BicycleMovement bm)
        {
            if (_broken)
            {
                StopAll();   // a loop started before the failure must not play on
                return;
            }
            try
            {
                var at = new Attributes3D
                {
                    Position = pos,
                    Velocity = _havePos && dt > 0f ? (pos - _lastPos) / dt : Vector3.zero,
                    Forward = rot * Vector3.forward,
                    Up = rot * Vector3.up,
                };
                if (!_havePos) _crash = pose.Crash;
                _lastPos = pos;
                _havePos = true;

                float speed = Mathf.Abs(pose.Speed);
                float ratio = Mathf.Clamp01(speed / Mathf.Max(0.1f, bm.maxSpeed));
                Loop(ref _roll, "Bike Roll", speed > 0.2f, ref at, ratio, Mathf.Lerp(bm.minRollPitch, bm.maxRollPitch, ratio));
                Loop(ref _pedal, "Bike Pedal", pose.Pedalling, ref at, ratio, Mathf.Lerp(bm.minPedalPitch, bm.maxPedalPitch, ratio));
                Loop(ref _brake, "Bike Brake", pose.Braking, ref at, 1f, 1f);
                if (pose.Crash != _crash)
                {
                    _crash = pose.Crash;
                    Play("Bike Crash", ref at);
                }
            }
            catch (Exception e) { Fail(e.Message); }
        }

        public static void OneShot(string name, Vector3 pos)
        {
            if (_broken) return;
            try
            {
                var at = new Attributes3D { Position = pos, Forward = Vector3.forward, Up = Vector3.up };
                Play(name, ref at);
            }
            catch (Exception e) { Fail(e.Message); }
        }

        public void StopAll()
        {
            _havePos = false;
            try
            {
                Stop(ref _roll);
                Stop(ref _pedal);
                Stop(ref _brake);
            }
            catch (Exception e) { Fail(e.Message); }
        }

        public List<string> Running()
        {
            var names = new List<string>();
            if (_roll != IntPtr.Zero) names.Add("Bike Roll");
            if (_pedal != IntPtr.Zero) names.Add("Bike Pedal");
            if (_brake != IntPtr.Zero) names.Add("Bike Brake");
            return names;
        }

        private static void Loop(ref IntPtr instance, string name, bool on, ref Attributes3D at, float volume, float pitch)
        {
            if (!on)
            {
                Stop(ref instance);
                return;
            }
            bool fresh = instance == IntPtr.Zero;
            if (fresh)
            {
                instance = Create(name);
                if (instance == IntPtr.Zero) return;
            }
            FMOD_Studio_EventInstance_Set3DAttributes(instance, ref at);
            FMOD_Studio_EventInstance_SetVolume(instance, volume);
            FMOD_Studio_EventInstance_SetPitch(instance, pitch);
            if (fresh) Check(FMOD_Studio_EventInstance_Start(instance), "start " + name);
        }

        private static void Play(string name, ref Attributes3D at)
        {
            var instance = Create(name);
            if (instance == IntPtr.Zero) return;
            FMOD_Studio_EventInstance_Set3DAttributes(instance, ref at);
            Check(FMOD_Studio_EventInstance_Start(instance), "start " + name);
            FMOD_Studio_EventInstance_Release(instance);
        }

        private static void Stop(ref IntPtr instance)
        {
            if (instance == IntPtr.Zero) return;
            var stopping = instance;
            instance = IntPtr.Zero;
            FMOD_Studio_EventInstance_Stop(stopping, AllowFadeout);
            FMOD_Studio_EventInstance_Release(stopping);
        }

        private static IntPtr Create(string name)
        {
            if (_broken || !TryId(name, out var id)) return IntPtr.Zero;
            var system = Il2CppFMODUnity.RuntimeManager.StudioSystem.handle;
            if (!Check(FMOD_Studio_System_GetEventByID(system, ref id, out var description), "find " + name)) return IntPtr.Zero;
            return Check(FMOD_Studio_EventDescription_CreateInstance(description, out var instance), "create " + name) ? instance : IntPtr.Zero;
        }

        /// <summary>The GUID at the start of the Sound's EventReference, read from the object itself.</summary>
        private static bool TryId(string name, out Guid id)
        {
            if (_ids.TryGetValue(name, out id)) return true;
            var am = AudioManager.instance;
            var sounds = am != null ? am.combinedArray : null;
            if (sounds == null) return false;
            var field = IL2CPP.GetIl2CppField(Il2CppClassPointerStore<Sound>.NativeClassPtr, "soundEvent");
            int offset = (int)IL2CPP.il2cpp_field_get_offset(field);
            for (int i = 0; i < sounds.Length; i++)
            {
                var sound = sounds[i];
                if (sound == null || sound.name != name) continue;
                var bytes = new byte[16];
                Marshal.Copy(sound.Pointer + offset, bytes, 0, bytes.Length);
                id = new Guid(bytes);
                _ids[name] = id;
                return true;
            }
            Fail($"no sound named '{name}'");
            return false;
        }

        private static bool Check(int result, string what)
        {
            if (result != 0) Fail($"{what}: FMOD result {result}");
            return result == 0;
        }

        private static void Fail(string why)
        {
            if (_broken) return;
            _broken = true;
            MelonLogger.Warning("[bike] teammate bike sounds off: " + why);
        }
    }
}
