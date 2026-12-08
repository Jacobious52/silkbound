using SSMP.Networking.Packet;
using SSMP.Networking.Packet.Data;

namespace BossRule;

/// <summary>
/// BossRule's packets between the players' games and the server.
/// </summary>
internal enum BossPacketId {
    WaitStatus,
    FightStarted,
    Downed,
    BossDefeated,
    Outcome,
    ArenaFollow,
    Mark,
    CutsceneState,
    BossReady,
    Dialogue,
    DropTaken,
    TollCoins,
    Greeting,
    Fight,
    CutsceneSkip,
    CoinTake,
    CoinFling,
    WorldRumble,
    Rebind,
    Report,
    ReloadPoll,
    ReloadState
}

internal abstract class BossPacket : IPacketData {
    public bool IsReliable => true;

    public virtual bool DropReliableDataIfNewerExists => false;

    public abstract void WriteData(IPacket packet);

    public abstract void ReadData(IPacket packet);

    public static IPacketData Create(BossPacketId id) => id switch {
        BossPacketId.WaitStatus => new WaitStatus(),
        BossPacketId.FightStarted => new FightStarted(),
        BossPacketId.Downed => new Downed(),
        BossPacketId.BossDefeated => new BossDefeated(),
        // (0.3.21) a collection: two words in one update (a faller's two platforms' resets) both arrive; as single data
        // the second replaced the first (crumble_reset, 2026-11-10_183308)
        BossPacketId.ArenaFollow => new PacketDataCollection<ArenaFollow>(),
        BossPacketId.ReloadPoll => new ReloadPoll(),
        BossPacketId.ReloadState => new ReloadState(),
        BossPacketId.Report => new PacketDataCollection<ReportPart>(),
        BossPacketId.Mark => new PacketDataCollection<Mark>(),
        BossPacketId.CutsceneState => new PacketDataCollection<CutsceneState>(),
        BossPacketId.BossReady => new BossReady(),
        BossPacketId.Dialogue => new PacketDataCollection<DialogueMessage>(),
        BossPacketId.DropTaken => new DropTaken(),
        BossPacketId.TollCoins => new TollCoins(),
        // (0.3.22) a collection: her greeting enters several states in one frame (Do Camlock?, Shout Burst, Hero Anim)
        BossPacketId.Greeting => new PacketDataCollection<GreetingState>(),
        BossPacketId.Fight => new PacketDataCollection<FightFrame>(),
        // (coop, 0.3.23.3) the default below is Outcome: a missing case would read a skip as an outcome
        BossPacketId.CutsceneSkip => new CutsceneSkip(),
        // (Silkbound 0.3.24) a collection: a magnet pulls several coins in in one frame
        BossPacketId.CoinTake => new PacketDataCollection<CoinTake>(),
        // (Silkbound 0.3.27) a collection: one break flings several kinds of coin at once
        BossPacketId.CoinFling => new PacketDataCollection<CoinFling>(),
        BossPacketId.WorldRumble => new WorldRumble(),
        // (Silkbound) a collection: a room's windows can end together (two Ended news to one player in one send)
        BossPacketId.Rebind => new PacketDataCollection<RebindMessage>(),
        _ => new Outcome()
    };

    protected static void WriteIds(IPacket packet, ushort[] ids) {
        packet.Write((byte) ids.Length);
        foreach (var id in ids) packet.Write(id);
    }

    protected static ushort[] ReadIds(IPacket packet) {
        var ids = new ushort[packet.ReadByte()];
        for (var i = 0; i < ids.Length; i++) ids[i] = packet.ReadUShort();
        return ids;
    }
}

/// <summary>
/// The scene host's waiting line for a boss room (empty once nobody is missing), shown to the players in that room.
/// </summary>
internal class WaitStatus : BossPacket {
    public string Scene = "";
    public string Message = "";

    // Only the newest line matters
    public override bool DropReliableDataIfNewerExists => true;

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(Message);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        Message = packet.ReadString();
    }
}

/// <summary>
/// A listed boss fight started in a room, with the players in its arena at that moment. From the scene host:
/// the other players in the arena, and whether the sender is in it. From the server, to each player in the room: all
/// fighters, and the receiver's own id (SSMP's client API does not tell a player their id).
/// </summary>
internal class FightStarted : BossPacket {
    public string Scene = "";
    public string Flag = "";
    public ushort[] Fighters = [];
    public bool SenderFights;
    public ushort Self;

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(Flag);
        WriteIds(packet, Fighters);
        packet.Write(SenderFights);
        packet.Write(Self);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        Flag = packet.ReadString();
        Fighters = ReadIds(packet);
        SenderFights = packet.ReadBool();
        Self = packet.ReadUShort();
    }
}

/// <summary>
/// (coop) A player's game has a listed boss room's boss: its start gate is armed and every body is there. From a game:
/// the room; from the server, to the other players in the room: with the sender's id. The game that runs the boss holds
/// the fight's start for it (StartGate, ReadyWait).
/// </summary>
internal class BossReady : BossPacket {
    public string Scene = "";
    public ushort Player;

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(Player);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        Player = packet.ReadUShort();
    }
}

/// <summary>
/// The sending player went down in the boss fight of a room.
/// </summary>
internal class Downed : BossPacket {
    public string Scene = "";

    public override void WriteData(IPacket packet) => packet.Write(Scene);

    public override void ReadData(IPacket packet) => Scene = packet.ReadString();
}

/// <summary>
/// The boss of a room was beaten (sent by that room's scene host).
/// </summary>
internal class BossDefeated : BossPacket {
    public string Scene = "";

    public override void WriteData(IPacket packet) => packet.Write(Scene);

    public override void ReadData(IPacket packet) => Scene = packet.ReadString();
}

/// <summary>
/// What happens to players of a boss fight: watch, come back (won) or die normally (wiped); Kind is an OutcomeKind.
/// </summary>
internal class Outcome : BossPacket {
    public string Scene = "";
    public byte Kind;
    public ushort[] Players = [];

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(Kind);
        WriteIds(packet, Players);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        Kind = packet.ReadByte();
        Players = ReadIds(packet);
    }
}

/// <summary>
/// The scene host's arena reached the catalog's follow state of a fight (its intro runs there only); the server passes
/// it to the other players in the room.
/// </summary>
internal class ArenaFollow : BossPacket {
    public string Scene = "";
    public string Flag = "";
    public string State = "";

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(Flag);
        packet.Write(State);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        Flag = packet.ReadString();
        State = packet.ReadString();
    }
}

/// <summary>
/// A room's cutscene (by its catalog name) entered a state in its leader's game, the seq-th that run told: from that game
/// to the server, and from the server to the room's other players. Sent as collection data: as single data a second state
/// in the same send overwrote the first (a shrine's End and Set Finished come in one frame).
/// </summary>
internal class CutsceneState : BossPacket {
    public string Scene = "";
    public string Name = "";
    public string State = "";
    public ushort Seq;

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(Name);
        packet.Write(State);
        packet.Write(Seq);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        Name = packet.ReadString();
        State = packet.ReadString();
        Seq = packet.ReadUShort();
    }
}

/// <summary>
/// A player marked a moment (the mark key): from the presser's game to the server, and from the server to every other
/// connected player, whose game writes its own record under the same id.
/// </summary>
internal class Mark : BossPacket {
    public string Id = "";
    public string By = "";
    public ushort Peers;

    public override void WriteData(IPacket packet) {
        packet.Write(Id);
        packet.Write(By);
        packet.Write(Peers);
    }

    public override void ReadData(IPacket packet) {
        Id = packet.ReadString();
        By = packet.ReadString();
        Peers = packet.ReadUShort();
    }
}

/// <summary>
/// (coop) A page of a friend's talk, or a quest they took or finished (DialogueShare's encoding): from the talker's game to
/// the server, and from the server to every other connected player. Sent as collection data: as single data a second page
/// in the same send overwrote the first.
/// </summary>
internal class DialogueMessage : BossPacket {
    public string Body = "";

    public override void WriteData(IPacket packet) => packet.Write(Body);

    public override void ReadData(IPacket packet) => Body = packet.ReadString();
}

/// <summary>
/// (0.3.21) A take of an enemy's item drop (<see cref="DropShare"/>): from the taker's game to the server; from the server
/// to every other connected player when it is the drop's first take, or back to the taker (Lost) when another game's
/// came first.
/// </summary>
internal class DropTaken : BossPacket {
    public string Scene = "";
    public string Id = "";
    public bool Lost;

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(Id);
        packet.Write(Lost);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        Id = packet.ReadString();
        Lost = packet.ReadBool();
    }
}

/// <summary>
/// (0.3.21) A toll machine's payment sound (<see cref="TollFollow"/>): the payer's scene and the state of its machine's
/// payment sub-FSM that played it, from the payer's game to the server and on to every other connected player.
/// </summary>
internal class TollCoins : BossPacket {
    public string Scene = "";
    public string State = "";

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(State);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        State = packet.ReadString();
    }
}

/// <summary>(0.3.22) A state Shakra's greeting entered in the walker's game (Fsm, State), or a line she spoke there
/// (Fsm "voice", State her voice table) (GreetingFollow).</summary>
internal class GreetingState : BossPacket {
    public string Scene = "";
    public string Fsm = "";
    public string State = "";

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(Fsm);
        packet.Write(State);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        Fsm = packet.ReadString();
        State = packet.ReadString();
    }
}

/// <summary>(0.3.22) A frame of Shakra's fight in the scene host's game: the state it entered (empty for a look
/// alone), her place, facing, whether she shows, and her clip (FightFollow).</summary>
internal class FightFrame : BossPacket {
    public string Scene = "";
    public string State = "";
    public float X;
    public float Y;
    public bool Right;
    public bool Shown;
    public string Clip = "";

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(State);
        packet.Write(X);
        packet.Write(Y);
        packet.Write(Right);
        packet.Write(Shown);
        packet.Write(Clip);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        State = packet.ReadString();
        X = packet.ReadFloat();
        Y = packet.ReadFloat();
        Right = packet.ReadBool();
        Shown = packet.ReadBool();
        Clip = packet.ReadString();
    }
}

/// <summary>
/// (coop, 0.3.23.3) A player skipped a cutscene in that room: from that game to the server, and from the server to every
/// other connected player, whose game skips too if it is in the same room and in its cutscene (SharedSkips).
/// </summary>
internal class CutsceneSkip : BossPacket {
    public string Scene = "";

    /// <summary>The sender's skips in that room's cutscene with this one (SharedSkip: a part per skip).</summary>
    public ushort Count;

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(Count);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        Count = packet.ReadUShort();
    }
}

/// <summary>
/// (Silkbound 0.3.24) A coin taken (<see cref="SharedCoins"/>): from the taker's game to the server; from the server to
/// every other connected player when it is the coin's first take (their games remove it, unpaid), or back to the taker
/// (Refused) when another game's came first (its game takes the money back).
/// </summary>
internal class CoinTake : BossPacket {
    public string Room = "";
    public string Source = "";
    public int Number;
    public int Amount;
    public byte Type;
    public bool Refused;

    public override void WriteData(IPacket packet) {
        packet.Write(Room);
        packet.Write(Source);
        packet.Write(Number);
        packet.Write(Amount);
        packet.Write(Type);
        packet.Write(Refused);
    }

    public override void ReadData(IPacket packet) {
        Room = packet.ReadString();
        Source = packet.ReadString();
        Number = packet.ReadInt();
        Amount = packet.ReadInt();
        Type = packet.ReadByte();
        Refused = packet.ReadBool();
    }
}

/// <summary>(Silkbound 0.3.27) The scene host's world rumble (<see cref="WorldRumbles"/>): its scene, manager and seed.</summary>
internal class WorldRumble : BossPacket {
    public string Scene = "";
    public string Manager = "";
    public int Seed;

    public override void WriteData(IPacket packet) {
        packet.Write(Scene);
        packet.Write(Manager);
        packet.Write(Seed);
    }

    public override void ReadData(IPacket packet) {
        Scene = packet.ReadString();
        Manager = packet.ReadString();
        Seed = packet.ReadInt();
    }
}

/// <summary>
/// (Silkbound 0.3.27) A room object's coins, flung in the game of the player who broke it (<see cref="SharedCoins"/>): the
/// server passes it to every other player, whose game in that room flings the same coins (same seed, same numbers), so
/// everyone sees them and the first touch pays.
/// </summary>
internal class CoinFling : BossPacket {
    public string Room = "";
    public string Source = "";
    public byte Prefab;
    public bool Shards;
    public float SpeedMin, SpeedMax, AngleMin, AngleMax, OriginX, OriginY, X, Y, Z, BlackThread;
    public int AmountMin, AmountMax;

    public override void WriteData(IPacket packet) {
        packet.Write(Room);
        packet.Write(Source);
        packet.Write(Prefab);
        packet.Write(Shards);
        foreach (var f in new[] { SpeedMin, SpeedMax, AngleMin, AngleMax, OriginX, OriginY, X, Y, Z, BlackThread }) packet.Write(f);
        packet.Write(AmountMin);
        packet.Write(AmountMax);
    }

    public override void ReadData(IPacket packet) {
        Room = packet.ReadString();
        Source = packet.ReadString();
        Prefab = packet.ReadByte();
        Shards = packet.ReadBool();
        SpeedMin = packet.ReadFloat(); SpeedMax = packet.ReadFloat();
        AngleMin = packet.ReadFloat(); AngleMax = packet.ReadFloat();
        OriginX = packet.ReadFloat(); OriginY = packet.ReadFloat();
        X = packet.ReadFloat(); Y = packet.ReadFloat(); Z = packet.ReadFloat();
        BlackThread = packet.ReadFloat();
        AmountMin = packet.ReadInt();
        AmountMax = packet.ReadInt();
    }
}

/// <summary>
/// (Silkbound) A Rebind message (<see cref="RebindRooms"/>): from a game, what happened to its player (Kind a
/// <see cref="RebindKind"/>; Player the downed friend for Begun / Done / Failed, Heal the Bind's heal for Done); from the
/// server, news for the room's players (Down / Freed / Ended about Player), Yours when the news is about the receiver
/// (SSMP's client API does not tell a player their id).
/// </summary>
internal class RebindMessage : BossPacket {
    public byte Kind;
    public string Scene = "";
    public ushort Player;
    public byte Heal;
    public bool Yours;

    public override void WriteData(IPacket packet) {
        packet.Write(Kind);
        packet.Write(Scene);
        packet.Write(Player);
        packet.Write(Heal);
        packet.Write(Yours);
    }

    public override void ReadData(IPacket packet) {
        Kind = packet.ReadByte();
        Scene = packet.ReadString();
        Player = packet.ReadUShort();
        Heal = packet.ReadByte();
        Yours = packet.ReadBool();
    }
}

internal sealed class ReportPart : BossPacket {
    public string MarkId = "";
    public ushort Source;
    public byte Index, Count;
    public byte[] Bytes = [];

    public override void WriteData(IPacket packet) {
        packet.Write(MarkId);
        packet.Write(Source);
        packet.Write(Index);
        packet.Write(Count);
        packet.Write((ushort)Bytes.Length);
        packet.Write(Bytes);
    }

    public override void ReadData(IPacket packet) {
        MarkId = packet.ReadString();
        Source = packet.ReadUShort();
        Index = packet.ReadByte();
        Count = packet.ReadByte();
        var length = packet.ReadUShort();
        if (!ReportParts.Valid(Index, Count, length)) throw new System.IO.InvalidDataException("Invalid report part");
        Bytes = packet.ReadBytes(length);
    }
}

internal sealed class ReloadPoll : BossPacket {
    public string Connection = "";
    public int Round;
    public ReloadVote Vote;
    public string Hash = "";
    public override void WriteData(IPacket packet) { packet.Write(Connection); packet.Write(Round); packet.Write((byte)Vote); packet.Write(Hash); }
    public override void ReadData(IPacket packet) { Connection = packet.ReadString(); Round = packet.ReadInt(); Vote = (ReloadVote)packet.ReadByte(); Hash = packet.ReadString(); }
}

internal sealed class ReloadState : BossPacket {
    public string Connection = "";
    public ReloadView View = new(0, ReloadPhase.Idle, ReloadAgreement.BuiltIn, "", ReloadResult.Waiting);
    public override void WriteData(IPacket packet) {
        packet.Write(Connection);
        packet.Write(View.Round); packet.Write((byte)View.Phase); packet.Write(View.Stable);
        packet.Write(View.Target); packet.Write((byte)View.Result);
    }
    public override void ReadData(IPacket packet) {
        Connection = packet.ReadString();
        View = new(packet.ReadInt(), (ReloadPhase)packet.ReadByte(), packet.ReadString(),
            packet.ReadString(), (ReloadResult)packet.ReadByte());
    }
}
