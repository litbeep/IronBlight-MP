using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Il2Cpp;
using MelonLoader;
using MelonLoader.Utils;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.InputSystem;
using IronBlightMP.Hooks;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using InputKey = UnityEngine.InputSystem.Key;
using UnitySceneManager = UnityEngine.SceneManagement.SceneManager;

namespace IronBlightMP.Debugging
{
    /// <summary>
    /// Dev-only loopback TCP command server (IBMP_AITEST_PORT) for deterministic AI and co-op testing.
    /// Runs strictly on the Unity main thread inside Tick(); inert when IBMP_AITEST_PORT is unset.
    /// </summary>
    internal static unsafe partial class AiTest
    {
        private static readonly int Port = ParsePort();
        private const int MaxClientBuffer = 65536;
        private const int EventCapacity = 2000;
        private const float ScanInterval = 1f / 30f;

        private sealed class ClientConn
        {
            public TcpClient Tcp;
            public NetworkStream Stream;
            public byte[] Buf = new byte[4096];
            public int Len;
        }

        private sealed class Args
        {
            private readonly Dictionary<string, string> _kv;
            public Args(Dictionary<string, string> kv) { _kv = kv; }
            public bool Has(string k) => _kv.ContainsKey(k);
            public string Str(string k, string def = null) => _kv.TryGetValue(k, out string v) ? v : def;
            public string ReqStr(string k) => _kv.TryGetValue(k, out string v) && v.Length > 0 ? v : throw new ArgumentException($"missing {k}");

            public bool TryFloat(string k, out float val)
            {
                if (_kv.TryGetValue(k, out string s))
                {
                    if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
                        throw new ArgumentException($"invalid float for {k}: '{s}'");
                    return true;
                }
                val = 0f;
                return false;
            }

            public float Float(string k, float def) => TryFloat(k, out float v) ? v : def;
            public float ReqFloat(string k) => TryFloat(k, out float v) ? v : throw new ArgumentException($"missing {k}");

            public int Int(string k, int def)
            {
                if (!_kv.TryGetValue(k, out string s)) return def;
                if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                    throw new ArgumentException($"invalid int for {k}: '{s}'");
                return v;
            }

            public bool Bool(string k, bool def)
            {
                if (!_kv.TryGetValue(k, out string s)) return def;
                if (s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("on", StringComparison.OrdinalIgnoreCase)) return true;
                if (s == "0" || s.Equals("false", StringComparison.OrdinalIgnoreCase) || s.Equals("off", StringComparison.OrdinalIgnoreCase)) return false;
                throw new ArgumentException($"invalid bool for {k}: '{s}'");
            }

            public bool ReqBool(string k) => _kv.ContainsKey(k) ? Bool(k, false) : throw new ArgumentException($"missing {k}");

            public Vector3 ReqVec3(string k)
            {
                string s = ReqStr(k);
                string[] p = s.Split(',');
                if (p.Length != 3
                    || !float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                    || !float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
                    || !float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                    throw new ArgumentException($"invalid vector for {k}: '{s}' (expected x,y,z)");
                return new Vector3(x, y, z);
            }
        }

        private struct EventRec
        {
            public int Seq, Frame;
            public long T;
            public string Kind, Id, Name;
            public object From, To;
            public bool HasPos;
            public Vector3 Pos;
        }

        private struct NpcSnap
        {
            public string Id, Name, Target;
            public bool Alert, Attack, AttackDoor, InRange, Dead;
            public float Health;
            public Vector3 Pos;
            public int Stamp;
        }

        private struct AvatarSnap { public string Name; public Vector3 Pos; public int Stamp; }

        private struct PrefabEntry
        {
            public string Name, Variant;
            public bool InManagerList;
            public NPC Npc;
        }

        private static TcpListener _listener;
        private static bool _started, _failed;
        private static readonly List<ClientConn> _clients = new List<ClientConn>();
        private static readonly byte[] _rxScratch = new byte[4096];

        private static readonly List<NPC> _npcBuf = new List<NPC>();
        private static readonly List<NPCSpawner> _spawnerBuf = new List<NPCSpawner>();
        private static readonly HashSet<int> _seenIds = new HashSet<int>();
        private static readonly List<Transform> _targetsBuf = new List<Transform>();
        private static readonly List<int> _staleKeys = new List<int>();
        private static readonly HashSet<InputKey> _heldKeys = new HashSet<InputKey>();

        private static readonly EventRec[] _ring = new EventRec[EventCapacity];
        private static int _seq, _eventCount, _scanStamp;
        private static float _lastScanAt = -1f;
        private static string _lastScene;
        private static bool _hasPlayerSnap, _lastPlayerDowned;
        private static float _lastPlayerHealth;
        private static readonly Dictionary<int, NpcSnap> _npcSnaps = new Dictionary<int, NpcSnap>();
        private static readonly Dictionary<int, AvatarSnap> _avatarSnaps = new Dictionary<int, AvatarSnap>();

        private static StreamWriter _traceWriter;
        private static string _traceFile;
        private static float _traceHz = 10f, _traceLastAt = -1f;
        private static int _traceSamples;
        private static readonly HashSet<string> _traceSeenAlive = new HashSet<string>(StringComparer.Ordinal);

        private static PropertyInfo[] _npcFieldProps;
        private static IntPtr _npcTakeDamagePtr, _canSeeTargetPtr, _canSeeTargetInternalPtr;

        private static readonly (string Name, string Usage, Func<Args, Dictionary<string, object>> Handler)[] CommandDefs =
        {
            ("ping", "ping", CmdPing),
            ("state", "state", CmdState),
            ("npcs", "npcs [alive=1] [radius=N]", CmdNpcs),
            ("npc", "npc id=<id|prefix|nearest>", CmdNpc),
            ("prefabs", "prefabs [all=1]", CmdPrefabs),
            ("spawners", "spawners [free=1] [radius=N]", CmdSpawners),
            ("setprefab", "setprefab spawner=<id|prefix|nearest> prefab=<name|variant> [all=1 loads every NPC asset]", CmdSetPrefab),
            ("spawn", "spawn [spawner=<id>] [at=x,y,z] [yaw=deg]", CmdSpawn),
            ("place", "place id=<id> at=x,y,z [yaw=deg]", CmdPlace),
            ("kill", "kill id=<id> | all=1", CmdKill),
            ("damage", "damage id=<id> amount=<N>", CmdDamage),
            ("alert", "alert id=<id>", CmdAlert),
            ("stagger", "stagger id=<id> [pushback=1]  (calls NPC.OnStagger natively)", CmdStagger),
            ("calm", "calm id=<id> | all=1", CmdCalm),
            ("ai", "ai on=0|1  (0 = freeze every enemy while setting up)", CmdAi),
            ("tp", "tp at=x,y,z | npc=<id> dist=N [angle=deg] | spawner=<id> dist=N [angle=deg] [yaw=] [pitch=] [face=<id>] [snap=1]", CmdTp),
            ("points", "points [ref=x,y,z | npc=<id>] [where=indoor|outdoor] [los=clear|blocked] [min=] [max=] [reach=1] [samefloor=1] [npcclear=N] [sort=near|far] [count=5] [seed=1] | describe=x,y,z", CmdPoints),
            ("where", "where", CmdWhere),
            ("look", "look yaw=deg pitch=deg | npc=<id>", CmdLook),
            ("objs", "objs [kind=door|item|key|all] [radius=15]  (InteractionObjects near the player: guid, state, item)", CmdObjs),
            ("lookat", "lookat id=<guid> | at=x,y,z  (aim the camera at that InteractionObject)", CmdLookAt),
            ("rva", "rva  (GameAssembly RVAs of the key-use methods, for IDA)", CmdRva),
            ("elevators", "elevators [offsets=1]  (elevator buttons, cars, floors, doors, ElevatorChildTriggers, player elevator flags)", CmdElevators),
            ("switches", "switches [type=puzzleSwitch|misc] [key=<key>] [radius=N]  (switches and misc toggles: state, objects, timer; sequential puzzle locks)", CmdSwitches),
            ("pressure", "pressure [p=N] [hold=N]  (inspect pressure locks and set pressure or hold locally)", CmdPressure),
            ("punchcard", "punchcard [pickup=1]  (punch card machine: digits, code flag, reset button, cards lying around; pickup = send a late pickup message)", CmdPunchCard),
            ("press", "press key=<key from switches> [n=1] [wake=1]  (wake: activate its parents first; InteractObject natively, the player's own press path)", CmdPress),
            ("unlock", "unlock id=<guid from locks>  (PuzzleLock.TryUnlock with the key it takes)", CmdUnlock),
            ("symdump", "symdump path=<file>  (every game method RVA + field offset, for IDA)", CmdSymDump),
            ("triggers", "triggers [full=1] [name=<part>]  (NPCEventTriggers: key, done, what each entry switches; full = target components and streaming owners)", CmdTriggers),
            ("triggerenter", "triggerenter key=<key from triggers> [wake=1]  (the local player enters it, through the game's OnTriggerEnter)", CmdTriggerEnter),
            ("trigsync", "trigsync  (TriggerSync state: fired keys with age, scheduled entries, fired/received/ignored counters)", a => Sync.TriggerSync.Bench()),
            ("treefall", "treefall  (the tree in Prasnova: entries taken out of its event, fallen, standing, times put back up)", a => Sync.TreeFall.Bench()),
            ("quips", "quips  (every line this player said, and the ones after a kill left out because a teammate made it)", a => Sync.KillQuips.Bench()),
            ("breakables", "breakables [name=<part>] [all=1]  (doors, planks, ... that are not enemies: health, broken, awake)", CmdBreakables),
            ("breakhit", "breakhit key=<guid|key> [amount=10] [n=1] [random=1]  (the game's TakeDamage, n pellets in one frame)", CmdBreakHit),
            ("breakwake", "breakwake key=<guid|key> on=0|1  (switch its area on or off, as streaming does)", CmdBreakWake),
            ("doorattack", "doorattack id=<npc> key=<guid|key>  (this machine's copy of the enemy hits the door, from its animation event)", CmdDoorAttack),
            ("breaksync", "breaksync  (BreakableSync counters, touched and pending)", a => { var r = Sync.BreakableSync.Bench(); int n = 0; foreach (var d in SceneAll<DamageableObject>()) if (d.objectToDestroy != null && !d.isCritter && d.npc == null && d.GetComponentInParent<NPC>(true) == null && d.GetComponentInParent<Bird>(true) == null && Sync.BreakableSync.KeyOf(d) == null) n++; r["unmapped"] = n; return r; }),
            ("census", "census  (stateful objects in this scene that the mod has no hook on: triggers, puzzles, breakables)", CmdCensus),
            ("elevator", "elevator [power=0|1] [press=1]  (elevator sync bench: lights on/off, press the first button natively; returns ElevatorSync state)", CmdElevator),
            ("savegame", "savegame [trigger=0|1]  (SaveSystem.SaveGame through the detour, as the game would)", a => new Dictionary<string, object> { ["called"] = SaveDetours.CallSaveGame(a.Bool("trigger", false)) }),
            ("loadsave", "loadsave  (host: load the latest save again, as the death menu does; the client follows)", a => new Dictionary<string, object> { ["called"] = SaveDetours.CallOnContinue(true, viaDetour: true) }),
            ("lastinv", "lastinv [call=1] [slot=N]  (MainMenu.lastLevelName / slotToLoad (slot= sets it); call=1 runs Player.LoadLastSceneInventory())", a => { var r = new Dictionary<string, object>(); try { r["lastLevelName"] = MainMenu.instance?.lastLevelName; if (a.Has("slot")) MainMenu.instance.slotToLoad = a.Int("slot", -1); r["slotToLoad"] = MainMenu.instance?.slotToLoad; r["latestPath"] = SaveSystem.GetLatestValidSavePath(); } catch (Exception e) { r["lastLevelName"] = "err " + e.Message; } if (a.Bool("call", false)) { Player.instance.LoadLastSceneInventory(); r["called"] = true; } return r; }),
            ("keyvis", "keyvis  (Player.collectedKeys and which backpack key objects are shown; refresh=1 calls Player.SetKeys first)", CmdKeyVis),
            ("locks", "locks [radius=500]  (PuzzleLocks: guid, pos, unlocked, key types)", CmdLocks),
            ("keystate", "keystate  (PuzzleKeyHandler: currentLock, currentKeyType, isPreventUse, key usage table)", CmdKeyState),
            ("usekey", "usekey type=<KeyType int>  (sets currentKeyType, calls PuzzleKeyHandler.TryUnlockForward)", CmdUseKey),
            ("tweens", "tweens [list=1]  (the game's animation library: frames its loop is behind, slots in use, what TweenGuard cut, inventory open)", CmdTweens),
            ("toolhand", "toolhand [type=<KeyType int>] [lock=<guid>]  (type: take that tool in hand, with the inventory open; lock: does it move the player, and where to)", CmdToolHand),
            ("journal", "journal  (owned journal pages, index, open state, pending)", a => IronBlightMP.Sync.JournalSync.BenchJournal()),
            ("mapfog", "mapfog  (MapSync counters and the explored map areas)", a => IronBlightMP.Sync.MapSync.Bench()),
            ("mapinfo", "mapinfo  (floors, cameras and icons of the level's map)", CmdMapInfo),
            ("mapplayers", "mapplayers  (teammate icons on the map)", a => IronBlightMP.UI.MapPlayers.Bench()),
            ("doors", "doors [name=<part>]  (every door, sleeping ones too: awake, started, open, locked, yaw)", CmdDoors),
            ("doorlocks", "doorlocks  (every PuzzleLock, sleeping ones too: unlocked, its door, what onUnlock calls)", CmdDoorLocks),
            ("areawake", "areawake key=<key from doors or doorlocks> on=0|1  (switch the area around it off or on, as streaming does)", CmdAreaWake),
            ("lootzones", "lootzones [pool=1]  (random loot zones and the items they made; pool = the prefabs they can roll)", CmdLootZones),
            ("lootzoneenter", "lootzoneenter name=<zone> [health=N] [item=<prefab>]  (the local player enters it; item = also spawn that one, a well-stocked player rolls nothing)", CmdLootZoneEnter),
            ("lootzoneset", "lootzoneset name=<zone> | all=1 on=0|1  (toggle zones)", CmdLootZoneSet),
            ("lootzoneroll", "lootzoneroll health=N  (override roll health for physics entries, -1 to clear)", CmdLootZoneRoll),
            ("drops", "drops [id=<npc>] [dead=1]  (the loot enemies carry or dropped, and every runtime item)", CmdDrops),
            ("bikes", "bikes [tree=1]  (every bicycle, the local rider; tree = prefabs and ride visuals in full)", CmdBikes),
            ("bikeoff", "bikeoff  (get off through the game's own HopOffBike; get on with take id=<bike guid>)", CmdBikeOff),
            ("bikeride", "bikeride [v=-1..1] [h=-1..1] [speed=N] [yaw=deg]  (pedal and steer input, held until changed)", CmdBikeRide),
            ("seatrec", "seatrec [on=1]  (passenger: record the seat frame by frame; without on=1 stop and report how even the speed was)", CmdSeatRec),
            ("bikecam", "bikecam deg=<0..360> [dist=2.6] [up=0.4] | off=1  (rider: watch the own bike from outside, 0 = from the front)", CmdBikeCam),
            ("rayhits", "rayhits [dist=8]  (every collider in the line of sight, triggers too, and the masks of the scan and the gun)", CmdRayHits),
            ("bitten", "bitten on=0|1  (PlayerMovement.isBitten, as the game sets it during a bite)", CmdBitten),
            ("chasespeed", "chasespeed  (host: speed of every living enemy as the game gets it, and with the rider flag off and on)", CmdChaseSpeed),
            ("tanks", "tanks [bias=1]  (tank state and sync counters; bias checks input restoration)", CmdTanks),
            ("failload", "failload  (client: the next coordinated load fails before it leaves the old world)", a => { SaveSync.DebugFailStage = true; return new Dictionary<string, object> { ["armed"] = true }; }),
            ("enemygroups", "enemygroups  (enemy group activation and sync counters)", CmdEnemyGroups),
            ("noises", "noises [saveroom=0|1] [silencer=0|1] [make=radius] [fall=speed] [hunt=0|1]  (recent noise and sync counters)", CmdNoises),
            ("soundinfo", "soundinfo [name=<part>]  (every named sound: 2D or 3D, one-shot, length, range, live instances)", CmdSoundInfo),
            ("playersounds", "playersounds [play=<name>] [stop=<name>]  (player sound sync and doll gestures)", CmdPlayerSounds),
            ("pickuppkt", "pickuppkt guid=<id> [round=N]  (send an ItemPickup packet)", CmdPickupPacket),
            ("myhp", "myhp [v=N]  (set this player's health directly)", CmdMyHp),
            ("bagforget", "bagforget item=<name>  (remove an item from the bag without dropping it)", CmdBagForget),
            ("droppkt", "droppkt guid=<id> item=<prefab>  (announce a drop with this id without making it here)", CmdDropPacket),
            ("dropitem", "dropitem item=<prefab> [ammo=N] [at=x,y,z]  (what every inventory drop ends up calling)", CmdDropItem),
            ("killzones", "killzones [vanilla=1]  (run the game's kill-all before reporting zones and the host's run)", CmdKillZones),
            ("savepoints", "savepoints [area=<guid> on=0|1]  (every save trigger, the save index of this machine's folder and the SavePointSync counters)", CmdSavePoints),
            ("newcampaign", "newcampaign  (host: New Campaign from here, the client is pulled in)", CmdNewCampaign),
            ("unlocks", "unlocks  (owned attachments and cures, world copies, pending and counters)", a => CmdUnlocks()),
            ("unlockwake", "unlockwake id=<guid> on=0|1  (switch the parent of that attachment or cure off or on, as streaming does)", CmdUnlockWake),
            ("endingcures", "endingcures  (the cures the ending would read now, what the save file alone holds, and the ending objects that are on)", CmdEndingCures),
            ("cutscenes", "cutscenes [send=<manager>] [events=1]  (send: only tell the teammate that it plays; every cutscene manager of the level, the game's current one, cameras, cursor)", CmdCutscenes),
            ("endingui", "endingui [press=<button>]  (buttons whose click list switches a cutscene, as the ending choice does; press clicks one)", CmdEndingUi),
            ("unlockgive", "unlockgive kind=1|2 value=<int or enum name>  (grant an attachment or cure locally)", CmdUnlockGive),
            ("playtime", "playtime [v=N]  (set this player's own playtime, then the agreed ending time and the last ending pick)", CmdPlaytime),
            ("changelog", "changelog  (host: logged changes since the last save; client: last replay result)", a => IronBlightMP.Sync.ChangeLog.Bench()),
            ("visuals", "visuals  (host: recorded decal/impact/gib-decal packets by kind; all: active DecalProjectors; client: last replay result)", a => IronBlightMP.Sync.VisualHistory.Bench()),
            ("debris", "debris  (scan of casings/magazines in the scene by kind; client: last snapshot apply result)", a => IronBlightMP.Sync.DebrisSnapshot.Bench()),
            ("livebag", "livebag  (client's live bag: away, world, file, history, the kept copy and the bag as it is now)", a => IronBlightMP.Sync.LiveBag.Bench()),
            ("keyholders", "keyholders  (single-owner key items: host = the registry-built holders table, client = the last table received)", a => IronBlightMP.Sync.KeyItemSync.BenchHolders()),
            ("lockcheck", "lockcheck [id=<guid>]  (the 'X has the Y' notice the aimed object, or that guid, would show; nothing is pushed)", CmdLockCheck),
            ("bag", "bag [max=N]  (backpack items and slot limit; max= changes the limit, a full bag refuses pickups)", CmdBag),
            ("track", "track id=<guid> [seconds=2] | get=1  (sample that object every frame: active, pos, scale, renderer centre, camera)", CmdTrack),
            ("take", "take id=<guid, or the name of an object without one>  (InteractionObject.InteractObject natively on that object: the game's own pickup/use path)", CmdTake),
            ("dormgate", "dormgate open=0|1  (this player's own flag that the Dormitory gate switch was used; the car asks for it, see state.dormGate)", a => { Player.instance.isDormGateOpen = a.Float("open", 1) != 0; return new Dictionary<string, object> { ["open"] = Player.instance.isDormGateOpen }; }),
            ("keypool", "keypool [give=kind:value] [remove=kind:value]  (kind 1 door key | 2 tool | 3 cassette; changes the local owned set as if the game did it, then lists it)", CmdKeyPool),
            ("interact", "interact [id=<guid> | use=1]  (use: as if the use key went down, the next scan does the rest; else Interaction.Interact(); reports what it was aiming at, id= aims at that object first. Real input: demo step=t@use)", CmdInteract),
            ("crouch", "crouch on=0|1", CmdCrouch),
            ("god", "god on=0|1", CmdGod),
            ("netstats", "netstats  (LiteNetLib packet and byte counters since start)", CmdNetStats),
            ("fpscap", "fpscap [n]  (frame-rate cap for this instance; 0 = off; no n = report)", CmdFpsCap),
            ("heal", "heal", CmdHeal),
            ("sick", "sick [on=0|1] [pct=0..1]", CmdSick),
            ("netstop", "netstop  (leave the session, like quitting to menu)", CmdNetStop),
            ("netconnect", "netconnect [host=127.0.0.1] [port=9050]  (client: join again)", CmdNetConnect),
            ("pdmg", "pdmg amount=N [sick=N] [flags=N]  (host: send a PlayerDamage packet to the client; flags 1 die, 2 enemy, 4 clamp)", CmdPdmg),
            ("downed", "downed on=0|1", CmdDowned),
            ("downedprobe", "downedprobe [state=1] [use=1]  (downed hold, doll pose and blood, revive meter; without state=1 also dumps the prompt, badge and decal objects to the log)", CmdDownedProbe),
            ("demo", "demo step=<DemoInput script>", CmdDemo),
            ("key", "key name=<Key> down=0|1", CmdKey),
            ("keys", "keys [release=1]", CmdKeys),
            ("see", "see id=<id>", CmdSee),
            ("gun", "gun [ready=1] [damage=N] [shoot=1]", CmdGun),
            ("gibs", "gibs [mark=1]", CmdGibs),
            ("animspeed", "animspeed id=<id> [v=N]", CmdAnimSpeed),
            ("freeze", "freeze ms=N  (stall this instance's main thread; its network threads keep running)", a => { int ms = (int)a.Float("ms", 1000f); System.Threading.Thread.Sleep(ms); return new Dictionary<string, object> { ["ms"] = ms }; }),
            ("difficulty", "difficulty [v=N]  (this player's flags, 1 easy 2 hardcore; and the host's as last received)", CmdDifficulty),
            ("hp", "hp id=<id> v=N  (host: set health, so an arm burst can leave it alive)", CmdHp),
            ("gibinfo", "gibinfo id=<id>", CmdGibInfo),
            ("aim", "aim id=<id> part=head|larm|rarm|body", CmdAim),
            ("scene", "scene name=<sceneName>", CmdScene),
            ("nofollow", "nofollow on=0|1  (stay in a different scene from the teammate)", CmdNoFollow),
            ("scenes", "scenes  (build-index scene paths)", CmdScenes),
            ("mark", "mark text=\"...\"", CmdMark),
            ("events", "events [since=<seq>] [id=<prefix>] [max=200]", CmdEvents),
            ("trace", "trace on=1 [hz=10] [file=path] | on=0", CmdTrace),
            ("npcdump", "npcdump id=<id>  (structure: animator, rig, renderers, rigidbodies, gib fields)", CmdNpcDump),
            ("parts", "parts id=<id>  (every child transform: active, renderer enabled, rb, position)", CmdParts),
            ("snapobjs", "snapobjs  (remember every live transform id)", CmdSnapObjs),
            ("newobjs", "newobjs [near=x,y,z] [radius=N]  (transforms created since snapobjs)", CmdNewObjs),
            ("rec", "rec on=1 [ids=a,b|all=1] [hz=0] [file=path] | on=0  (per-frame enemy recorder: pose, animator, bones)", CmdRec),
            ("explosives", "explosives [go=<index>]  (list ExplosionPushForce objects; go= triggers Explode())", CmdExplosives),
            ("netsim", "netsim [on=0|1] [min=ms] [max=ms] [loss=pct]  (LiteNetLib receive-side latency/jitter/loss)", CmdNetSim),
            ("corpses", "corpses  (every NPC: dead, DeathAnim, root pose, key bone positions)", CmdCorpses),
            ("killall", "killall  (host: Die(false,true,true) on every living NPC)", CmdKillAll),
            ("fakedeath", "fakedeath id=<id>  (host: NPC.FakeDeath)", CmdFakeDeath),
            ("respawn", "respawn id=<id>  (host: its spawner makes a new one)", CmdRespawn),
            ("adopt", "adopt id=<id> spawner=<id>  (link a half-spawned enemy to its spawner; run on both peers)", CmdAdopt),
            ("friends", "friends  (all-friends-dead triggers and what they switch)", CmdFriends),
            ("nudge", "nudge id=<id> [dycm=] [yaw=]  (move an NPC root)", CmdNudge),
            ("enemystats", "enemystats [reset=1]  (enemy sync counters)", CmdEnemyStats),
            ("emdie", "emdie id=<id> mode=damage|die [amount=N]  (kill, record method)", CmdEmDie),
            ("dbgmenu", "dbgmenu op=dump|menu open=0|1|reset|grant_ammo|refill|grant_weapon|equip_weapon|grant_all|catalog|spawn|break_melee|get_ammo|swing|pickup", CmdDbgMenu),
            ("quitmenu", "quitmenu [save=0|1]  (pause-menu 'Main Menu' as the player: host -> everyone to the lobby; client -> leaves the session at the menu)", a => new Dictionary<string, object> { ["called"] = Hooks.MenuDetours.CallOnMainMenu(a.Bool("save", true), asPlayer: true) }),
            ("coopmenu","coopmenu op=open|close|save|back|start|newgame|slot n=<1..3>|vanillaload|click name=<GameObject>|name text=<teammate>|forcecolor n=<i>|state", CmdCoopMenu),
            ("help", "help", CmdHelp),
        };

        private static readonly Dictionary<string, Func<Args, Dictionary<string, object>>> Commands = BuildCommands();

        private static Dictionary<string, Func<Args, Dictionary<string, object>>> BuildCommands()
        {
            var d = new Dictionary<string, Func<Args, Dictionary<string, object>>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < CommandDefs.Length; i++) d[CommandDefs[i].Name] = CommandDefs[i].Handler;
            return d;
        }

        private static int ParsePort()
        {
            string s = Environment.GetEnvironmentVariable("IBMP_AITEST_PORT");
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p >= 1 && p <= 65535 ? p : 0;
        }

        // ---- Lifecycle & TCP pump --------------------------------------------------------------

        public static void Tick()
        {
            if (Port == 0 || _failed) return;
            try
            {
                if (!_started)
                {
                    _started = true;
                    try
                    {
                        _listener = new TcpListener(IPAddress.Loopback, Port);
                        _listener.Start();
                        MelonLogger.Msg($"[aitest] listening on 127.0.0.1:{Port}");
                    }
                    catch (Exception e)
                    {
                        _failed = true;
                        _listener = null;
                        MelonLogger.Error($"[aitest] failed to bind 127.0.0.1:{Port}: {e.Message}");
                        return;
                    }
                }

                DemoInput.ReleaseTick();

                while (_listener != null && _listener.Pending())
                {
                    var tc = _listener.AcceptTcpClient();
                    tc.NoDelay = true;
                    tc.SendTimeout = 1000;
                    _clients.Add(new ClientConn { Tcp = tc, Stream = tc.GetStream() });
                }

                for (int i = _clients.Count - 1; i >= 0; i--) PumpClient(i);
                ScanEvents();
                TickTrace();
                TickTrack();
            }
            catch (Exception e) { MelonLogger.Warning("[aitest] tick error: " + e.Message); }
        }

        public static void LateTick()
        {
            if (_listener != null && UnityEngine.Time.unscaledDeltaTime > 2f) MelonLoader.MelonLogger.Msg($"[aitest] main thread stalled {UnityEngine.Time.unscaledDeltaTime:0.0}s");
            if (Port == 0 || _failed) return;
            try { EnemyRec.Tick(); BikeCamTick(); Sync.PlayerSync.SeatGauge(); }
            catch (Exception e) { MelonLogger.Warning("[aitest] rec tick error: " + e.Message); }
        }

        public static void Stop()
        {
            if (Port == 0) return;
            try { CloseTrace(); } catch { }
            try { EnemyRec.Stop(); } catch { }
            try { ReleaseAllHeldKeys(); } catch { }
            for (int i = _clients.Count - 1; i >= 0; i--) DropClient(i);
            try { _listener?.Stop(); } catch { }
            _listener = null;
        }

        private static void PumpClient(int idx)
        {
            var c = _clients[idx];
            try
            {
                if (!c.Tcp.Connected || (c.Tcp.Client.Poll(0, SelectMode.SelectRead) && c.Tcp.Available == 0))
                {
                    DropClient(idx);
                    return;
                }

                while (c.Tcp.Available > 0)
                {
                    int n = c.Stream.Read(_rxScratch, 0, _rxScratch.Length);
                    if (n <= 0 || c.Len + n > MaxClientBuffer) { DropClient(idx); return; }
                    if (c.Len + n > c.Buf.Length)
                        Array.Resize(ref c.Buf, Math.Min(MaxClientBuffer, Math.Max(c.Buf.Length * 2, c.Len + n)));
                    Buffer.BlockCopy(_rxScratch, 0, c.Buf, c.Len, n);
                    c.Len += n;
                }

                while (c.Len > 0)
                {
                    int nl = Array.IndexOf(c.Buf, (byte)'\n', 0, c.Len);
                    if (nl < 0) break;
                    int lineLen = nl > 0 && c.Buf[nl - 1] == (byte)'\r' ? nl - 1 : nl;
                    string line = Encoding.UTF8.GetString(c.Buf, 0, lineLen);
                    int rem = c.Len - (nl + 1);
                    if (rem > 0) Buffer.BlockCopy(c.Buf, nl + 1, c.Buf, 0, rem);
                    c.Len = rem;

                    byte[] payload = Encoding.UTF8.GetBytes(ExecuteLine(line) + "\n");
                    c.Stream.Write(payload, 0, payload.Length);
                    c.Stream.Flush();
                }
            }
            catch { DropClient(idx); }
        }

        private static void DropClient(int idx)
        {
            var c = _clients[idx];
            _clients.RemoveAt(idx);
            try { c.Stream?.Close(); } catch { }
            try { c.Tcp?.Close(); } catch { }
        }

        // ---- Line parser & dispatch ------------------------------------------------------------

        private static string ExecuteLine(string line)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int frame = Time.frameCount;
            try
            {
                ParseLine(line, out string cmd, out Args args);
                if (!Commands.TryGetValue(cmd, out var handler))
                    throw new ArgumentException($"unknown command '{cmd}'");
                var body = handler(args) ?? new Dictionary<string, object>();
                var reply = new Dictionary<string, object>(body.Count + 3) { ["ok"] = true, ["t"] = nowMs, ["frame"] = frame };
                foreach (var kv in body) reply[kv.Key] = kv.Value;
                return JsonSerializer.Serialize(reply);
            }
            catch (Exception e)
            {
                return JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = false, ["error"] = e.Message, ["t"] = nowMs, ["frame"] = frame });
            }
        }

        private static void ParseLine(string line, out string cmd, out Args args)
        {
            int i = 0, len = line != null ? line.Length : 0;
            while (i < len && char.IsWhiteSpace(line[i])) i++;
            if (i >= len) throw new ArgumentException("empty command");
            int cmdStart = i;
            while (i < len && !char.IsWhiteSpace(line[i])) i++;
            cmd = line.Substring(cmdStart, i - cmdStart).ToLowerInvariant();

            var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (i < len)
            {
                while (i < len && char.IsWhiteSpace(line[i])) i++;
                if (i >= len) break;
                int ks = i;
                while (i < len && line[i] != '=' && !char.IsWhiteSpace(line[i])) i++;
                if (i >= len || line[i] != '=' || i == ks)
                    throw new ArgumentException($"expected key=value near '{line.Substring(ks)}'");
                string key = line.Substring(ks, i - ks);
                i++;

                string val;
                if (i >= len) val = "";
                else if (line[i] == '"')
                {
                    i++;
                    var sb = new StringBuilder();
                    bool closed = false;
                    while (i < len)
                    {
                        if (line[i] == '\\' && i + 1 < len && (line[i + 1] == '"' || line[i + 1] == '\\')) { sb.Append(line[i + 1]); i += 2; }
                        else if (line[i] == '"') { i++; closed = true; break; }
                        else { sb.Append(line[i]); i++; }
                    }
                    if (!closed) throw new ArgumentException($"unterminated quote for '{key}'");
                    val = sb.ToString();
                }
                else
                {
                    int vs = i;
                    while (i < len && !char.IsWhiteSpace(line[i])) i++;
                    val = line.Substring(vs, i - vs);
                }
                kv[key] = val;
            }
            args = new Args(kv);
        }

        // ---- Formatting, identity & enumeration helpers ----------------------------------------

        private static object F(float v) => float.IsNaN(v) || float.IsInfinity(v) ? (object)null : Math.Round((double)v, 3);
        private static object[] V(Vector3 v) => new object[] { F(v.x), F(v.y), F(v.z) };
        private static string Role() => CoopNet.IsHost ? "host" : CoopNet.IsClient ? "client" : "none";
        private static bool SafeIsDead(NPC npc) { if (npc == null) return true; try { return npc.GetIsDead(); } catch { return true; } }

        private static string NpcId(NPC npc)
        {
            if (npc == null) return "";
            if (npc.spawner != null)
            {
                string g = EnemySync.GetSpawnerGuid(npc.spawner);
                if (!string.IsNullOrEmpty(g)) return g;
            }
            return TankSync.GuidOf(npc) ?? "iid:" + npc.GetInstanceID();
        }

        private static string DescribeTarget(Transform t)
        {
            if (t == null) return "none";
            var p = Player.instance;
            if (p != null && (t == p.transform || t.IsChildOf(p.transform))) return "local";
            for (var cur = t; cur != null; cur = cur.parent)
                if (cur.name != null && cur.name.StartsWith("IBMP_RemotePlayer_", StringComparison.Ordinal))
                    return "avatar:" + cur.name;
            return "other:" + (t.name ?? "");
        }

        private static readonly List<NPC> _tankNpcs = new List<NPC>();

        private static void EnumerateNpcs(List<NPC> dst)
        {
            dst.Clear();
            _seenIds.Clear();
            var mgr = NPCManager.instance;
            var spawners = mgr != null ? mgr.npcSpawnersWithInactive ?? mgr.npcSpawners : null;
            if (spawners != null)
                for (int i = 0; i < spawners.Count; i++)
                {
                    var n = spawners[i] != null ? spawners[i].npcInstance : null;
                    if (n != null && _seenIds.Add(n.GetInstanceID())) dst.Add(n);
                }
            var list = mgr != null ? mgr.npcs : null;
            if (list != null)
                for (int i = 0; i < list.Count; i++)
                {
                    var n = list[i];
                    if (n != null && _seenIds.Add(n.GetInstanceID())) dst.Add(n);
                }
            TankSync.ActiveNpcs(_tankNpcs);
            foreach (var n in _tankNpcs)
                if (n != null && _seenIds.Add(n.GetInstanceID())) dst.Add(n);
        }

        private static void EnumerateSpawners(List<NPCSpawner> dst)
        {
            dst.Clear();
            var mgr = NPCManager.instance;
            var spawners = mgr != null ? (mgr.npcSpawnersWithInactive ?? mgr.npcSpawners) : null;
            if (spawners == null) return;
            for (int i = 0; i < spawners.Count; i++)
                if (spawners[i] != null) dst.Add(spawners[i]);
        }

        private static NPC ResolveNpc(string idArg)
        {
            if (string.IsNullOrEmpty(idArg)) throw new ArgumentException("missing id");
            EnumerateNpcs(_npcBuf);
            if (idArg.Equals("nearest", StringComparison.OrdinalIgnoreCase))
            {
                var p = Player.instance ?? throw new InvalidOperationException("no local player for nearest");
                Vector3 pp = p.transform.position;
                NPC best = null; float bestSq = float.MaxValue;
                for (int i = 0; i < _npcBuf.Count; i++)
                {
                    var n = _npcBuf[i];
                    if (SafeIsDead(n)) continue;
                    float d = (n.transform.position - pp).sqrMagnitude;
                    if (d < bestSq) { bestSq = d; best = n; }
                }
                return best ?? throw new InvalidOperationException("no living npc found");
            }

            NPC exact = null, prefix = null; int count = 0;
            for (int i = 0; i < _npcBuf.Count; i++)
            {
                string nid = NpcId(_npcBuf[i]);
                if (string.Equals(nid, idArg, StringComparison.Ordinal)) { exact = _npcBuf[i]; break; }
                if (nid.StartsWith(idArg, StringComparison.OrdinalIgnoreCase)) { prefix = _npcBuf[i]; count++; }
            }
            if (exact != null) return exact;
            if (count == 1) return prefix;
            if (count > 1) throw new ArgumentException($"ambiguous npc id prefix '{idArg}' ({count} matches)");
            throw new ArgumentException($"npc not found: '{idArg}'");
        }

        private static NPCSpawner ResolveSpawner(string arg)
        {
            if (string.IsNullOrEmpty(arg)) throw new ArgumentException("missing spawner");
            EnumerateSpawners(_spawnerBuf);
            if (arg.Equals("nearest", StringComparison.OrdinalIgnoreCase))
            {
                var p = Player.instance ?? throw new InvalidOperationException("no local player for nearest");
                Vector3 pp = p.transform.position;
                NPCSpawner best = null; float bestSq = float.MaxValue;
                for (int i = 0; i < _spawnerBuf.Count; i++)
                {
                    float d = (_spawnerBuf[i].transform.position - pp).sqrMagnitude;
                    if (d < bestSq) { bestSq = d; best = _spawnerBuf[i]; }
                }
                return best ?? throw new InvalidOperationException("no spawner found");
            }

            var direct = EnemySync.FindSpawner(arg);
            if (direct != null) return direct;
            NPCSpawner prefix = null; int count = 0;
            for (int i = 0; i < _spawnerBuf.Count; i++)
            {
                string sid = EnemySync.GetSpawnerGuid(_spawnerBuf[i]) ?? "";
                if (sid.StartsWith(arg, StringComparison.OrdinalIgnoreCase)) { prefix = _spawnerBuf[i]; count++; }
            }
            if (count == 1) return prefix;
            if (count > 1) throw new ArgumentException($"ambiguous spawner prefix '{arg}' ({count} matches)");
            throw new ArgumentException($"spawner not found: '{arg}'");
        }

        private static bool IsFreeSpawner(NPCSpawner s)
            => s != null && s.npcPrefab != null && !s.isSpawned && s.npcInstance == null && !s.isStartDead;

        private static List<PrefabEntry> CollectPrefabs()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var found = new List<PrefabEntry>();
            void Add(NPC npc, bool inList)
            {
                if (npc == null || string.IsNullOrEmpty(npc.name) || !seen.Add(npc.name)) return;
                found.Add(new PrefabEntry { Name = npc.name, Variant = npc.npcVariant.ToString(), InManagerList = inList, Npc = npc });
            }
            var mgr = NPCManager.instance;
            if (mgr != null && mgr.prefabs != null)
                for (int i = 0; i < mgr.prefabs.Count; i++) Add(mgr.prefabs[i], true);
            EnumerateSpawners(_spawnerBuf);
            for (int i = 0; i < _spawnerBuf.Count; i++) Add(_spawnerBuf[i].npcPrefab, false);
            if (_resourcePrefabs)
            {
                // Bench-only: every NPC asset the build ships (soldiers are in no Dormitory list). Scene objects skipped.
                var all = Resources.FindObjectsOfTypeAll<NPC>();
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != null && !all[i].gameObject.scene.IsValid()) Add(all[i], false);
            }
            return found;
        }

        private static bool _resourcePrefabs;

        private static Transform GetCamTransform()
        {
            var pm = PlayerMovement.instance;
            if (pm != null && pm.playerCamera != null) return pm.playerCamera.transform;
            return Camera.main != null ? Camera.main.transform : null;
        }

        private static float SignedPitch(Transform camT) { float x = camT.eulerAngles.x; return x > 180f ? x - 360f : x; }

        private static List<object> BuildAvatarsList()
        {
            var list = new List<object>();
            foreach (var (key, go, target) in PlayerSync.DebugAvatars())
                list.Add(new Dictionary<string, object> { ["key"] = key, ["name"] = go.name, ["pos"] = V(go.transform.position), ["target"] = V(target) });
            return list;
        }

        private static Dictionary<string, object> NpcSummary(NPC npc, Vector3? playerPos)
        {
            string id = NpcId(npc);
            Vector3 pos = npc.transform.position;
            var target = npc.npcTarget;
            var agent = npc.agent;
            bool agentOn = agent != null && agent.enabled;
            float agentSpeed = agentOn && agent.isOnNavMesh ? agent.velocity.magnitude : 0f;

            var d = new Dictionary<string, object>
            {
                ["id"] = id, ["name"] = npc.name, ["variant"] = npc.npcVariant.ToString(),
                ["pos"] = V(pos), ["yaw"] = F(npc.transform.eulerAngles.y), ["health"] = F(npc.health),
                ["dead"] = SafeIsDead(npc), ["alert"] = npc.IsAlert, ["target"] = DescribeTarget(target),
                ["targetDist"] = target != null ? F(Vector3.Distance(pos, target.position)) : null,
                ["playerInRange"] = npc.isPlayerInRange, ["inAttackRange"] = npc.isInAttackRange,
                ["attacking"] = npc.isAttackingPlayer, ["attackingDoor"] = npc.isAttackingDoor,
                ["canAttack"] = npc.canAttack, ["forgetTimer"] = F(npc.forgetTimer), ["sound"] = F(npc.soundMeter),
                ["animMoveSpeed"] = F(npc.animationMoveSpeed), ["agentOn"] = agentOn, ["agentSpeed"] = F(agentSpeed),
                ["dist"] = playerPos.HasValue ? F(Vector3.Distance(pos, playerPos.Value)) : null,
                ["animAttack"] = npc.animator != null ? (object)npc.animator.GetBool(Animator.StringToHash("IsAttacking")) : null,
            };
            {
                var hostT = Player.instance != null ? Player.instance.transform : null;
                if (Sync.NpcRangeTrigger.Gap(npc, hostT, out float hgap, out float trad))
                {
                    var td = new Dictionary<string, object> { ["radius"] = F(trad), ["hostGap"] = F(hgap) };
                    if (target != null && Sync.NpcRangeTrigger.Gap(npc, target, out float tgap, out _)) { td["targetGap"] = F(tgap); td["targetInside"] = tgap <= 0f; }
                    d["trigger"] = td;
                }
            }
            if (agent != null)
            {
                var ad = new Dictionary<string, object>
                {
                    ["enabled"] = agent.enabled, ["onMesh"] = agentOn && agent.isOnNavMesh,
                    ["isStopped"] = agentOn && agent.isOnNavMesh ? (object)agent.isStopped : null,
                    ["hasPath"] = agentOn && agent.isOnNavMesh ? (object)agent.hasPath : null,
                    ["pathPending"] = agentOn && agent.isOnNavMesh ? (object)agent.pathPending : null,
                    ["speed"] = F(agent.speed), ["destination"] = agentOn && agent.isOnNavMesh ? V(agent.destination) : null,
                    ["remaining"] = agentOn && agent.isOnNavMesh ? F(agent.remainingDistance) : null,
                };
                d["agent"] = ad;
                var anim = npc.GetComponentInChildren<Animator>();
                if (anim != null)
                {
                    bool vis = false;
                    foreach (var r in npc.GetComponentsInChildren<Renderer>()) if (r != null && r.isVisible) { vis = true; break; }
                    d["anim"] = new Dictionary<string, object> { ["enabled"] = anim.enabled, ["culling"] = anim.cullingMode.ToString(), ["speed"] = F(anim.speed), ["rootMotion"] = anim.applyRootMotion, ["visible"] = vis };
                }
            }
            if (CoopNet.IsClient && EnemySync.TryGetMirror(id, out Vector3 mt, out float myaw, out bool mdead))
                d["mirror"] = new Dictionary<string, object> { ["target"] = V(mt), ["yaw"] = F(myaw), ["dead"] = mdead, ["lag"] = F(Vector3.Distance(pos, mt)) };
            return d;
        }

        // ---- Native method helpers (avoid il2cpp_value_box crash on float/Vector3 args) --------

        private static IntPtr ResolveNpcTakeDamage()
        {
            if (_npcTakeDamagePtr == IntPtr.Zero)
                _npcTakeDamagePtr = NativeHooks.ResolveNative(typeof(NPC), nameof(NPC.TakeDamage), new Type[] { typeof(float) }, "NPC.TakeDamage");
            return _npcTakeDamagePtr;
        }

        private static IntPtr ResolveCanSeeTarget()
        {
            if (_canSeeTargetPtr == IntPtr.Zero)
                _canSeeTargetPtr = NativeHooks.ResolveNative(typeof(NPC), nameof(NPC.CanSeeTarget), new Type[] { typeof(Vector3), typeof(bool), typeof(bool), typeof(bool) }, "NPC.CanSeeTarget");
            return _canSeeTargetPtr;
        }

        private static IntPtr ResolveCanSeeTargetInternal()
        {
            if (_canSeeTargetInternalPtr == IntPtr.Zero)
                _canSeeTargetInternalPtr = NativeHooks.ResolveNative(typeof(NPC), "CanSeeTargetInternal", new Type[] { typeof(Vector3), typeof(bool), typeof(bool), typeof(bool) }, "NPC.CanSeeTargetInternal");
            return _canSeeTargetInternalPtr;
        }

        private static bool CallCanSeeNative(IntPtr fnPtr, IntPtr self, Vector3 pos)
        {
            float* v = stackalloc float[3];
            v[0] = pos.x; v[1] = pos.y; v[2] = pos.z;
            return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, byte, byte, byte, IntPtr, byte>)fnPtr)(self, (IntPtr)v, 0, 0, 0, IntPtr.Zero) != 0;
        }

        // ---- Command handlers ------------------------------------------------------------------

        private static Dictionary<string, object> CmdPing(Args args)
        {
            EnumerateNpcs(_npcBuf);
            int alive = 0;
            for (int i = 0; i < _npcBuf.Count; i++) if (!SafeIsDead(_npcBuf[i])) alive++;
            return new Dictionary<string, object>
            {
                ["role"] = Role(), ["scene"] = UnitySceneManager.GetActiveScene().name ?? "",
                ["inGame"] = Player.instance != null, ["hasPeer"] = CoopNet.HasPeer, ["sameScene"] = SceneSync.SameScene,
                ["detours"] = EnemyAiDetours.AllInstalled, ["aiPaused"] = AiPaused, ["npcCount"] = _npcBuf.Count, ["aliveCount"] = alive,
            };
        }

        private static Dictionary<string, object> CmdState(Args args)
        {
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            var camT = GetCamTransform();
            object yaw = camT != null ? F(camT.eulerAngles.y) : (p != null ? F(p.transform.eulerAngles.y) : null);
            return new Dictionary<string, object>
            {
                ["pos"] = p != null ? V(p.transform.position) : null, ["feet"] = p != null ? V(PlayerFeet()) : null, ["yaw"] = yaw,
                ["pitch"] = camT != null ? F(SignedPitch(camT)) : null, ["camPos"] = camT != null ? V(camT.position) : null,
                ["health"] = p != null ? F(p.health) : null, ["isCrouch"] = pm != null && pm.isCrouch,
                ["isDead"] = p != null && p.IsDead, ["isDowned"] = DownedState.IsDowned,
                ["remoteDowned"] = ReviveSystem.RemoteDowned, ["god"] = DebugMenu.GodMode, ["dormGate"] = p != null && p.isDormGateOpen,
                ["canMove"] = pm != null && pm.canMove,
                ["sickness"] = p != null ? F(p.currentSicknessPercent) : null, ["sicknessMode"] = p != null && p.isSicknessMode,
                ["bitRoutine"] = p != null && p.getDamagedRoutine != null,
                ["avatars"] = BuildAvatarsList(),
                ["localScene"] = SceneSync.LocalScene, ["remoteScene"] = SceneSync.RemoteScene,
                ["counters"] = new Dictionary<string, object>
                {
                    ["canSeeTarget"] = EnemyAiDetours.CsCalls,
                    ["zombieRanged"] = EnemyAiDetours.ZrCalls,
                    ["updateHeadlessTarget"] = EnemyAiDetours.UhtCalls,
                },
            };
        }

        private static Dictionary<string, object> CmdNpcs(Args args)
        {
            bool onlyAlive = args.Bool("alive", false);
            bool hasRadius = args.TryFloat("radius", out float radius);
            var p = Player.instance;
            Vector3? pp = p != null ? p.transform.position : (Vector3?)null;
            if (hasRadius && !pp.HasValue) throw new InvalidOperationException("no local player for radius");

            EnumerateNpcs(_npcBuf);
            var rows = new List<(float dist, string id, NPC npc)>(_npcBuf.Count);
            for (int i = 0; i < _npcBuf.Count; i++)
            {
                var n = _npcBuf[i];
                if (onlyAlive && SafeIsDead(n)) continue;
                float d = pp.HasValue ? Vector3.Distance(n.transform.position, pp.Value) : 0f;
                if (hasRadius && d > radius) continue;
                rows.Add((d, NpcId(n), n));
            }
            rows.Sort((a, b) => pp.HasValue ? a.dist.CompareTo(b.dist) : string.CompareOrdinal(a.id, b.id));
            var list = new List<object>(rows.Count);
            for (int i = 0; i < rows.Count; i++) list.Add(NpcSummary(rows[i].npc, pp));
            return new Dictionary<string, object> { ["npcs"] = list };
        }

        private static Dictionary<string, object> CmdNpc(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            var p = Player.instance;
            var d = NpcSummary(npc, p != null ? p.transform.position : (Vector3?)null);
            d["headlessTarget"] = DescribeTarget(npc.npcTargetHeadless);

            if (_npcFieldProps == null)
            {
                var all = typeof(NPC).GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                var keep = new List<PropertyInfo>();
                for (int i = 0; i < all.Length; i++)
                {
                    var pr = all[i];
                    if (!pr.CanRead || pr.GetIndexParameters().Length != 0) continue;
                    var pt = pr.PropertyType;
                    if (pt == typeof(bool) || pt == typeof(int) || pt == typeof(float) || pt == typeof(string) || pt == typeof(Vector3) || pt.IsEnum)
                        keep.Add(pr);
                }
                _npcFieldProps = keep.ToArray();
            }

            var fields = new Dictionary<string, object>(_npcFieldProps.Length);
            for (int i = 0; i < _npcFieldProps.Length; i++)
            {
                var pr = _npcFieldProps[i];
                try
                {
                    object val = pr.GetValue(npc);
                    fields[pr.Name] = val == null ? null
                        : val is float fv ? F(fv)
                        : val is Vector3 vv ? V(vv)
                        : pr.PropertyType.IsEnum ? val.ToString() : val;
                }
                catch { }
            }
            d["fields"] = fields;
            return d;
        }

        private static Dictionary<string, object> CmdPrefabs(Args args)
        {
            if (args.Bool("all", false) && !_resourcePrefabs) { Resources.LoadAll("", Il2CppInterop.Runtime.Il2CppType.Of<GameObject>()); _resourcePrefabs = true; }
            var prefabs = CollectPrefabs();
            var list = new List<object>(prefabs.Count);
            for (int i = 0; i < prefabs.Count; i++)
                list.Add(new Dictionary<string, object> { ["name"] = prefabs[i].Name, ["variant"] = prefabs[i].Variant, ["inManagerList"] = prefabs[i].InManagerList });
            return new Dictionary<string, object> { ["prefabs"] = list };
        }

        private static Dictionary<string, object> CmdSpawners(Args args)
        {
            bool onlyFree = args.Bool("free", false);
            bool hasRadius = args.TryFloat("radius", out float radius);
            var p = Player.instance;
            Vector3? pp = p != null ? p.transform.position : (Vector3?)null;
            if (hasRadius && !pp.HasValue) throw new InvalidOperationException("no local player for radius");

            EnumerateSpawners(_spawnerBuf);
            var rows = new List<(float dist, string id, NPCSpawner s)>(_spawnerBuf.Count);
            for (int i = 0; i < _spawnerBuf.Count; i++)
            {
                var s = _spawnerBuf[i];
                if (onlyFree && !IsFreeSpawner(s)) continue;
                float d = pp.HasValue ? Vector3.Distance(s.transform.position, pp.Value) : 0f;
                if (hasRadius && d > radius) continue;
                rows.Add((d, EnemySync.GetSpawnerGuid(s) ?? "", s));
            }
            rows.Sort((a, b) => pp.HasValue ? a.dist.CompareTo(b.dist) : string.CompareOrdinal(a.id, b.id));

            var list = new List<object>(rows.Count);
            for (int i = 0; i < rows.Count; i++)
            {
                var s = rows[i].s;
                var pc = s.npcPrefab;
                string variant = pc != null ? pc.npcVariant.ToString() : (s.npcInstance != null ? s.npcInstance.npcVariant.ToString() : null);
                list.Add(new Dictionary<string, object>
                {
                    ["id"] = rows[i].id, ["name"] = s.name, ["pos"] = V(s.transform.position),
                    ["dist"] = pp.HasValue ? F(rows[i].dist) : null, ["prefab"] = s.npcPrefab != null ? s.npcPrefab.name : null,
                    ["variant"] = variant, ["spawned"] = s.isSpawned, ["alive"] = s.npcInstance != null && !SafeIsDead(s.npcInstance),
                    ["startDead"] = s.isStartDead, ["wave"] = s.isWaveNPC, ["noKillAll"] = s.dontKillOnKillAll,
                });
            }
            return new Dictionary<string, object> { ["spawners"] = list };
        }

        private static Dictionary<string, object> CmdSetPrefab(Args args)
        {
            var spawner = ResolveSpawner(args.ReqStr("spawner"));
            if (spawner.isSpawned || spawner.npcInstance != null) throw new InvalidOperationException("spawner already spawned");

            string want = args.ReqStr("prefab");
            if (args.Bool("all", false) && !_resourcePrefabs) { Resources.LoadAll("", Il2CppInterop.Runtime.Il2CppType.Of<GameObject>()); _resourcePrefabs = true; }
            var prefabs = CollectPrefabs();
            PrefabEntry? chosen = null;
            for (int i = 0; i < prefabs.Count; i++)
                if (string.Equals(prefabs[i].Name, want, StringComparison.OrdinalIgnoreCase)) { chosen = prefabs[i]; break; }
            if (!chosen.HasValue)
                for (int i = 0; i < prefabs.Count; i++)
                    if (string.Equals(prefabs[i].Variant, want, StringComparison.OrdinalIgnoreCase)) { chosen = prefabs[i]; break; }
            if (!chosen.HasValue) throw new ArgumentException($"prefab not found: '{want}'");
            var c = chosen.Value;
            spawner.npcPrefab = c.Npc;
            return new Dictionary<string, object> { ["spawner"] = EnemySync.GetSpawnerGuid(spawner), ["prefab"] = c.Name, ["variant"] = c.Variant };
        }

        private static Dictionary<string, object> CmdSpawn(Args args)
        {
            if (CoopNet.IsClient) throw new InvalidOperationException("spawn is host/none only");
            bool hasAt = args.Has("at");
            Vector3 sampledPos = Vector3.zero;
            if (hasAt)
            {
                if (!NavMesh.SamplePosition(args.ReqVec3("at"), out NavMeshHit hit, 5f, NavMesh.AllAreas))
                    throw new InvalidOperationException("no NavMesh within 5m of at=");
                sampledPos = hit.position;
            }

            NPCSpawner spawner;
            if (args.Has("spawner"))
            {
                spawner = ResolveSpawner(args.Str("spawner"));
                if (spawner.npcPrefab == null) throw new InvalidOperationException("spawner has no npcPrefab");
                if (spawner.isSpawned || spawner.npcInstance != null) throw new InvalidOperationException("spawner already spawned");
            }
            else
            {
                Vector3 refPos = hasAt ? sampledPos
                    : Player.instance != null ? Player.instance.transform.position
                    : throw new InvalidOperationException("no local player and no at= specified");
                EnumerateSpawners(_spawnerBuf);
                spawner = null; float bestSq = float.MaxValue;
                for (int i = 0; i < _spawnerBuf.Count; i++)
                {
                    if (!IsFreeSpawner(_spawnerBuf[i])) continue;
                    float d = (_spawnerBuf[i].transform.position - refPos).sqrMagnitude;
                    if (d < bestSq) { bestSq = d; spawner = _spawnerBuf[i]; }
                }
                if (spawner == null) throw new InvalidOperationException("no free spawner found");
            }

            Vector3 spawnerPos = spawner.transform.position;
            NPC npc = spawner.SpawnNPC() ?? throw new InvalidOperationException("SpawnNPC returned null");
            bool hasYaw = args.TryFloat("yaw", out float yaw);
            if (hasAt) PlaceNpcAt(npc, sampledPos, hasYaw ? yaw : (float?)null);
            else if (hasYaw) SetYaw(npc.transform, yaw);

            return new Dictionary<string, object>
            {
                ["id"] = NpcId(npc), ["name"] = npc.name, ["variant"] = npc.npcVariant.ToString(),
                ["pos"] = V(npc.transform.position), ["spawnerPos"] = V(spawnerPos),
            };
        }

        private static void PlaceNpcAt(NPC npc, Vector3 sampledPos, float? yaw)
        {
            var agent = npc.agent;
            if (agent != null && agent.enabled) agent.Warp(sampledPos);
            else npc.transform.position = sampledPos;
            if (yaw.HasValue) SetYaw(npc.transform, yaw.Value);
        }

        private static void SetYaw(Transform t, float yaw) { var e = t.eulerAngles; t.eulerAngles = new Vector3(e.x, yaw, e.z); }

        private static Dictionary<string, object> CmdPlace(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            Vector3 at = args.ReqVec3("at");
            bool sampled = NavMesh.SamplePosition(at, out NavMeshHit hit, 5f, NavMesh.AllAreas);
            if (!sampled && npc.agent != null && npc.agent.enabled)
                throw new InvalidOperationException("no NavMesh within 5m of at=");
            bool hasYaw = args.TryFloat("yaw", out float yaw);
            PlaceNpcAt(npc, sampled ? hit.position : at, hasYaw ? yaw : (float?)null);
            return new Dictionary<string, object> { ["id"] = NpcId(npc), ["pos"] = V(npc.transform.position), ["yaw"] = F(npc.transform.eulerAngles.y) };
        }

        private static Dictionary<string, object> CmdKill(Args args)
        {
            if (CoopNet.IsClient) throw new InvalidOperationException("kill is host/none only");
            if (args.Bool("all", false))
            {
                EnumerateNpcs(_npcBuf);
                int count = 0;
                for (int i = 0; i < _npcBuf.Count; i++) if (!SafeIsDead(_npcBuf[i])) { _npcBuf[i].Die(); count++; }
                return new Dictionary<string, object> { ["count"] = count };
            }
            var npc = ResolveNpc(args.ReqStr("id"));
            int killed = 0;
            if (!SafeIsDead(npc)) { npc.Die(); killed = 1; }
            return new Dictionary<string, object> { ["id"] = NpcId(npc), ["count"] = killed };
        }

        private static Dictionary<string, object> CmdDamage(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            float amount = args.ReqFloat("amount");
            IntPtr ptr = ResolveNpcTakeDamage();
            if (ptr == IntPtr.Zero) throw new InvalidOperationException("NPC.TakeDamage native ptr unavailable");
            float before = npc.health;
            ((delegate* unmanaged[Cdecl]<IntPtr, float, IntPtr, void>)ptr)(npc.Pointer, amount, IntPtr.Zero);
            return new Dictionary<string, object> { ["id"] = NpcId(npc), ["before"] = F(before), ["after"] = F(npc.health) };
        }

        private static IntPtr _onStaggerPtr;
        private static Dictionary<string, object> CmdStagger(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            if (_onStaggerPtr == IntPtr.Zero)
                _onStaggerPtr = NativeHooks.ResolveNative(typeof(NPC), nameof(NPC.OnStagger), new Type[] { typeof(bool), typeof(bool) }, "NPC.OnStagger");
            if (_onStaggerPtr == IntPtr.Zero) throw new InvalidOperationException("NPC.OnStagger native ptr unavailable");
            ((delegate* unmanaged[Cdecl]<IntPtr, byte, byte, IntPtr, void>)_onStaggerPtr)(npc.Pointer, 0, (byte)(args.Bool("pushback", false) ? 1 : 0), IntPtr.Zero);
            return new Dictionary<string, object> { ["id"] = NpcId(npc) };
        }

        private static Dictionary<string, object> CmdAlert(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            npc.GetAlert(true, false, false);
            return new Dictionary<string, object> { ["id"] = NpcId(npc), ["alert"] = npc.IsAlert };
        }

        private static Dictionary<string, object> CmdCalm(Args args)
        {
            if (args.Bool("all", false))
            {
                var mgr = NPCManager.instance ?? throw new InvalidOperationException("no NPCManager");
                mgr.CalmDown();
                return new Dictionary<string, object> { ["all"] = true };
            }
            var npc = ResolveNpc(args.ReqStr("id"));
            npc.GetCalm(true);
            return new Dictionary<string, object> { ["id"] = NpcId(npc), ["alert"] = npc.IsAlert };
        }

        /// <summary>Enemies stand still and don't think (checked by the NPC.Update prefix), so a setup can't drift before the test starts.</summary>
        internal static bool AiPaused { get; private set; }

        private static Dictionary<string, object> CmdAi(Args args)
        {
            if (CoopNet.IsClient) throw new InvalidOperationException("ai is host/none only");
            AiPaused = !args.ReqBool("on");
            EnumerateNpcs(_npcBuf);
            for (int i = 0; i < _npcBuf.Count; i++)
            {
                var agent = _npcBuf[i].agent;
                if (agent == null || !agent.enabled || !agent.isOnNavMesh) continue;
                agent.isStopped = AiPaused;
                if (AiPaused) agent.velocity = Vector3.zero;
            }
            return new Dictionary<string, object> { ["ai"] = !AiPaused };
        }

        private static Dictionary<string, object> CmdTp(Args args)
        {
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            Vector3 dst;
            if (args.Has("at")) dst = args.ReqVec3("at");
            else if (args.Has("npc")) dst = OffsetFromForward(ResolveNpc(args.Str("npc")).transform, args.Float("dist", 0f), args.Float("angle", 0f));
            else if (args.Has("spawner")) dst = OffsetFromForward(ResolveSpawner(args.Str("spawner")).transform, args.Float("dist", 0f), args.Float("angle", 0f));
            else throw new ArgumentException("tp requires at=, npc=, or spawner=");

            var pm = PlayerMovement.instance;
            var cc = pm != null ? pm.playerController : null;
            if (args.Bool("snap", true))
            {
                // Relative to an enemy the spot must be real: snapping through a wall or to another storey would fake the setup.
                if (!NavMesh.SamplePosition(dst, out NavMeshHit hit, args.Has("at") ? 4f : 1.5f, NavMesh.AllAreas))
                    throw new InvalidOperationException("no floor at the requested spot");
                dst = hit.position + Vector3.up * (0.05f - FeetOffset());
            }

            bool prevEnabled = cc != null && cc.enabled;
            if (cc != null) cc.enabled = false;
            try { p.transform.position = dst; }
            finally { if (cc != null) cc.enabled = prevEnabled; }

            if (args.Has("face")) LookAtNpc(ResolveNpc(args.Str("face")));
            bool hasYaw = args.TryFloat("yaw", out float yaw);
            bool hasPitch = args.TryFloat("pitch", out float pitch);
            if (hasYaw || hasPitch) ApplyLook(hasYaw ? yaw : (float?)null, hasPitch ? pitch : (float?)null);

            var camT = GetCamTransform();
            return new Dictionary<string, object>
            {
                ["pos"] = V(p.transform.position),
                ["yaw"] = F(camT != null ? camT.eulerAngles.y : p.transform.eulerAngles.y),
                ["pitch"] = camT != null ? F(SignedPitch(camT)) : null,
            };
        }

        // ---- Finding places for the players ------------------------------------------------------

        /// <summary>The player's transform sits at waist height; floors, dolls and enemies are all measured at the feet.</summary>
        private static Vector3 PlayerFeet() => Player.instance.transform.position + Vector3.up * FeetOffset();

        private static float FeetOffset()
        {
            var cc = PlayerMovement.instance != null ? PlayerMovement.instance.playerController : null;
            return cc != null ? (cc.center.y - cc.height * 0.5f) * cc.transform.lossyScale.y : 0f;
        }

        private static List<Vector3> LivingNpcPositions()
        {
            EnumerateNpcs(_npcBuf);
            var l = new List<Vector3>(_npcBuf.Count);
            for (int i = 0; i < _npcBuf.Count; i++) if (!SafeIsDead(_npcBuf[i])) l.Add(_npcBuf[i].transform.position);
            return l;
        }

        private static Dictionary<string, object> SpotDict(AiTestPoints.Spot s)
        {
            if (s == null) return new Dictionary<string, object> { ["onFloor"] = false };
            return new Dictionary<string, object>
            {
                ["onFloor"] = true, ["pos"] = V(s.Pos), ["indoor"] = s.Indoor, ["ceiling"] = s.Ceiling >= 0f ? F(s.Ceiling) : null,
                ["dist"] = F(s.Dist), ["pathLength"] = s.PathLength >= 0f ? F(s.PathLength) : null,
                ["clear"] = s.Clear, ["blocker"] = s.Blocker, ["nearestNpc"] = s.NearestNpc < float.MaxValue ? F(s.NearestNpc) : null,
            };
        }

        private static Dictionary<string, object> CmdPoints(Args args)
        {
            Vector3 from = args.Has("ref") ? args.ReqVec3("ref")
                : args.Has("npc") ? ResolveNpc(args.Str("npc")).transform.position
                : Player.instance != null ? PlayerFeet()
                : throw new InvalidOperationException("no local player and no ref=");
            var npcs = LivingNpcPositions();
            int mask = AiTestPoints.SightMask();
            if (args.Has("describe"))
            {
                var spot = AiTestPoints.Describe(args.ReqVec3("describe"), from, npcs, mask, needRoom: false);
                if (spot != null) spot.PathLength = AiTestPoints.PathLength(from, spot.Pos);
                return SpotDict(spot);
            }

            var found = AiTestPoints.Find(new AiTestPoints.Query
            {
                Ref = from, Where = Choice(args, "where", "indoor", "outdoor"), Los = Choice(args, "los", "clear", "blocked"),
                Sort = Choice(args, "sort", "near", "far"), Min = args.Float("min", 0f), Max = args.Float("max", float.MaxValue),
                NpcClear = args.Float("npcclear", 0f), ReachOnly = args.Bool("reach", false), SameFloor = args.Bool("samefloor", false),
                Count = Math.Clamp(args.Int("count", 5), 1, 100), Seed = args.Int("seed", 1),
            }, npcs, mask);
            var list = new List<object>(found.Count);
            for (int i = 0; i < found.Count; i++) list.Add(SpotDict(found[i]));
            return new Dictionary<string, object> { ["ref"] = V(from), ["points"] = list };
        }

        private static string Choice(Args args, string key, string a, string b)
        {
            string v = args.Str(key);
            if (v != null && v != a && v != b) throw new ArgumentException($"{key} must be {a} or {b}");
            return v;
        }

        private static Dictionary<string, object> CmdWhere(Args args)
        {
            if (Player.instance == null) throw new InvalidOperationException("no local player");
            Vector3 pos = PlayerFeet();
            return SpotDict(AiTestPoints.Describe(pos, pos, LivingNpcPositions(), AiTestPoints.SightMask(), needRoom: false));
        }

        private static Vector3 OffsetFromForward(Transform origin, float dist, float angleDeg)
        {
            Vector3 fwd = origin.forward; fwd.y = 0f;
            fwd = fwd.sqrMagnitude < 1e-4f ? Vector3.forward : fwd.normalized;
            return origin.position + (Quaternion.Euler(0f, angleDeg, 0f) * fwd) * dist;
        }

        private static void ApplyLook(float? yaw, float? pitch)
        {
            var p = Player.instance;
            var cam = PlayerCamera.instance;
            Transform body = cam != null && cam.playerBody != null ? cam.playerBody.transform : p != null ? p.transform : null;
            if (yaw.HasValue && body != null) SetYaw(body, yaw.Value);
            if (pitch.HasValue && cam != null)
            {
                float clamped = Mathf.Clamp(pitch.Value, -89f, 89f);
                cam.rotationX = clamped;
                if (cam.transform != body) { var le = cam.transform.localEulerAngles; cam.transform.localEulerAngles = new Vector3(clamped, le.y, le.z); }
            }
        }

        private static void LookAtNpc(NPC npc)
        {
            var p = Player.instance;
            Vector3 aim = npc.eye != null ? npc.eye.position : npc.transform.position + Vector3.up * 1.5f;
            var camT = GetCamTransform();
            Vector3 d = aim - (camT != null ? camT.position : p.transform.position + Vector3.up * 1.6f);
            float yaw = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
            if (yaw < 0f) yaw += 360f;
            ApplyLook(yaw, -Mathf.Atan2(d.y, Mathf.Sqrt(d.x * d.x + d.z * d.z)) * Mathf.Rad2Deg);
        }

        // ---- world objects (regression bench: doors, items, switches) ----
        private static Transform AimPoint(InteractionObject io)
            => io.doorHandle != null ? io.doorHandle.transform : io.transform;

        private static Vector3 AimPos(InteractionObject io)
        {
            var c = io.GetComponentInChildren<Collider>();
            return c != null ? c.bounds.center : AimPoint(io).position;
        }

        private static Dictionary<string, object> CmdObjs(Args args)
        {
            string kind = args.Str("kind") ?? "all";
            float radius = args.TryFloat("radius", out float r) ? r : 15f;
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            Vector3 pp = p.transform.position;
            var all = UnityEngine.Object.FindObjectsOfType<InteractionObject>(true);
            var rows = new List<(float d, Dictionary<string, object> row)>();
            for (int i = 0; i < all.Length; i++)
            {
                var io = all[i];
                if (io == null) continue;
                bool isItem = io.item != null;
                bool isDoor = !isItem && (io.doorHandle != null || io.doorOpenObject != null || io.isDoorOpen || io.isOpenAtStart);
                if (kind == "item" && !isItem) continue;
                if (kind == "door" && !isDoor) continue;
                bool isKey = io.objectType == InteractionObject.ObjectType.Key || io.objectType == InteractionObject.ObjectType.puzzleKey;
                if (kind == "key" && !isKey) continue;
                Vector3 pos = AimPos(io);
                float d = Vector3.Distance(pos, pp);
                if (d > radius) continue;
                rows.Add((d, new Dictionary<string, object>
                {
                    ["id"] = Sync.LootSync.GuidOf(io.gameObject), ["name"] = io.name, ["pos"] = V(pos), ["dist"] = F(d),
                    ["active"] = io.gameObject.activeInHierarchy, ["self"] = io.gameObject.activeSelf, ["door"] = isDoor, ["open"] = io.isDoorOpen, ["locked"] = io.isLocked,
                    ["item"] = isItem ? io.item.itemName : null, ["state"] = io.currentState,
                    ["type"] = io.objectType.ToString(),
                    ["icon"] = io.mapIcon == null ? null : io.mapIcon.gameObject == io.gameObject ? "self" : io.transform.IsChildOf(io.mapIcon.transform) ? "parent" : "other",
                    ["key"] = io.objectType == InteractionObject.ObjectType.Key ? io.doorKey.ToString()
                            : io.objectType == InteractionObject.ObjectType.puzzleKey ? io.puzzleKeyType.ToString() : null,
                    ["target"] = io.targetObject != null ? io.targetObject.name : null, ["targetPos"] = io.targetObject != null ? V(io.targetObject.position) : null,
                    ["unlocks"] = io.doorToUnlock != null ? io.doorToUnlock.name : null,
                    ["pressed"] = io.isButtonActivated,
                    ["turnsOff"] = io.deactivateObject != null ? $"{io.deactivateObject.name}={io.deactivateObject.activeSelf}" : null,
                    ["turnsOn"] = io.activateObject != null ? $"{io.activateObject.name}={io.activateObject.activeSelf}" : null,
                }));
            }
            rows.Sort((a, c) => a.d.CompareTo(c.d));
            var list = new List<object>(rows.Count);
            foreach (var x in rows) list.Add(x.row);
            return new Dictionary<string, object> { ["objs"] = list };
        }

        private static InteractionObject FindIo(string guid)
        {
            var all = UnityEngine.Object.FindObjectsOfType<InteractionObject>(true);
            for (int i = 0; i < all.Length; i++)
                if (all[i] != null && (Sync.LootSync.GuidOf(all[i].gameObject) ?? all[i].name) == guid) return all[i];
            throw new ArgumentException($"no InteractionObject with guid '{guid}'");
        }

        private static Dictionary<string, object> CmdLookAt(Args args)
        {
            Vector3 target = args.Has("at") ? args.ReqVec3("at") : AimPos(FindIo(args.ReqStr("id")));
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            var camT = GetCamTransform();
            Vector3 d = target - (camT != null ? camT.position : p.transform.position + Vector3.up * 1.6f);
            float yaw = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
            if (yaw < 0f) yaw += 360f;
            ApplyLook(yaw, -Mathf.Atan2(d.y, Mathf.Sqrt(d.x * d.x + d.z * d.z)) * Mathf.Rad2Deg);
            return new Dictionary<string, object> { ["yaw"] = F(yaw), ["dist"] = F(d.magnitude) };
        }

        private delegate void InteractObjectDel(IntPtr self, byte isKicked, byte forceClose, IntPtr methodInfo);
        private static InteractObjectDel _interactObjectFn;

        private static Dictionary<string, object> CmdKeyVis(Args args)
        {
            var p = Player.instance ?? throw new InvalidOperationException("no Player");
            if (args.Bool("refresh", false)) p.SetKeys();
            var res = new Dictionary<string, object>();
            var keys = new List<string>();
            if (p.collectedKeys != null) foreach (var k in p.collectedKeys) keys.Add(k.ToString());
            res["collectedKeys"] = keys;
            void List(string label, Il2CppSystem.Collections.Generic.List<GameObject> l)
            {
                var rows = new List<string>();
                if (l != null) foreach (var go in l) if (go != null) rows.Add($"{go.name}={(go.activeSelf ? "on" : "off")}");
                res[label] = rows;
            }
            List("small", p.keyListSmallBackpack);
            List("medium", p.keyListMediumBackpack);
            List("large", p.keyListLargeBackpack);
            return res;
        }

        private static Dictionary<string, object> CmdRva(Args args)
        {
            var mod = System.Diagnostics.Process.GetCurrentProcess().Modules;
            long baseAddr = 0;
            foreach (System.Diagnostics.ProcessModule m in mod) if (m.ModuleName == "GameAssembly.dll") baseAddr = (long)m.BaseAddress;
            var res = new Dictionary<string, object> { ["base"] = baseAddr.ToString("X") };
            void Add(Type t, string name)
            {
                foreach (var mi in t.GetMethods())
                {
                    if (mi.Name != name) continue;
                    IntPtr p = NativeHooks.ResolveNative(mi, t.Name + "." + name);
                    res[t.Name + "." + name + "/" + mi.GetParameters().Length] = p == IntPtr.Zero ? null : ((long)p - baseAddr).ToString("X");
                }
            }
            Add(typeof(PuzzleKeyHandler), "UseCurrentKey"); Add(typeof(PuzzleKeyHandler), "TryUnlockForward");
            Add(typeof(PuzzleKeyHandler), "WaitAndUnlock"); Add(typeof(PuzzleKeyHandler), "FindPuzzleLock");
            Add(typeof(PuzzleKeyHandler), "SetKeyStates"); Add(typeof(PuzzleKeyHandler), "TogglePuzzleItemSelectorOn");
            Add(typeof(PuzzleKeyHandler._WaitAndUnlock_d__15), "MoveNext");
            Add(typeof(PuzzleKeyHandler.__c__DisplayClass15_0), "_WaitAndUnlock_b__0"); Add(typeof(PuzzleKeyHandler.__c__DisplayClass15_0), "_WaitAndUnlock_b__1");
            Add(typeof(PuzzleKeyHandler.__c__DisplayClass15_0), "_WaitAndUnlock_b__2"); Add(typeof(PuzzleKeyHandler.__c__DisplayClass15_1), "_WaitAndUnlock_b__4");
            Add(typeof(PuzzleKeyHandler.__c__DisplayClass18_0), "_TryUnlockForward_b__0");
            Add(typeof(PuzzleLock), "TryUnlock"); Add(typeof(PuzzleLock), "CanUnlock"); Add(typeof(PuzzleLock), "InteractObject");
            Add(typeof(InventorySlotSelector), "UseCurrentKey");
            Add(typeof(Player), "AddCassette"); Add(typeof(Player), "UseCassette"); Add(typeof(Player), "UpdateCassettes");
            Add(typeof(InteractionObject), "InteractObject"); Add(typeof(SaveSystem), "SaveGame");
            Add(typeof(Player), "CheckLevelLeave"); Add(typeof(Player), "LoadLastSceneInventory"); Add(typeof(Player), "LoadSaveLastPart");
            Add(typeof(Player), "Start"); Add(typeof(Player), "SetKeys"); Add(typeof(Player), "AddKey"); Add(typeof(InteractionObject), "RotateHandleLocked");
            Add(typeof(SaveSystem), "LoadInventoryAttachmentsAndTools"); Add(typeof(SaveSystem), "LoadGame"); Add(typeof(SaveSystem), "ResolveSavePath");
            Add(typeof(MainMenu), "OnLoadLevel"); Add(typeof(MainMenu), "OnContinue"); Add(typeof(MainMenu), "OnSaveSlotSelected"); Add(typeof(MainMenu), "OnNewGame");
            Add(typeof(MainMenu._SceneLoadInitRoutine_d__37), "MoveNext"); Add(typeof(MainMenu._LoadSceneAsync_d__49), "MoveNext"); Add(typeof(Interaction), "Interact");
            foreach (var n in new[] { "PressButton", "ToggleDoor", "UnlockDoor", "SetDoorState", "ApplyDoorState", "SetState", "UseElevator", "StartElevator", "RotateDoor" })
                Add(typeof(InteractionObject), n);
            if (args.Has("t") && args.Has("m"))   // any other: rva t=<Il2Cpp type name, nested with +> m=<method>
            {
                var t = typeof(InteractionObject).Assembly.GetType("Il2Cpp." + args.Str("t"));
                if (t != null) Add(t, args.Str("m")); else res["t"] = "type not found";
            }
            return res;
        }

        private static Dictionary<string, object> CmdLocks(Args args)
        {
            float radius = args.TryFloat("radius", out float r) ? r : 500f;
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            var list = new List<object>();
            foreach (var pl in UnityEngine.Object.FindObjectsOfType<PuzzleLock>(true))
            {
                if (pl == null) continue;
                float d = Vector3.Distance(pl.transform.position, p.transform.position);
                if (d > radius) continue;
                var types = new List<object>();
                if (pl.keyTypes != null)
                    for (int i = 0; i < pl.keyTypes.Count; i++) { var kv = pl.keyTypes[i]; if (kv == null) continue;
                        // Il2CppInterop misreads this generic class's fields; IDA shows key int at +24, bool at +28.
                        int kt = System.Runtime.InteropServices.Marshal.ReadInt32(kv.Pointer, 24); byte kb = System.Runtime.InteropServices.Marshal.ReadByte(kv.Pointer, 28);
                        types.Add(((PuzzleKey.KeyType)kt).ToString() + "=" + kt + ":" + (kb != 0)); }
                var oss = pl.GetComponent<ObjectStateSave>() ?? pl.GetComponentInParent<ObjectStateSave>();
                list.Add(new Dictionary<string, object> { ["id"] = oss != null ? oss.GetGuid() : null, ["name"] = pl.name, ["pos"] = V(pl.transform.position),
                    ["dist"] = F(d), ["active"] = pl.gameObject.activeInHierarchy, ["unlocked"] = pl.isUnlocked, ["keys"] = types });
            }
            return new Dictionary<string, object> { ["locks"] = list };
        }

        private static Dictionary<string, object> CmdKeyState(Args args)
        {
            var h = PuzzleKeyHandler.instance ?? throw new InvalidOperationException("no PuzzleKeyHandler");
            var usage = new List<object>();
            if (h.puzzleKeys != null)
                foreach (var k in h.puzzleKeys) if (k != null) usage.Add(k.keyType + "=" + (int)k.keyType + ":" + k.usage);
            var owned = new List<object>();
            if (h.ownedKeyTypes != null) for (int i = 0; i < h.ownedKeyTypes.Count; i++) owned.Add(h.ownedKeyTypes[i].ToString());
            var it = Interaction.instance;
            return new Dictionary<string, object> { ["currentLock"] = h.currentLock != null ? h.currentLock.name : null,
                ["currentKeyType"] = h.currentKeyType.ToString(), ["isPreventUse"] = h.isPreventUse, ["isToggling"] = h.isToggling,
                ["aim"] = it != null && it.interactGO != null ? it.interactGO.name : null, ["owned"] = owned, ["usage"] = usage };
        }

        private static Dictionary<string, object> CmdUseKey(Args args)
        {
            var h = PuzzleKeyHandler.instance ?? throw new InvalidOperationException("no PuzzleKeyHandler");
            var type = (PuzzleKey.KeyType)(int)args.Float("type", 0f);
            PuzzleKey key = null;
            foreach (var k in h.puzzleKeys) if (k != null && k.keyType == type) { key = k; break; }
            if (key == null) throw new ArgumentException("no PuzzleKey asset for " + type);
            h.currentKeyType = type;
            h.TryUnlockForward(key);
            return CmdKeyState(args);
        }

        private static Dictionary<string, object> CmdLockCheck(Args args)
        {
            GameObject go = null;
            if (args.Has("id"))
            {
                string id = args.ReqStr("id");
                foreach (var pl in UnityEngine.Object.FindObjectsOfType<PuzzleLock>(true))
                    if (pl != null && Sync.LootSync.GuidOf(pl.gameObject) == id) { go = pl.gameObject; break; }
                if (go == null) go = FindIo(id).gameObject;
            }
            else go = Interaction.instance != null ? Interaction.instance.interactGO : null;
            return IronBlightMP.Sync.KeyItemSync.BenchLockCheck(go);
        }

        private static GameObject _trackGo;
        private static float _trackUntil;
        private static readonly List<object> _trackSamples = new List<object>();

        private static Dictionary<string, object> CmdTrack(Args args)
        {
            if (args.Bool("get", false))
                return new Dictionary<string, object> { ["running"] = _trackGo != null, ["samples"] = new List<object>(_trackSamples) };
            var io = FindIo(args.ReqStr("id"));
            _trackGo = io.gameObject;
            _trackUntil = UnityEngine.Time.unscaledTime + args.Float("seconds", 2f);
            _trackSamples.Clear();
            TickTrack();
            return new Dictionary<string, object> { ["name"] = io.name, ["started"] = true };
        }

        private static void TickTrack()
        {
            if ((object)_trackGo == null) return;
            if (UnityEngine.Time.unscaledTime > _trackUntil || _trackSamples.Count > 2000) { _trackGo = null; return; }
            var s = new Dictionary<string, object> { ["f"] = UnityEngine.Time.frameCount, ["t"] = F(UnityEngine.Time.unscaledTime) };
            if (_trackGo == null) { s["destroyed"] = true; _trackSamples.Add(s); _trackGo = null; return; }
            var tr = _trackGo.transform;
            s["active"] = _trackGo.activeInHierarchy;
            s["parent"] = tr.parent != null ? tr.parent.name : null;
            s["pos"] = V(tr.position);
            s["scale"] = V(tr.lossyScale);
            var r = _trackGo.GetComponentInChildren<Renderer>(true);
            if (r != null) { s["rc"] = V(r.bounds.center); s["rOn"] = r.enabled && r.gameObject.activeInHierarchy; }
            var cam = Camera.main;
            if (cam != null) s["cam"] = V(cam.transform.position);
            var p = Player.instance;
            if (p != null) s["player"] = V(p.transform.position);
            _trackSamples.Add(s);
        }

        private static Dictionary<string, object> CmdBag(Args args)
        {
            var inv = PlayerInventory.instance ?? throw new InvalidOperationException("no PlayerInventory");
            if (args.Has("max")) inv.maxItems = (int)args.Float("max", inv.maxItems);
            var names = new List<string>();
            for (int i = 0; inv.items != null && i < inv.items.Count; i++) names.Add(inv.items[i] != null ? inv.items[i].itemName : null);
            return new Dictionary<string, object> { ["items"] = names, ["count"] = names.Count, ["max"] = inv.maxItems };
        }

        private static Dictionary<string, object> CmdTake(Args args)
        {
            var io = FindIo(args.ReqStr("id"));
            CallInteractObject(io);
            return new Dictionary<string, object> { ["name"] = io.name, ["type"] = io.objectType.ToString(), ["activeAfter"] = io.gameObject.activeInHierarchy };
        }

        private static void CallInteractObject(InteractionObject io)
        {
            if (_interactObjectFn == null)
            {
                var p = NativeHooks.ResolveNative(typeof(InteractionObject), nameof(InteractionObject.InteractObject),
                    new[] { typeof(bool), typeof(bool) }, "InteractionObject.InteractObject");
                if (p == IntPtr.Zero) throw new InvalidOperationException("InteractObject native pointer unresolved");
                _interactObjectFn = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<InteractObjectDel>(p);
            }
            // The aim tracker reads Interaction.interactGO: point it at the object like a real look would.
            var it = Interaction.instance;
            if (it != null) it.interactGO = io.gameObject;
            if (!Sync.KeyItemSync.IsDisabled) Sync.KeyItemSync.NotePress();
            Sync.UnlockSync.OnInteract();
            _interactObjectFn(io.Pointer, 0, 0, IntPtr.Zero);
        }

        private static Dictionary<string, object> CmdInteract(Args args)
        {
            var it = UnityEngine.Object.FindObjectOfType<Interaction>() ?? throw new InvalidOperationException("no Interaction");
            if (args.Bool("use", false))
            {
                string aim = it.interactGO != null ? it.interactGO.name : null;
                it.isUsing = true;   // what the use key sets; the next scan acts on what is aimed at
                return new Dictionary<string, object> { ["target"] = aim };
            }
            if (args.Has("id"))
            {
                var aimed = FindIo(args.ReqStr("id"));
                it.interactGO = aimed.gameObject;
                it.interactObject = aimed.Cast<IInterractable>();
                it.isUsing = true;   // the use key is down, or Interact() does nothing
            }
            var go = it.interactGO;
            string target = go != null ? go.name : null;
            string guid = go != null ? Sync.LootSync.GuidOf(go) : null;
            it.Interact();
            return new Dictionary<string, object> { ["target"] = target, ["id"] = guid };
        }

        private static Dictionary<string, object> CmdLook(Args args)
        {
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            if (args.Has("npc")) LookAtNpc(ResolveNpc(args.Str("npc")));
            else
            {
                bool hasYaw = args.TryFloat("yaw", out float yaw);
                bool hasPitch = args.TryFloat("pitch", out float pitch);
                if (!hasYaw && !hasPitch) throw new ArgumentException("look requires yaw=, pitch=, or npc=");
                ApplyLook(hasYaw ? yaw : (float?)null, hasPitch ? pitch : (float?)null);
            }
            var cam = PlayerCamera.instance;
            var body = cam != null && cam.playerBody != null ? cam.playerBody.transform : p.transform;
            var camT = GetCamTransform();
            return new Dictionary<string, object> { ["yaw"] = F(body.eulerAngles.y), ["pitch"] = F(cam != null ? cam.rotationX : (camT != null ? SignedPitch(camT) : 0f)) };
        }

        private static Dictionary<string, object> CmdCrouch(Args args)
        {
            var pm = PlayerMovement.instance ?? throw new InvalidOperationException("no PlayerMovement");
            bool want = args.ReqBool("on");
            if (pm.isCrouch != want) { if (want) pm.CrouchPressed(); else pm.CrouchReleased(); }
            return new Dictionary<string, object> { ["isCrouch"] = pm.isCrouch };
        }

        private static Dictionary<string, object> CmdGod(Args args)
        {
            DebugMenu.GodMode = args.ReqBool("on");
            return new Dictionary<string, object> { ["god"] = DebugMenu.GodMode };
        }

        private static Dictionary<string, object> CmdFpsCap(Args args)
        {
            if (args.Has("n")) BenchThrottle.Set((int)args.Float("n", 0f));
            else if (args.Has("fps")) BenchThrottle.Set((int)args.Float("fps", 0f));
            BenchThrottle.Tick();   // apply now so the reply shows the values in force, not the previous ones
            return new Dictionary<string, object> { ["cap"] = BenchThrottle.Cap, ["targetFrameRate"] = Application.targetFrameRate, ["vSyncCount"] = QualitySettings.vSyncCount, ["fps"] = F(Time.smoothDeltaTime > 0f ? 1f / Time.smoothDeltaTime : 0f) };
        }

        private static Dictionary<string, object> CmdNetStats(Args args)
        {
            var st = CoopNet.LiteStats;
            if (st == null) throw new InvalidOperationException("no LiteNetLib node");
            return new Dictionary<string, object> { ["packetsSent"] = st.PacketsSent, ["packetsReceived"] = st.PacketsReceived, ["bytesSent"] = st.BytesSent, ["bytesReceived"] = st.BytesReceived, ["packetLoss"] = st.PacketLoss };
        }


        private static Dictionary<string, object> CmdPdmg(Args args)
        {
            if (!CoopNet.IsHost) throw new InvalidOperationException("pdmg is host only");
            CoopNet.SendPlayerDamage(args.Float("amount", 0f), 0, args.Float("sick", 0f), (int)args.Float("flags", 0f));
            return new Dictionary<string, object> { ["sent"] = true };
        }

        private static Dictionary<string, object> CmdNetStop(Args args)
        {
            CoopNet.Stop();
            return new Dictionary<string, object> { ["running"] = CoopNet.IsRunning, ["myPlayerId"] = CoopNet.MyPlayerId };
        }

        private static Dictionary<string, object> CmdNetConnect(Args args)
        {
            CoopNet.Connect(args.Str("host") ?? "127.0.0.1", (int)args.Float("port", 9050f));
            return new Dictionary<string, object> { ["running"] = CoopNet.IsRunning };
        }

        private static Dictionary<string, object> CmdSick(Args args)
        {
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            if (args.Has("on")) p.isSicknessMode = args.Bool("on", true);
            if (args.TryFloat("pct", out float pct)) p.currentSicknessPercent = pct;
            return new Dictionary<string, object> { ["sicknessMode"] = p.isSicknessMode, ["sickness"] = F(p.currentSicknessPercent) };
        }

        private static Dictionary<string, object> CmdKeyPool(Args args)
        {
            var list = IronBlightMP.Sync.KeyItemSync.BenchPool(args.Str("give"), args.Str("remove"));
            return new Dictionary<string, object> { ["owned"] = list, ["count"] = list.Count };
        }

        private static Dictionary<string, object> CmdHeal(Args args)
        {
            var p = Player.instance ?? throw new InvalidOperationException("no local player");
            p.health = p.baseHealth > 0f ? p.baseHealth : 100f;
            return new Dictionary<string, object> { ["health"] = F(p.health) };
        }

        private static Dictionary<string, object> CmdDowned(Args args)
        {
            if (Player.instance == null) throw new InvalidOperationException("no local player");
            if (args.ReqBool("on")) DownedState.EnterDowned(); else DownedState.Revive();
            return new Dictionary<string, object> { ["isDowned"] = DownedState.IsDowned };
        }

        private static Dictionary<string, object> CmdDemo(Args args)
        {
            string step = args.ReqStr("step");
            DemoInput.RunStep(step);
            return new Dictionary<string, object> { ["step"] = step };
        }

        private static Dictionary<string, object> CmdKey(Args args)
        {
            string name = args.ReqStr("name");
            bool down = args.ReqBool("down");
            if (!Enum.TryParse<InputKey>(name, true, out InputKey key) || !Enum.IsDefined(typeof(InputKey), key) || key == InputKey.None)
                throw new ArgumentException($"unknown key '{name}'");
            var kb = Keyboard.current ?? throw new InvalidOperationException("no Keyboard.current");
            DemoInput.EnsureIgnoreFocus();
            DemoInput.SetControl(kb[key], down);
            if (down) _heldKeys.Add(key); else _heldKeys.Remove(key);
            return new Dictionary<string, object> { ["name"] = key.ToString(), ["down"] = down, ["held"] = _heldKeys.Count };
        }

        private static int ReleaseAllHeldKeys()
        {
            int count = _heldKeys.Count;
            if (count == 0) return 0;
            var kb = Keyboard.current;
            if (kb != null) foreach (var k in _heldKeys) { try { DemoInput.SetControl(kb[k], false); } catch { } }
            _heldKeys.Clear();
            return count;
        }

        private static Dictionary<string, object> CmdKeys(Args args)
        {
            if (args.Bool("release", false))
                return new Dictionary<string, object> { ["released"] = ReleaseAllHeldKeys(), ["held"] = new List<object>() };
            var held = new List<object>(_heldKeys.Count);
            foreach (var k in _heldKeys) held.Add(k.ToString());
            return new Dictionary<string, object> { ["held"] = held };
        }

        private static Dictionary<string, object> CmdSee(Args args)
        {
            var npc = ResolveNpc(args.ReqStr("id"));
            PlayerSync.PopulatePlayerTargets(_targetsBuf);
            Transform eye = npc.eye != null ? npc.eye : npc.transform;
            Vector3 eyePos = eye.position, eyeFwd = eye.forward;
            float sightRange = npc.sightRange, sightAngle = npc.sightAngle;
            int obstacleMask = npc.obstacleMask;
            IntPtr csPtr = ResolveCanSeeTarget(), csiPtr = ResolveCanSeeTargetInternal();

            var results = new List<object>(_targetsBuf.Count);
            bool savedCache = npc._cachedCanSeePlayer;
            float savedNext = npc._nextLOSCheckTime;
            try
            {
                for (int i = 0; i < _targetsBuf.Count; i++)
                {
                    var t = _targetsBuf[i];
                    if (t == null) continue;
                    Vector3 tpos = t.position, dir = tpos - eyePos;
                    float dist = dir.magnitude;
                    float angle = dist > 1e-4f ? Vector3.Angle(eyeFwd, dir) : 0f;

                    object coop = null, vanilla = null;
                    if (csPtr != IntPtr.Zero) { npc._nextLOSCheckTime = 0f; coop = CallCanSeeNative(csPtr, npc.Pointer, tpos); }
                    if (csiPtr != IntPtr.Zero) { npc._nextLOSCheckTime = 0f; vanilla = CallCanSeeNative(csiPtr, npc.Pointer, tpos); }

                    string blocker = null;
                    if (dist > 0.01f && Physics.Raycast(eyePos, dir / dist, out RaycastHit hit, dist, obstacleMask, QueryTriggerInteraction.Ignore))
                    {
                        var col = hit.collider;
                        blocker = $"{(col != null ? col.transform.root.name + "/" + col.gameObject.name : "?")} ({(col != null ? LayerMask.LayerToName(col.gameObject.layer) : "?")})";
                    }
                    results.Add(new Dictionary<string, object>
                    {
                        ["who"] = DescribeTarget(t), ["dist"] = F(dist), ["angle"] = F(angle),
                        ["sightRange"] = F(sightRange), ["sightAngle"] = F(sightAngle),
                        ["coop"] = coop, ["vanilla"] = vanilla, ["blocker"] = blocker,
                    });
                }
            }
            finally { npc._cachedCanSeePlayer = savedCache; npc._nextLOSCheckTime = savedNext; }
            return new Dictionary<string, object> { ["id"] = NpcId(npc), ["targets"] = results };
        }

        private static Dictionary<string, object> CmdScene(Args args)
        {
            string name = args.ReqStr("name");
            // Loading the Tutorial scene deletes the owner's save slots (the save folder is shared with the real install).
            if (name.IndexOf("Tutorial", StringComparison.OrdinalIgnoreCase) >= 0 && Environment.GetEnvironmentVariable("IBMP_ALLOW_TUTORIAL") != "1")
                throw new Exception("refused: the Tutorial scene deletes save slots; set IBMP_ALLOW_TUTORIAL=1 to force");
            var mm = MainMenu.instance;
            if (mm != null) mm.OnLoadLevel(name); else UnitySceneManager.LoadScene(name);
            return new Dictionary<string, object> { ["scene"] = name };
        }

        private static Dictionary<string, object> CmdNoFollow(Args args)
        {
            SceneSync.DebugNoFollow = args.Bool("on", true);
            return new Dictionary<string, object> { ["noFollow"] = SceneSync.DebugNoFollow };
        }

        private static Dictionary<string, object> CmdScenes(Args args)
        {
            var list = new List<object>();
            int n = UnitySceneManager.sceneCountInBuildSettings;
            for (int i = 0; i < n; i++) list.Add(UnityEngine.SceneManagement.SceneUtility.GetScenePathByBuildIndex(i));
            return new Dictionary<string, object> { ["scenes"] = list };
        }

        private static Dictionary<string, object> CmdMark(Args args)
        {
            string text = args.ReqStr("text");
            MelonLogger.Msg($"[aitest] MARK {text}");
            var p = Player.instance;
            int seq = PushEvent("mark", null, null, null, text, p != null, p != null ? p.transform.position : Vector3.zero);
            return new Dictionary<string, object> { ["seq"] = seq, ["text"] = text };
        }

        private static Dictionary<string, object> CmdEvents(Args args)
        {
            int since = args.Int("since", 0);
            string idFilter = args.Str("id", null);
            int max = Math.Clamp(args.Int("max", 200), 1, EventCapacity);

            var list = new List<object>();
            int lastSeq = since;
            if (_eventCount > 0)
            {
                int start = Math.Max(_seq - _eventCount + 1, since + 1);
                for (int s = start; s <= _seq && list.Count < max; s++)
                {
                    ref var ev = ref _ring[(s - 1) % EventCapacity];
                    if (!string.IsNullOrEmpty(idFilter) && (ev.Id == null || !ev.Id.StartsWith(idFilter, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    lastSeq = ev.Seq;
                    list.Add(new Dictionary<string, object>
                    {
                        ["seq"] = ev.Seq, ["t"] = ev.T, ["frame"] = ev.Frame, ["kind"] = ev.Kind,
                        ["id"] = ev.Id, ["name"] = ev.Name, ["from"] = ev.From, ["to"] = ev.To,
                        ["pos"] = ev.HasPos ? V(ev.Pos) : null,
                    });
                }
            }
            return new Dictionary<string, object> { ["events"] = list, ["next"] = list.Count >= max ? lastSeq : Math.Max(since, _seq) };
        }

        private static Dictionary<string, object> CmdTrace(Args args)
        {
            if (!args.ReqBool("on"))
            {
                string prevFile = _traceFile; int samples = _traceSamples;
                CloseTrace();
                return new Dictionary<string, object> { ["tracing"] = false, ["samples"] = samples, ["file"] = prevFile };
            }
            CloseTrace();
            _traceHz = Mathf.Clamp(args.Float("hz", 10f), 0.1f, 120f);
            string file = args.Str("file", null);
            if (string.IsNullOrEmpty(file)) file = Path.Combine(MelonEnvironment.UserDataDirectory, $"aitest-{Role()}.jsonl");
            string dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            _traceWriter = new StreamWriter(file, false, Encoding.UTF8);
            _traceFile = file; _traceSamples = 0; _traceLastAt = -1f;
            _traceSeenAlive.Clear();
            EnumerateNpcs(_npcBuf);
            for (int i = 0; i < _npcBuf.Count; i++) if (!SafeIsDead(_npcBuf[i])) _traceSeenAlive.Add(NpcId(_npcBuf[i]));
            return new Dictionary<string, object> { ["tracing"] = true, ["hz"] = F(_traceHz), ["file"] = _traceFile };
        }

        private static Dictionary<string, object> CmdNoises(Args args)
        {
            var player = Player.instance;
            if (args.Has("saveroom"))
            {
                if (player == null) throw new InvalidOperationException("No local player");
                player.isInSaveRoom = args.ReqBool("saveroom");
            }
            if (args.Has("silencer"))
            {
                var gun = GunHandler.instance;
                if (gun == null) throw new InvalidOperationException("No local gun handler");
                gun.hasSilencer = args.ReqBool("silencer");
            }
            if (args.TryFloat("make", out float radius))
            {
                if (!float.IsFinite(radius)) throw new ArgumentException("make requires a finite radius");
                if (player == null || !NoiseDetours.BenchMake(player.transform.position, radius))
                    throw new InvalidOperationException("Local distraction entry unavailable");
            }
            if (args.TryFloat("fall", out float speed))
            {
                if (!float.IsFinite(speed) || speed < 0f) throw new ArgumentException("fall requires a finite nonnegative speed");
                var movement = PlayerMovement.instance;
                if (movement == null) throw new InvalidOperationException("No local player movement");
                movement.vertSpeed = -speed;
                movement.playLandSound = true;
            }
            if (args.Has("hunt"))   // a hunting tank answers noise with the "Tank Sus" sounds
                foreach (var entry in TankSync.All())
                    if (entry.Tank != null) entry.Tank.huntPlayer = args.ReqBool("hunt");
            return NoiseSync.Bench();
        }

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private delegate int GetAmmoFromBoxDel(IntPtr self, int requestAmount, IntPtr methodInfo);
        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private delegate void TryAddItemDel(IntPtr self, IntPtr obj, IntPtr item, int ammoCount, byte isDropMelee, IntPtr methodInfo);
        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private delegate void SetBackpackDel(IntPtr self, int backpack, IntPtr methodInfo);

        private static GetAmmoFromBoxDel _getAmmoFromBoxFn;
        private static TryAddItemDel _tryAddItemFn;
        private static SetBackpackDel _setBackpackFn;

        private static Dictionary<string, object> DbgInvSnapshot(PlayerInventory inv)
        {
            var itemsList = new List<Dictionary<string, object>>();
            int ammoBoxes = 0;
            if (inv?.items != null)
            {
                for (int i = 0; i < inv.items.Count; i++)
                {
                    var it = inv.items[i];
                    if (it == null) continue;
                    var row = new Dictionary<string, object> { ["name"] = it.name, ["kind"] = it.GetIl2CppType().Name };
                    var a = it.TryCast<Ammo>();
                    if (a != null) { row["ammoType"] = a.ammoType.ToString(); row["bulletPerBox"] = a.bulletPerBox; ammoBoxes++; }
                    var g = it.TryCast<Gun>();
                    if (g != null) { row["gunType"] = g.gunType.ToString(); row["ammoCount"] = g.ammoCount; row["baseAmmoCount"] = g.baseAmmoCount; row["isMelee"] = g.isMelee; }
                    itemsList.Add(row);
                }
            }
            var qs = new List<string>();
            if (inv?.quickSlotGuns != null)
                for (int i = 0; i < inv.quickSlotGuns.Length; i++)
                    qs.Add(inv.quickSlotGuns[i]?.name);
            string active = null;
            var p = Player.instance;
            if (p?.weapons != null)
                for (int i = 0; i < p.weapons.Count; i++)
                    if (p.weapons[i] != null && p.weapons[i].activeSelf) { active = p.weapons[i].name; break; }
            // Which melee model GunHandler.OnEnable left showing (normal / damaged / broken).
            string meleeModel = null, ghGun = null;
            try
            {
                var gh = GunHandler.instance;
                if (gh != null && gh.isMeleeWeapon)
                    meleeModel = gh.brokenMeleeModel != null && gh.brokenMeleeModel.activeSelf ? "broken"
                        : gh.damagedMeleeModel != null && gh.damagedMeleeModel.activeSelf ? "damaged"
                        : gh.normalMeleeModel != null && gh.normalMeleeModel.activeSelf ? "normal" : "none";
                ghGun = gh?.currentGun?.name;
            }
            catch { }
            int ioCount = -1;
            try { ioCount = UnityEngine.Object.FindObjectsOfType<InteractionObject>()?.Length ?? -1; } catch { }
            return new Dictionary<string, object>
            {
                ["maxItems"] = inv?.maxItems ?? 0,
                ["count"] = inv?.items?.Count ?? 0,
                ["ammoBoxes"] = ammoBoxes,
                ["items"] = itemsList,
                ["quickSlots"] = qs,
                ["activeWeapon"] = active,
                ["handlerGun"] = ghGun,
                ["meleeModel"] = meleeModel,
                ["menuOpen"] = DebugMenu.IsOpen,
                ["ammo"] = inv == null ? null : new Dictionary<string, object>
                {
                    ["pistol"] = inv.pistolAmmoCount, ["pistolBox"] = inv.pistolAmmoMax,
                    ["shotgun"] = inv.shotgunAmmoCount, ["shotgunBox"] = inv.shotgunAmmoMax,
                    ["smg"] = inv.smgAmmoCount, ["smgBox"] = inv.smgAmmoMax,
                    ["rifle"] = inv.rifleAmmoCount, ["rifleBox"] = inv.rifleAmmoMax,
                    ["revolver"] = inv.revolverAmmoCount, ["revolverBox"] = inv.revolverAmmoMax,
                    ["ar"] = inv.assaultRifleAmmoCount, ["arBox"] = inv.assaultRifleAmmoMax,
                },
                ["interactionObjects"] = ioCount,
                ["status"] = DebugMenu.LastStatus,
            };
        }

        private static Ammo.Type ParseAmmoType(string s)
        {
            switch ((s ?? "").ToLowerInvariant())
            {
                case "pistol": return Ammo.Type.pistol;
                case "shotgun": return Ammo.Type.shotgun;
                case "smg": return Ammo.Type.smg;
                case "rifle": return Ammo.Type.rifle;
                case "revolver": return Ammo.Type.revolver;
                case "ar": case "assaultrifle": return Ammo.Type.assaultRifle;
                default: throw new ArgumentException($"unknown ammo type: '{s}'");
            }
        }

        private static Dictionary<string, object> CmdDbgMenu(Args args)
        {
            var inv = PlayerInventory.instance;
            if (inv == null) throw new InvalidOperationException("PlayerInventory.instance is null");
            string op = args.ReqStr("op").ToLowerInvariant();
            var res = new Dictionary<string, object> { ["op"] = op };

            switch (op)
            {
                case "dump":
                    break;
                case "menu":
                    DebugMenu.SetOpen(args.Int("open", 1) != 0);
                    break;
                case "reset":
                    if (inv.items != null) inv.items.Clear();
                    if (inv.quickSlotGuns != null) for (int i = 0; i < inv.quickSlotGuns.Length; i++) inv.quickSlotGuns[i] = null;
                    inv.pistolAmmoCount = 0; inv.shotgunAmmoCount = 0; inv.smgAmmoCount = 0;
                    inv.rifleAmmoCount = 0; inv.revolverAmmoCount = 0; inv.assaultRifleAmmoCount = 0;
                    if (_setBackpackFn == null)
                    {
                        var bp = NativeHooks.ResolveNative(typeof(PlayerInventory), nameof(PlayerInventory.SetBackpack),
                            new[] { typeof(PlayerInventory.Backpack) }, "PlayerInventory.SetBackpack");
                        if (bp != IntPtr.Zero) _setBackpackFn = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<SetBackpackDel>(bp);
                    }
                    _setBackpackFn?.Invoke(inv.Pointer, (int)PlayerInventory.Backpack.small, IntPtr.Zero);
                    InventoryUI.instance?.SetWeaponSlots();
                    break;
                case "grant_ammo":
                    int added = DebugMenu.GrantAmmo(inv, ParseAmmoType(args.ReqStr("type")), args.Int("amount", 10), out bool full);
                    res["added"] = added; res["backpackFull"] = full;
                    break;
                case "refill":
                    res["message"] = DebugMenu.RefillAllAmmo();
                    break;
                case "grant_weapon":
                    res["ok"] = DebugMenu.GrantWeapon(DebugMenu.ResolveGun(args.ReqStr("id")));
                    break;
                case "equip_weapon":
                    string wid = args.ReqStr("id");
                    DebugMenu.EquipWeapon(DebugMenu.ResolveGun(wid), wid);
                    break;
                case "grant_all":
                    DebugMenu.GrantAllWeapons();
                    break;
                case "catalog":
                    res["catalog"] = DebugMenu.GetSpawnCatalog();
                    break;
                case "spawn":
                    if (args.Has("ammo")) DebugMenu.SetSpawnAmmo(args.Int("ammo", 30));
                    res["ok"] = DebugMenu.SpawnItemOnGround(args.ReqStr("name"));
                    break;
                case "break_melee":
                    var mg = DebugMenu.ResolveGun(args.ReqStr("id"));
                    if (mg == null) throw new ArgumentException("unknown weapon");
                    mg.ammoCount = 0;
                    res["ammoCount"] = mg.ammoCount;
                    break;
                case "get_ammo":
                    var gh = GunHandler.instance;
                    if (gh == null) throw new InvalidOperationException("GunHandler.instance is null");
                    if (_getAmmoFromBoxFn == null)
                    {
                        var p = NativeHooks.ResolveNative(typeof(GunHandler), nameof(GunHandler.GetAmmoFromBox),
                            new[] { typeof(int) }, "GunHandler.GetAmmoFromBox");
                        if (p != IntPtr.Zero) _getAmmoFromBoxFn = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<GetAmmoFromBoxDel>(p);
                    }
                    res["got"] = _getAmmoFromBoxFn != null ? _getAmmoFromBoxFn(gh.Pointer, args.Int("amount", 10), IntPtr.Zero) : -1;
                    break;
                case "swing":
                    var mgh = GunHandler.instance;
                    if (mgh == null) throw new InvalidOperationException("GunHandler.instance is null");
                    mgh.AttackMelee();
                    break;
                case "pickup":
                    var player = Player.instance;
                    if (player == null) throw new InvalidOperationException("Player.instance is null");
                    var ios = UnityEngine.Object.FindObjectsOfType<InteractionObject>();
                    InteractionObject best = null;
                    float bestD = float.MaxValue;
                    var pp = player.transform.position;
                    if (ios != null)
                        foreach (var io in ios)
                            if (io != null && io.isPlayerDropped)
                            {
                                float d = (io.transform.position - pp).sqrMagnitude;
                                if (d < bestD) { bestD = d; best = io; }
                            }
                    if (best == null) { res["picked"] = false; break; }
                    var oss = best.GetComponent<ObjectStateSave>();
                    res["pickedObj"] = best.name;
                    res["pickedAmmo"] = best.ammoCount;
                    res["isPlayerDropped"] = best.isPlayerDropped;
                    res["hasObjectStateSave"] = oss != null;
                    if (_tryAddItemFn == null)
                    {
                        var p = NativeHooks.ResolveNative(typeof(PlayerInventory), nameof(PlayerInventory.TryAddItem),
                            new[] { typeof(GameObject), typeof(AbstractInventoryItem), typeof(int), typeof(bool) }, "PlayerInventory.TryAddItem");
                        if (p != IntPtr.Zero) _tryAddItemFn = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<TryAddItemDel>(p);
                    }
                    if (_tryAddItemFn != null && best.item != null)
                    {
                        _tryAddItemFn(inv.Pointer, best.gameObject.Pointer, best.item.Pointer, best.ammoCount, 0, IntPtr.Zero);
                        res["picked"] = true;
                    }
                    else res["picked"] = false;
                    break;
                default:
                    throw new ArgumentException($"unknown op: '{op}'");
            }
            res["inv"] = DbgInvSnapshot(inv);
            return res;
        }

        private static Dictionary<string, object> CmdCoopMenu(Args a)
        {
            string op = (a.Str("op", "state") ?? "state").ToLowerInvariant();
            switch (op)
            {
                case "open": IronBlightMP.UI.LobbyMenu.OpenFromMainMenu(); break;
                case "close": IronBlightMP.UI.LobbyMenu.CloseAndLeave(); break;
                case "save": IronBlightMP.UI.LobbyMenu.ShowSaveView(); break;
                case "back": IronBlightMP.UI.LobbyMenu.ShowPlayersView(); break;
                case "start": IronBlightMP.UI.LobbyMenu.ClickStart(); break;
                case "newgame": IronBlightMP.UI.LobbyMenu.ClickNewCampaign(); break;
                case "slot": CampaignSlots.Select(a.Int("n", 0)); IronBlightMP.UI.LobbyMenu.OnSlotChanged(); break;
                case "vanillaload": { var mc = UnityEngine.Object.FindObjectOfType<Il2Cpp.MainMenuCaller>(); mc?.OnDisplaySaveSlotsToTexts(); var c = IronBlightMP.UI.MenuClone.Find("Canvas/LoadGameMenu/Content"); c?.gameObject.SetActive(true); break; }   // dev: open the vanilla Load Game panel for visual reference
                case "click":   // dev: fire a real Button.onClick (exercises our listeners) by GameObject name
                {
                    string n = a.ReqStr("name");
                    foreach (var b in UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.UI.Button>())
                        if (b != null && b.name == n && b.gameObject.activeInHierarchy) { b.onClick.Invoke(); break; }
                    break;
                }
                case "name": PlayerSync.SetPeerName(0, a.ReqStr("text")); break;   // the teammate's name in the list
                case "forcecolor": PlayerColors.BenchForce(a.Int("n", 0)); break;
                case "state": break;
                default: throw new ArgumentException($"unknown coopmenu op '{op}'");
            }
            return new Dictionary<string, object>
            {
                ["state"] = CoopSession.Current.ToString(),
                ["verified"] = SaveSync.RedirectVerified,
                ["folder"] = SaveSync.CoopFolder ?? "",
                ["open"] = IronBlightMP.UI.LobbyMenu.IsOpen,
                ["campaign"] = CampaignSlots.Selected,
                ["rows"] = IronBlightMP.UI.LobbyMenu.RowTexts(),
                ["colors"] = PlayerColors.Bench()
            };
        }

        private static Dictionary<string, object> CmdHelp(Args args)
        {
            var d = new Dictionary<string, object>(CommandDefs.Length);
            for (int i = 0; i < CommandDefs.Length; i++) d[CommandDefs[i].Name] = CommandDefs[i].Usage;
            return new Dictionary<string, object> { ["commands"] = d };
        }

        // ---- Event ring buffer & throttled state scanner ---------------------------------------

        private static int PushEvent(string kind, string id, string name, object from, object to, bool hasPos, Vector3 pos)
        {
            int seq = ++_seq;
            _ring[(seq - 1) % EventCapacity] = new EventRec
            {
                Seq = seq, Frame = Time.frameCount, T = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Kind = kind, Id = id, Name = name, From = from, To = to, HasPos = hasPos, Pos = pos,
            };
            if (_eventCount < EventCapacity) _eventCount++;
            return seq;
        }

        private static void ScanEvents()
        {
            float now = Time.unscaledTime;
            if (_lastScanAt >= 0f && now - _lastScanAt < ScanInterval) return;
            _lastScanAt = now;
            _scanStamp++;

            string curScene = UnitySceneManager.GetActiveScene().name ?? "";
            if (_lastScene != curScene)
            {
                if (_lastScene != null) PushEvent("scene", null, null, _lastScene, curScene, false, Vector3.zero);
                _lastScene = curScene;
                AiPaused = false;
                _npcSnaps.Clear();
            }

            EnumerateNpcs(_npcBuf);
            for (int i = 0; i < _npcBuf.Count; i++)
            {
                var n = _npcBuf[i];
                int iid = n.GetInstanceID();
                string id = NpcId(n), name = n.name, target = DescribeTarget(n.npcTarget);
                Vector3 pos = n.transform.position;
                bool alert = n.IsAlert, attack = n.isAttackingPlayer, attackDoor = n.isAttackingDoor, inRange = n.isInAttackRange, dead = SafeIsDead(n);
                float health = n.health;

                if (!_npcSnaps.TryGetValue(iid, out var prev))
                    PushEvent("spawn", id, name, null, n.npcVariant.ToString(), true, pos);
                else
                {
                    if (prev.Alert != alert) PushEvent("alert", id, name, prev.Alert, alert, true, pos);
                    if (prev.Target != target) PushEvent("target", id, name, prev.Target, target, true, pos);
                    if (prev.Attack != attack) PushEvent("attack", id, name, prev.Attack, attack, true, pos);
                    if (prev.AttackDoor != attackDoor) PushEvent("attackDoor", id, name, prev.AttackDoor, attackDoor, true, pos);
                    if (prev.InRange != inRange) PushEvent("inRange", id, name, prev.InRange, inRange, true, pos);
                    if (prev.Dead != dead) PushEvent("dead", id, name, prev.Dead, dead, true, pos);
                    if (Mathf.Abs(prev.Health - health) > 0.001f) PushEvent("health", id, name, F(prev.Health), F(health), true, pos);
                }
                _npcSnaps[iid] = new NpcSnap { Id = id, Name = name, Target = target, Alert = alert, Attack = attack, AttackDoor = attackDoor, InRange = inRange, Dead = dead, Health = health, Pos = pos, Stamp = _scanStamp };
            }

            _staleKeys.Clear();
            foreach (var kv in _npcSnaps) if (kv.Value.Stamp != _scanStamp) _staleKeys.Add(kv.Key);
            for (int i = 0; i < _staleKeys.Count; i++)
            {
                var prev = _npcSnaps[_staleKeys[i]];
                PushEvent("despawn", prev.Id, prev.Name, null, null, true, prev.Pos);
                _npcSnaps.Remove(_staleKeys[i]);
            }

            var p = Player.instance;
            if (p != null)
            {
                float hp = p.health; bool downed = DownedState.IsDowned; Vector3 ppos = p.transform.position;
                if (_hasPlayerSnap)
                {
                    if (Mathf.Abs(_lastPlayerHealth - hp) > 0.001f) PushEvent("playerHealth", null, null, F(_lastPlayerHealth), F(hp), true, ppos);
                    if (_lastPlayerDowned != downed) PushEvent("playerDowned", null, null, _lastPlayerDowned, downed, true, ppos);
                }
                _hasPlayerSnap = true; _lastPlayerHealth = hp; _lastPlayerDowned = downed;
            }
            else _hasPlayerSnap = false;

            foreach (var (key, go, _) in PlayerSync.DebugAvatars())
            {
                Vector3 apos = go.transform.position;
                if (!_avatarSnaps.ContainsKey(key)) PushEvent("avatar", key.ToString(CultureInfo.InvariantCulture), go.name, null, "add", true, apos);
                _avatarSnaps[key] = new AvatarSnap { Name = go.name, Pos = apos, Stamp = _scanStamp };
            }
            _staleKeys.Clear();
            foreach (var kv in _avatarSnaps) if (kv.Value.Stamp != _scanStamp) _staleKeys.Add(kv.Key);
            for (int i = 0; i < _staleKeys.Count; i++)
            {
                int key = _staleKeys[i];
                var prev = _avatarSnaps[key];
                PushEvent("avatar", key.ToString(CultureInfo.InvariantCulture), prev.Name, "present", "remove", true, prev.Pos);
                _avatarSnaps.Remove(key);
            }
        }

        // ---- JSONL trace sampler ---------------------------------------------------------------

        private static void CloseTrace()
        {
            if (_traceWriter != null) { try { _traceWriter.Flush(); _traceWriter.Dispose(); } catch { } _traceWriter = null; }
            _traceFile = null; _traceSamples = 0; _traceLastAt = -1f; _traceSeenAlive.Clear();
        }

        private static void TickTrace()
        {
            if (_traceWriter == null) return;
            float now = Time.unscaledTime;
            if (_traceLastAt >= 0f && now - _traceLastAt < 1f / _traceHz) return;
            _traceLastAt = now;

            var p = Player.instance;
            var camT = GetCamTransform();
            Vector3? pp = p != null ? p.transform.position : (Vector3?)null;
            object playerObj = p != null ? new Dictionary<string, object>
            {
                ["pos"] = V(p.transform.position),
                ["yaw"] = F(camT != null ? camT.eulerAngles.y : p.transform.eulerAngles.y),
                ["health"] = F(p.health),
            } : null;

            EnumerateNpcs(_npcBuf);
            var npcs = new List<object>(_npcBuf.Count);
            for (int i = 0; i < _npcBuf.Count; i++)
            {
                var n = _npcBuf[i];
                string id = NpcId(n);
                if (!SafeIsDead(n)) { _traceSeenAlive.Add(id); npcs.Add(NpcSummary(n, pp)); }
                else if (_traceSeenAlive.Contains(id)) npcs.Add(NpcSummary(n, pp));
            }

            var sample = new Dictionary<string, object>
            {
                ["t"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["frame"] = Time.frameCount,
                ["player"] = playerObj, ["avatars"] = BuildAvatarsList(), ["npcs"] = npcs,
            };
            try { _traceWriter.WriteLine(JsonSerializer.Serialize(sample)); _traceWriter.Flush(); _traceSamples++; }
            catch (Exception e) { MelonLogger.Warning("[aitest] trace write failed, stopping trace: " + e.Message); CloseTrace(); }
        }
    }
}
