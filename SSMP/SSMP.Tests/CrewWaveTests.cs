using SSMP.Game.Client.Entity;
using Xunit;

namespace SSMP.Tests;

public class CrewWaveTests {
    [Theory]
    [InlineData("Bay Pirate Hookshot (3)", "Jump In BG Setup", true)]
    [InlineData("Bay Pirate Hookshot (4)", "Jump In BG Setup", true)]
    [InlineData("Bay Pirate Hookshot (3)", "Attack", false)]
    [InlineData("Bay Pirate Hookshot (1)", "Jump In BG Setup", false)]
    [InlineData("Bay Pirate Hulk", "Jump In BG Setup", true)]
    [InlineData("Bay Pirate Bomber", "Jump In Setup", true)]
    [InlineData("Bay Pirate Cannon", "Fly In Ready", true)]
    public void Only_authored_waiting_states_receive_start(string name, string state, bool expected) =>
        Assert.Equal(expected, CrewWave.ArmadaEntry(name, state));

    [Theory]
    [InlineData(true, 0, 3, false)]
    [InlineData(true, 2, 3, false)]
    [InlineData(true, 3, 0, true)]
    [InlineData(true, 3, -1, true)]
    [InlineData(true, 2, -1, true)]
    [InlineData(false, 0, 3, true)]
    [InlineData(false, 3, 0, false)]
    public void Guests_use_confirmed_runner_progress_and_hosts_use_local_progress(
        bool copy, int local, int observed, bool blocked) =>
        Assert.Equal(blocked, CrewWave.Waiting(3, CrewWave.HitWave(copy, local, observed), 4));

    [Fact]
    public void Validate_the_wave_and_collision_shape_before_applying_either() {
        Assert.True(CrewWave.ValidCombat(3, 11, 3, 4, -1, 2));
        Assert.False(CrewWave.ValidCombat(4, 11, 3, 4, -1, 2));
        Assert.False(CrewWave.ValidCombat(3, 32, 3, 4, -1, 2));
        Assert.False(CrewWave.ValidCombat(3, 11, -1, 4, -1, 2));
        Assert.False(CrewWave.ValidCombat(3, 11, 3, float.NaN, -1, 2));
        Assert.False(CrewWave.ValidCombat(3, 11, 3, 4, -1, float.PositiveInfinity));
    }

    [Theory]
    [InlineData(1, 0, 4, true)]
    [InlineData(2, 1, 4, true)]
    [InlineData(3, 2, 4, true)]
    [InlineData(3, 3, 4, false)]
    [InlineData(1, 2, 4, false)]
    [InlineData(-1, 0, 4, false)]
    [InlineData(4, 2, 4, false)]
    [InlineData(2, 1, 3, false)]
    public void Only_future_members_are_protected(int member, int current, int waves, bool waiting) =>
        Assert.Equal(waiting, CrewWave.Waiting(member, current, waves));

    [Theory]
    [InlineData("Control", "Set Hook Parameters", true)]
    [InlineData("Control", "Init", true)]
    [InlineData("Control", "Kelp Rest", true)]
    [InlineData("Control", "Shoot Antic", false)]
    [InlineData("Stun Control", "Init", false)]
    public void Delay_only_startup_states(string fsm, string state, bool defer) =>
        Assert.Equal(defer, CrewWave.RestoreAfterEnable(fsm, state));
}
