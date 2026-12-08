using SSMP.Game.Client.Entity;
using Xunit;

public class SplinterGateTests {
    [Theory]
    [InlineData("Splinter Queen Gate Spike", true)]
    [InlineData("Splinter Queen Gate Spike (7)", true)]
    [InlineData("Splinter Queen Gate Spike(Clone)", true)]
    [InlineData("Splinter Queen Gate Spike (3)(Clone)", true)]
    [InlineData("Splinter Queen", false)]
    [InlineData("Splinter Queen(Clone)", false)]
    [InlineData("Splinter Queen Spike (4)", false)]
    [InlineData("Splinter Queen Gate Spikeling", false)]
    public void Only_entrance_spikes_stay_under_local_control(string name, bool local) =>
        Assert.Equal(local, SplinterGates.IsEntranceSpike(name));
}
