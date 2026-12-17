namespace BossRule;

/// <summary>What a following game does with one of its wave arenas for the scene host's (ArenaWaves).</summary>
internal enum WaveStep { None, Start, Wave }

/// <summary>
/// (coop) The step an ordinary wave arena takes in a game that does not run its room, for the wave the scene host's
/// arena reached. Unity-free, so it is tested without the game.
/// </summary>
internal static class ArenaWave {
    /// <summary>
    /// Start (the arena's own start: its gates shut) once the scene host's started and this one has not; then Wave (the
    /// next wave) while the waves this game started are behind the host's. Nothing once it ended here, or with no host
    /// wave yet (-1). kicked: the last wave this game started, or its own current wave, whichever is later.
    /// </summary>
    public static WaveStep For(bool started, bool completed, int kicked, int hostWave, bool canStart,
        bool pending = false, int waveCount = int.MaxValue) =>
        completed || pending || hostWave < 0 || hostWave >= waveCount ? WaveStep.None
        : !started ? kicked < 0 && canStart ? WaveStep.Start : WaveStep.None
        : kicked < hostWave ? WaveStep.Wave : WaveStep.None;

    // This boss uses a catalog intro, then a regular four-wave BattleScene.
    public const string CrewRoom = "Bay_Cave_11";
    public static bool Tracks(string room, bool? catalog) =>
        catalog == false || (catalog == true && room == CrewRoom);

    // Crew announcements are the active wave, not a queued request. A retry can
    // return to zero without ever changing scene names.
    public static int Announced(string room, int previous, int incoming) =>
        room == CrewRoom ? incoming : System.Math.Max(previous, incoming);

    // The standby states observed on the original room runner before these waves.
    public static bool MissedCrewStart(string name, string state) => (name, state) switch {
        ("Bay Pirate Hook Fly Kelp Variant" or "Bay Pirate Cannon Kelp Variant", "Fly In Ready") => true,
        ("Bay Pirate Crab Kelp Variant", "Corpse") => true,
        ("Bay Pirate Hulk Kelp Variant", "Kelp Rest") => true,
        _ => false
    };

    public static string? CrewStandby(string name, string state) => (name, state) switch {
        ("Bay Pirate Hook Fly Kelp Variant" or "Bay Pirate Cannon Kelp Variant", "Set Hook Parameters") => "Fly In Ready",
        ("Bay Pirate Crab Kelp Variant", "Init") => "Corpse",
        ("Bay Pirate Hulk Kelp Variant", "Init") => "Kelp Rest",
        _ => null
    };

    public static bool ResumeCrew(int wave, int count, bool sawFinal, bool pending, bool earlierAlive,
        bool resting, float clearFor) =>
        wave is >= 0 and < 3 && count == 4 && sawFinal && !pending && !earlierAlive &&
        resting && clearFor >= 2f;

    // WaveEnd may run twice before the delayed StartWave coroutine updates currentWave.
    public static bool DuplicateAdvance(int current, int kicked, bool pending) =>
        pending && kicked == current + 1;

    // A promoted follower can retain the first two waves' hidden originals. Only accept
    // the observed layout after the occupied last wave empties and stays clear.
    public static bool FortCleared(int wave, int waves, int counted, int threshold, int first, int second,
        int last, bool followed, bool sawLast, bool live, float clearSeconds) =>
        wave == 2 && waves == 3 && counted == 4 && threshold == 0 && first == 2 && second == 2 &&
        last == 0 && followed && sawLast && !live && clearSeconds >= 2f;

    // A whole room's span plus clearance allows for normal jumps and offscreen entrances.
    public static bool Escaped(float dx, float dy, float width, float height) =>
        width > 0 && height > 0 && (System.Math.Abs(dx) > width + 16 || System.Math.Abs(dy) > height + 16);

    public static bool EscapedInRoom(float dx, float dy, float width, float height, bool knownSpawn) {
        if (knownSpawn && width > 0 && height > 0) return Escaped(dx, dy, width, height);
        return Escaped(dx, dy, System.Math.Max(width, 512f), System.Math.Max(height, 512f));
    }

    /// <summary>A wave message's text: the arena's path and the wave.</summary>
    public static string Message(string path, int wave) => $"{path}|{wave}";

    /// <summary>A wave message's arena path and wave, or null if it is not one.</summary>
    public static (string Path, int Wave)? Parse(string text) {
        var bar = text.LastIndexOf('|');
        return bar > 0 && int.TryParse(text.Substring(bar + 1), out var wave) ? (text.Substring(0, bar), wave) : null;
    }
}
