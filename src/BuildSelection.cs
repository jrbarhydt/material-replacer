using Kiln;

namespace MaterialReplacer;

/// <summary>
/// What a player has selected in build mode, read from the game's own components on the server:
/// <c>NetworkCursor.currentBuildingItemId</c> (the shape in the hammer; none outside build mode) and
/// <c>SlotSelection.materialSelection</c> (the material picked for walls and floors, the one for roofs and the one for
/// terrain).
/// A restricted material the player picked from the list (<see cref="Choose"/>) takes the place of the build menu's,
/// until the player picks another material in the build menu, or creative mode or the world's setting goes off
/// (<paramref name="restrictedAllowed"/>).
/// </summary>
internal sealed class BuildSelection(BlockCatalog blocks, Func<EntityId, bool> restrictedAllowed, Logger log)
{
    /// <summary>What the player would build: the material, the shape's item name, the game's cursor entity (the preview of
    /// the shape, which other players see too), whether the material is a restricted one they picked, and whether they
    /// may pick one.</summary>
    public readonly record struct Current(bool Building, byte Material, string? Shape = null, uint Cursor = 0, bool Restricted = false,
        bool RestrictedAllowed = false, uint ShapeItem = 0);

    /// <summary>The build menu's materials, as items: walls and floors, roofs, terrain.</summary>
    private readonly record struct Menu(uint Wall, uint Roof, uint Terrain);

    /// <summary>A restricted material picked from the list, and the build menu's materials when it was picked.</summary>
    private readonly record struct Pick(byte Material, Menu Menu);

    private readonly Dictionary<EntityId, string> _logged = [];
    private readonly Dictionary<EntityId, Pick> _picks = [];
    private readonly Dictionary<EntityId, Menu> _menus = [];

    /// <summary>Picks a restricted material for the player, or with 0 goes back to the build menu's. Null when done,
    /// else why not.</summary>
    public string? Choose(EntityId player, byte material)
    {
        if (material == 0)
        {
            if (_picks.Remove(player)) log.Info($"player {player.Value}: back to the build menu's material");
            return null;
        }
        if (!restrictedAllowed(player)) return "Restricted materials need creative mode, and the world has to allow them.";
        if (Content.TryGetVoxelMaterials() is not { Available: true } catalog) return "The game's materials aren't read yet. Try again in a moment.";
        if (RestrictedMaterials.Get(catalog, material) is not { } entry) return "That material isn't on the list.";
        Read(player);   // the build menu's materials now, so picking one there later ends the pick
        _picks[player] = new Pick(material, _menus.GetValueOrDefault(player));
        log.Info($"player {player.Value}: picked restricted material {material} {entry.Name}");
        return null;
    }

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

        // A restricted material picked from the list, while the build menu's materials stay as they were.
        var menu = new Menu(wallItem, roofItem, terrainItem);
        _menus[player] = menu;
        var allowed = restrictedAllowed(player);
        var restricted = false;
        if (_picks.TryGetValue(player, out var pick))
        {
            if (!allowed || pick.Menu != menu)
            {
                _picks.Remove(player);
                log.Info($"player {player.Value}: back to the build menu's material ({(allowed ? "picked one there" : "creative mode or the world's setting is off")})");
            }
            else (material, restricted) = (pick.Material, true);
        }

        // Without the cursor component we can't tell build mode apart, so count a selected material as enough.
        var building = hasCursor ? shape != 0 : material != 0;

        Trace(player, $"cursor {(hasCursor ? $"{shape:x8} {shapeName}" : "unreadable")}, " +
                      $"materials {(hasSlots ? $"wall {wallItem:x8} roof {roofItem:x8} terrain {Describe(terrainItem)} overgrowth {Describe(overgrowthItem)}" : "unreadable")} -> " +
                      $"{(building ? "building" : "not building")} with {blocks.NameOf(material)}");
        return new Current(building, material, shapeName,
            hasCursor ? cursor.cursorEntityId.id : 0, restricted, allowed, shape);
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

    public void Forget(EntityId player)
    {
        _logged.Remove(player);
        _picks.Remove(player);
        _menus.Remove(player);
    }
}
