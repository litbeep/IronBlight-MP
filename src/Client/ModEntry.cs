using MelonLoader;
using IronBlightMP;
using IronBlightMP.Net;
using IronBlightMP.Sync;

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
    private bool _autoLoad;      // IBMP_AUTOLOAD=1 → auto-Continue into the latest save
    private bool _autoLoadDone;

    public override void OnInitializeMelon()
    {
        LoggerInstance.Msg("========================================");
        LoggerInstance.Msg("  IronBlight-MP loaded — co-op groundwork online.");
        LoggerInstance.Msg("========================================");

        // Keep updating (and pumping the network) when the window isn't focused. Unity
        // otherwise throttles/pauses a background window to a crawl, which stalls LiteNetLib
        // polling and breaks connections whenever the other instance has focus. Essential
        // for local two-instance testing and for real co-op (you tab away, peers keep syncing).
        KeepRunningInBackground();
    }

    private static void KeepRunningInBackground()
    {
        UnityEngine.Application.runInBackground = true;
    }

    // Runs after all melons init & Harmony patches are applied — report what we hooked.
    public override void OnLateInitializeMelon()
    {
        int n = 0;
        foreach (var m in HarmonyInstance.GetPatchedMethods())
        {
            LoggerInstance.Msg($"  Harmony patched: {m.DeclaringType?.Name}.{m.Name}");
            n++;
        }
        LoggerInstance.Msg($"Harmony sanity: {n} game method(s) patched by IronBlight-MP.");

        // Networking mode is chosen by environment variables so we can launch two
        // instances in different roles without any in-game UI (temporary — a real
        // join flow / Steam invite replaces this later):
        //   IBMP_MODE = host | client | loopback | off   (default: loopback)
        //   IBMP_HOST = <address to connect to>          (client mode; default 127.0.0.1)
        //   IBMP_PORT = <port>                           (default 47600)
        string mode = (System.Environment.GetEnvironmentVariable("IBMP_MODE") ?? "loopback").ToLowerInvariant();
        string host = System.Environment.GetEnvironmentVariable("IBMP_HOST") ?? "127.0.0.1";
        int port = int.TryParse(System.Environment.GetEnvironmentVariable("IBMP_PORT"), out int p) ? p : NetProtocol.DefaultPort;
        LoggerInstance.Msg($"[net] startup mode='{mode}' host={host} port={port}");

        switch (mode)
        {
            case "host": CoopNet.StartHost(port); break;
            case "client": CoopNet.Connect(host, port); break;
            case "loopback": CoopNet.StartLoopbackSelfTest(port); break;
            case "steamhost": CoopNet.StartSteamHost(); break;
            case "steamclient":
            {
                string sid = System.Environment.GetEnvironmentVariable("IBMP_STEAM_HOST");
                if (ulong.TryParse(sid, out ulong hostId)) CoopNet.ConnectSteam(hostId);
                else LoggerInstance.Warning("[net] IBMP_MODE=steamclient needs IBMP_STEAM_HOST=<steamid64>");
                break;
            }
            case "off": LoggerInstance.Msg("[net] networking disabled (IBMP_MODE=off)"); break;
            default: LoggerInstance.Warning($"[net] unknown IBMP_MODE '{mode}', doing nothing"); break;
        }

        Net.SteamProbe.Log(); // confirm we can call the game's Facepunch Steam from interop

        _autoLoad = System.Environment.GetEnvironmentVariable("IBMP_AUTOLOAD") == "1";
        if (_autoLoad) LoggerInstance.Msg("[autoload] enabled — will Continue into the latest save.");
    }

    // LiteNetLib must be pumped on the main thread every frame; its events (and thus our
    // packet handlers) fire from here, so game interop from handlers is main-thread-safe.
    public override void OnUpdate()
    {
        CoopNet.Poll();
        PlayerSync.Tick();          // broadcast our transform
        PlayerSync.UpdateAvatars(); // interpolate remote avatars
        EnemySync.HostTick();       // host: broadcast enemy transforms
        EnemySync.UpdateMirrors();  // client: interpolate mirrored enemies
        Sync.ReviveSystem.Tick();   // hold-to-revive a downed teammate
        Sync.DownedState.Tick();    // both-down: fade + reload last autosave
        Sync.PlayerModelProbe.Tick(); // live hierarchy & model probe (IBMP_PROBE=1)
        Sync.MuzzleProbe.Tick();      // muzzle VFX & audio probe (IBMP_MUZZLE_PROBE=1)
        Debugging.DebugHotkeys.Tick(); // dev hotkeys (IBMP_DEBUG=1)
        Debugging.DebugMenu.Tick();    // F1 in-game debug menu
        TryAutoLoad();
    }

    private void TryAutoLoad()
    {
        if (!_autoLoad || _autoLoadDone) return;
        try
        {
            var menu = Il2Cpp.MainMenu.instance;
            if (menu != null)
            {
                if (Il2Cpp.SaveSystem.IsThereSave())
                {
                    LoggerInstance.Msg("[autoload] MainMenu ready + save present — triggering Continue…");
                    menu.OnContinue(false); // false = keep latest save slot (resume most recent)
                    _autoLoadDone = true;
                }
                else
                {
                    LoggerInstance.Msg("[autoload] MainMenu ready, no save found — triggering NewGame…");
                    menu.OnNewGame();
                    _autoLoadDone = true;
                }
            }
        }
        catch (System.Exception e)
        {
            LoggerInstance.Warning("[autoload] failed: " + e);
            _autoLoadDone = true; // don't spam
        }
    }

    public override void OnGUI()
    {
        Sync.ReviveSystem.OnGUI();  // filling-circle revive indicator
        Sync.DownedState.OnGUI();   // both-down fade-to-black (drawn on top)
        Debugging.DebugMenu.OnGUI(); // F1 in-game debug menu (drawn on top)
    }


    public override void OnApplicationQuit()
    {
        CoopNet.Stop();
    }

    public override void OnSceneWasInitialized(int buildIndex, string sceneName)
    {
        KeepRunningInBackground(); // re-assert; the game may reset it on scene loads
        PlayerSync.ClearAvatars(); // drop stale dolls; they respawn from incoming transforms
        Sync.EnemySync.Clear();    // drop stale enemy mirrors; they re-resolve from incoming state
        Sync.DownedState.ResetOnSceneLoad(); // clear downed/game-over state (reloaded save is fresh)
        Sync.WorldSync.NotifySceneLoaded(); // start the "ignore load-restore" grace window
        Sync.SceneSync.NotifyLocalScene(sceneName); // tell the peer which scene we're now in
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
