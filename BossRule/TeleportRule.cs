namespace BossRule;

internal static class TeleportRule {
    public static bool NormalGate(string name) => !string.IsNullOrWhiteSpace(name) && name != "dreamGate" && name != "door_dreamReturn";
    // A newly created remote avatar can sit at the origin until its first update.
    public static bool ValidPosition(float x, float y) =>
        float.IsFinite(x) && float.IsFinite(y) && (x != 0 || y != 0);
}

internal sealed class TravelRequest {
    private ushort _id;
    private float _deadline;
    private string? _destination;
    public bool Pending { get; private set; }
    public bool Arrived { get; private set; }
    public bool Expired(float now) => now >= _deadline;

    public ushort Begin(float now) {
        Cancel();
        Pending = true;
        _deadline = now + 8;
        return ++_id;
    }

    public bool Accept(ushort id, float now) {
        if (!Pending || _destination != null || id != _id || Expired(now)) return false;
        Cancel();
        return true;
    }

    public void Load(string scene, float now) {
        Pending = true;
        _destination = scene;
        _deadline = now + 45;
    }

    public void Entered(string scene) {
        if (_destination == null || _destination != scene) Cancel();
        else Arrived = true;
    }

    public void Cancel() {
        _destination = null;
        Pending = Arrived = false;
    }
}
