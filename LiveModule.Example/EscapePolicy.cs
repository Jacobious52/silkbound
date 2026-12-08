using System;
using BossRule;

namespace Silkbound.DebugExample {
    // Start with the built-in threshold. Edit the margin and rebuild to test a local change.
    public sealed class EscapePolicy : IArenaEscapePolicy {
        public bool Escaped(float dx, float dy, float roomWidth, float roomHeight) =>
            roomWidth > 0 && roomHeight > 0 &&
            (Math.Abs(dx) > roomWidth + 16 || Math.Abs(dy) > roomHeight + 16);
    }
}
