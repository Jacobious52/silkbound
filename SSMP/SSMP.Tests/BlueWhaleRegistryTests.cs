using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SSMP.Game.Client.Entity;
using Xunit;

public class BlueWhaleRegistryTests {
    [Fact]
    public void The_whales_damage_target_stays_inside_the_networked_body() {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "entity-registry.json")));
        var entries = json.RootElement.EnumerateArray().ToArray();
        var whale = Assert.Single(entries.Where(e => e.GetProperty("base_object_name").GetString() == "Blue Whale Boss"));
        Assert.Equal("Boss Scene", whale.GetProperty("parent_name").GetString());
        var group = Assert.Single(whale.GetProperty("children").EnumerateArray());
        Assert.Equal("Sorting Group", group.GetProperty("base_object_name").GetString());
        var head = Assert.Single(group.GetProperty("children").EnumerateArray());
        Assert.Equal("Head", head.GetProperty("base_object_name").GetString());
        Assert.Contains("Control", head.GetProperty("fsm_names").EnumerateArray().Select(e => e.GetString()));
        var parts = new[] { whale, group, head };
        foreach (var part in parts) {
            Assert.Equal(nameof(EntityType.BlueWhale), part.GetProperty("type").GetString());
        }
        var ids = parts.Select(part => PreMadeIds.WhalePart("Bay_Island_Basement_boss",
            part.GetProperty("base_object_name").GetString()!));
        Assert.Equal(3, ids.Distinct().Count());
    }
}
