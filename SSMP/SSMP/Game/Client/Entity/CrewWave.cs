namespace SSMP.Game.Client.Entity;

internal static class CrewWave {
    public const string Room = "Bay_Cave_11";

    // These enemies are present and have hitboxes before their BATTLE START event.
    public static bool Waiting(int index, int current, int count) =>
        count == 4 && index > current && index > 0 && index < count;

    public static bool RestoreAfterEnable(string fsm, string state) =>
        fsm == "Control" && state is "Init" or "Set Hook Parameters" or "Fly In Ready" or "Corpse" or "Kelp Rest";
}
