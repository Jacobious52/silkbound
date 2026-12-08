using System.Collections.Generic;
using System.Linq;
using SSMP.Api.Server;
using SSMP.Api.Server.Networking;

namespace BossRule;

/// <summary>
/// BossRule's part in the host's server: passes a boss room's waiting line to everyone in that room, and keeps each
/// room's boss fight (who fights, who watches) so it survives a scene host change.
/// </summary>
internal class BossRuleServerAddon : ServerAddon {
    private readonly FightRooms _fights = new();
    private readonly DropTakes _drops = new();
    private readonly RebindRooms _rebinds = new();
    private IServerApi? _api;
    private IServerAddonNetworkSender<BossPacketId>? _sender;

    protected override string Name => "BossRule";

    protected override string Version => BossRulePlugin.Version;

    public override bool NeedsNetwork => true;

    public override uint ApiVersion => 1;

    public override void Initialize(IServerApi serverApi) {
        _api = serverApi;
        _sender = serverApi.NetServer.GetNetworkSender<BossPacketId>(this);
        var receiver = serverApi.NetServer.GetNetworkReceiver<BossPacketId>(this, BossPacket.Create);
        receiver.RegisterPacketHandler<WaitStatus>(BossPacketId.WaitStatus, (_, packet) => {
            var inRoom = InRoom(packet.Scene);
            if (inRoom.Length > 0) _sender.SendSingleData(BossPacketId.WaitStatus, packet, inRoom);
        });
        receiver.RegisterPacketHandler<FightStarted>(BossPacketId.FightStarted, OnFightStarted);
        receiver.RegisterPacketHandler<BossReady>(BossPacketId.BossReady, (id, packet) => {
            var others = InRoom(packet.Scene).Where(p => p != id).ToArray();
            if (others.Length > 0) {
                _sender.SendSingleData(BossPacketId.BossReady, new BossReady { Scene = packet.Scene, Player = id }, others);
            }
        });
        receiver.RegisterPacketHandler<Downed>(BossPacketId.Downed, (id, packet) => {
            Tell(packet.Scene, _fights.Downed(packet.Scene, id));
            // (Rebind) a new watcher is no longer up: a room with no one up left ends its windows
            Send(_rebinds.Recheck(packet.Scene, UpInRoom(packet.Scene)));
        });
        // (Rebind) the server orders downs, rescues and window ends; SSMP hands a collection's items one by one
        receiver.RegisterPacketHandler<RebindMessage>(BossPacketId.Rebind, (id, message) => Send((RebindKind) message.Kind switch {
            RebindKind.Down => _rebinds.Down(id, message.Scene, UpInRoom(message.Scene)),
            RebindKind.Begun => _rebinds.Begun(id, message.Player),
            RebindKind.Done => _rebinds.Done(id, message.Player, message.Heal),
            RebindKind.Failed => _rebinds.Failed(id, message.Player),
            RebindKind.Expired => _rebinds.Expired(id),
            RebindKind.Risen => _rebinds.Risen(id),
            _ => []
        }));
        receiver.RegisterPacketHandler<BossDefeated>(BossPacketId.BossDefeated,
            (_, packet) => Tell(packet.Scene, _fights.BossDefeated(packet.Scene)));
        receiver.RegisterPacketHandler<ArenaFollow>(BossPacketId.ArenaFollow, (id, packet) => {
            // (0.3.21) a static a set state keeps goes to every player: one who comes in later reads it
            var to = LocalTraps.ToEveryone(packet.State)
                ? serverApi.ServerManager.Players.Select(p => p.Id)
                : InRoom(packet.Scene);
            var others = to.Where(p => p != id).ToArray();
            if (others.Length > 0) _sender.SendCollectionData(BossPacketId.ArenaFollow, packet, others);
        });
        // SSMP hands a collection's items to the handler one by one
        receiver.RegisterPacketHandler<CutsceneState>(BossPacketId.CutsceneState, (id, state) => {
            var others = InRoom(state.Scene).Where(p => p != id).ToArray();
            if (others.Length > 0) _sender.SendCollectionData(BossPacketId.CutsceneState, state, others);
        });
        // A mark goes to every other connected player, at most MarkBudget.Max of one player's a session
        var agreement = new ReloadAgreement();
        var reloadClock = System.Diagnostics.Stopwatch.StartNew();
        void ResetAgreement() { lock (agreement) agreement.RosterChanged(); }
        serverApi.ServerManager.PlayerConnectEvent += _ => ResetAgreement();
        serverApi.ServerManager.PlayerDisconnectEvent += _ => ResetAgreement();
        serverApi.ServerManager.ServerShutdownEvent += ResetAgreement;
        receiver.RegisterPacketHandler<ReloadPoll>(BossPacketId.ReloadPoll, (id, poll) => {
            if (!System.Guid.TryParseExact(poll.Connection, "N", out _)) return;
            ReloadView view;
            lock (agreement) {
                var roster = serverApi.ServerManager.Players.Select(p => p.Id).ToArray();
                view = agreement.Poll(id, roster, poll.Round, poll.Vote, poll.Hash, reloadClock.Elapsed.TotalSeconds);
            }
            _sender.SendSingleData(BossPacketId.ReloadState, new ReloadState { Connection = poll.Connection, View = view }, id);
        });

        var marks = new MarkBudget();
        var windows = new Dictionary<string, ReportWindow>();
        var order = new Queue<string>();
        void SendToParticipants<T>(BossPacketId kind, T data, ushort[] ids) where T : BossPacket, new() {
            foreach (var peer in ids) {
                try { _sender.SendCollectionData(kind, data, peer); }
                catch (System.InvalidOperationException) { /* Peer disconnected after the snapshot. */ }
            }
        }

        receiver.RegisterPacketHandler<Mark>(BossPacketId.Mark, (id, packet) => {
            if (!System.Guid.TryParseExact(packet.Id, "N", out _)) return;
            var players = serverApi.ServerManager.Players.Select(p => p.Id).ToArray();
            if (players.Length == 0) return;
            lock (windows) {
                if (windows.ContainsKey(packet.Id) || !marks.Take(id)) return;
                if (order.Count >= 8) windows.Remove(order.Dequeue());
                packet.Peers = (ushort)players.Length;
                order.Enqueue(packet.Id);
                windows.Add(packet.Id, new ReportWindow(players));
            }
            SendToParticipants(BossPacketId.Mark, packet, players);
        });
        receiver.RegisterPacketHandler<ReportPart>(BossPacketId.Report, (id, part) => {
            ushort[] peers;
            lock (windows) {
                if (!windows.TryGetValue(part.MarkId, out var window) ||
                    !window.Accept(id, part.Index, part.Count, part.Bytes.Length)) return;
                peers = window.Players.Where(p => p != id).ToArray();
            }
            part.Source = id;
            SendToParticipants(BossPacketId.Report, part, peers);
        });
        serverApi.ServerManager.PlayerDisconnectEvent += player => {
            lock (windows) {
                marks.Forget(player.Id);
                foreach (var window in windows.Values) window.Players.Remove(player.Id);
            }
        };
        // (coop, 0.3.23.3) A cutscene skip goes to every other connected player: a cinematic room is no SSMP scene, so
        // each game decides itself whether it is in that cutscene (SharedSkips)
        receiver.RegisterPacketHandler<CutsceneSkip>(BossPacketId.CutsceneSkip, (id, packet) => {
            var others = serverApi.ServerManager.Players.Where(p => p.Id != id).Select(p => p.Id).ToArray();
            if (others.Length > 0) _sender.SendSingleData(BossPacketId.CutsceneSkip, packet, others);
        });
        // (coop) A friend's talk and quests go to every other connected player, in any room: each game routes them itself
        receiver.RegisterPacketHandler<DialogueMessage>(BossPacketId.Dialogue, (id, message) => {
            var others = serverApi.ServerManager.Players.Where(p => p.Id != id).Select(p => p.Id).ToArray();
            if (others.Length > 0) _sender.SendCollectionData(BossPacketId.Dialogue, message, others);
        });
        // (0.3.21) An enemy drop's first take goes to every other player, whose games take their copies away; a later
        // take goes back to its taker, whose game gives the item back (one kill, one item)
        receiver.RegisterPacketHandler<DropTaken>(BossPacketId.DropTaken, (id, packet) => {
            if (_drops.Take(packet.Scene, packet.Id)) {
                var others = serverApi.ServerManager.Players.Where(p => p.Id != id).Select(p => p.Id).ToArray();
                if (others.Length > 0) _sender.SendSingleData(BossPacketId.DropTaken, packet, others);
            } else {
                _sender.SendSingleData(BossPacketId.DropTaken, new DropTaken { Scene = packet.Scene, Id = packet.Id, Lost = true }, id);
            }
        });

        // (Silkbound 0.3.24) A coin's first take goes to every other player, whose games remove that coin unpaid; a take
        // that came second goes back to its taker, whose game takes the money back (each coin pays the wallet once)
        var coins = new CoinClaims();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        receiver.RegisterPacketHandler<CoinTake>(BossPacketId.CoinTake, (id, take) => {
            if (coins.First(take.Source + "|" + take.Number, clock.Elapsed.TotalSeconds)) {
                var others = serverApi.ServerManager.Players.Where(p => p.Id != id).Select(p => p.Id).ToArray();
                if (others.Length > 0) _sender.SendCollectionData(BossPacketId.CoinTake, take, others);
            } else {
                take.Refused = true;
                _sender.SendCollectionData(BossPacketId.CoinTake, take, id);
            }
        });

        // (Silkbound 0.3.27) A room object's coins go to every other player: their game in that room flings the same ones
        receiver.RegisterPacketHandler<CoinFling>(BossPacketId.CoinFling, (id, fling) => {
            var others = serverApi.ServerManager.Players.Where(p => p.Id != id).Select(p => p.Id).ToArray();
            if (others.Length > 0) _sender.SendCollectionData(BossPacketId.CoinFling, fling, others);
        });

        // (Silkbound 0.3.27) The scene host's world rumble goes to every other player: their game in that room plays it
        receiver.RegisterPacketHandler<WorldRumble>(BossPacketId.WorldRumble, (id, rumble) => {
            var others = serverApi.ServerManager.Players.Where(p => p.Id != id).Select(p => p.Id).ToArray();
            if (others.Length > 0) _sender.SendSingleData(BossPacketId.WorldRumble, rumble, others);
        });

        // (0.3.21) A toll's payment sound goes to every other player: a game whose machine still waits plays it
        receiver.RegisterPacketHandler<TollCoins>(BossPacketId.TollCoins, (id, packet) => {
            var others = serverApi.ServerManager.Players.Where(p => p.Id != id).Select(p => p.Id).ToArray();
            if (others.Length > 0) _sender.SendSingleData(BossPacketId.TollCoins, packet, others);
        });

        // (0.3.22) Shakra's greeting goes to every other player: a game whose own greeting does not run plays it
        receiver.RegisterPacketHandler<GreetingState>(BossPacketId.Greeting, (id, packet) => {
            var others = serverApi.ServerManager.Players.Where(p => p.Id != id).Select(p => p.Id).ToArray();
            if (others.Length > 0) _sender.SendCollectionData(BossPacketId.Greeting, packet, others);
        });
        // (0.3.22) Shakra's fight in the scene host's game goes to every other player: a following game shows it
        receiver.RegisterPacketHandler<FightFrame>(BossPacketId.Fight, (id, packet) => {
            var others = serverApi.ServerManager.Players.Where(p => p.Id != id).Select(p => p.Id).ToArray();
            if (others.Length > 0) _sender.SendCollectionData(BossPacketId.Fight, packet, others);
        });

        // A player who leaves the room or the game stops fighting. SSMP does not report every room change as a leave,
        // so entering another room counts too
        serverApi.ServerManager.PlayerLeaveSceneEvent += player => Left(player.Id);
        serverApi.ServerManager.PlayerEnterSceneEvent += player => Left(player.Id, player.CurrentScene);
        serverApi.ServerManager.PlayerDisconnectEvent += player => Left(player.Id);

        Logger.Info("BossRule server add-on registered");
    }

    private void OnFightStarted(ushort id, FightStarted packet) {
        var fighters = packet.Fighters.ToList();
        if (packet.SenderFights) fighters.Add(id);
        // A fight already on in that room stays as it is (a new scene host's game may report its start again)
        if (!_fights.Start(packet.Scene, packet.Flag, fighters)) {
            Logger.Info($"A start in {packet.Scene} came while its fight was on; the fight stays as it is");
            return;
        }

        // Each player in the room learns the fighters and their own id
        foreach (var player in InRoom(packet.Scene)) {
            _sender!.SendSingleData(BossPacketId.FightStarted, new FightStarted {
                Scene = packet.Scene, Flag = packet.Flag, Fighters = fighters.ToArray(), Self = player
            }, player);
        }
    }

    /// <summary>
    /// A player left the fights in every room but <paramref name="stillIn"/>.
    /// </summary>
    private void Left(ushort id, string? stillIn = null) {
        foreach (var (scene, outcome) in _fights.Left(id, stillIn)) Tell(scene, outcome);

        // (Rebind) SSMP clears the room before its leave/disconnect events and an enter names only the new one, so every
        // occupied room is rechecked: a downed player is still in theirs, and a room without one has nothing to end
        Send(_rebinds.Left(id));
        foreach (var scene in _api!.ServerManager.Players.Select(p => p.CurrentScene).Where(s => s.Length > 0).Distinct().ToList()) {
            Send(_rebinds.Recheck(scene, UpInRoom(scene)));
        }
    }

    /// <summary>(Rebind) A room's players who can still free a friend: not downed, not watching its fight.</summary>
    private ushort[] UpInRoom(string scene) => InRoom(scene).Except(_rebinds.DownedIn(scene)).Except(_fights.Watchers(scene)).ToArray();

    /// <summary>(Rebind) Each piece of news to the players in its room and to the player it is about, one copy each.</summary>
    private void Send(List<RebindNews> news) {
        if (news.Count == 0) return;

        var connected = _api!.ServerManager.Players.Select(p => p.Id).ToHashSet();
        foreach (var item in news) {
            foreach (var player in InRoom(item.Scene).Append(item.Player).Distinct().Where(connected.Contains)) {
                _sender!.SendCollectionData(BossPacketId.Rebind, new RebindMessage {
                    Kind = (byte) item.Kind, Scene = item.Scene, Player = item.Player, Heal = item.Heal, Yours = player == item.Player
                }, player);
            }
        }
    }

    /// <summary>
    /// Send an outcome to the players it names and to everyone in its room (they hide or show the watchers).
    /// </summary>
    private void Tell(string scene, FightOutcome? outcome) {
        if (outcome == null) return;

        var connected = _api!.ServerManager.Players.Select(p => p.Id).ToHashSet();
        var to = InRoom(scene).Union(outcome.Players).Where(connected.Contains).ToArray();
        if (to.Length == 0) return;

        _sender!.SendSingleData(BossPacketId.Outcome, new Outcome {
            Scene = scene, Kind = (byte) outcome.Kind, Players = outcome.Players.ToArray()
        }, to);
    }

    private ushort[] InRoom(string scene) =>
        _api!.ServerManager.Players.Where(p => p.CurrentScene == scene).Select(p => p.Id).ToArray();
}
