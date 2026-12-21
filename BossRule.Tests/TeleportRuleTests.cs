using Xunit;

namespace BossRule.Tests;

public class TeleportRuleTests {
    [Fact]
    public void Only_the_current_request_can_trigger_one_load() {
        var travel = new TravelRequest();
        var id = travel.Begin(10);
        Assert.False(travel.Accept(0, 11));
        Assert.True(travel.Accept(id, 11));
        travel.Load("room", 11);
        Assert.False(travel.Arrived);
        Assert.False(travel.Accept(id, 12));
        travel.Entered("room");
        Assert.True(travel.Arrived);
        travel.Cancel();
        Assert.False(travel.Pending);
        Assert.False(travel.Arrived);
    }

    [Fact]
    public void Disconnect_manual_transition_and_timeout_invalidate_replies() {
        var travel = new TravelRequest();
        var id = travel.Begin(0);
        travel.Cancel();
        Assert.False(travel.Accept(id, 1));
        id = travel.Begin(2);
        travel.Entered("other");
        Assert.False(travel.Accept(id, 3));
        id = travel.Begin(4);
        Assert.False(travel.Accept(id, 12));
        var next = travel.Begin(13);
        Assert.False(travel.Accept(id, 14));
        Assert.True(travel.Accept(next, 14));
        travel.Load("room", 14);
        travel.Entered("other");
        Assert.False(travel.Arrived);
        Assert.False(travel.Pending);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("dreamGate", false)]
    [InlineData("door_dreamReturn", false)]
    [InlineData("left1", true)]
    public void Request_a_normal_entrance(string gate, bool valid) =>
        Assert.Equal(valid, TeleportRule.NormalGate(gate));

    [Theory]
    [InlineData(898.704f, 29.84f, true)]
    [InlineData(0, 15, true)]
    [InlineData(0, 0, false)]
    [InlineData(float.NaN, 15, false)]
    [InlineData(5, float.PositiveInfinity, false)]
    public void Skip_uninitialized_or_invalid_positions(float x, float y, bool valid) =>
        Assert.Equal(valid, TeleportRule.ValidPosition(x, y));
}
