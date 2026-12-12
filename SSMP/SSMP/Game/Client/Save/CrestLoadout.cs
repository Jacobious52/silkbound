using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace SSMP.Game.Client.Save;

// A guest's own tool choices. Slot ownership travels separately in ToolEquips/ExtraToolEquips.
internal static class CrestLoadout {
    public const string Field = "SilkboundGuestCrestLoadout";

    public static string Read(PlayerData pd) {
        var equipped = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, crest) in pd.ToolEquips.Enumerate()) {
            if (crest.Slots == null) continue;
            for (int i = 0; i < crest.Slots.Count; i++) {
                var tool = crest.Slots[i].EquippedTool;
                if (!string.IsNullOrEmpty(tool)) equipped[Slot(name, i)] = tool;
            }
        }
        foreach (var (id, slot) in pd.ExtraToolEquips.Enumerate()) {
            if (!string.IsNullOrEmpty(slot.EquippedTool)) equipped["extra/" + id] = slot.EquippedTool;
        }
        return JsonConvert.SerializeObject(equipped);
    }

    public static void Apply(PlayerData pd, string saved) {
        var equipped = JsonConvert.DeserializeObject<Dictionary<string, string>>(saved)
            ?? throw new JsonSerializationException("Missing crest loadout");
        // The snapshot is complete. An absent tool means this player deliberately left the slot empty.
        foreach (var (name, crest) in pd.ToolEquips.Enumerate().ToArray()) {
            if (crest.Slots == null) continue;
            for (int i = 0; i < crest.Slots.Count; i++) {
                var slot = crest.Slots[i];
                equipped.TryGetValue(Slot(name, i), out var tool);
                slot.EquippedTool = tool;
                crest.Slots[i] = slot;
            }
            pd.ToolEquips.SetData(name, crest);
        }
        foreach (var entry in pd.ExtraToolEquips.Enumerate().ToArray()) {
            var slot = entry.Value;
            equipped.TryGetValue("extra/" + entry.Key, out var tool);
            slot.EquippedTool = tool;
            pd.ExtraToolEquips.SetData(entry.Key, slot);
        }
        ToolItemManager.IncrementVersion();
    }

    private static string Slot(string crest, int index) =>
        "crest/" + crest + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
