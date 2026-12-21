using HarmonyLib;
using Il2Cpp;
using MelonLoader;

namespace IronBlightMP.Hooks
{
    // Announce the START of a level load to the teammate (SceneSync.OnLocalLevelLoadStart) so both
    // players begin loading at the same moment. Both entry points take only a string → Harmony prefix
    // is safe (no value-type params). OnLoadLevel normally calls LoadSceneAsync; SceneSync dedupes.
    [HarmonyPatch(typeof(MainMenu), nameof(MainMenu.OnLoadLevel))]
    internal static class MainMenu_OnLoadLevel_Announce
    {
        private static void Prefix(string levelName)
        {
            try { Sync.SaveSync.OnLevelExit(levelName); }
            catch (System.Exception e) { MelonLogger.Warning("[save-sync] level-exit save threw: " + e.Message); }
            try { Sync.SceneSync.OnLocalLevelLoadStart(levelName, "OnLoadLevel"); }
            catch (System.Exception e) { MelonLogger.Warning("[scene] OnLoadLevel announce threw: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(MainMenu), nameof(MainMenu.LoadSceneAsync))]
    internal static class MainMenu_LoadSceneAsync_Announce
    {
        private static void Prefix(string sceneName)
        {
            try { Sync.SceneSync.OnLocalLevelLoadStart(sceneName, "LoadSceneAsync"); }
            catch (System.Exception e) { MelonLogger.Warning("[scene] LoadSceneAsync announce threw: " + e.Message); }
        }
    }
}
