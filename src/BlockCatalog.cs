using Kiln;

namespace MaterialReplacer;

/// <summary>Which block item places each building material ("Stone Block" places material 143), from the server's items.</summary>
internal sealed class BlockCatalog(Logger log)
{
    private Dictionary<byte, ItemInfo>? _byMaterial;

    /// <summary>The block item that places this material, or null when there is none (or the items aren't loaded yet).</summary>
    public ItemInfo? ItemFor(byte material) => Load()?.GetValueOrDefault(material);

    public string NameOf(byte material) =>
        ItemFor(material) is { } item ? item.DisplayName ?? item.Name
        : Content.TryGetVoxelMaterials() is { Available: true } c && RestrictedMaterials.Get(c, material) is { } r ? r.Name
        : $"material {material}";

    private Dictionary<byte, ItemInfo>? Load()
    {
        if (_byMaterial is not null) return _byMaterial;
        var map = new Dictionary<byte, ItemInfo>();
        foreach (var item in Items.All)
        {
            var m = Build.MaterialOf(item.Id.Value);
            if (m == 0) continue;
            // Several items can place one material. Prefer the one players carry: it has a name players see.
            if (!map.TryGetValue((byte)m, out var had) || (had.DisplayName is null && item.DisplayName is not null))
                map[(byte)m] = item;
        }
        if (map.Count == 0) return null;   // the world hasn't loaded its items yet: try again later
        log.Info($"{map.Count(e => Replacer.IsBlock(e.Key))} building materials have a block item");
        // Logged to plan replacing terrain: which terrain materials an item places, and so could be paid with.
        log.Info("terrain materials with an item: " + string.Join(", ", map.Where(e => !Replacer.IsBlock(e.Key)).OrderBy(e => e.Key)
            .Select(e => $"{e.Key} {e.Value.Name} \"{e.Value.DisplayName}\"")));
        return _byMaterial = map;
    }
}
