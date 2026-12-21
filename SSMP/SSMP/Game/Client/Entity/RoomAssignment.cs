namespace SSMP.Game.Client.Entity;

// A same-room retry registers fresh enemies before the server receives the new
// entry. Hold transfers until the entry snapshot establishes this visit's epoch.
internal sealed class RoomAssignment {
    private uint? _epoch;
    private (uint Epoch, bool Demote)? _pending;

    public void Reset() {
        _epoch = null;
        _pending = null;
    }

    public (uint Epoch, bool Demote)? Transfer(uint epoch, bool demote) {
        if (!_epoch.HasValue) {
            if (!_pending.HasValue || epoch > _pending.Value.Epoch) _pending = (epoch, demote);
            return null;
        }
        if (epoch <= _epoch.Value) return null;
        _epoch = epoch;
        return (epoch, demote);
    }

    public (uint Epoch, bool Demote)? Enter(uint epoch) {
        _epoch = epoch;
        var pending = _pending;
        _pending = null;
        return pending.HasValue ? Transfer(pending.Value.Epoch, pending.Value.Demote) : null;
    }
}
