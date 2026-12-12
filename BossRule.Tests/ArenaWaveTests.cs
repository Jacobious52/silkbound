using Xunit;

namespace BossRule.Tests;

public class ArenaWaveTests {
    [Theory]
    [InlineData(-295, 1218, 140, 180, true)] // Chapel capture, relative to the fight
    [InlineData(0, -197, 140, 180, true)]
    [InlineData(157, 0, 140, 180, true)]
    [InlineData(156, 196, 140, 180, false)]
    [InlineData(-12, 25, 140, 180, false)]
    [InlineData(1000, 1000, 0, 180, false)]
    public void Escape_requires_more_than_a_room_of_displacement(
        float dx, float dy, float width, float height, bool escaped) =>
        Assert.Equal(escaped, ArenaWave.Escaped(dx, dy, width, height));

    [Theory]
    [InlineData(-143, 1921, 0, 0, false, true)] // Hang_04 Heavy Sentry, relative to the hero
    [InlineData(0, 40, 100, 25, false, false)]
    [InlineData(0, 600, 100, 800, false, false)]
    public void Missing_spawn_or_dimensions_use_a_conservative_room_margin(
        float x, float y, float width, float height, bool spawn, bool escaped) =>
        Assert.Equal(escaped, ArenaWave.EscapedInRoom(x, y, width, height, spawn));

    [Fact]
    public void A_host_start_waits_until_the_local_hero_reaches_the_trigger() {
        Assert.Equal(WaveStep.None, ArenaWave.For(false, false, -1, 2, canStart: false));
        Assert.Equal(WaveStep.Start, ArenaWave.For(false, false, -1, 2, canStart: true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Catch_up_waits_for_activation_even_when_the_host_is_several_waves_ahead(int wave) {
        Assert.Equal(WaveStep.None, ArenaWave.For(true, false, wave, 3, true, pending: true, waveCount: 4));
        Assert.Equal(WaveStep.Wave, ArenaWave.For(true, false, wave, 3, true, pending: false, waveCount: 4));
    }

    [Fact]
    public void An_unknown_wave_cannot_close_gates_or_index_past_the_last_wave() {
        Assert.Equal(WaveStep.None, ArenaWave.For(false, false, -1, 3, true, waveCount: 3));
        Assert.Equal(WaveStep.None, ArenaWave.For(true, false, 2, 3, true, waveCount: 3));
    }

    // Bone_01 with both in: the friend's waves counted SSMP's hidden originals and stopped at wave 3
    [Fact]
    public void A_wave_behind_the_hosts_starts_the_next() => Assert.Equal(WaveStep.Wave, ArenaWave.For(true, false, 2, 3, canStart: false));

    // its wave started here but its start delay has not set currentWave: started once only
    [Fact]
    public void A_wave_started_here_is_not_started_again() => Assert.Equal(WaveStep.None, ArenaWave.For(true, false, 3, 3, canStart: true));

    // the arena's own start is still in its start pause (started is set after it): not started twice
    [Fact]
    public void A_start_under_way_is_not_started_again() => Assert.Equal(WaveStep.None, ArenaWave.For(false, false, 0, 0, canStart: true));

    [Fact]
    public void An_arena_that_ended_here_is_left_alone() => Assert.Equal(WaveStep.None, ArenaWave.For(false, true, -1, 2, canStart: true));

    [Fact]
    public void No_host_wave_starts_nothing() => Assert.Equal(WaveStep.None, ArenaWave.For(false, false, -1, -1, canStart: true));

    [Fact]
    public void A_message_reads_back_its_path_and_wave() {
        Assert.Equal(("Battle Scene", 3), ArenaWave.Parse(ArenaWave.Message("Battle Scene", 3)));
        Assert.Equal(("Quest Scene/Final|Encounter", 0), ArenaWave.Parse(ArenaWave.Message("Quest Scene/Final|Encounter", 0)));
        Assert.Null(ArenaWave.Parse("Battle Scene"));
        Assert.Null(ArenaWave.Parse("Battle Scene|x"));
    }
}
