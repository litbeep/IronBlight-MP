using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Hooks
{
    /// <summary>
    /// Vanilla bug: LeanTween.update runs every animation in one loop and only then removes the finished ones and calls
    /// their callbacks. One per-frame callback that throws ends that loop in every frame from then on: doors swing again
    /// and again, and the inventory, the tools and the menu fade wait forever for a callback. A second click with a tool
    /// right after it opened a lock does that (docs/game-bugs.md, 6).
    ///
    /// Only fields are read and written here. A hook around the loop is no option: the exception would pass through our
    /// managed frame and end the game. Kill switch: IBMP_NO_TWEEN_GUARD=1.
    /// </summary>
    internal static class TweenGuard
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_TWEEN_GUARD") == "1";
        private static IntPtr _suspect;
        internal static int Cut;   // bench

        /// <summary>Frames since the loop last ran to its end: 0 or 1 is normal. -1 = LeanTween has not run yet.</summary>
        internal static int Behind
        {
            get { int last = LeanTween.frameRendered; return last < 0 ? -1 : Time.frameCount - last; }
        }

        internal static void Tick()
        {
            if (Disabled) return;
            if (Behind < 2) { _suspect = IntPtr.Zero; return; }
            var tween = LeanTween.tween;   // the one the loop stopped at
            if (tween == null || !tween.toggle) return;
            if (tween.Pointer != _suspect) { _suspect = tween.Pointer; return; }   // act when it is still the same one a frame later

            // Without its per-frame callback it runs out as usual and its completion callback still comes.
            bool callback = tween.hasUpdateCallback;
            if (callback) tween.hasUpdateCallback = false;
            else tween.toggle = false;
            if (++Cut <= 20)
                MelonLogger.Warning($"[tween] '{Describe(tween)}' threw in every frame and held up all animations: " + (callback ? "its callback is off" : "stopped"));
        }

        internal static string Describe(LTDescr tween)
        {
            string on = tween.trans != null ? tween.trans.name : "-";
            var d = tween._optional?.onUpdateFloat;
            if (d == null || d.method == IntPtr.Zero) return $"{tween.type} on {on}";
            string type = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(IL2CPP.il2cpp_method_get_class(d.method)));
            return $"{tween.type} on {on}, {type}.{Marshal.PtrToStringAnsi(IL2CPP.il2cpp_method_get_name(d.method))}";
        }
    }
}
