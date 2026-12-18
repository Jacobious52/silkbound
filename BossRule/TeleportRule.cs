namespace BossRule;

internal static class TeleportRule {
    // A newly created remote avatar can sit at the origin until its first update.
    public static bool ValidPosition(float x, float y) =>
        float.IsFinite(x) && float.IsFinite(y) && (x != 0 || y != 0);
}
