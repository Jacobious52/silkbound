using SSMP.Game.Client.Entity;
using SSMP.Game.Server;
using Xunit;

namespace SSMP.Tests;

public class CrewRetryTests {
    [Fact]
    public void Staggered_respawns_discard_the_old_fight_only_on_last_return() {
        var first = new CrewRetry();
        var last = new CrewRetry();
        first.Died(1);
        first.Died(2);
        Assert.False(first.Enter(CrewWave.Room, 7, [last]));
        last.Died(9);
        Assert.True(last.Enter(CrewWave.Room, 13, [first]));
        Assert.False(last.Enter(CrewWave.Room, 14, [first]));
        first.Died(15);
        Assert.False(first.Enter(CrewWave.Room, 20, [last]));
    }

    [Fact]
    public void A_survivor_keeps_the_fight_even_after_two_others_died() {
        var first = new CrewRetry();
        var second = new CrewRetry();
        var survivor = new CrewRetry();
        first.Died(1);
        second.Died(2);
        Assert.False(first.Enter(CrewWave.Room, 5, [second, survivor]));
        Assert.False(second.Enter(CrewWave.Room, 6, [first, survivor]));
        Assert.False(survivor.Enter(CrewWave.Room, 7, [first, second]));
    }

    [Theory]
    [InlineData("other", 5)]
    [InlineData(CrewWave.Room, 40)]
    public void Room_changes_and_old_deaths_do_not_reset_a_later_fight(string scene, int time) {
        var first = new CrewRetry();
        var second = new CrewRetry();
        first.Died(1);
        Assert.False(first.Enter(scene, 4, [second]));
        second.Died(time);
        Assert.False(second.Enter(CrewWave.Room, time + 4, [first]));
    }

    [Fact]
    public void Empty_room_eviction_consumes_any_pending_retry() {
        var first = new CrewRetry();
        var second = new CrewRetry();
        first.Died(1);
        second.Died(2);
        first.Clear();
        second.Clear();
        Assert.False(first.Enter(CrewWave.Room, 5, []));
        Assert.False(second.Enter(CrewWave.Room, 6, [first]));
    }
}
