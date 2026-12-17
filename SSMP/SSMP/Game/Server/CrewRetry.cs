using System.Collections.Generic;
using System.Linq;
using SSMP.Game.Client.Entity;

namespace SSMP.Game.Server;

// A respawn can reload the arena itself. When the two loads overlap the room
// never empties, so the normal empty-room eviction doesn't run.
internal sealed class CrewRetry {
    private double? _death;
    private double? _returned;

    public void Died(double now) {
        _death = now;
        _returned = null;
    }

    public void Clear() => _death = _returned = null;

    public bool Enter(string scene, double now, IEnumerable<CrewRetry> others) {
        var died = _death;
        Clear();
        if (scene != CrewWave.Room || died == null || now - died.Value > 30) return false;
        var peers = others.ToArray();
        if (peers.Length == 0) return false;
        // A living teammate still owns this attempt. Follow them until they
        // too have died and reloaded. Expire old returns between attempts.
        if (!peers.All(p => p._returned is double t && now - t <= 30)) {
            _returned = now;
            return false;
        }
        foreach (var peer in peers) peer.Clear();
        return true;
    }
}
