using Xunit;

namespace BossRule.Tests;

public class RebindRuleTests {
    [Fact]
    public void Repair_a_released_cocoon_only_while_waiting_for_rescue() {
        Assert.True(RebindRule.RestoreHold(false, true, false, false));
        Assert.True(RebindRule.RestoreHold(false, false, true, false));
        Assert.False(RebindRule.RestoreHold(false, false, true, true));
        Assert.False(RebindRule.RestoreHold(true, true, false, false));
    }

    [Fact]
    public void A_death_with_a_friend_up_goes_down() => Assert.True(RebindRule.MayGoDown(true, false, true, 0, 1));

    [Fact]
    public void No_down_when_off_non_lethal_alone_or_used_up() {
        Assert.False(RebindRule.MayGoDown(false, false, true, 0, 1));
        Assert.False(RebindRule.MayGoDown(true, true, true, 0, 1));
        Assert.False(RebindRule.MayGoDown(true, false, false, 0, 1));
        Assert.False(RebindRule.MayGoDown(true, false, true, 1, 1));
    }

    [Fact]
    public void Two_rescues_per_fight_allow_a_second_down() => Assert.True(RebindRule.MayGoDown(true, false, true, 1, 2));

    [Fact]
    public void Only_a_hazard_hit_in_the_deaths_own_frame_puts_the_down_on_safe_ground() {
        Assert.True(RebindRule.OnSafeGround(true, 100, 100));
        // an earlier spike hit (respawned), then a frost death that took no hit: where it stands
        Assert.False(RebindRule.OnSafeGround(true, 40, 100));
        Assert.False(RebindRule.OnSafeGround(false, 100, 100));
    }

    [Fact]
    public void At_the_cocoon_within_two_and_a_half_units() {
        // (user 2026-12-02: 1.5 was too close)
        Assert.True(RebindRule.AtCocoon(1.7f, 1.7f));
        Assert.True(RebindRule.AtCocoon(2.4f, 0f));
        Assert.False(RebindRule.AtCocoon(1.8f, 1.8f));
    }

    [Fact]
    public void Remote_downs_only_apply_to_the_current_room() {
        Assert.True(RebindRule.SameScene("Coral_27", "Coral_27"));
        Assert.False(RebindRule.SameScene("Room_Prev", "Coral_27"));
        Assert.False(RebindRule.SameScene("", "Coral_27"));
        Assert.False(RebindRule.SameScene("Coral_27", null));
    }
}
