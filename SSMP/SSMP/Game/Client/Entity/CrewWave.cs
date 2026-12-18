namespace SSMP.Game.Client.Entity;

internal static class CrewWave {
    public const string Armada = "Bay_Armada";

    public static bool ArmadaEntry(string name, string state) => (name, state) switch {
        ("Bay Pirate Hookshot (3)" or "Bay Pirate Hookshot (4)" or "Bay Pirate Hulk", "Jump In BG Setup") => true,
        ("Bay Pirate Bomber", "Jump In Setup") => true,
        ("Bay Pirate Cannon", "Fly In Ready") => true,
        _ => false
    };

    public const string Room = "Bay_Cave_11";

    public const string Boss = "Bay Pirate Hulk Kelp Variant";

    public static bool ValidCombat(int wave, int layer, float width, float height, float x, float y) =>
        wave is >= 0 and <= 3 && layer is >= 0 and <= 31 &&
        width is >= 0 and <= 64 && height is >= 0 and <= 64 &&
        System.Math.Abs(x) <= 64 && System.Math.Abs(y) <= 64;

    public static int Confirmed(int snapshot, int announcement) =>
        snapshot is >= 0 and <= 3 ? snapshot : announcement;

    public static int HitWave(bool copy, int local, int observed) =>
        !copy ? local : observed is >= 0 and <= 3 ? observed : 0;

    // These enemies are present and have hitboxes before their BATTLE START event.
    public static bool Waiting(int index, int current, int count) =>
        count == 4 && index > current && index > 0 && index < count;

    public static bool RestoreAfterEnable(string fsm, string state) =>
        fsm == "Control" && state is "Init" or "Set Hook Parameters" or "Fly In Ready" or "Corpse" or "Kelp Rest";
}
