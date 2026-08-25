using MelonLoader;
using IronBlightMP;

[assembly: MelonInfo(typeof(ModEntry), "IronBlight-MP", "0.1.0", "litbeep")]
[assembly: MelonGame("Ronesans Interactive", "Iron Blight")]

namespace IronBlightMP;

/// <summary>
/// MelonLoader entry point. Milestone 1: prove the mod loads and can reach the game's
/// own IL2CPP types (interop works). Real co-op systems get wired in from here later
/// per docs/coop-sync-design.md.
/// </summary>
public class ModEntry : MelonMod
{
    public override void OnInitializeMelon()
    {
        LoggerInstance.Msg("========================================");
        LoggerInstance.Msg("  IronBlight-MP loaded — co-op groundwork online.");
        LoggerInstance.Msg("========================================");
    }

    public override void OnSceneWasInitialized(int buildIndex, string sceneName)
    {
        LoggerInstance.Msg($"Scene initialized: '{sceneName}' (build {buildIndex})");

        // Interop probe: touch a real game singleton to confirm we can read game state.
        try
        {
            var player = Il2Cpp.Player.instance;
            if (player != null)
                LoggerInstance.Msg($"  interop OK — Player.instance found, health={player.health}");
            else
                LoggerInstance.Msg("  interop OK — no Player yet (likely a menu scene).");
        }
        catch (System.Exception e)
        {
            LoggerInstance.Warning("  interop probe threw: " + e);
        }
    }
}
