using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using SSMP.Api.Client;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BossRule;

/// <summary>
/// BossRule's part in each player's game: holds a boss fight's start until everyone is in the arena (every game runs
/// its own arena, so every game holds), lets a player who goes down in the fight watch, and keeps the room's cutscenes
/// in step (CutsceneFollower).
/// </summary>
internal class BossRuleClientAddon : ClientAddon {
    private readonly IReadOnlyList<BossEntry> _bosses;
    private StartGate? _gate;
    private Spectate? _spectate;
    private Rebind? _rebind;
    private TeleportHost? _travel;
    private ArenaFollower? _follower;
    private CutsceneFollower? _cutscenes;
    private readonly IReadOnlyList<CutsceneEntry> _cutsceneCatalog;
    private RoomEnd? _roomEnd;
    private bool _wantArm;
    private bool _connected;
    private float _nextArmTry;
    private float _nextReadyLook;
    private string? _readySent;
    private System.Action<string>? _sendReady;

    public BossRuleClientAddon(IReadOnlyList<BossEntry> bosses, IReadOnlyList<CutsceneEntry> cutscenes) {
        _bosses = bosses;
        _cutsceneCatalog = cutscenes;
    }

    protected override string Name => "BossRule";

    protected override string Version => BossRulePlugin.Version;

    public override bool NeedsNetwork => true;

    public override uint ApiVersion => 1;

    public override void Initialize(IClientApi clientApi) {
        var sender = clientApi.NetClient.GetNetworkSender<BossPacketId>(this);
        var receiver = clientApi.NetClient.GetNetworkReceiver<BossPacketId>(this, BossPacket.Create);
        _travel = new TeleportHost(clientApi, () => _connected,
            packet => sender.SendCollectionData(BossPacketId.HostTravel, packet));
        clientApi.CommandManager.RegisterCommand(_travel);
        receiver.RegisterPacketHandler<HostTravel>(BossPacketId.HostTravel, _travel.Receive);
        receiver.RegisterPacketHandler<WaitStatus>(BossPacketId.WaitStatus, packet => {
            if (packet.Message != "") clientApi.UiManager.ChatBox.AddMessage(packet.Message);
        });

        _spectate = new Spectate(clientApi.ClientManager, _bosses,
            scene => sender.SendSingleData(BossPacketId.Downed, new Downed { Scene = scene }),
            scene => sender.SendSingleData(BossPacketId.BossDefeated, new BossDefeated { Scene = scene }));
        // (Rebind) downs, rescues and window ends go as collection data: the server's news for a room can come in pairs
        _rebind = new Rebind(clientApi.ClientManager, m => sender.SendCollectionData(BossPacketId.Rebind, m),
            () => _cutscenes?.Playing == true);
        receiver.RegisterPacketHandler<RebindMessage>(BossPacketId.Rebind, m => _rebind.Received(m));
        clientApi.ClientManager.PlayerLeaveSceneEvent += player => {
            _rebind.Forget(player.Id);
            _spectate.Forget(player.Id);
        };
        clientApi.ClientManager.PlayerDisconnectEvent += player => {
            _rebind.Forget(player.Id);
            _spectate.Forget(player.Id);
        };
        receiver.RegisterPacketHandler<FightStarted>(BossPacketId.FightStarted, packet => {
            _spectate.OnFightStarted(packet);
            _gate?.FollowStart(packet.Scene, packet.Flag);
        });
        receiver.RegisterPacketHandler<BossReady>(BossPacketId.BossReady, packet => {
            StartGate.Loaded.Ready(packet.Player, packet.Scene);
            Debug.Log($"[BossRule] Player {packet.Player}'s game has the boss of {packet.Scene}");
        });
        // A player who comes into this room learns that this game has its boss (they missed the first word); one who
        // leaves it, or the game, has to say so again
        clientApi.ClientManager.PlayerEnterSceneEvent += _ => {
            _readySent = null;
            ArenaWins.PlayerEntered();
        };
        clientApi.ClientManager.PlayerLeaveSceneEvent += player => StartGate.Loaded.Forget(player.Id);
        clientApi.ClientManager.PlayerDisconnectEvent += player => StartGate.Loaded.Forget(player.Id);
        _sendReady = scene => sender.SendSingleData(BossPacketId.BossReady, new BossReady { Scene = scene });
        receiver.RegisterPacketHandler<Outcome>(BossPacketId.Outcome, packet => {
            _spectate.OnOutcome(packet);
            var kind = (OutcomeKind) packet.Kind;
            if (kind is OutcomeKind.Won or OutcomeKind.Wiped) _gate?.CancelFollowStart(packet.Scene);
            if (kind == OutcomeKind.Won) {
                _gate?.EndFollowed(packet.Scene);
                _gate?.Won(packet.Scene);
            }
        });

        // print only (a gate's friend's ground bell up 0.69 s after the host's): each arena follow message with its
        // time in both games, so a late one, or one a second in the same send replaced (single data), shows
        void SendFollow(string scene, string flag, string state) {
            Debug.Log($"[BossRule] ArenaFollow sent: {state} ({scene})");
            var follow = new ArenaFollow { Scene = scene, Flag = flag, State = state };
            sender.SendCollectionData(BossPacketId.ArenaFollow, follow);
        }

        _follower = new ArenaFollower(SendFollow);
        _roomEnd = new RoomEnd(SendFollow);
        DoorBells.Send = state => {
            var scene = GameManager.SilentInstance?.sceneName;
            if (_connected && _bosses.FirstOrDefault(e => e.Scene == scene) is { } room) {
                SendFollow(room.Scene, room.Flag, state);
            }
        };
        // A cutscene's states go as collection data, each one numbered: as single data a second state in one send
        // overwrote the first. The server sends them to the room's other players only
        _cutscenes = new CutsceneFollower(_cutsceneCatalog, (scene, name, state, seq) => {
            if (_connected) {
                sender.SendCollectionData(BossPacketId.CutsceneState,
                    new CutsceneState { Scene = scene, Name = name, State = state, Seq = seq });
            }
        }, () => clientApi.ClientManager.IsSceneHost);
        // SSMP hands a collection's items to the handler one by one, in their order
        receiver.RegisterPacketHandler<CutsceneState>(BossPacketId.CutsceneState, s => {
            if (!Conductors.Received(s.Scene, s.Name, s.State, s.Seq)) _cutscenes?.Received(s.Scene, s.Name, s.State, s.Seq);
        });
        // (Silkbound) a fight's conductor: its states go as a cutscene's do, its seed in the number
        Conductors.Send = (scene, name, state, seed) => {
            if (_connected) {
                sender.SendCollectionData(BossPacketId.CutsceneState,
                    new CutsceneState { Scene = scene, Name = name, State = state, Seq = seed });
            }
        };
        Conductors.SceneHost = () => !_connected || clientApi.ClientManager.IsSceneHost;
        GroundBells.Send = DoorBells.Send;
        GroundBells.NotSceneHost = () => _connected && !clientApi.ClientManager.IsSceneHost;
        // (coop, 0.3.23) stamped as it goes: how long this game was frozen just before (FrameGaps)
        MultiHits.Send = message => DoorBells.Send(MultiHitPath.Stamp(message, MultiHits.Frozen()));
        MultiHits.NotSceneHost = GroundBells.NotSceneHost;
        MultiHits.SceneHost = () => _connected && clientApi.ClientManager.IsSceneHost;
        MultiHits.Username = () => clientApi.ClientManager.Username;
        MultiHits.PlayerObject = name => clientApi.ClientManager.Players
            .FirstOrDefault(p => p.Username == name && p.IsInLocalScene)?.PlayerObject;
        ArenaWins.Send = (scene, state) => SendFollow(scene, "", state);
        FreeStarts.Send = DoorBells.Send;  // to the room's other players, as the door bells go
        TrapFollow.Send = (scene, state) => SendFollow(scene, "", state);  // any room, as arena wins go
        BenchBells.Send = TrapFollow.Send;  // (0.3.21) a struck bench bell, to the room's other players
        ContactFollow.Send = TrapFollow.Send;  // (0.3.21) a box that brings things out, to the room's other players
        HiddenAreas.Friends = () => clientApi.ClientManager.Players
            .Where(p => p.IsInLocalScene && p.PlayerObject != null).Select(p => p.PlayerObject!);
        PerformWake.Send = (scene, state) => SendFollow(scene, "", state);
        ArenaWins.SceneHost = MultiHits.SceneHost;
        ArenaWins.NotSceneHost = GroundBells.NotSceneHost;
        ArenaWins.CatalogRoom = scene => _bosses.Any(e => e.Scene == scene);
        clientApi.ClientManager.SceneHostChangedEvent += ArenaWaves.OnSceneHostChanged;
        receiver.RegisterPacketHandler<ArenaFollow>(BossPacketId.ArenaFollow, packet => {
            Debug.Log($"[BossRule] ArenaFollow received: {packet.State} ({packet.Scene})");
            // (0.3.21) another player's set state that keeps a game static (the Lech's wound): this game keeps it
            // too, in any room, so it reads it on its next entry; the word goes on to the room's echo below
            if (packet.State.StartsWith(TrapFollow.Prefix)) TrapFollow.KeepStatic(packet.State.Substring(TrapFollow.Prefix.Length));
            if (GameManager.SilentInstance?.sceneName != packet.Scene) return;
            // another player's hero was caught by a boss's multi-hitter there: the scene host's game sends its connect
            if (packet.State.StartsWith(MultiHits.Prefix)) {
                MultiHits.Received(packet.State.Substring(MultiHits.Prefix.Length));
                return;
            }

            // the scene host's ground bell holder rose: this game's rises too, if it follows the scene host
            if (packet.State.StartsWith(GroundBells.Prefix)) {
                GroundBells.Echo(packet.State.Substring(GroundBells.Prefix.Length));
                return;
            }

            // the scene host's game won an ordinary arena: this game's ends too
            if (packet.State.StartsWith(ArenaWins.Prefix)) {
                ArenaWins.Received(packet.Scene, packet.State.Substring(ArenaWins.Prefix.Length));
                return;
            }

            // the scene host's game started an ordinary arena or one of its waves: this game's follows
            if (packet.State.StartsWith(ArenaWaves.Prefix)) {
                ArenaWaves.Received(packet.Scene, packet.State.Substring(ArenaWaves.Prefix.Length));
                return;
            }

            // (0.3.23) another game's fight in this room is on: a game that came in after its start starts its own
            if (packet.State.StartsWith(FreeStarts.RunningPrefix)) {
                FreeStarts.Late(packet.State.Substring(FreeStarts.RunningPrefix.Length));
                return;
            }

            // (0.3.23) another game's fight in this room is on: a game that came in after its start starts its own
            if (packet.State.StartsWith(FreeStarts.RunningPrefix)) {
                FreeStarts.Late(packet.State.Substring(FreeStarts.RunningPrefix.Length));
                return;
            }

            // another player freed the room's boss from its trap: this game's frees too, the scene host's as well
            if (packet.State.StartsWith(FreeStarts.Prefix)) {
                FreeStarts.Echo(packet.State.Substring(FreeStarts.Prefix.Length));
                return;
            }

            // another player set off terrain there (a crumble, a boulder): this game's same object goes too
            if (packet.State.StartsWith(TrapFollow.Prefix)) {
                TrapFollow.Echo(packet.State.Substring(TrapFollow.Prefix.Length));
                return;
            }
            // another player struck a bench bell there: this game's swings and rings the same way
            if (packet.State.StartsWith(BenchBells.Prefix)) {
                BenchBells.Echo(packet.State.Substring(BenchBells.Prefix.Length));
                return;
            }
            // another player's body set off a box that brings things out (Bone_10's Bone Crawler): this game's goes too
            if (packet.State.StartsWith(ContactFollow.Prefix)) {
                ContactFollow.Echo(packet.State.Substring(ContactFollow.Prefix.Length));
                return;
            }
            if (packet.State.StartsWith(PerformWake.Prefix)) {
                PerformWake.Echo(packet.State.Substring(PerformWake.Prefix.Length));
                return;
            }

            // the door bells shake in every game but the sender's, the scene host's too
            if (packet.State is DoorBells.Start or DoorBells.Stop) {
                DoorBells.Echo(packet.State);
                return;
            }

            // the scene host's intro reached an echo state: every other game runs it on its own arena
            if (packet.State.StartsWith(ArenaFollower.EchoPrefix)) {
                if (_bosses.FirstOrDefault(e => e.Flag == packet.Flag && e.Scene == packet.Scene) is { } echoed) {
                    ArenaFollower.EchoState(echoed, packet.State.Substring(ArenaFollower.EchoPrefix.Length));
                }

                return;
            }

            // another game's room reached its own end (the Widow's, run where a player rang her shrine): this one too,
            // whichever game is the scene host now
            if (packet.State.StartsWith(RoomEnd.Prefix)) {
                if (_bosses.FirstOrDefault(e => e.Flag == packet.Flag && e.Scene == packet.Scene) is { } ended) {
                    RoomEnd.Follow(ended, packet.State.Substring(RoomEnd.Prefix.Length));
                }

                return;
            }

            if (clientApi.ClientManager.IsSceneHost) return;
            if (_bosses.FirstOrDefault(e => e.Flag == packet.Flag && e.Scene == packet.Scene) is { } entry) {
                ArenaFollower.FollowArena(entry, packet.State);
            }
        });

        SharedReports.Notify = message => clientApi.UiManager.ChatBox.AddMessage(message);
        SharedReports.Send = part => sender.SendCollectionData(BossPacketId.Report, part);
        receiver.RegisterPacketHandler<ReportPart>(BossPacketId.Report, SharedReports.Receive);
        Marks.Connect(clientApi, mark => sender.SendCollectionData(BossPacketId.Mark, mark));
        // (coop, 0.3.23.3) this player's cutscene skip goes to every other player; theirs skip this game's in that room
        SharedSkips.Send = (scene, count) => {
            if (_connected) {
                sender.SendSingleData(BossPacketId.CutsceneSkip, new CutsceneSkip { Scene = scene, Count = (ushort) count });
            }
        };
        receiver.RegisterPacketHandler<CutsceneSkip>(BossPacketId.CutsceneSkip, SharedSkips.Received);
        // (coop) A friend's talk: this game's pages and quests go out while connected; theirs come in to the box or the chat
        DialogueHooks.Username = () => clientApi.ClientManager.Username;
        DialogueChat.AddMessage = line => clientApi.UiManager.ChatBox.AddMessage(line);
        receiver.RegisterPacketHandler<DialogueMessage>(BossPacketId.Dialogue, message => DialogueChat.Received(message.Body));
        receiver.RegisterPacketHandler<Mark>(BossPacketId.Mark, Marks.Received);
        receiver.RegisterPacketHandler<DropTaken>(BossPacketId.DropTaken, DropShare.Received);
        receiver.RegisterPacketHandler<TollCoins>(BossPacketId.TollCoins, TollFollow.Received);
        receiver.RegisterPacketHandler<CoinTake>(BossPacketId.CoinTake, SharedCoins.Received);
        receiver.RegisterPacketHandler<CoinFling>(BossPacketId.CoinFling, SharedCoins.ReceivedFling);
        receiver.RegisterPacketHandler<WorldRumble>(BossPacketId.WorldRumble, r => WorldRumbles.Received(r.Scene, r.Manager, r.Seed));
        receiver.RegisterPacketHandler<RandomChildrenPicked>(BossPacketId.RandomChildren, r => RandomChildren.Received(r.Scene, r.Path, r.Children));
        receiver.RegisterPacketHandler<GreetingState>(BossPacketId.Greeting, GreetingFollow.Received);
        receiver.RegisterPacketHandler<FightFrame>(BossPacketId.Fight, FightFollow.Received);
        // (Silkbound, remote fishing) the other players' lures and lines
        receiver.RegisterPacketHandler<LurePlace>(BossPacketId.LurePlace, LureShare.Received);
        // (Silkbound) a vehicle trip another player in the room set off
        receiver.RegisterPacketHandler<RideTrip>(BossPacketId.RideTrip, Rides.Received);
        // (Silkbound) whether the other players' games show their heroes
        receiver.RegisterPacketHandler<HeroShown>(BossPacketId.HeroShown, HeroShows.Received);
        // (Silkbound) which room each player is in, for the teammate markers' cross-scene aim
        receiver.RegisterPacketHandler<PlayerScene>(BossPacketId.PlayerScene, TeammateIndicators.ReceivedScene);
        HeroShows.PlayerObject = id => LureShare.PlayerObject?.Invoke(id);
        clientApi.ClientManager.PlayerLeaveSceneEvent += player => HeroShows.Forget(player.Id);
        clientApi.ClientManager.PlayerDisconnectEvent += player => HeroShows.Forget(player.Id);
        LureShare.PlayerObject = id => clientApi.ClientManager.Players
            .FirstOrDefault(p => p.Id == id && p.IsInLocalScene)?.PlayerObject;
        clientApi.ClientManager.PlayerLeaveSceneEvent += player => LureShare.Forget(player.Id);
        clientApi.ClientManager.PlayerDisconnectEvent += player => LureShare.Forget(player.Id);
        clientApi.ClientManager.PlayerDisconnectEvent += player => TeammateIndicators.Forget(player.Id);
        clientApi.ClientManager.PlayerDisconnectEvent += player => TeammateMapIcons.Forget(player.Id);

        _gate = new StartGate(clientApi.ClientManager,
            (scene, message) => sender.SendSingleData(BossPacketId.WaitStatus, new WaitStatus { Scene = scene, Message = message }),
            (entry, others, local) => {
                sender.SendSingleData(BossPacketId.FightStarted, new FightStarted {
                    Scene = entry.Scene, Flag = entry.Flag, Fighters = others, SenderFights = local
                });
                _follower.Watch(entry, StartGate.FindFsm(entry.Start));
            });

        // Every game holds its own arena's start from entering the room (or joining in it) until the fight starts there.
        // A scene host change does not arm it again: the fight may be on, and the server keeps it
        clientApi.ClientManager.ConnectEvent += () => {
            _connected = true;
            _wantArm = true;
            Spectate.Leaving = false;
            DialogueChat.Reset();
            TeammateIndicators.Connect(clientApi.ClientManager, () => clientApi.UiManager.ChatBox.IsOpen);
            TeammateMapIcons.Connect(clientApi.ClientManager);
            DialogueHooks.Send = body => sender.SendCollectionData(BossPacketId.Dialogue, new DialogueMessage { Body = body });
            DropShare.Send = (scene, id) => sender.SendSingleData(BossPacketId.DropTaken, new DropTaken { Scene = scene, Id = id });
            TollFollow.Send = (scene, state) => sender.SendSingleData(BossPacketId.TollCoins, new TollCoins { Scene = scene, State = state });
            SharedCoins.Send = take => sender.SendCollectionData(BossPacketId.CoinTake, take);
            SharedCoins.SendFling = fling => sender.SendCollectionData(BossPacketId.CoinFling, fling);
            WorldRumbles.Send = (scene, manager, seed) =>
                sender.SendSingleData(BossPacketId.WorldRumble, new WorldRumble { Scene = scene, Manager = manager, Seed = seed });
            WorldRumbles.Follows = () => _connected && !clientApi.ClientManager.IsSceneHost;
            RandomChildren.Send = (scene, path, children) => sender.SendCollectionData(BossPacketId.RandomChildren,
                new RandomChildrenPicked { Scene = scene, Path = path, Children = children });
            RandomChildren.Follows = WorldRumbles.Follows;
            GreetingFollow.Send = (scene, fsm, state) =>
                sender.SendCollectionData(BossPacketId.Greeting, new GreetingState { Scene = scene, Fsm = fsm, State = state });
            FightFollow.Send = frame => sender.SendCollectionData(BossPacketId.Fight, frame);
            FightFollow.SceneHost = () => clientApi.ClientManager.IsSceneHost;
            LureShare.Send = place => sender.SendCollectionData(BossPacketId.LurePlace, place);
            Rides.Send = trip => sender.SendSingleData(BossPacketId.RideTrip, trip);
            HeroShows.Send = shown => sender.SendCollectionData(BossPacketId.HeroShown, shown);
            TeammateIndicators.SendScene = scene => sender.SendCollectionData(BossPacketId.PlayerScene, scene);
        };
        clientApi.ClientManager.DisconnectEvent += () => {
            _connected = false;
            TeammateIndicators.Disconnect();
            TeammateMapIcons.Disconnect();
            _travel.Cancel();
            SharedReports.Reset();
            DialogueHooks.Send = null;
            DropShare.Send = null;
            TollFollow.Send = null;
            SharedCoins.Send = null;
            SharedCoins.SendFling = null;
            WorldRumbles.Send = null;
            WorldRumbles.Follows = null;
            RandomChildren.Send = null;
            RandomChildren.Follows = null;
            GreetingFollow.Send = null;
            FightFollow.Send = null;
            FightFollow.SceneHost = null;
            LureShare.Send = null;
            Rides.Send = null;
            Rides.Unhook();
            HeroShows.Send = null;
            HeroShows.Reset();
            LureShare.Clear();
            DropShare.Reset();
            SharedCoins.Reset();
            DialogueChat.Reset();
            StartGate.ForgetRoom();
            StartGate.Loaded.Clear();
            _gate.Disarm();
            _follower.Stop();
            _cutscenes?.Stop();
            _wantArm = false;
            _spectate.OnDisconnect();
            _rebind.OnDisconnect();
            RebindLook.Clear();
        };
        // Played alone (no SSMP connection) there is nobody to wait for: no gate, which needs the connection's names.
        // The room's entries are set at once, so a start before the first look arms the gate (StartGate.ArmOnStart)
        // Discard the previous runner’s queued waves before announcing our own.
        clientApi.ClientManager.SceneHostChangedEvent += host => {
            if (host) ArenaWaves.ResetVisit(SceneManager.GetActiveScene().name);
        };
        SceneManager.activeSceneChanged += (_, next) => {
            _travel.Entered(next.name);
            _gate.Disarm();
            _rebind.OnSceneChanged();
            _spectate.OnSceneChanged(next.name);
            TeammateIndicators.Clear();
            LureShare.Clear();
            ArenaWaves.ResetVisit(next.name);
            ArenaWins.ResetVisit(next.name);
            StartGate.Loaded.Clear();
            _readySent = null;
            _follower.Stop();
            _wantArm = !PlaysAlone();
            StartGate.Unarmed = _wantArm ? Unarmed(next.name) : null;
        };

        Logger.Info($"BossRule client add-on registered ({_bosses.Count} bosses)");
    }

    /// <summary>
    /// Once per frame, from the plugin.
    /// </summary>
    public void Tick() {
        if (_gate == null) return;
        _travel?.Tick();

        // A start that came first armed the gate itself; a join in a room sets the room's entries here
        if (_wantArm && StartGate.Armed != null) _wantArm = false;
        if (_wantArm && StartGate.Unarmed == null && GameManager.SilentInstance is { } gm) {
            StartGate.Unarmed = Unarmed(gm.sceneName);
        }

        // A boss usually lives in its own scene, loaded a moment after the room: keep looking for its start
        if (_wantArm && Time.unscaledTime >= _nextArmTry) {
            _nextArmTry = Time.unscaledTime + 0.5f;
            TryArm();
        }

        if (_connected && Time.unscaledTime >= _nextReadyLook) {
            _nextReadyLook = Time.unscaledTime + 0.25f;
            SayReady();
        }

        _gate.Tick();
        _follower!.Tick();
        if (_connected) _cutscenes!.Tick();
        Conductors.Tick(_bosses);
        if (_connected) _roomEnd!.Tick(_bosses, GameManager.SilentInstance?.sceneName);
        _spectate!.Tick();
        _rebind!.Tick();
        RebindLook.Tick();
        GroundBells.Tick();
        MultiHits.Tick();
        ArenaWins.Tick();
        ArenaWaves.Tick();
        if (_connected) FreeStarts.Tick();
        if (_connected) TrapFollow.Tick();
        if (_connected) BenchBells.Tick();
        HiddenAreas.Tick(_connected);
        if (_connected) TollFollow.Tick();
        if (_connected) PerformWake.Tick();
        if (_connected) RandomChildren.Tick();
        if (_connected) LureShare.Tick();
        if (_connected) Rides.Tick();
        if (_connected) HeroShows.Tick();
        if (_connected) NameTags.Tick();
        if (_connected) TeammateIndicators.Tick();
        if (_connected) TeammateMapIcons.Tick();
    }

    /// <summary>
    /// Whether this game plays without an SSMP connection, so holds no boss start: alone, SSMP's client has no name,
    /// and the gate threw on every frame and on every start, so no listed boss of a solo save ever started.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)] // a check's twin switches it off with a patch
    public bool PlaysAlone() => !_connected;

    /// <summary>
    /// Whether this game is in an SSMP session (the mark key works only then).
    /// </summary>
    public bool Connected => _connected;

    /// <summary>
    /// (coop) The gate and a room's catalog entries for StartGate.Unarmed, or null for a room without one (or before the
    /// save is loaded).
    /// </summary>
    private (StartGate, IReadOnlyList<BossEntry>)? Unarmed(string scene) {
        if (_gate == null || PlayerData.instance == null) return null;
        var candidates = BossCatalog.Candidates(_bosses, scene, PlayerData.instance.GetBool);
        return candidates.Count == 0 ? null : (_gate, candidates);
    }

    /// <summary>
    /// (coop) Once this game's gate is armed and every body of its boss is here (its boss scene loaded), tell the others
    /// in the room, so the game that runs the boss can hold the fight's start for it.
    /// </summary>
    private void SayReady() {
        if (StartGate.Armed?.Entry is not { } entry || _readySent == entry.Scene) return;
        if (!entry.Boss.Split('|').All(body => SceneObjects.Named(body).Any())) return;
        _readySent = entry.Scene;
        _sendReady?.Invoke(entry.Scene);
        Debug.Log($"[BossRule] This game has {entry.Boss} ({entry.Flag}): told the room");
    }

    private void TryArm() {
        var gm = GameManager.SilentInstance;
        if (gm == null || PlayerData.instance == null) return;

        // A room can hold two entries (a black-threaded variant, a rematch): the best one whose start is there
        var candidates = BossCatalog.Candidates(_bosses, gm.sceneName, PlayerData.instance.GetBool);
        if (candidates.Count == 0) {
            _wantArm = false;
            return;
        }

        foreach (var entry in candidates) {
            if (entry.Start.Kind == "battleScene") {
                if (StartGate.FindBattle(entry.Start) is not { } battle) continue;
                _gate!.Arm(entry, null, battle);
            } else {
                if (StartGate.FindFsm(entry.Start) is not { } fsm) continue;
                _gate!.Arm(entry, fsm, null);
            }

            _wantArm = false;
            return;
        }
    }
}
