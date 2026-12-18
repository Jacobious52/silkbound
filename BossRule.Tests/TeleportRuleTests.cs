using Xunit;

namespace BossRule.Tests;

public class TeleportRuleTests {
    [Theory]
    [InlineData(898.704f, 29.84f, true)]
    [InlineData(0, 15, true)]
    [InlineData(0, 0, false)]
    [InlineData(float.NaN, 15, false)]
    [InlineData(5, float.PositiveInfinity, false)]
    public void Skip_uninitialized_or_invalid_positions(float x, float y, bool valid) =>
        Assert.Equal(valid, TeleportRule.ValidPosition(x, y));
}
