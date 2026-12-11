using System.Collections.Generic;

namespace SSMP.Game.Client.Save.Complex;

// Global Collectables holds the native host balance. Adding back host spending gives
// the shared pickup total, from which each player's own spending can be deducted.
internal sealed class MemoryLockets : Dictionary<string, int> {
    public const string Item = "Crest Socket Unlocker";
    public MemoryLockets() { }
    public MemoryLockets(Dictionary<string, int> saved) : base(saved) { }

    public static bool IsAmount(EntryChange change) => change.Entry == Item && change.Member == "Amount";
    public int Spent(string? player) => player != null && TryGetValue(player, out var value) ? value : 0;
    public int Available(string? host, string player, int hostBalance) =>
        (int)System.Math.Min(int.MaxValue, System.Math.Max(0L, (long)hostBalance + Spent(host) - Spent(player)));

    public int Change(string? host, string player, int hostBalance, int value, bool absolute) {
        var available = Available(host, player, hostBalance);
        long requested = absolute ? (long)value - available : value;
        var delta = (int)System.Math.Min(int.MaxValue - hostBalance, System.Math.Max(-available, requested));
        if (delta < 0) this[player] = (int)System.Math.Min(int.MaxValue, (long)Spent(player) - delta);
        return delta;
    }
}
