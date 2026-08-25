using Il2CppSteamworks;
using MelonLoader;

// Steam integration probe (docs/coop-sync-design.md §4). The game already initializes Facepunch
// Steamworks (AppID 4001350); this confirms we can CALL it from our interop code — the prerequisite
// for the whole Steam P2P transport. If SteamClient reports valid + our SteamId/name, we're clear to
// build lobbies + SteamNetworkingSockets relay on top.

namespace IronBlightMP.Net
{
    internal static class SteamProbe
    {
        public static void Log()
        {
            try
            {
                bool valid = SteamClient.IsValid;
                if (!valid) { MelonLogger.Warning("[steam] SteamClient.IsValid == false — Steam not initialized for us"); return; }

                var id = SteamClient.SteamId;
                string name = SteamClient.Name;
                MelonLogger.Msg($"[steam] OK — name='{name}' steamId={id.Value} appId={SteamClient.AppId.Value}");
            }
            catch (System.Exception e)
            {
                MelonLogger.Warning("[steam] probe threw (can't reach Facepunch from interop?): " + e);
            }
        }
    }
}
