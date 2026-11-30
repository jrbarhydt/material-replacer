using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace MaterialReplacer;

/// <summary>
/// The box each of the game's building shapes fills, from its item name (Blueprint_Voxel_Block_Ceiling_2m and so on).
/// Kiln can't read a game shape's cells, so this is the box around the shape: for stairs, roofs and walls with a door or
/// window, Replace Material also takes the blocks in the box the shape itself leaves empty.
/// </summary>
internal static partial class Shapes
{
    private const float Thin = 0.5f;   // walls, ceilings and columns are one block thick

    /// <summary>Width (x), height (y) and depth (z) in metres before the shape is turned, or null for no building shape.</summary>
    public static Vector3? SizeOf(string? name)
    {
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

    /// <summary>A size in a shape's name: "05" is half a metre, as in Blueprint_Voxel_Block_05m.</summary>
    private static float Metres(string digits) => digits == "05" ? 0.5f : float.Parse(digits, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"_(05|\d+)x(05|\d+)m", RegexOptions.IgnoreCase)]
    private static partial Regex TwoSizes();

    [GeneratedRegex(@"_(05|\d+)m(?:_|$)", RegexOptions.IgnoreCase)]
    private static partial Regex OneSize();
}
