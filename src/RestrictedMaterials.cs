using Kiln;

namespace MaterialReplacer;

/// <summary>
/// The materials no item places, so the build menu can't offer them: the world's lava, shroud lava and bedrock, ores, slime,
/// and a few old building materials the game no longer uses. Creative mode can pick them from a list (Ctrl+L) when the
/// world allows it (<see cref="ServerSettings.RestrictedMaterials"/>).
/// </summary>
internal static class RestrictedMaterials
{
    /// <summary>One material on the list: its number, its name, and whether it's a building block (else terrain).</summary>
    public readonly record struct Entry(byte Cell, string Name, bool Block);

    /// <summary>
    /// Names for the ones the game has none for, from a play test on 15 December 2026 (a grid of each, built in creative mode). The world's own effects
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

    public static bool IsRestricted(VoxelMaterial m) => m.CellId is > 0 and < 256 && m.PlacingItems.Count == 0;

    /// <summary>Every restricted material, terrain first, each by its number. Two that share a name are told apart by a
    /// number after it (Springlands Dirt, Springlands Dirt 2).</summary>
    public static IReadOnlyList<Entry> List(VoxelMaterialCatalog catalog) => Of(catalog).List;

    /// <summary>The restricted material with this number, or null when it isn't one.</summary>
    public static Entry? Get(VoxelMaterialCatalog catalog, byte cell) => Of(catalog).ByCell.TryGetValue(cell, out var e) ? e : null;

    private static Cached Of(VoxelMaterialCatalog catalog)
    {
        if (_cached is { } c && ReferenceEquals(c.From, catalog)) return c;
        var seen = new Dictionary<string, int>();
        var list = new List<Entry>();
        foreach (var m in catalog.Where(IsRestricted).OrderBy(m => m.Kind == VoxelMaterialKind.Building).ThenBy(m => m.CellId))
        {
            var name = Names.GetValueOrDefault(m.CellId) ?? (string.IsNullOrEmpty(m.Label) ? m.Name : m.Label);
            var n = seen[name] = seen.GetValueOrDefault(name) + 1;
            list.Add(new Entry((byte)m.CellId, n == 1 ? name : $"{name} {n}", m.Kind == VoxelMaterialKind.Building));
        }
        var made = new Cached(catalog, list, list.ToDictionary(e => e.Cell));
        _cached = made;
        return made;
    }
}
