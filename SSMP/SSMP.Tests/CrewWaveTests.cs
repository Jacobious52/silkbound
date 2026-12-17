using SSMP.Game.Client.Entity;
using Xunit;

namespace SSMP.Tests;

public class CrewWaveTests {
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
