using Kiln;

namespace MaterialReplacer;

/// <summary>
/// Every material of the game, for creative mode's list (Ctrl+L). The build menu lists only what's in the player's bag and
/// the base's Magic chests. Some of them are restricted: no item places them, so the build menu can never offer them (the
/// world's lava, shroud lava and bedrock, ores, slime, and a few old building materials the game no longer uses). Those
/// can be picked only when the world allows it (<see cref="ServerSettings.RestrictedMaterials"/>).
/// </summary>
internal static class MaterialList
{
    public enum Group { Blocks, Roofs, Terrain }

    /// <summary>One material on the list: its number, its name, what it is, and whether no item places it.</summary>
    public readonly record struct Entry(byte Cell, string Name, Group Group, bool Restricted);

    /// <summary>
    /// Names for the restricted ones the game has none for, from a play test on 15 December 2026 (a grid of each, built in creative mode). The world's own effects
    /// come with them: lava sets you on fire, you sink into shroud lava and your shroud timer runs, and bedrock can't be dug.
    /// The others are Kiln's, after what digging them gives (Copper Ore).
    /// </summary>
    private static readonly Dictionary<int, string> Names = new()
    {
        [5] = "Bedrock",
        [16] = "Shroud Lava",
        [34] = "Lava",
        [129] = "Blue (unused)",
        [131] = "Green (unused)",
        [134] = "White (unused)",
        [137] = "Red Planks (unused)",
        [139] = "Crate (unused)",
        [156] = "Red (unused)",
    };

    private sealed record Cached(VoxelMaterialCatalog From, IReadOnlyList<Entry> List, Dictionary<byte, Entry> ByCell);
    private static volatile Cached? _cached;

    /// <summary>A roof is told by its item's English name ("Plant Fiber Roof Block"): a joined player's game has no item
    /// catalog to ask.</summary>
    private static Group GroupOf(VoxelMaterial m) =>
        m.Kind != VoxelMaterialKind.Building ? Group.Terrain
        : m.PlacingItems.Any(i => Items.DisplayNameIn(i, "en-us")?.Contains("Roof", StringComparison.OrdinalIgnoreCase) == true)
          || m.Name.Contains("Roof", StringComparison.OrdinalIgnoreCase) ? Group.Roofs
        : Group.Blocks;

    /// <summary>Every material, the ones items place first, each by its number. Two that share a name are told apart by a
    /// number after it (Flower Soil, and the world's own Flower Soil 2, which no item places).</summary>
    public static IReadOnlyList<Entry> List(VoxelMaterialCatalog catalog) => Of(catalog).List;

    /// <summary>The material with this number, or null when the game has none.</summary>
    public static Entry? Get(VoxelMaterialCatalog catalog, byte cell) => Of(catalog).ByCell.TryGetValue(cell, out var e) ? e : null;

    private static Cached Of(VoxelMaterialCatalog catalog)
    {
        if (_cached is { } c && ReferenceEquals(c.From, catalog)) return c;
        var seen = new Dictionary<string, int>();
        var list = new List<Entry>();
        foreach (var m in catalog.Where(m => m.CellId is > 0 and < 256).OrderBy(m => m.PlacingItems.Count == 0).ThenBy(m => m.CellId))
        {
            var restricted = m.PlacingItems.Count == 0;
            var name = (restricted ? Names.GetValueOrDefault(m.CellId) : null) ?? (string.IsNullOrEmpty(m.Label) ? m.Name : m.Label);
            var n = seen[name] = seen.GetValueOrDefault(name) + 1;
            list.Add(new Entry((byte)m.CellId, n == 1 ? name : $"{name} {n}", GroupOf(m), restricted));
        }
        var made = new Cached(catalog, list, list.ToDictionary(e => e.Cell));
        _cached = made;
        return made;
    }
}
