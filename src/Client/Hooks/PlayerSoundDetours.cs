using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using MelonLoader.NativeUtils;
using UnityEngine;

namespace IronBlightMP.Hooks
{
    internal static unsafe class PlayerSoundDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SoundDel(IntPtr self, IntPtr name, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void VariedDel(IntPtr self, IntPtr name, float pitch, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LocationDel(IntPtr self, IntPtr pos, IntPtr name, float pitch, byte longRange, IntPtr follow, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LocationVolumeDel(IntPtr self, IntPtr pos, IntPtr name, float pitch, float volume, byte longRange, IntPtr follow, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ScopeDel(IntPtr self, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate float LosDel(IntPtr self, Vector3* source, Vector3* destination, IntPtr mi);

        private static readonly SoundDel _play = Play, _stop = Stop;
        private static readonly VariedDel _varied = PlayVaried;
        private static readonly LocationDel _location = PlayLocation;
        private static readonly LocationVolumeDel _locationVolume = PlayLocationVolume;
        private static readonly ScopeDel _step = Footstep, _vertical = Vertical, _fixed = Fixed;
        private static SoundDel _origPlay, _origStop;
        private static VariedDel _origVaried;
        private static LocationDel _origLocation;
        private static LocationVolumeDel _origLocationVolume;
        private static ScopeDel _origStep, _origVertical, _origFixed;
        private static LosDel _los;
        private static IntPtr _losInfo, _playInfo, _stopInfo;
        private static NativeHook<SoundDel> _playHook, _stopHook;
        private static NativeHook<VariedDel> _variedHook;
        private static NativeHook<LocationDel> _locationHook;
        private static NativeHook<LocationVolumeDel> _locationVolumeHook;
        private static NativeHook<ScopeDel> _stepHook, _verticalHook, _fixedHook;
        private static bool _playDone, _stopDone, _variedDone, _locationDone, _locationVolumeDone, _stepDone, _verticalDone, _fixedDone, _losDone;
        private static int _mainThread, _errors;
        [ThreadStatic] private static bool _footScope;
        private static readonly bool BenchOn = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IBMP_AITEST_PORT"));

        internal static int Errors => _errors;
        internal static bool Ready => _origPlay != null && _origStop != null && _origVaried != null
            && _origLocation != null && _origLocationVolume != null && _origStep != null
            && _origVertical != null && _origFixed != null && _los != null;

        internal static void TryInstall()
        {
            if (Ready || PlayerSoundSync.Disabled && !BenchOn || Player.instance == null || AudioManager.instance == null) return;
            _mainThread = Environment.CurrentManagedThreadId;
            var audio = typeof(AudioManager);
            if (!_playDone) _playDone = Install(audio, "Play", new[] { typeof(string) }, _play, ref _origPlay, ref _playHook, ref _playInfo);
            if (!_stopDone) _stopDone = Install(audio, "Stop", new[] { typeof(string) }, _stop, ref _origStop, ref _stopHook, ref _stopInfo);
            IntPtr unused = IntPtr.Zero;
            if (!_variedDone) _variedDone = Install(audio, "PlayVaried", new[] { typeof(string), typeof(float) }, _varied, ref _origVaried, ref _variedHook, ref unused);
            if (!_locationDone) _locationDone = Install(audio, "PlayAtLocationVaried",
                new[] { typeof(Vector3), typeof(string), typeof(float), typeof(bool), typeof(Transform) },
                _location, ref _origLocation, ref _locationHook, ref unused);
            if (!_locationVolumeDone) _locationVolumeDone = Install(audio, "PlayAtLocationVaried",
                new[] { typeof(Vector3), typeof(string), typeof(float), typeof(float), typeof(bool), typeof(Transform) },
                _locationVolume, ref _origLocationVolume, ref _locationVolumeHook, ref unused);
            if (!_stepDone) _stepDone = Install(typeof(PlayerFootstepPlayer), "PlaySFX", Type.EmptyTypes, _step, ref _origStep, ref _stepHook, ref unused);
            if (!_verticalDone) _verticalDone = Install(typeof(PlayerMovement), "SetVerticalSpeed", Type.EmptyTypes, _vertical, ref _origVertical, ref _verticalHook, ref unused);
            if (!_fixedDone) _fixedDone = Install(typeof(PlayerMovement), "FixedUpdate", Type.EmptyTypes, _fixed, ref _origFixed, ref _fixedHook, ref unused);
            if (!_losDone) _losDone = ResolveLos();
        }

        private static bool Install<T>(Type type, string name, Type[] args, T detour, ref T original, ref NativeHook<T> hook, ref IntPtr info) where T : Delegate
        {
            string label = type.Name + "." + name + "/" + args.Length;
            try
            {
                if (!Resolve(type, name, args, label, out var ptr, out info)) return false;
                if (ptr == IntPtr.Zero) return true;
                original = NativeHooks.Attach(ptr, detour, out hook);
                MelonLogger.Msg($"[native] {label} native detour attached.");
            }
            catch (Exception e) { Warn(label, e); }
            return true;
        }

        // False while the class is not live yet: try again next frame. A missing method gives true and no pointer.
        private static bool Resolve(Type type, string name, Type[] args, string label, out IntPtr ptr, out IntPtr info)
        {
            ptr = info = IntPtr.Zero;
            var method = AccessTools.Method(type, name, args);
            if (method == null)
            {
                MelonLogger.Error($"[native] {label}: method is null (signature changed by a game update?)");
                return true;
            }
            var field = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method)
                ?? throw new MissingFieldException(label);
            ptr = NativeHooks.ResolveNative(method, label);
            info = (IntPtr)field.GetValue(null);
            return ptr != IntPtr.Zero;
        }

        private static bool ResolveLos()
        {
            try
            {
                if (!Resolve(typeof(AudioManager), "CheckLOS", new[] { typeof(Vector3), typeof(Vector3) },
                    "AudioManager.CheckLOS", out var ptr, out _losInfo)) return false;
                if (ptr == IntPtr.Zero) return true;
                _los = Marshal.GetDelegateForFunctionPointer<LosDel>(ptr);
            }
            catch (Exception e) { Warn("CheckLOS", e); }
            return true;
        }

        internal static float Lowpass(Vector3 source, Vector3 destination)
        {
            var audio = AudioManager.instance;
            return _los != null && audio != null ? 1f - Mathf.Clamp01(_los(audio.Pointer, &source, &destination, _losInfo)) : 0f;
        }

        private static bool Capture => Environment.CurrentManagedThreadId == _mainThread && (BenchOn || !PlayerSoundSync.Disabled);

        private static void Play(IntPtr self, IntPtr name, IntPtr mi)
        {
            try
            {
                _origPlay(self, name, mi);
                if (Capture && name != IntPtr.Zero) PlayerSoundSync.OnLocal(IL2CPP.Il2CppStringToManaged(name), 1f, 1f);
            }
            catch (Exception e) { Warn(nameof(Play), e); }
        }

        private static void Stop(IntPtr self, IntPtr name, IntPtr mi)
        {
            try
            {
                _origStop(self, name, mi);
                if (Capture && name != IntPtr.Zero && PlayerSoundSync.CanStop) PlayerSoundSync.OnLocalStop(IL2CPP.Il2CppStringToManaged(name));
            }
            catch (Exception e) { Warn(nameof(Stop), e); }
        }

        private static void PlayVaried(IntPtr self, IntPtr name, float pitch, IntPtr mi)
        {
            try
            {
                _origVaried(self, name, pitch, mi);
                if (Capture && name != IntPtr.Zero) PlayerSoundSync.OnLocal(IL2CPP.Il2CppStringToManaged(name), pitch, 1f);
            }
            catch (Exception e) { Warn(nameof(PlayVaried), e); }
        }

        private static void PlayLocation(IntPtr self, IntPtr pos, IntPtr name, float pitch, byte longRange, IntPtr follow, IntPtr mi)
        {
            try
            {
                _origLocation(self, pos, name, pitch, longRange, follow, mi);
                if (_footScope && Capture && name != IntPtr.Zero)
                    PlayerSoundSync.OnLocal(IL2CPP.Il2CppStringToManaged(name), pitch, 1f, feetOnly: true);
            }
            catch (Exception e) { Warn(nameof(PlayLocation), e); }
        }

        private static void PlayLocationVolume(IntPtr self, IntPtr pos, IntPtr name, float pitch, float volume, byte longRange, IntPtr follow, IntPtr mi)
        {
            try
            {
                _origLocationVolume(self, pos, name, pitch, volume, longRange, follow, mi);
                if (_footScope && Capture && name != IntPtr.Zero)
                    PlayerSoundSync.OnLocal(IL2CPP.Il2CppStringToManaged(name), pitch, volume, feetOnly: true);
            }
            catch (Exception e) { Warn(nameof(PlayLocationVolume), e); }
        }

        private static void Footstep(IntPtr self, IntPtr mi) => RunScope(_origStep, self, mi, nameof(Footstep));
        private static void Vertical(IntPtr self, IntPtr mi) => RunScope(_origVertical, self, mi, nameof(Vertical));
        private static void Fixed(IntPtr self, IntPtr mi) => RunScope(_origFixed, self, mi, nameof(Fixed));

        private static void RunScope(ScopeDel original, IntPtr self, IntPtr mi, string label)
        {
            bool capture = Capture;
            bool previous = _footScope;
            try
            {
                if (capture) _footScope = true;
                original(self, mi);
            }
            catch (Exception e) { Warn(label, e); }
            finally { if (capture) _footScope = previous; }
        }

        internal static void BenchSound(string name, bool stop)
        {
            var audio = AudioManager.instance;
            if (audio == null || (stop ? _origStop : _origPlay) == null)
                throw new InvalidOperationException("Player sound hook unavailable.");
            var nativeName = IL2CPP.ManagedStringToIl2Cpp(name);
            if (stop) Stop(audio.Pointer, nativeName, _stopInfo);
            else Play(audio.Pointer, nativeName, _playInfo);
        }

        private static void Warn(string action, Exception e)
        {
            if (System.Threading.Interlocked.Increment(ref _errors) > 5) return;
            try { MelonLogger.Warning($"[player sound] {action}: {e.Message}"); }
            catch (Exception) { }
        }
    }
}
