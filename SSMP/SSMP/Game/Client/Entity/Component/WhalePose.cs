namespace SSMP.Game.Client.Entity.Component;

internal static class WhalePose {
    public static bool Matches(string scene, string head, string? group, string? root) =>
        (scene is "Bay_Island_Basement" or "Bay_Island_Basement_boss") && head == "Head" && group == "Sorting Group" && root == "Blue Whale Boss";

    // Prefab-local attachment in Bay_Island_Basement_boss. Allow animation travel, but recover
    // a head stranded more than half the length of the head-to-group arm away from its mount.
    public const float MountX = -1.5239563f, MountY = 12.504612f;

    public static bool Displaced(float x, float y, int hp) {
        var dx = x - MountX;
        var dy = y - MountY;
        return hp > 0 && dx * dx + dy * dy > (MountX * MountX + MountY * MountY) / 4;
    }

    // Two world offsets from the head, each with a Z angle and XY scale, then head angle and box flags.
    public const int Count = 12;

    public static bool Valid(float[] pose) {
        if (pose.Length != Count) return false;
        for (var i = 0; i < Count; i++) {
            var limit = i switch { 2 or 7 or 10 => 360f, 3 or 4 or 8 or 9 => 10f, _ => 100f };
            if (!(System.Math.Abs(pose[i]) <= limit)) return false;
        }
        return pose[11] is >= 0 and <= 15 && pose[11] == (int)pose[11];
    }
}
