using Xunit;

namespace BossRule.Tests;

public class WaitRuleTests {
    private static bool Near(float x, float y) =>
        WaitRule.InPirateIntro("Bay_Treasure_Island", "silkbound:bayPirateBossFinal", x, y);

    [Theory]
    [InlineData(290.215f, 56.569f, 291.525f, 56.569f)]
    [InlineData(285.919f, 56.569f, 290.215f, 61.456f)]
    public void Both_captured_intro_pairs_are_present(float x, float y, float otherX, float otherY) =>
        Assert.True(WaitRule.Evaluate(new[] { P(1, "A", true, Near(x, y)),
            P(2, "B", true, Near(otherX, otherY)) }).Allowed);

    [Fact]
    public void The_intro_does_not_admit_a_distant_friend_or_affect_another_fight() {
        Assert.False(WaitRule.Evaluate(new[] { P(1, "A", true, Near(290, 57)),
            P(2, "B", true, Near(260, 57)) }).Allowed);
        Assert.False(Near(290, 43));
        Assert.False(WaitRule.InPirateIntro("other", "silkbound:bayPirateBossFinal", 290, 57));
        Assert.False(WaitRule.InPirateIntro("Bay_Treasure_Island", "other", 290, 57));
    }

    private static PlayerPresence P(ushort id, string name, bool connected, bool inArea) => new(id, name, connected, inArea);

    [Fact]
    public void All_in_area_is_allowed() =>
        Assert.True(WaitRule.Evaluate(new[] { P(1, "Ann", true, true), P(2, "Bob", true, true) }).Allowed);

    [Fact]
    public void Missing_players_are_named_alphabetically_with_counts() {
        var r = WaitRule.Evaluate(new[] { P(1, "Ann", true, true), P(3, "Carol", true, false), P(2, "Bob", true, false) });
        Assert.False(r.Allowed);
        Assert.Equal("Waiting for Bob, Carol (1 of 3 in the arena)", WaitRule.Message(r));
    }

    [Fact]
    public void Disconnected_players_do_not_count() =>
        Assert.True(WaitRule.Evaluate(new[] { P(1, "Ann", true, true), P(2, "Bob", false, false) }).Allowed);

    [Fact]
    public void Disconnected_players_are_not_in_the_counts() {
        var r = WaitRule.Evaluate(new[] { P(1, "Ann", true, true), P(2, "Bob", true, false), P(3, "Carol", false, false) });
        Assert.Equal("Waiting for Bob (1 of 2 in the arena)", WaitRule.Message(r));
    }

    [Fact]
    public void Alone_is_the_normal_game() => Assert.True(WaitRule.Evaluate(new[] { P(1, "Ann", true, true) }).Allowed);
}
