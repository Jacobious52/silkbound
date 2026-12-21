using SSMP.Game.Client.Entity;
using Xunit;

namespace SSMP.Tests;

public class RoomAssignmentTests {
    [Fact]
    public void Old_visit_promotion_must_not_run_the_new_guests_enemies() {
        var roles = new RoomAssignment();
        Assert.Null(roles.Enter(1));
        roles.Reset();
        Assert.Null(roles.Transfer(2, false));
        Assert.Null(roles.Enter(2));
        Assert.Null(roles.Transfer(2, false));
        Assert.Null(roles.Transfer(1, false));
        Assert.Equal((3u, false), roles.Transfer(3, false)!.Value);
        Assert.Equal((4u, true), roles.Transfer(4, true)!.Value);
    }

    [Fact]
    public void Latest_newer_transfer_runs_once_after_the_snapshot() {
        var roles = new RoomAssignment();
        Assert.Null(roles.Transfer(5, true));
        Assert.Null(roles.Transfer(4, false));
        Assert.Equal((5u, true), roles.Enter(3)!.Value);
        Assert.Null(roles.Transfer(5, true));
        roles.Reset();
        Assert.Null(roles.Transfer(8, false));
        roles.Reset();
        Assert.Null(roles.Enter(0));
    }

    [Fact]
    public void A_copy_uses_the_announced_wave_until_a_combat_snapshot_arrives() {
        Assert.Equal(0, CrewWave.Confirmed(-1, 0));
        Assert.Equal(3, CrewWave.Confirmed(-1, 3));
        Assert.Equal(0, CrewWave.Confirmed(0, 2));
        Assert.Equal(3, CrewWave.Confirmed(3, 0));
    }
}
