using SSMP.Game;
using Xunit;

namespace SSMP.Tests;

public class ArenaRetryTests {
    [Fact]
    public void Scripted_boss_needs_both_respawns_before_discarding_the_death_state() {
        const string scene = "Bay_Treasure_Island";
        var first = new ArenaRetry();
        var second = new ArenaRetry();
        var a = new ArenaDeath();
        var b = new ArenaDeath();
        a.Record(scene, false);
        b.Record(scene, false);
        b.Record(scene, false); // Rebind expired
        first.Leave();
        Assert.False(first.Enter(scene, a.Consume(scene), 1, [second]));
        second.Leave();
        Assert.True(second.Enter(scene, b.Consume(scene), 6, [first]));
        Assert.False(second.Enter(scene, b.Consume(scene), 7, [first]));
    }

    [Fact]
    public void A_single_return_and_an_ordinary_entry_leave_the_live_boss_alone() {
        const string scene = "Bay_Treasure_Island";
        var first = new ArenaRetry();
        var second = new ArenaRetry();
        var death = new ArenaDeath();
        death.Record(scene, false);
        Assert.False(first.Enter(scene, death.Consume(scene), 1, [second]));
        Assert.False(second.Enter(scene, false, 6, [first]));
    }

    [Fact]
    public void An_unrelated_room_without_waves_is_not_a_retry() {
        var death = new ArenaDeath();
        death.Record("other", false);
        Assert.False(death.Consume("other"));
        death.Record("Bay_Treasure_Island", false);
        Assert.False(death.Consume("other"));
        Assert.False(death.Consume("Bay_Treasure_Island"));
    }

    [Theory]
    [InlineData("Bay_Cave_11")]
    [InlineData("Bay_Fort_12")]
    [InlineData("another arena")]
    public void Staggered_respawns_replace_the_old_fight_once(string room) {
        var first = new ArenaRetry();
        var last = new ArenaRetry();
        var death = new ArenaDeath();
        death.Record(room, true);
        death.Record(room, true);
        Assert.False(first.Enter(room, death.Consume(room), 7, [last]));
        Assert.False(death.Consume(room));
        last.Leave();
        Assert.True(last.Enter(room, true, 13, [first]));
        Assert.False(last.Enter(room, false, 14, [first]));
        Assert.False(first.Enter(room, true, 20, [last]));
    }

    [Fact]
    public void A_survivor_keeps_the_fight_even_after_two_others_died() {
        var first = new ArenaRetry();
        var second = new ArenaRetry();
        var survivor = new ArenaRetry();
        Assert.False(first.Enter("a", true, 5, [second, survivor]));
        Assert.False(second.Enter("a", true, 6, [first, survivor]));
        Assert.False(survivor.Enter("a", false, 7, [first, second]));
    }

    [Theory]
    [InlineData("other", 5, false)]
    [InlineData("a", 40, false)]
    [InlineData("a", 5, true)]
    public void Room_changes_expiry_and_leaving_cancel_old_returns(string scene, int time, bool left) {
        var first = new ArenaRetry();
        var second = new ArenaRetry();
        Assert.False(first.Enter("a", true, 4, [second]));
        if (left) first.Leave();
        Assert.False(second.Enter(scene, true, time, [first]));
    }

    [Fact]
    public void A_different_respawn_room_or_disconnect_consumes_the_death() {
        var death = new ArenaDeath();
        death.Record("a", true);
        Assert.False(death.Consume("b"));
        Assert.False(death.Consume("a"));
        death.Record("a", true);
        death.Clear();
        Assert.False(death.Consume("a"));
    }

    [Fact]
    public void An_empty_room_is_already_clean() {
        var first = new ArenaRetry();
        Assert.False(first.Enter("a", true, 5, []));
        Assert.False(new ArenaRetry().Enter("a", true, 6, [first]));
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 2)]
    [InlineData(true, true, 3)]
    public void Reliable_entry_preserves_facing_and_retry(bool right, bool retry, byte expected) {
        var flags = RoomEntryFlags.Encode(right, retry);
        Assert.Equal(expected, flags);
        Assert.Equal(right, RoomEntryFlags.Right(flags));
        Assert.Equal(retry, RoomEntryFlags.Retry(flags));
    }
}
