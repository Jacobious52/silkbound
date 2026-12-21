using System.Collections.Generic;
using System.Linq;

namespace SSMP.Game;

// Keep the existing one-byte facing field, with bit 1 for a same-arena respawn.
// Ordinary entries and old clients still send 0 or 1.
internal static class RoomEntryFlags {
    public static byte Encode(bool right, bool retry) => (byte)((right ? 1 : 0) | (retry ? 2 : 0));
    public static bool Right(byte flags) => (flags & 1) != 0;
    public static bool Retry(byte flags) => (flags & 2) != 0;
}

internal sealed class ArenaDeath {
    private string? _scene;
    // This encounter runs entirely through PlayMaker. Its final death reaction
    // can survive a takeover even though both heroes have since respawned.
    public void Record(string scene, bool multiWave) =>
        _scene = multiWave || scene == "Bay_Treasure_Island" ? scene : null;
    public void Clear() => _scene = null;

    public bool Consume(string scene) {
        var same = scene.Length > 0 && scene == _scene;
        Clear();
        return same;
    }
}

// Overlapping loads never empty the room. The last returner still has a
// pristine scene, while earlier arrivals followed the previous fight.
internal sealed class ArenaRetry {
    private string? _scene;
    private double _returned;

    public void Leave() => _scene = null;

    public bool Enter(string scene, bool retry, double now, IEnumerable<ArenaRetry> others) {
        Leave();
        if (!retry) return false;
        var peers = others.ToArray();
        if (peers.Length == 0) return false;
        if (!peers.All(p => p._scene == scene && now - p._returned <= 30)) {
            _scene = scene;
            _returned = now;
            return false;
        }
        foreach (var peer in peers) peer.Leave();
        return true;
    }
}
