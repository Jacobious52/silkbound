using Xunit;

namespace BossRule.Tests;

public class ArenaWaveTests {
    [Fact]
    public void Late_follower_waits_for_local_activation_even_at_default_index_zero() {
        Assert.True(ArenaWave.WaitingForActivation(-1, -1, false));
        Assert.True(ArenaWave.WaitingForActivation(0, -1, false));
        Assert.True(ArenaWave.WaitingForActivation(0, 0, true));
        Assert.False(ArenaWave.WaitingForActivation(0, 0, false));
        Assert.True(ArenaWave.WaitingForActivation(2, 1, false));
        Assert.False(ArenaWave.WaitingForActivation(2, 2, false));
    }

    [Theory]
    [InlineData("BATTLE START", "Enter", true)]
    [InlineData("BATTLE START", "Standby", false)]
    [InlineData("BATTLE START", null, false)]
    [InlineData("FINISHED", "Enter", false)]
    public void Signal_must_leave_the_waiting_state(string trigger, string? destination, bool allowed) =>
        Assert.Equal(allowed, ArenaWave.EntryTransition("Standby", trigger, destination));

    [Fact]
    public void A_continuously_hidden_waiter_gets_one_retry_after_three_seconds() {
        var wait = new EntryWait();
        Assert.False(wait.Retry("Wait", false, 5));
        Assert.False(wait.Retry("Wait", false, 7.99f));
        Assert.True(wait.Retry("Wait", false, 8));
        Assert.False(wait.Retry("Wait", false, 15));
    }

    [Fact]
    public void A_visible_enemy_cannot_be_restarted_when_it_disappears_again() {
        var wait = new EntryWait();
        Assert.False(wait.Retry("Wait", false, 0));
        Assert.False(wait.Retry(null, true, 1));
        Assert.False(wait.Retry("Wait", false, 2));
        Assert.False(wait.Retry("Wait", false, 10));
    }

    [Fact]
    public void A_state_change_or_missing_transition_resets_the_timer() {
        var wait = new EntryWait();
        Assert.False(wait.Retry("Wait", false, 0));
        Assert.False(wait.Retry("Ready", false, 3));
        Assert.False(wait.Retry(null, false, 4));
        Assert.False(wait.Retry("Ready", false, 6));
        Assert.True(wait.Retry("Ready", false, 9));
    }

    [Fact]
    public void Entry_retry_waits_for_the_actual_wave_start() {
        Assert.True(ArenaWave.CanRetryEntry(0, 0, false, 2, 4));
        Assert.True(ArenaWave.CanRetryEntry(3, 3, false, 1, 4));
        Assert.False(ArenaWave.CanRetryEntry(0, -1, false, 2, 4));
        Assert.False(ArenaWave.CanRetryEntry(0, 0, true, 2, 4));
        Assert.False(ArenaWave.CanRetryEntry(0, 1, true, 1, 4));
        Assert.False(ArenaWave.CanRetryEntry(0, 0, false, 0, 4));
        Assert.True(ArenaWave.CanRetryEntry(0, 0, false, 2, 1));
        Assert.False(ArenaWave.CanRetryEntry(1, 1, false, 2, 1));
        Assert.False(ArenaWave.CanRetryEntry(0, 0, false, 2, 0));
    }

    [Fact]
    public void Crew_retry_takes_the_new_active_wave_even_in_the_same_room() {
        var received = ArenaWave.Announced("Bay_Cave_11", 2, 0);
        Assert.Equal(0, received);
        Assert.Equal(WaveStep.None, ArenaWave.For(true, false, 0, received, true));
        Assert.Equal(2, ArenaWave.Announced("Bay_Fort_08", 2, 0));
    }

    [Theory]
    [InlineData(0, true, false, false, true, 2f, true)]
    [InlineData(0, false, false, false, true, 2f, false)]
    [InlineData(0, true, false, true, true, 5f, false)]
    [InlineData(0, true, false, false, false, 5f, false)]
    [InlineData(2, true, true, false, true, 3f, false)]
    [InlineData(3, true, false, false, true, 3f, false)]
    [InlineData(0, true, false, false, true, 1.9f, false)]
    public void Resume_only_a_previously_active_final_wave_after_an_empty_handover(
        int wave, bool confirmed, bool pending, bool active, bool resting, float seconds, bool resume) =>
        Assert.Equal(resume, ArenaWave.ResumeCrew(wave, 4, confirmed, pending, active, resting, seconds));

    [Fact]
    public void Only_known_stalled_setup_states_return_to_standby() {
        Assert.Equal("Fly In Ready", ArenaWave.CrewStandby("Bay Pirate Cannon Kelp Variant", "Set Hook Parameters"));
        Assert.Equal("Corpse", ArenaWave.CrewStandby("Bay Pirate Crab Kelp Variant", "Init"));
        Assert.Equal("Kelp Rest", ArenaWave.CrewStandby("Bay Pirate Hulk Kelp Variant", "Init"));
        Assert.Null(ArenaWave.CrewStandby("Bay Pirate Hulk Kelp Variant", "Attack"));
        Assert.Null(ArenaWave.CrewStandby("Unrelated", "Init"));
    }

    [Fact]
    public void Only_the_crew_uses_wave_follow_with_a_catalog_intro() {
        Assert.True(ArenaWave.Tracks("Bay_Cave_11", true));
        Assert.False(ArenaWave.Tracks("Bay_Cave_10", true));
        Assert.False(ArenaWave.Tracks("Bay_Cave_11", null));
        Assert.True(ArenaWave.Tracks("Bay_Fort_08", false));
    }

    [Theory]
    [InlineData("Bay Pirate Hulk Kelp Variant", "Kelp Rest", true)]
    [InlineData("Bay Pirate Hook Fly Kelp Variant", "Fly In Ready", true)]
    [InlineData("Bay Pirate Cannon Kelp Variant", "Fly In Ready", true)]
    [InlineData("Bay Pirate Crab Kelp Variant", "Corpse", true)]
    [InlineData("Bay Pirate Crab Kelp Variant", "Init", false)]
    [InlineData("Bay Pirate Hulk Kelp Variant", "Attack", false)]
    [InlineData("Bay Pirate Hulk Kelp Variant(Clone)", "Kelp Rest", false)]
    public void Retry_only_known_standby_states(string actor, string state, bool retry) =>
        Assert.Equal(retry, ArenaWave.MissedCrewStart(actor, state));

    [Theory]
    [InlineData(0, 1, true, true)]
    [InlineData(1, 2, true, true)]
    [InlineData(1, 1, true, false)]
    [InlineData(0, 1, false, false)]
    [InlineData(2, 2, false, false)]
    public void Only_suppress_a_second_advance_during_the_next_wave_delay(
        int current, int kicked, bool pending, bool duplicate) =>
        Assert.Equal(duplicate, ArenaWave.DuplicateAdvance(current, kicked, pending));

    [Fact]
    public void Fort_handover_requires_the_captured_stale_count_and_a_confirmed_empty_final_wave() {
        static bool Clear(int wave = 2, int waves = 3, int count = 4, int threshold = 0, int first = 2,
            int second = 2, int last = 0, bool followed = true, bool sawLast = true, bool live = false,
            float seconds = 2f) => ArenaWave.FortCleared(wave, waves, count, threshold, first, second, last,
                followed, sawLast, live, seconds);
        Assert.True(Clear());
        Assert.False(Clear(last: 1)); // guest snapshot
        Assert.False(Clear(live: true));
        Assert.False(Clear(sawLast: false));
        Assert.False(Clear(followed: false));
        Assert.False(Clear(seconds: 1.99f));
        Assert.False(Clear(count: 5));
        Assert.False(Clear(first: 1));
        Assert.False(Clear(second: 3));
        Assert.False(Clear(threshold: 1));
        Assert.False(Clear(wave: 1));
        Assert.False(Clear(waves: 4));
    }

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
