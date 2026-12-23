using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Il2Cpp;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace IronBlightMP.Sync
{
    internal static class FmodSound
    {
        private const string Lib = "fmodstudio";
        internal const int AllowFadeout = 0, Immediate = 1;
        internal const int PlayingState = 0, SustainingState = 1, StoppedState = 2;
        internal const int NotReady = 46, StudioNotLoaded = 76;

        [StructLayout(LayoutKind.Sequential)]
        internal struct Attributes3D { public Vector3 Position, Velocity, Forward, Up; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ParameterDescription
        {
            public IntPtr Name;
            public uint Id1, Id2;
            public float Minimum, Maximum, DefaultValue;
            public int Type;
            public uint Flags;
            public Guid Guid;
        }

        [DllImport(Lib)] private static extern int FMOD_Studio_System_GetEventByID(IntPtr system, ref Guid id, out IntPtr description);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventDescription_CreateInstance(IntPtr description, out IntPtr instance);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventDescription_Is3D(IntPtr description, out int is3D);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventDescription_IsOneshot(IntPtr description, out int oneshot);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventDescription_GetLength(IntPtr description, out int ms);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventDescription_GetMinMaxDistance(IntPtr description, out float min, out float max);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventDescription_GetInstanceCount(IntPtr description, out int count);
        [DllImport(Lib)] private static extern int FMOD_Studio_EventDescription_GetParameterDescriptionCount(IntPtr description, out int count);
        [DllImport(Lib)] private static extern int FMOD_Studio_EventDescription_GetParameterDescriptionByIndex(IntPtr description, int index, out ParameterDescription parameter);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventInstance_Set3DAttributes(IntPtr instance, ref Attributes3D attributes);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventInstance_Start(IntPtr instance);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventInstance_Stop(IntPtr instance, int mode);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventInstance_Release(IntPtr instance);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventInstance_SetVolume(IntPtr instance, float volume);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventInstance_SetPitch(IntPtr instance, float pitch);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventInstance_SetPaused(IntPtr instance, int paused);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventInstance_GetPlaybackState(IntPtr instance, out int state);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventInstance_GetChannelGroup(IntPtr instance, out IntPtr group);
        [DllImport(Lib)] internal static extern int FMOD_Studio_EventInstance_SetParameterByName(IntPtr instance, string name, float value, int ignoreSeekSpeed);
        [DllImport(Lib)] internal static extern int FMOD_ChannelGroup_SetPan(IntPtr group, float pan);

        private static readonly Dictionary<string, Guid> _ids = new();

        internal static bool TryId(string name, out Guid id, out bool soundsReady)
        {
            soundsReady = true;
            if (_ids.TryGetValue(name, out id)) return true;
            var audio = AudioManager.instance;
            var sounds = audio != null ? audio.combinedArray : null;
            soundsReady = sounds != null;
            if (!soundsReady) return false;
            for (int i = 0; i < sounds.Length; i++)
            {
                var sound = sounds[i];
                if (sound == null || sound.name != name) continue;
                id = EventId(sound);
                _ids[name] = id;
                return true;
            }
            return false;
        }

        internal static Guid EventId(Sound sound)
        {
            // EventReference begins with the FMOD GUID.
            var field = IL2CPP.GetIl2CppField(Il2CppClassPointerStore<Sound>.NativeClassPtr, "soundEvent");
            if (field == IntPtr.Zero) throw new MissingFieldException("Sound.soundEvent");
            int offset = (int)IL2CPP.il2cpp_field_get_offset(field);
            var bytes = new byte[16];
            Marshal.Copy(sound.Pointer + offset, bytes, 0, bytes.Length);
            return new Guid(bytes);
        }

        internal static int Find(Guid id, out IntPtr description) =>
            FMOD_Studio_System_GetEventByID(Il2CppFMODUnity.RuntimeManager.StudioSystem.handle, ref id, out description);

        internal static int Create(IntPtr description, out IntPtr instance) =>
            FMOD_Studio_EventDescription_CreateInstance(description, out instance);

        internal static int HasParameter(IntPtr description, string name, out bool found)
        {
            found = false;
            int result = FMOD_Studio_EventDescription_GetParameterDescriptionCount(description, out int count);
            if (result != 0) return result;
            for (int i = 0; i < count; i++)
            {
                result = FMOD_Studio_EventDescription_GetParameterDescriptionByIndex(description, i, out var parameter);
                if (result != 0) return result;
                if (Marshal.PtrToStringAnsi(parameter.Name) != name) continue;
                found = true;
                break;
            }
            return 0;
        }
    }
}
