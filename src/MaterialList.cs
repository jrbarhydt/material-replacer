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

    /// <summary>One material on the list: its number, its name, what it is, whether no item places it, and its biome.</summary>
    public readonly record struct Entry(byte Cell, string Name, Group Group, bool Restricted, string Biome);

    /// <summary>The list's sections, in the order the game takes a player through the biomes. The biome is the tier of the
    /// item that places a material, or of what digging it gives; Revelwood and Blackmire share a tier and are told apart by
    /// hand. A material that isn't here (a later game's, or another mod's) is under Other.</summary>
    private static readonly (string Biome, byte[] Cells)[] ByBiome =
    [
        ("Springlands",
        [
            1, 2, 3, 4, 8, 14, 15, 17, 19, 20, 21, 22, 23, 32, 33, 35, 37, 39, 43, 45, 48, 49, 50, 51, 60, 61, 65, 66, 67, 68, 72, 73, 79, 91, 114,
            130, 133, 138, 143, 147, 149, 155, 163, 166, 167, 172, 173, 174, 175, 177, 182,
        ]),
        ("Revelwood", [12, 18, 25, 26, 40, 80, 81, 82, 140, 142, 144, 148, 153, 159, 171, 176, 179, 180]),
        ("Blackmire", [47, 52, 53, 54, 55, 104, 105, 106, 107, 181, 183, 185]),
        ("Nomad Highlands", [11, 27, 38, 42, 69, 70, 71, 78, 83, 128, 145, 151, 162, 165, 168, 169, 170, 178, 186]),
        ("Kindlewastes", [9, 28, 29, 30, 31, 36, 41, 46, 74, 75, 76, 84, 132, 135, 136, 146, 150, 152, 158, 161, 164, 187, 188, 189, 190, 197, 200]),
        ("Albaneve Summits", [6, 7, 13, 24, 56, 57, 58, 59, 62, 63, 64, 77, 85, 191, 192, 193, 194, 195, 196, 198, 199]),
        ("Veilwater Basin", [10, 86, 87, 88, 89, 90, 92, 93, 94, 95, 96, 97, 98, 99, 201, 202, 203, 204, 205, 206, 207, 208, 209, 210]),
        ("Cinder's Cradle", [44, 100, 101, 102, 103, 108, 109, 110, 111, 112, 113, 115, 116, 141, 154, 157, 160, 184, 211, 212]),
        ("World", [5, 16, 34]),
        ("Unused", [129, 131, 134, 137, 139, 156]),
    ];

    private const string Other = "Other";

    public static readonly IReadOnlyList<string> Biomes = [.. ByBiome.Select(b => b.Biome), Other];

    private static readonly Dictionary<byte, string> BiomeOf =
        ByBiome.SelectMany(b => b.Cells, (b, cell) => (cell, b.Biome)).ToDictionary(x => x.cell, x => x.Biome);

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
            list.Add(new Entry((byte)m.CellId, n == 1 ? name : $"{name} {n}", GroupOf(m), restricted,
                BiomeOf.GetValueOrDefault((byte)m.CellId, Other)));
        }
        var made = new Cached(catalog, list, list.ToDictionary(e => e.Cell));
        _cached = made;
        return made;
    }
}
