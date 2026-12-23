using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Hooks;
using IronBlightMP.Sync;
using static IronBlightMP.Sync.FmodSound;

namespace IronBlightMP.Debugging
{
    internal static partial class AiTest
    {
        private static Dictionary<string, object> CmdPlayerSounds(Args args)
        {
            if (args.Has("play")) PlayerSoundDetours.BenchSound(args.ReqStr("play"), stop: false);
            if (args.Has("stop")) PlayerSoundDetours.BenchSound(args.ReqStr("stop"), stop: true);
            return PlayerSoundSync.Bench();
        }

        private static Dictionary<string, object> CmdSoundInfo(Args args)
        {
            string part = args.Str("name", null);
            var am = AudioManager.instance;
            if (am == null) throw new InvalidOperationException("No AudioManager");
            var rows = new List<object>();
            var groups = new (string Name, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Sound> List)[]
            {
                ("player", am.playerSounds), ("npc", am.npcSounds), ("equipment", am.equipmentSounds), ("environment", am.environmentSounds),
                ("ambience", am.ambienceSounds), ("music", am.musicSounds), ("ui", am.uiSounds), ("event", am.eventSounds),
            };
            foreach (var g in groups)
                for (int i = 0; g.List != null && i < g.List.Length; i++)
                {
                    var s = g.List[i];
                    if (s == null || part != null && (s.name ?? "").IndexOf(part, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    int rc = Find(EventId(s), out var d);
                    if (rc != 0) { rows.Add($"{g.Name}|{s.name}|error {rc}"); continue; }
                    FMOD_Studio_EventDescription_Is3D(d, out int is3D);
                    FMOD_Studio_EventDescription_IsOneshot(d, out int oneshot);
                    FMOD_Studio_EventDescription_GetLength(d, out int ms);
                    FMOD_Studio_EventDescription_GetMinMaxDistance(d, out float min, out float max);
                    FMOD_Studio_EventDescription_GetInstanceCount(d, out int count);
                    rows.Add($"{g.Name}|{s.name}|{(is3D != 0 ? "3D" : "2D")}|{(oneshot != 0 ? "oneshot" : "loop")}|{ms}ms|{min:F0}-{max:F0}|x{count}");
                }
            return new Dictionary<string, object> { ["sounds"] = rows };
        }
    }
}
