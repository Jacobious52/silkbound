using System;
using System.Collections.Generic;
using System.Linq;

namespace BossRule;

// Kept below the transport MTU; the sender spaces parts out during gameplay.
internal sealed class ReportParts {
    public const int Size = 600;
    public const int MaxParts = 128;
    public const int MaxBytes = Size * MaxParts;
    private readonly byte[][] _parts;
    private int _received;

    public ReportParts(int count) { _parts = new byte[count][]; }

    public static bool Valid(int index, int count, int length) =>
        count is > 0 and <= MaxParts && index >= 0 && index < count &&
        length is > 0 and <= Size && (index == count - 1 || length == Size);

    public byte[]? Add(int index, int count, byte[] bytes) {
        if (count != _parts.Length || !Valid(index, count, bytes.Length) || _parts[index] != null) return null;
        _parts[index] = bytes;
        return ++_received == count ? _parts.SelectMany(b => b).ToArray() : null;
    }
}

// Only the players present for this F9 can contribute or receive. Each sender gets one report.
internal sealed class ReportWindow {
    public readonly HashSet<ushort> Players;
    private readonly Dictionary<ushort, bool[]> _seen = new();
    public ReportWindow(IEnumerable<ushort> players) { Players = new(players); }
    public bool Accept(ushort sender, int index, int count, int length) {
        if (!Players.Contains(sender) || !ReportParts.Valid(index, count, length)) return false;
        if (!_seen.TryGetValue(sender, out var seen)) _seen[sender] = seen = new bool[count];
        if (seen.Length != count || seen[index]) return false;
        seen[index] = true;
        return true;
    }
}
