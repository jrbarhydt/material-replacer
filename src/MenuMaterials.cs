using System.Runtime.CompilerServices;
using Kiln;

namespace MaterialReplacer;

/// <summary>
/// Creative mode, in the player's game: every material goes into the game's own build menu (Kiln's BuildMaterials, since
/// 0.2.0-dev.33.45), also those the player has none of, to pick there like their own. Wall materials are listed for wall
/// shapes, roof materials for roofs and terrain materials for terrain: the game takes no other. They show behind the
/// player's own, by biome as in the mod's list, and go when creative mode does.
/// Everything that names BuildMaterials is in methods of its own, so an older Kiln, and 1.0.1-beta.1, which don't have it,
/// still run the mod.
/// </summary>
internal sealed class MenuMaterials(Logger log)
{
    private volatile bool _listed, _missing, _posted;   // the calls run on the client's main thread
    private ShapeKind _kind;                            // render thread only, as _checkAt
    private long _checkAt;

    /// <summary>Puts the materials in the list or takes them out, when that changes.</summary>
    public void Update(bool wanted, VoxelMaterialCatalog? catalog)
    {
        if (_missing || _posted || wanted == _listed || wanted && catalog is null) return;
        _posted = true;
        Client.Post(() =>
        {
            try
            {
                if (!wanted)
                {
                    Clear();
                    log.Info("build menu: took the mod's materials out");
                    _listed = false;
                }
                else if (Add(catalog!)) _listed = true;
                else _missing = true;
            }
            // A Kiln without BuildMaterials throws as soon as a method that names it is called.
            catch (Exception e)
            {
                _missing = true;
                log.Info($"build menu: this Kiln can't add materials to it ({e.GetType().Name}: {e.Message})");
            }
            _posted = false;
        });
    }

    /// <summary>Logged while testing: what the game's list holds, a moment after another kind of shape is taken in hand.</summary>
    public void Check(ShapeKind kind)
    {
        if (!_listed || kind == ShapeKind.None) return;
        if (kind != _kind)
        {
            (_kind, _checkAt) = (kind, Environment.TickCount64 + 1000);
            return;
        }
        if (_checkAt == 0 || Environment.TickCount64 < _checkAt) return;
        _checkAt = 0;
        Client.Post(() =>
        {
            try { LogList(kind); }
            catch (Exception e) { log.Info($"build menu: the list can't be read: {e.GetType().Name}: {e.Message}"); }
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Add(VoxelMaterialCatalog catalog)
    {
        if (!BuildMaterials.Available)
        {
            log.Info($"build menu: Kiln can't add materials to it: {Capabilities.Why(BuildMaterials.Capability)}");
            return false;
        }
        var biomes = MaterialList.Biomes.ToList();
        var count = new int[3];   // by shape; no type of Kiln's here may show in a signature
        foreach (var e in MaterialList.List(catalog).Where(e => !e.Restricted)
                     .OrderBy(e => biomes.IndexOf(e.Biome)).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (MaterialReplacerMod.ItemFor(catalog, e.Cell) is not { } item) continue;
            var shape = e.Group switch
            {
                MaterialList.Group.Roofs => BuildShapeKind.Roof,
                MaterialList.Group.Terrain => BuildShapeKind.Terrain,
                _ => BuildShapeKind.Wall,
            };
            if (BuildMaterials.Add(shape, item)) count[(int)shape]++;
        }
        log.Info($"build menu: added materials: {count[(int)BuildShapeKind.Wall]} wall, {count[(int)BuildShapeKind.Roof]} roof, " +
                 $"{count[(int)BuildShapeKind.Terrain]} terrain");
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Clear()
    {
        foreach (var shape in Enum.GetValues<BuildShapeKind>()) BuildMaterials.Clear(shape);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LogList(ShapeKind kind)
    {
        var shape = kind switch { ShapeKind.Roofs => BuildShapeKind.Roof, ShapeKind.Terrain => BuildShapeKind.Terrain, _ => BuildShapeKind.Wall };
        var list = GameInput.AmmoOf(kind == ShapeKind.Terrain ? AmmoKinds.TerrainMaterial : AmmoKinds.BuildingMaterial);
        var ours = BuildMaterials.Get(shape);
        log.Info($"build menu: {kind} list: {(list.Known ? $"{list.Count} rows, {ours.Count(list.Contains)} of the mod's {ours.Count} in it" : "not known")}");
    }
}
