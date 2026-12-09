using System.Collections.Generic;
using System.Globalization;

namespace SSMP.Game.Client.Save.Complex;

/// <summary>
/// The shared members of an item container (a PlayerData field such as Tools) and how each one merges. Members that
/// are not listed stay with each player (uses left, equipped slots, seen and new-indicator flags).
/// </summary>
internal sealed record ComplexFieldSpec(string FieldName, IReadOnlyDictionary<string, MergeRule> SharedMembers) {
    // Slots are identified by position within their own crest. EquippedTool remains local.
    public static string Slot(int index) => "Slot." + index.ToString(CultureInfo.InvariantCulture);
    public static bool SlotIndex(string member, out int index) {
        index = -1;
        return member.StartsWith("Slot.", System.StringComparison.Ordinal) &&
            int.TryParse(member.Substring(5), NumberStyles.None, CultureInfo.InvariantCulture, out index) &&
            index >= 0 && index < 256;
    }

    public bool Rule(string member, out MergeRule rule) {
        if (FieldName == "ToolEquips" && SlotIndex(member, out _)) {
            rule = MergeRule.Max;
            return true;
        }
        return SharedMembers.TryGetValue(member, out rule);
    }
}
