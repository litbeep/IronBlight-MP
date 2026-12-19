using System;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Debugging
{
    /// <summary>
    /// Frame-rate cap for background test instances (IBMP_FPS_CAP=<fps> at start, `fpscap n` from the AI test server
    /// while running, 0 = off). With no variable and no command nothing here runs, so normal play is untouched.
    /// The cap is held in <see cref="Cap"/> (not in the process environment) and applied every frame, because the game
    /// applies its own saved FPS limit / vsync again whenever its options load. We write Unity's runtime values only:
    /// the game's option setters and settings files are never touched, so nothing capped is ever saved. Turning the cap
    /// off puts back the values found when it was first applied.
    /// </summary>
    internal static class BenchThrottle
    {
        internal static int Cap { get; private set; }
        private static bool _envRead, _applied;
        private static int _origTarget, _origVsync;

        internal static void Set(int fps)
        {
            _envRead = true;
            Cap = fps < 0 ? 0 : fps;
        }

        internal static void Tick()
        {
            if (!_envRead)
            {
                _envRead = true;
                if (int.TryParse(Environment.GetEnvironmentVariable("IBMP_FPS_CAP"), out int n) && n > 0)
                {
                    Cap = n;
                    MelonLogger.Msg($"[bench] frame rate capped at {n} fps (IBMP_FPS_CAP)");
                }
            }
            if (Cap <= 0)
            {
                if (_applied)
                {
                    _applied = false;
                    QualitySettings.vSyncCount = _origVsync;
                    Application.targetFrameRate = _origTarget;
                    MelonLogger.Msg($"[bench] frame cap off (target {_origTarget}, vsync {_origVsync})");
                }
                return;
            }
            if (!_applied)
            {
                _applied = true;
                _origTarget = Application.targetFrameRate; _origVsync = QualitySettings.vSyncCount;
            }
            if (QualitySettings.vSyncCount != 0) QualitySettings.vSyncCount = 0;
            if (Application.targetFrameRate != Cap) Application.targetFrameRate = Cap;
        }
    }
}
