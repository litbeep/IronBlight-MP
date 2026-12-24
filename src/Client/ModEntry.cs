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

        if (System.Environment.GetEnvironmentVariable("IBMP_NO_PATCH") == "1")
        {
            HarmonyInstance.UnpatchSelf();
            LoggerInstance.Msg("IBMP_NO_PATCH=1 — all Harmony patches removed for diagnosis.");
            return;
        }

        // Diagnostic: IBMP_UNPATCH="Type.Method,Type.Method" removes only our patches on those
        // game methods, keeping the rest (incl. MainMenu focus so autoload still works). Bisect aid.
        var unpatch = System.Environment.GetEnvironmentVariable("IBMP_UNPATCH");
        if (!string.IsNullOrEmpty(unpatch))
        {
            bool exceptMainMenu = unpatch == "EXCEPT_MAINMENU";
            bool onlyFocus = unpatch == "ONLY_FOCUS"; // keep only MainMenu.OnApplicationFocus, unpatch the rest
            // KEEP:a.b,c.d  → keep only the listed methods (+ MainMenu.OnApplicationFocus for autoload), unpatch the rest.
            bool keepMode = unpatch.StartsWith("KEEP:");
            var keepSet = keepMode
                ? new System.Collections.Generic.HashSet<string>((unpatch.Substring(5) + ",MainMenu.OnApplicationFocus").Split(','))
                : null;
            var targets = new System.Collections.Generic.HashSet<string>(unpatch.Split(','));
            foreach (var m in new System.Collections.Generic.List<System.Reflection.MethodBase>(HarmonyInstance.GetPatchedMethods()))
            {
                var key = $"{m.DeclaringType?.Name}.{m.Name}";
                bool hit = exceptMainMenu ? (m.DeclaringType?.Name != "MainMenu")
                         : onlyFocus ? (key != "MainMenu.OnApplicationFocus")
                         : keepMode ? !keepSet.Contains(key)
                         : targets.Contains(key);
                if (hit)
                {
                    HarmonyInstance.Unpatch(m, HarmonyLib.HarmonyPatchType.All, HarmonyInstance.Id);
                    LoggerInstance.Msg($"IBMP_UNPATCH — removed our patch on {key}");
                }
            }
        }

        // The curated gameplay input handlers that must be swallowed while the co-op pause menu is open
        // are hooked with native detours (CallbackContext can't be Harmony-patched on 1.01); installed
        // from OnUpdate — see CoopPauseInputBlock.TryInstall.

        // Mode can be forced via IBMP_MODE env / cfg "mode=" (host|client|loopback|steamhost|steamclient|off)
        // for dev, but by DEFAULT the mod is a live Steam host: it opens a friends-only lobby so friends can
        // invite/join at any time with zero config. Accepting an invite switches us to a client (see
        // SteamLobby). If Steam launched us specifically to join a friend (a cold-start connect arg), we
        // default to a passive client instead of hosting.
        //   IBMP_HOST = <address to connect to>          (LiteNet client mode; default 127.0.0.1)
        //   IBMP_PORT = <port>                           (default 47600)
        string defaultMode = "menu";
        string mode = Cfg("MODE", defaultMode).ToLowerInvariant();
        string host = Cfg("HOST", "127.0.0.1");
        int port = int.TryParse(Cfg("PORT", ""), out int p) ? p : NetProtocol.DefaultPort;
        LoggerInstance.Msg($"[net] startup mode='{mode}' host={host} port={port}");

        switch (mode)
        {
            case "menu":
                LoggerInstance.Msg("[net] co-op idle until the Multiplayer menu is used");
                break;
            case "host":
                CoopSession.DevMode = true;
                CoopNet.StartHost(port);
                CoopSession.MarkActiveFromDevMode();
                break;
            case "client":
                CoopSession.DevMode = true;
                CoopNet.Connect(host, port);
                CoopSession.MarkActiveFromDevMode();
                break;
            case "loopback":
                CoopSession.DevMode = true;
                CoopNet.StartLoopbackSelfTest(port);
                CoopSession.MarkActiveFromDevMode();
                break;
            case "steamhost":
                CoopSession.DevMode = true;
                CoopNet.StartSteamHost();
                Net.SteamLobby.CreateHostLobby();
                CoopSession.MarkActiveFromDevMode();
                break;
            case "steamclient":
            {
                CoopSession.DevMode = true;
                string sid = Cfg("STEAM_HOST", "");
                if (ulong.TryParse(sid, out ulong hostId))
                {
                    CoopNet.ConnectSteam(hostId);
                    CoopSession.MarkActiveFromDevMode();
                }
                else LoggerInstance.Warning("[net] steamclient needs steam_host=<steamid64> (IBMP_STEAM_HOST or cfg)");
                break;
            }
            case "off":
                CoopSession.Disabled = true;
                LoggerInstance.Msg("[net] networking disabled (IBMP_MODE=off)");
                break;
            default:
                LoggerInstance.Warning($"[net] unknown IBMP_MODE '{mode}', doing nothing");
                break;
        }

        Net.SteamProbe.Log(); // confirm we can call the game's Facepunch Steam from interop

        // Steam invite / "Join Game" hooks: register in every mode so this process can receive an
        // invite even if it didn't start as a Steam client (the zero-config join path). Host lobby
        // creation happens above in the steamhost case.
        Net.SteamLobby.Init();

        _autoLoad = Cfg("AUTOLOAD", "0") == "1";
        if (_autoLoad) LoggerInstance.Msg("[autoload] enabled — will Continue into the latest save.");

        // Debug menu is a dev tool (reads live game state, enables cheats) — gate it behind the "debug"
        // option (IBMP_DEBUG env or cfg "debug=1"); off by default so shipped players can't open it.
        Debugging.DebugMenu.Enabled = Cfg("DEBUG", "0") == "1";
        LoggerInstance.Msg($"[net] debug menu {(Debugging.DebugMenu.Enabled ? "ENABLED (F1)" : "disabled")}");
    }

    // Config resolution: an IBMP_<KEY> environment variable wins (used by the dev launcher scripts);
    // otherwise fall back to a UserData/IronBlightMP.cfg file of `key = value` lines. The file path lets
    // the game be launched STRAIGHT FROM STEAM (no cmd-wrapper launch options), which is required for the
    // Steam overlay to inject — a wrapper makes Steam track the wrong process and skip the overlay.
    /// <summary>IBMP_CUTSCENE_GATHER (default on): before replaying a teammate's story cutscene, teleport to them.</summary>
    internal static bool CutsceneGather => Cfg("CUTSCENE_GATHER", "1") != "0";

    /// <summary>IBMP_NO_ELEVATOR_SYNC=1: no elevator detour, no elevator packets, no exit rule.</summary>
    internal static bool NoElevatorSync => Cfg("NO_ELEVATOR_SYNC", "0") == "1";

    /// <summary>IBMP_DOLL_MODEL: `player` (default; clone of the first-person body) | `soldier` (enemy prefab).</summary>
    internal static string DollModel => Cfg("DOLL_MODEL", "player").Trim().ToLowerInvariant();

    private static System.Collections.Generic.Dictionary<string, string> _fileCfg;
    private static string Cfg(string key, string def)
    {
        string env = System.Environment.GetEnvironmentVariable("IBMP_" + key);
        if (!string.IsNullOrEmpty(env)) return env;
        if (_fileCfg == null) _fileCfg = LoadFileCfg();
        return _fileCfg.TryGetValue(key.ToLowerInvariant(), out string v) ? v : def;
    }

    private static System.Collections.Generic.Dictionary<string, string> LoadFileCfg()
    {
        var d = new System.Collections.Generic.Dictionary<string, string>();
        try
        {
            string path = System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "IronBlightMP.cfg");
            if (System.IO.File.Exists(path))
            {
                foreach (string raw in System.IO.File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    d[line.Substring(0, eq).Trim().ToLowerInvariant()] = line.Substring(eq + 1).Trim();
                }
                MelonLogger.Msg($"[cfg] loaded {d.Count} setting(s) from {path}");
            }
            else
            {
                MelonLogger.Msg($"[cfg] no config file at {path} (using env vars / defaults)");
            }
        }
        catch (System.Exception e) { MelonLogger.Warning("[cfg] read failed: " + e.Message); }
        return d;
    }

    // LiteNetLib must be pumped on the main thread every frame; its events (and thus our
    // packet handlers) fire from here, so game interop from handlers is main-thread-safe.
    public override void OnLateUpdate()
    {
        if (CoopNet.IsRunning)
        {
            try { PlayerSync.LateGlueRiders(); }
            catch (System.Exception e) { MelonLogger.Warning("[sync] LateGlueRiders: " + e.Message); }
        }
        // After Animator evaluation: player-body dolls re-show the head/arms their clips scale to 0.
        PlayerSync.LateUpdateAvatars();
        Sync.BikePassenger.LateTick();   // on the back of a teammate's bike, which has just moved
        Sync.PeerAudio.Tick();
        Sync.LocalShadowSync.LateTick();
        if (System.Environment.GetEnvironmentVariable("IBMP_MINIMAL") == "1") return;
        // after every Update and the animators: what the host streams is exactly what this frame shows
        EnemySync.HostTick();
        Sync.GibSync.Tick();
        Hooks.GibDetours.RestoreDifficulty();
        Debugging.AiTest.LateTick();   // bench recorder samples the same moment on both peers
        UI.ReviveMeter.LateTick();     // after the camera moved; hides itself outside a session
        UI.DownedScreen.LateTick();    // downed message and call-out marker
        UI.MapPlayers.LateTick();      // teammates on the paper map
    }

    public override void OnUpdate()
    {
        Debugging.BenchThrottle.Tick(); // IBMP_FPS_CAP / `fpscap`: bench-only frame cap (no-op otherwise)
        if (System.Environment.GetEnvironmentVariable("IBMP_NATIVE_TEST") == "1") { Hooks.NativeDetourTest.TryInstall(); Hooks.NativeDetourTest.Tick(); }
        if (System.Environment.GetEnvironmentVariable("IBMP_MINIMAL") == "1") { TryAutoLoad(); return; }
        NativeHooks.Tick();           // may this frame install a native hook? (before the TryInstall calls)
        Hooks.TweenGuard.Tick();      // a throwing animation callback must not stop all the others
        CoopNet.Poll();
        CoopSession.Tick();
        PlayerSync.Tick();            // broadcast our transform
        PlayerSync.UpdateAvatars();   // interpolate remote avatars
        Sync.PickupAbsorb.Tick();     // fly teammate-taken items into their doll
        Sync.InventorySync.UpdateVisuals(UnityEngine.Time.unscaledDeltaTime); // remote 3D inventory visuals
        Sync.FpRigProbe.Tick();
        Sync.WeaponSync.Tick();       // poll + broadcast the equipped weapon (state/flags/attachments)
        Sync.InventorySync.Tick();    // poll + broadcast local 3D inventory when open
        Debugging.DemoInput.Tick();   // IBMP_DEMO_INPUT=1: scripted real-input harness (dev)
        Sync.LocalShadowSync.Tick();  // invisible shadow-caster body so you see your OWN shadow
        PlayerSync.PruneDisconnected(); // drop avatars of peers who left/crashed (+ "left" notice)
        if (System.Environment.GetEnvironmentVariable("IBMP_NO_FLASHLIGHT") != "1")
            Sync.FlashlightSync.Tick();   // broadcast local flashlight on/off + flicker; drive remote doll beams
        Sync.NPC_Update_Patch.HostRetargetTick(); // host: re-assert co-op targets + ranged stall fallback (was an NPC.Update postfix)
        Hooks.KillZoneDetours.TryInstall(); // native detour on the kill-all-zombies routine; before a mirrored soldier can spawn
        Hooks.DropDetours.TryInstall();
        Hooks.BikeDetours.TryInstall();   // native detour on BicycleMovement.HopOnBike (bike ownership)
        Hooks.BikeChaseDetours.TryInstall(); // native detour on NPC.GetAgentSpeed (speed-up against a rider, per target)
        Hooks.TankDetours.TryInstall();
        Hooks.NoiseDetours.TryInstall();  // native detours: every noise an enemy can hear, and the bush and debris sounds behind some of it
        Hooks.PlayerSoundDetours.TryInstall();
        Sync.PlayerSoundSync.Tick();
        EnemySync.UpdateMirrors();  // client: interpolate mirrored enemies
        Sync.ReviveSystem.Tick();   // hold-to-revive a downed teammate
        Sync.DownedState.Tick();    // both-down: fade + reload last autosave
        Hooks.SaveDetours.TryInstall(); // native detours: SaveSystem.SaveGame/GetSlotPath/..., MainMenu.OnContinue (save sync)
        Hooks.MenuDetours.TryInstall(); // native detour: MainMenu.OnMainMenu (quit-to-menu -> lobby return)
        Hooks.CassetteDetours.TryInstall(); // native detour: Player.UseCassette (tape-recorder save -> host save)
        Hooks.FullBagDetours.TryInstall();  // native detour: PlayerInventory.CanAddItem (full bag still takes an owned gun as ammo)
        Hooks.CureDetours.TryInstall();    // native detour: share live cure ownership with the ending
        Hooks.EndingDetours.TryInstall();  // native detour: MultipleEndingObjectManager.ActivateObjects (one playtime for the ending)
        Hooks.PressureDetours.TryInstall(); // native detour: PressurePuzzleLock.ResetPuzzle (the host decides)
        Sync.SaveSync.Tick();       // co-op save mirroring + coordinated load state machine
        Sync.DifficultySync.Tick(); // host: 1 Hz diff/mod broadcast; client: mirror files + enforce Player flags
        Sync.PlaytimeSync.Tick();   // host: 5 s playtime broadcast
        UI.MainMenuButton.Tick();
        UI.LobbyMenu.Tick();
        Sync.GunHandler_TryShoot_Sync.LocalShotTick();  // detect local shots by polling shotCount (was a TryShoot postfix)
        Sync.ImpactSync.Tick();                         // capture game-spawned bullet impacts right after LocalShotTick
        Sync.CutsceneSync.Tick();         // finish a deferred cutscene PLAY on a just-activated manager
        Sync.SceneSync.Tick();            // host: 3 s authoritative-scene heartbeat
        Sync.WorldSync.Tick();            // broadcast puzzle-lock unlocks (was a TryUnlock postfix)
        Sync.PressureSync.Tick();         // host: pressure puzzle gauge, reset, solve
        Sync.PunchCardSync.Tick();
        Sync.TriggerSync.Tick();          // delayed entries of the teammate's event triggers
        Sync.TreeFall.Tick();             // the tree in Prasnova stays up
        Sync.EnemyGroupSync.Tick();
        Sync.BreakableSync.Tick();
        Sync.ElevatorSync.Tick();         // elevator moves, state sync, exit rule
        Sync.JournalSync.Tick();          // journal pages -> shared + notice
        Sync.MapSync.Tick();              // explored map -> shared
        Sync.UnlockSync.Tick();           // shared weapon attachments and cures
        Sync.LootZoneSync.Tick();
        Sync.DropSync.Tick();
        Sync.BikeSync.Tick();
        Sync.KillZoneSync.Tick();         // "kill zombies" zones: the host's run
        Sync.SavePointSync.Tick();        // save points the client reached: the host saves
        Sync.ChangeLog.Tick();            // host change log: replay to a rejoined client
        Sync.DebrisSnapshot.Tick();       // host casing/mag snapshot: spawn for a rejoined client
        Sync.VisualHistory.Tick();        // host decal/impact history: replay to a rejoined client
        Sync.KeyItemSync.Tick();          // key/tool pickups -> hide for peers + notice
        Sync.LiveBag.Tick();              // client: record the bag for a rejoin (after this frame's key reports)
        Hooks.FacingDetours.TryInstall();
        Hooks.MeleeDetours.TryInstall();       // native detours on Player.ZombieBite/ZombiePunch (stand-in melee)
        Sync.MeleeProxy.HostTick();            // host: impact timeline for melee on a stand-in
        Hooks.PlayerDamageDetour.TryInstall(); // native detour on Player.TakeDamage (unpatchable via Harmony on 1.01)
        Hooks.EnemyDeathDetours.TryInstall(); // native detour on NPC.AnimateDeath (host announces the death clip, client imposes it)
        Hooks.GibDetours.TryInstall();
        Hooks.CombatDamageDetours.TryInstall(); // native detours on NPC.TakeDamage + DamageableObject.TakeDamage (ditto)
        Hooks.EnemyAiDetours.TryInstall(); // native detours on NPC.UpdateHeadlessTarget/ZombieRanged/CanSeeTarget (ditto)
        Hooks.ElevatorDetours.TryInstall(); // native detour on InteractionObject.StartElevator (elevator sync)
        Hooks.WorldStateDetours.TryInstall(); // native detours on InteractionObject.ToggleDoor/UnlockDoor/SetState (ditto)
        Hooks.CutsceneDetours.TryInstall(); // native detours on CutsceneManager.PlayCutscene/StopCurrentCutscene (bool args)
        Hooks.CoopPauseInputBlock.TryInstall(); // native detours on the CallbackContext input handlers (ditto)
        Hooks.Player_DamageHelpers.GodModeTick(); // god-mode fallback if the detour didn't install
        Sync.PlayerModelProbe.Tick(); // live hierarchy & model probe (IBMP_PROBE=1)
        Sync.ImpactProbe.Tick();      // impact FX probe (IBMP_IMPACT_PROBE=1)
        Sync.MuzzleProbe.Tick();      // muzzle VFX & audio probe (IBMP_MUZZLE_PROBE=1)
        Debugging.DebugHotkeys.Tick(); // dev hotkeys (IBMP_DEBUG=1)
        Debugging.DebugMenu.Tick();    // F1 in-game debug menu
        Debugging.AiTest.Tick();       // IBMP_AITEST_PORT: dev-only TCP test command server
        UI.UiProbe.Tick();             // IBMP_UI_PROBE=1: canvas hierarchy dump
        TryAutoLoad();
    }

    private void TryAutoLoad()
    {
        if (!_autoLoad || _autoLoadDone) return;
        if (CoopSession.Active && !Sync.SaveSync.RedirectVerified) return; // wait until co-op save redirect is verified
        if (!Hooks.SaveDetours.Ready && !Sync.SaveSync.Disabled) return; // wait for the OnContinue detour (save sync)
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
        Sync.CoopMessages.OnGUI();  // join/leave notices (top-center, self-expiring)
        Sync.DownedState.OnGUI();   // both-down fade-to-black (drawn on top)
        Sync.SaveSync.OnGUI();      // coordinated-load fade overlay / game-over text
        Debugging.DebugMenu.OnGUI(); // F1 in-game debug menu (drawn on top)
    }


    public override void OnApplicationQuit()
    {
        Debugging.AiTest.Stop();
        CoopNet.Stop();
    }

    public override void OnSceneWasInitialized(int buildIndex, string sceneName)
    {
        KeepRunningInBackground(); // re-assert; the game may reset it on scene loads
        PlayerSync.ClearAvatars(); // drop stale dolls; they respawn from incoming transforms
        Sync.PickupAbsorb.Clear();    // finish in-flight pickup absorbs
        Sync.UnlockSync.OnSceneInitialized();
        Sync.LocalShadowSync.Clear(); // drop the local shadow body; it respawns in the new scene
        Sync.MeleeProxy.ClearAll("scene change");
        Sync.TankSync.Clear();
        Sync.EnemySync.Clear();    // drop stale enemy mirrors; they re-resolve from incoming state
        Sync.DownedState.ResetOnSceneLoad(); // clear downed/game-over state (reloaded save is fresh)
        Sync.WorldSync.NotifySceneLoaded(); // start the "ignore load-restore" grace window
        Sync.ChangeLog.OnWorldReset();      // switches/toggles are back at their defaults
        Sync.WorldSync.OnWorldReset();
        Sync.PressureSync.OnWorldReset();
        Sync.PunchCardSync.OnWorldReset();
        Sync.TriggerSync.OnWorldReset();
        Sync.TreeFall.OnWorldReset();
        Sync.SavePointSync.OnWorldReset();
        Sync.EnemyGroupSync.OnWorldReset();
        Sync.BreakableSync.OnWorldReset();
        Sync.KeyItemSync.OnWorldReset();
        Sync.JournalSync.OnWorldReset();
        Sync.EjectionSync.ClearOnSceneLoad(); // reset casing/magazine object pools
        Sync.ImpactSync.ClearOnSceneLoad();   // reset impact baseline, prefab cache, and object pool
        Sync.RangedFallback.Clear();   // forget per-enemy ranged stall timers
        Sync.SaveSync.OnSceneInitialized(sceneName); // coordinated load: scene is up, start the settle timer
        Sync.SceneSync.NotifyLocalScene(sceneName); // tell the peer which scene we're now in
        Sync.LootZoneSync.OnSceneInitialized();
        Sync.DropSync.OnSceneInitialized();
        Sync.BikeSync.OnSceneInitialized();
        Sync.EnemyLoot.OnSceneInitialized();
        Sync.ElevatorSync.OnSceneInit();            // rebuild the elevator index, arm the exit check
        UI.UiProbe.OnScene(sceneName);
        UI.MainMenuButton.OnScene(sceneName);
        UI.LobbyMenu.OnScene(sceneName);
        LoggerInstance.Msg($"Scene initialized: '{sceneName}' (build {buildIndex})");

        for (int i = 0; i < 32; i++)
        {
            string lName = UnityEngine.LayerMask.LayerToName(i);
            if (!string.IsNullOrEmpty(lName))
            {
                LoggerInstance.Msg($"  [layer] Layer {i} = '{lName}'");
            }
        }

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
