using Kiln;

namespace MaterialReplacer;

/// <summary>
/// What a player has selected in build mode, read from the game's own components on the server:
/// <c>NetworkCursor.currentBuildingItemId</c> (the shape in the hammer; none outside build mode) and
/// <c>SlotSelection.materialSelection</c> (the material picked for walls and floors, the one for roofs and the one for
/// terrain).
/// </summary>
internal sealed class BuildSelection(BlockCatalog blocks, Logger log)
{
    /// <summary>What the player would build: the material, the shape's item name, and the game's cursor entity (the
    /// preview of the shape, which other players see too).</summary>
    public readonly record struct Current(bool Building, byte Material, string? Shape = null, uint Cursor = 0);

    private readonly Dictionary<EntityId, string> _logged = [];

    public Current Read(EntityId player)
    {
        if (!World.Available) return default;
        var hasCursor = World.TryRead<Ecs.NetworkCursor>(player, "NetworkCursor", out var cursor);
        var hasSlots = World.TryRead<Ecs.SlotSelection>(player, "SlotSelection", out var slots);

        uint shape = hasCursor ? cursor.currentBuildingItemId : 0;
        uint wallItem = hasSlots ? slots.materialSelection.blueprintMaterialDefaultItemId : 0;
        uint roofItem = hasSlots ? slots.materialSelection.blueprintMaterialRoofItemId : 0;
        uint terrainItem = hasSlots ? slots.materialSelection.terrainMaterialItemId : 0;
        uint overgrowthItem = hasSlots ? slots.materialSelection.overgrowthMaterialItemId : 0;   // logged only

        // A terrain shape (the terrain menu's row, Blueprint_Terrain_*) builds with the terrain material, a roof shape with
        // the roof material, everything else with the wall and floor one.
        var shapeName = shape == 0 ? null : Items.Get(new ItemId(shape))?.Name;
        var terrain = shapeName?.StartsWith("Blueprint_Terrain_", StringComparison.OrdinalIgnoreCase) == true;
        var roof = shapeName?.Contains("Roof", StringComparison.OrdinalIgnoreCase) == true;
        var item = terrain ? terrainItem : roof && roofItem != 0 ? roofItem : wallItem;
        var material = item == 0 ? (byte)0 : (byte)Build.MaterialOf(item);

        // Without the cursor component we can't tell build mode apart, so count a selected material as enough.
        var building = hasCursor ? shape != 0 : material != 0;

        Trace(player, $"cursor {(hasCursor ? $"{shape:x8} {shapeName}" : "unreadable")}, " +
                      $"materials {(hasSlots ? $"wall {wallItem:x8} roof {roofItem:x8} terrain {Describe(terrainItem)} overgrowth {Describe(overgrowthItem)}" : "unreadable")} -> " +
                      $"{(building ? "building" : "not building")} with {blocks.NameOf(material)}");
        return new Current(building, material, shapeName,
            hasCursor ? cursor.cursorEntityId.id : 0);
    }

    /// <summary>An item id for the log: the id, the item's name and the voxel material it places.</summary>
    private static string Describe(uint item) =>
        item == 0 ? "none" : $"{item:x8} {Items.Get(new ItemId(item))?.Name ?? "?"} (material {Build.MaterialOf(item)})";

    /// <summary>Logs what was read whenever it changes, so a first test in a real game shows what the reads see.</summary>
    private void Trace(EntityId player, string line)
    {
        if (_logged.TryGetValue(player, out var had) && had == line) return;
        _logged[player] = line;
        log.Info($"player {player.Value}: {line}");
    }

    public void Forget(EntityId player) => _logged.Remove(player);
}
