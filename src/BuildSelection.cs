using Kiln;

namespace MaterialReplacer;

/// <summary>
/// What a player has selected in build mode, read from the game's own components on the server:
/// <c>NetworkCursor.currentBuildingItemId</c> (the shape in the hammer; none outside build mode) and
/// <c>SlotSelection.materialSelection</c> (the material picked for walls and floors, the one for roofs and the one for
/// terrain).
/// A material the player picked from the list (<see cref="Choose"/>, creative mode) takes the place of the build menu's:
/// for this mod's replaces, and through Kiln's HammerMaterials for what the player's hammer places. It lasts until the
/// player picks another material in the build menu, or creative mode goes off, or for a restricted one the world's setting
/// (<paramref name="restrictedOn"/>).
/// </summary>
internal sealed class BuildSelection(BlockCatalog blocks, Func<bool> restrictedOn, Logger log)
{
    /// <summary>What the player would build: the material, the shape's item name, the game's cursor entity (the preview of
    /// the shape, which other players see too), whether the material is one they picked from the list, whether they may
    /// pick one, and whether also a restricted one.</summary>
    public readonly record struct Current(bool Building, byte Material, string? Shape = null, uint Cursor = 0, bool Picked = false,
        bool PickAllowed = false, bool RestrictedAllowed = false, uint ShapeItem = 0);

    /// <summary>The build menu's materials, as items: walls and floors, roofs, terrain.</summary>
    private readonly record struct Menu(uint Wall, uint Roof, uint Terrain);

    /// <summary>A material picked from the list, and the build menu's last known materials: another one there ends the pick.
    /// Until <see cref="AdoptUntil"/> (after F, which the game answers with its own Sample Material) it doesn't.</summary>
    private readonly record struct Pick(byte Material, bool Restricted, Menu Menu, long AdoptUntil);

    private const int SampleMs = 1500;   // how long after F the build menu's materials may still change because of it

    private readonly Dictionary<EntityId, string> _logged = [];
    private readonly Dictionary<EntityId, Pick> _picks = [];
    private readonly Dictionary<EntityId, Menu> _menus = [];

    /// <summary>Picks a material for the player, or with 0 goes back to the build menu's. Null when done, else why not.
    /// <paramref name="hammer"/>: the player's hammer builds with it too, not only this mod's replaces.</summary>
    public string? Choose(EntityId player, byte material, bool sampled, out bool hammer)
    {
        hammer = false;
        if (material == 0)
        {
            if (_picks.ContainsKey(player)) End(player, "asked for it");
            return null;
        }
        if (!Creative.IsOn(player)) return "Picking any material needs creative mode.";
        if (Content.TryGetVoxelMaterials() is not { Available: true } catalog) return "The game's materials aren't read yet. Try again in a moment.";
        if (MaterialList.Get(catalog, material) is not { } entry) return "That material isn't on the list.";
        if (entry.Restricted && !restrictedOn()) return $"This world doesn't allow restricted materials such as {entry.Name}.";
        Read(player);   // the build menu's materials now, so picking one there later ends the pick
        _picks[player] = new Pick(material, entry.Restricted, _menus.GetValueOrDefault(player),
            sampled ? Environment.TickCount64 + SampleMs : 0);
        var why = SetHammer(player, material);
        hammer = why is null;
        log.Info($"player {player.Value}: picked material {material} {entry.Name} ({entry.Group}{(entry.Restricted ? ", restricted" : "")}" +
                 $"{(sampled ? ", with F" : "")}); hammer: {why ?? "builds with it"}");
        return null;
    }

    /// <summary>The material the player picked from the list, or 0.</summary>
    public byte PickOf(EntityId player) => _picks.TryGetValue(player, out var pick) ? pick.Material : (byte)0;

    /// <summary>Makes the player's hammer place the material. Null when done, else why not.</summary>
    private static string? SetHammer(EntityId player, byte material)
    {
        if (!HammerMaterials.Available) return "Kiln's hammer materials are off on this build";
        try
        {
            return HammerMaterials.Set(player, material) is { Ok: false } r ? r.Reason ?? "refused" : null;
        }
        catch (KilnUnavailableException e) { return e.Message; }
    }

    /// <summary>Ends the pick: the hammer and the replaces go back to the build menu's material.</summary>
    private void End(EntityId player, string why)
    {
        _picks.Remove(player);
        ClearHammer(player);
        log.Info($"player {player.Value}: back to the build menu's material ({why})");
    }

    private void ClearHammer(EntityId player)
    {
        try
        {
            if (HammerMaterials.Available) HammerMaterials.Clear(player);
        }
        catch (KilnUnavailableException e) { log.Warn($"player {player.Value}: the hammer's material not cleared: {e.Message}"); }
    }

    /// <summary>Whether the player picked another material in the build menu. The game empties and fills these as the held
    /// shape changes, so an empty one, before or after, says nothing.</summary>
    private static bool OtherPicked(Menu had, Menu now)
    {
        static bool Other(uint a, uint b) => a != 0 && b != 0 && a != b;
        return Other(had.Wall, now.Wall) || Other(had.Roof, now.Roof) || Other(had.Terrain, now.Terrain);
    }

    /// <summary>The materials now, with the last known one where the game has emptied it.</summary>
    private static Menu Known(Menu had, Menu now) =>
        new(now.Wall != 0 ? now.Wall : had.Wall, now.Roof != 0 ? now.Roof : had.Roof, now.Terrain != 0 ? now.Terrain : had.Terrain);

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

        // A material picked from the list, while the build menu's materials stay as they were.
        var menu = new Menu(wallItem, roofItem, terrainItem);
        _menus[player] = menu;
        var allowed = Creative.IsOn(player);
        var restrictedAllowed = allowed && restrictedOn();
        var picked = false;
        if (_picks.TryGetValue(player, out var pick))
        {
            var other = OtherPicked(pick.Menu, menu);
            if (!allowed) End(player, "creative mode is off");
            else if (pick.Restricted && !restrictedAllowed) End(player, "the world's setting is off");
            else if (other && Environment.TickCount64 > pick.AdoptUntil) End(player, "picked one there");
            else
            {
                if (other) log.Info($"player {player.Value}: F also changed the build menu's materials; the pick stays");
                _picks[player] = pick with { Menu = Known(pick.Menu, menu) };
                (material, picked) = (pick.Material, true);
            }
        }

        // Without the cursor component we can't tell build mode apart, so count a selected material as enough.
        var building = hasCursor ? shape != 0 : material != 0;

        Trace(player, $"cursor {(hasCursor ? $"{shape:x8} {shapeName}" : "unreadable")}, " +
                      $"materials {(hasSlots ? $"wall {wallItem:x8} roof {roofItem:x8} terrain {Describe(terrainItem)} overgrowth {Describe(overgrowthItem)}" : "unreadable")} -> " +
                      $"{(building ? "building" : "not building")} with {blocks.NameOf(material)}");
        return new Current(building, material, shapeName,
            hasCursor ? cursor.cursorEntityId.id : 0, picked, allowed, restrictedAllowed, shape);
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
        if (_picks.Remove(player)) ClearHammer(player);
        _menus.Remove(player);
    }
}
