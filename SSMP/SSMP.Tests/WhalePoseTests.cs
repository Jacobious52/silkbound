using SSMP.Game.Client.Entity.Component;
using Xunit;

namespace SSMP.Tests;

public class WhalePoseTests {
    [Theory]
    [InlineData("Bay_Island_Basement")]
    [InlineData("Bay_Island_Basement_boss")]
    public void OnlyTheNativeWhaleHead(string scene) {
        Assert.True(WhalePose.Matches(scene, "Head", "Sorting Group", "Blue Whale Boss"));
        Assert.False(WhalePose.Matches(scene, "Head(Clone)", "Sorting Group", "Blue Whale Boss"));
        Assert.False(WhalePose.Matches(scene, "Head", null, null));
        Assert.False(WhalePose.Matches("Other", "Head", "Sorting Group", "Blue Whale Boss"));
    }

    [Theory]
    [InlineData(-1.524f, 12.505f, 950, false)]
    [InlineData(-2, 14, 1425, false)]
    [InlineData(-1.524f, 49, 1425, true)]
    [InlineData(0, 0, 1425, true)]
    [InlineData(0, 0, 0, false)]
    public void OnlyRecoverLargeLiveDisplacements(float x, float y, int hp, bool recover) =>
        Assert.Equal(recover, WhalePose.Displaced(x, y, hp));

    [Fact]
    public void RotatedAndMirroredWithAnyBoxState() {
        float[] pose = [1.52f, -18.89f, 359, -1, 1, 1.52f, -12.5f, 0, 1, 1, 270, 0];
        for (var i = 0; i < 16; i++) {
            pose[11] = i;
            Assert.True(WhalePose.Valid(pose));
        }
        Assert.False(WhalePose.Valid(pose[..11]));
    }

    [Theory]
    [InlineData(0, float.NaN)]
    [InlineData(5, float.PositiveInfinity)]
    [InlineData(7, 400)]
    [InlineData(8, -200)]
    [InlineData(11, 16)]
    [InlineData(11, 0.5f)]
    public void RejectsBadPose(int index, float value) {
        float[] pose = [0, -19, 0, 1, 1, 0, -12, 0, 1, 1, 0, 3];
        pose[index] = value;
        Assert.False(WhalePose.Valid(pose));
    }
}
