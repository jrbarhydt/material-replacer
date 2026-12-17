using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Kiln;

namespace MaterialReplacer;

/// <summary>
/// The box each of the game's building shapes fills: its size in the game's own shapes' table, which Kiln reads
/// (<see cref="WorldTables.GameShapes"/>), else worked out from its item name (Blueprint_Voxel_Block_Ceiling_2m and so on).
/// Kiln gives the table's sizes but not which cells a shape fills, so this is the box around the shape: for stairs, roofs
/// and walls with a door or window, Replace Material also takes the blocks in the box the shape itself leaves empty.
/// </summary>
internal static partial class Shapes
{
    private const float Thin = 0.5f;   // walls, ceilings and columns are one block thick
    private const float Cell = 0.5f;

    /// <summary>The game's shapes' sizes in metres, by item id; null until Kiln has read the table.</summary>
    private static Dictionary<uint, Vector3>? _game;

    /// <summary>
    /// Width (x), height (y) and depth (z) in metres before the shape is turned, and where the size comes from ("game" or
    /// "name"); null for no building shape.
    /// </summary>
    public static (Vector3 Size, string From)? SizeOf(uint item, string? name, Logger log)
    {
        if (item != 0 && GameSizes(log) is { } game && game.TryGetValue(item, out var size)) return (size, "game");
        return SizeOf(name) is { } guess ? (guess, "name") : null;
    }

    /// <summary>The game's table, read once Kiln has it. Logs the shapes whose size differs from what their name says.</summary>
    private static Dictionary<uint, Vector3>? GameSizes(Logger log)
    {
        if (_game is not null) return _game;
        IReadOnlyList<GameShape> shapes;
        try { shapes = WorldTables.GameShapes; }
        catch (Exception e)
        {
            log.Warn($"the game's shapes can't be read ({e.GetType().Name}: {e.Message}); sizes come from the shapes' names");
            return _game = [];
        }
        if (shapes.Count == 0) return null;   // not read yet: ask again next time

        var sizes = new Dictionary<uint, Vector3>();
        var differ = new List<string>();
        foreach (var s in shapes)
        {
            // The Remove tool is in the table too, but it's no blueprint.
            if (s.DebugName.StartsWith("BuildTool_", StringComparison.OrdinalIgnoreCase)) continue;
            if (s.SizeX <= 0 || s.SizeY <= 0 || s.SizeZ <= 0) continue;
            var size = new Vector3(s.SizeX, s.SizeY, s.SizeZ) * Cell;
            if (!sizes.TryAdd(s.ItemId, size)) continue;
            if (SizeOf(s.DebugName) != size)
                differ.Add($"{s.DebugName} {Metres(size)} (name says {(SizeOf(s.DebugName) is { } g ? Metres(g) : "nothing")})");
        }
        log.Info($"shape sizes from the game's table: {sizes.Count} shapes" +
                 (differ.Count > 0 ? $"; {differ.Count} differ from their names: {string.Join("; ", differ)}" : ""));
        return _game = sizes;
    }

    private static string Metres(Vector3 v) => $"{v.X:0.#} x {v.Y:0.#} x {v.Z:0.#} m";

    /// <summary>Width (x), height (y) and depth (z) in metres from the shape's item name, or null for no building shape.</summary>
    private static Vector3? SizeOf(string? name)
    {
        if (name is not null && name.StartsWith("Blueprint_Terrain_", StringComparison.OrdinalIgnoreCase)) return TerrainSizeOf(name);
        if (name is null || !name.StartsWith("Blueprint_Voxel_", StringComparison.OrdinalIgnoreCase)) return null;

        var two = TwoSizes().Match(name);
        if (two.Success)
        {
            // Wall_Straight_2x4m, Wall_Window_2x4m: 4 m wide and 2 m high.
            var a = Metres(two.Groups[1].Value);
            var b = Metres(two.Groups[2].Value);
            if (a is <= 0 or > 8 || b is <= 0 or > 8) return null;
            return new Vector3(Math.Max(a, b), Math.Min(a, b), Thin);
        }
        var one = OneSize().Match(name);
        if (!one.Success) return null;
        var s = Metres(one.Groups[1].Value);
        if (s is <= 0 or > 8) return null;

        bool Has(string part) => name.Contains(part, StringComparison.OrdinalIgnoreCase);
        if (Has("_Ceiling_") || Has("_Roof_Flat_")) return new Vector3(s, Thin, s);
        if (Has("_Column_")) return new Vector3(Thin, s, Thin);
        if (Has("_Wall_")) return new Vector3(s, s, Thin);
        if (Has("_Foundation_")) return new Vector3(s, s / 2, s);   // half as high as it is wide: 4 m is 4 x 2 x 4
        return new Vector3(s, s, s);   // blocks, stairs and sloped roofs: the cube around them
    }

    /// <summary>
    /// The box around one of the terrain menu's shapes. Their names give sizes in metres: Blueprint_Terrain_Whitebox_2x2_Cube
    /// is the menu's "Cube 2m", Blueprint_Terrain_05m the half-metre one. The first number is the width and depth; a cube's
    /// second is its height (4x2_Cube is a slab 2 m high). Ramps are as high as they are wide at 45° and about half that at
    /// 22°; the disc is taken as 1 m thick.
    /// </summary>
    private static Vector3? TerrainSizeOf(string name)
    {
        bool Has(string part) => name.Contains(part, StringComparison.OrdinalIgnoreCase);
        var two = TwoTerrainSizes().Match(name);
        if (!two.Success)
        {
            var one = OneSize().Match(name);
            if (!one.Success) return null;
            var s = Metres(one.Groups[1].Value);
            return s is <= 0 or > 8 ? null : new Vector3(s, s, s);
        }
        var wide = Metres(two.Groups[1].Value);
        var second = Metres(two.Groups[2].Value);
        if (wide is <= 0 or > 8 || second is <= 0 or > 8) return null;
        if (Has("_Ramp_22")) return new Vector3(wide, Math.Max(0.5f, MathF.Ceiling(wide / 2 / 0.5f) * 0.5f), wide);
        if (Has("_Disc")) return new Vector3(wide, 1, wide);
        if (Has("_Cube")) return new Vector3(wide, second, wide);
        return new Vector3(wide, wide, wide);   // 45° ramps and the rock blob: the cube around them
    }

    /// <summary>A size in a shape's name: "05" is half a metre, as in Blueprint_Voxel_Block_05m.</summary>
    private static float Metres(string digits) => digits == "05" ? 0.5f : float.Parse(digits, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"_(05|\d+)x(05|\d+)m", RegexOptions.IgnoreCase)]
    private static partial Regex TwoSizes();

    [GeneratedRegex(@"_(05|\d+)x(05|\d+)m?_", RegexOptions.IgnoreCase)]
    private static partial Regex TwoTerrainSizes();

    [GeneratedRegex(@"_(05|\d+)m(?:_|$)", RegexOptions.IgnoreCase)]
    private static partial Regex OneSize();
}
