using System;

namespace SSMP.Game.Client.Entity;

internal static class SplinterGates {
    // Each client's entrance script drives these gates as its hero walks into Shellwood_18.
    // Their names and Control FSM would otherwise match the SisterSplinter registry entry.
    private const string Gate = "Splinter Queen Gate Spike";
    public static bool IsEntranceSpike(string name) =>
        name.StartsWith(Gate, StringComparison.Ordinal) &&
        (name.Length == Gate.Length || name[Gate.Length] == ' ' || name[Gate.Length] == '(');
}
