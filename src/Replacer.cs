using System.Diagnostics;
using System.Numerics;
using Kiln;

namespace MaterialReplacer;

/// <summary>
/// The server side: replaces, payment and undo. Runs on the tick thread (network handlers and their continuations).
///
/// What a replace takes:
///   Blocks and terrain alike: whatever material is selected (the terrain one while a terrain shape is held) replaces
///   whatever is there, block or terrain.
///   Replace Material (<see cref="ReplaceMode.Shape"/>): every block and all terrain inside the blueprint preview, the
///   shape the game shows where left-click would build. Any material but the one selected.
///   Replace All (<see cref="ReplaceMode.Connected"/>): the aimed cell and every cell of its material touching it,
///   by a face, or also by an edge or a corner when the player's setting says so (the steps of roofs and stairs touch
///   only there), within the player's reach setting. It stays inside the aimed cell's base (or outside every base) and skips
///   protected places, so it never spreads into someone else's base. The world's settings cap the reach and the cells
///   per replace.
/// What it costs:
///   Creative mode (/creative): nothing, and anything can be replaced.
///   Normal play: like building by hand (<see cref="PriceOf"/>), from your bag first and then the base's Magic chests.
///   Only what players built is replaced; the world's own (ruins, and terrain where the world had ground) is left
///   alone, unless the world's settings allow it (<see cref="ServerSettings.ReplaceWorldBlocks"/>): then inside a base
///   it costs the same, and gives back what digging it would (nothing for a ruin's block). Undo trades the items back.
/// Who may: inside a base, only players whose user group may edit bases, and never where a Kiln protection zone (a
/// protected base) denies building. The base's chests are used only by players who may open its inventories and where no
/// zone keeps the player from a chest. Every item move is recorded (<see cref="Ledger"/>), so a replace or undo that fails
/// halfway puts every item back.
/// </summary>
internal sealed class Replacer(BlockCatalog blocks, BuildSelection selection, Func<ServerSettings> limits,
    Action<EntityId, string, ToastKind> tell, Scheduler scheduler, Logger log)
{
    public const string Label = "material replace";
    private const float DefaultReach = 12f;      // metres, when a request's reach makes no sense
    private const float AimSearch = 0.5f;        // how far from the aimed point the aimed block may be
    private const double MaxReach = 40;          // metres from the player; the game's crosshair reaches 31 at most
    private const float MaxSpread = 40f;         // metres: Replace All's box is then 161 cells a side, inside Kiln's
                                                 // 4,194,304 cells a box (48 m made 193 a side, and Kiln refused it)
    private const double SliceMs = 4;            // Replace All looks this long a tick, then waits for the next one
    private const int UndoDepth = 20;
    private const double FixedOne = 4294967296.0;   // the game's positions are 32.32 fixed-point metres

    // What the game's hammer charges for terrain, measured on 12 December 2026: a 2 m terrain cube (64 cells) costs 4 and
    // gives 4 back when removed; removing the world's own ground with it gives 1.
    private const int TerrainCellsPerItem = 16;
    private const int WorldTerrainCellsPerItem = 64;

    /// <summary>One cell a replace changes: its index in the box, what it held and what it holds now, and whether it was
    /// the world's own.</summary>
    private readonly record struct Cell(int Index, Voxel Old, Voxel New, bool World);

    /// <summary>One replace, so undo can trade the items back: each changed cell, and where it was (its base is looked up
    /// again at undo: a base's id changes when its altars do).</summary>
    private sealed record Done(long JournalId, CellBox Box, Cell[] Cells, byte To, bool Paid, WorldPosition At);

    private readonly Dictionary<EntityId, List<Done>> _done = [];
    private readonly HashSet<EntityId> _busy = [];

    public void Forget(EntityId player)
    {
        _done.Remove(player);
        _busy.Remove(player);
    }

    public string NameOf(byte material) => blocks.NameOf(material);

    /// <summary>How many of the player's replaces can be undone (at most <see cref="UndoDepth"/>).
    /// Zero while the player's newest change is another mod's, as Ctrl+Z then leaves this mod's replaces alone.</summary>
    public int UndoCount(EntityId player) => !_done.TryGetValue(player, out var list) ? 0 : NewestOther(player) is null ? list.Count : 0;

    /// <summary>
    /// The player's newest journaled change when another mod made it with the player as builder, else null. Ctrl+Z can be
    /// shared with such a mod: each takes back only its own newest change, so one press undoes one change, newest first.
    /// </summary>
    private JournalInfo? NewestOther(EntityId player)
    {
        if (!_done.TryGetValue(player, out var list) || list.Count == 0) return null;
        var journal = Build.History(Build.JournalOwner(new BuildOptions { Actor = player }));
        var newest = journal.Count == 0 ? null : journal.MaxBy(e => e.Id);
        return newest is null || newest.Label == Label || list.Any(d => d.JournalId == newest.Id) ? null : newest;
    }

    public Task Replace(EntityId player, ReplaceRequest m)
    {
        if (m.Mode != ReplaceMode.Connected)
            log.Info($"player {player.Value}: {m.Mode}, aiming at {(m.From != 0 ? NameOf(m.From) : "nothing")} " +
                     $"at ({m.At.X:0.00}, {m.At.Y:0.00}, {m.At.Z:0.00}), surface facing ({m.NormalX:0.00}, {m.NormalY:0.00}, {m.NormalZ:0.00})");
        if (m.From != 0) LogAimedCells(player, m);
        return Once(player, () => ReplaceCore(player, m));
    }

    /// <summary>
    /// Logged to plan replacing terrain: the cells along the surface's normal at the aimed point, one cell deep under the
    /// surface, the surface's own cell and the one in front of it, each with its kind, material, fill and who placed it.
    /// </summary>
    private void LogAimedCells(EntityId player, ReplaceRequest m)
    {
        if (!double.IsFinite(m.At.X) || !double.IsFinite(m.At.Y) || !double.IsFinite(m.At.Z)) return;
        var n = new Vector3(m.NormalX, m.NormalY, m.NormalZ);
        n = float.IsFinite(n.X) && float.IsFinite(n.Y) && float.IsFinite(n.Z) && n.LengthSquared() > 1e-6f ? Vector3.Normalize(n) : Vector3.UnitY;
        var cells = new List<string>(3);
        foreach (var (name, depth) in new[] { ("deeper", -0.75f), ("surface", -0.25f), ("in front", 0.25f) })
        {
            var at = new WorldPosition(m.At.X + n.X * depth, m.At.Y + n.Y * depth, m.At.Z + n.Z * depth);
            var q = Build.BlockAt(at);
            cells.Add(q.Ok && q.Info is { } b
                ? $"{name} {Build.CellOf(at)}: {b.Kind} {b.Material} {NameOf(b.Material)}, fill {b.Fill}, {b.Provenance}"
                : $"{name} {Build.CellOf(at)}: unread ({q.Refusal}: {q.Reason})");
        }
        log.Info($"player {player.Value}: aimed at material {m.From} {NameOf(m.From)}; cells {string.Join("; ", cells)}");
    }

    public Task Undo(EntityId player, bool toChests)
    {
        log.Info($"player {player.Value}: undo");
        return Once(player, () => UndoCore(player, toChests));
    }

    /// <summary>One request at a time per player, so a held key can't pay twice for the same blocks.</summary>
    private async Task Once(EntityId player, Func<Task> work)
    {
        if (!_busy.Add(player)) return;
        try { await work(); }
        catch (Exception e)
        {
            log.Warn($"material replace for player {player.Value} failed: {e}");
            tell(player, "That didn't work. kiln\\logs\\kiln.log says why.", ToastKind.Error);
        }
        finally { _busy.Remove(player); }
    }

    // ---- The blueprint preview ----

    /// <summary>
    /// The cells of the blueprint preview: the game's cursor entity for the selected shape, whose position is the shape's
    /// lowest corner, with the shape's box running from there and turned with it. Null when there is none.
    /// </summary>
    public (CellPos Lo, CellPos Hi, string How)? Preview(BuildSelection.Current current)
    {
        if (Shapes.SizeOf(current.ShapeItem, current.Shape, log) is not var (size, from) || current.Cursor == 0) return null;
        if (!World.TryRead<Ecs.CurrentTransform>(new EntityId(current.Cursor), "CurrentTransform", out var t)) return null;

        var p = t.transform.position;
        var q = t.transform.orientation;
        var rotation = new Quaternion(q.x, q.y, q.z, q.w);
        rotation = float.IsFinite(rotation.W) && rotation.LengthSquared() > 1e-6f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
        var corner = new WorldPosition(p.x / FixedOne, p.y / FixedOne, p.z / FixedOne);

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (var i = 0; i < 8; i++)
        {
            var c = new Vector3((i & 1) * size.X, (i >> 1 & 1) * size.Y, (i >> 2 & 1) * size.Z);
            var turned = Vector3.Transform(c, rotation);
            min = Vector3.Min(min, turned);
            max = Vector3.Max(max, turned);
        }
        // A cell counts when its middle is inside: half a cell in from each side.
        var lo = Build.CellOf(new WorldPosition(corner.X + min.X + 0.25, corner.Y + min.Y + 0.25, corner.Z + min.Z + 0.25));
        var hi = Build.CellOf(new WorldPosition(corner.X + max.X - 0.25, corner.Y + max.Y - 0.25, corner.Z + max.Z - 0.25));
        var how = $"{current.Shape} {size.X:0.#} x {size.Y:0.#} x {size.Z:0.#} m (size from {from}) at ({corner.X:0.00}, {corner.Y:0.00}, {corner.Z:0.00}) " +
                  $"turned {Yaw(rotation):0}°, cells {lo} to {hi}";
        return (lo, hi, how);
    }

    /// <summary>Whether the preview holds a block or terrain that isn't the selected material (for the hint; the world's
    /// own count too, so the hint may light where a replace will then say no).</summary>
    public bool PreviewHasBlocks(BuildSelection.Current current)
    {
        if (current.Material == 0 || Preview(current) is not { } preview) return false;
        var box = CellBox.FromCorners(preview.Lo, preview.Hi);
        if (!Build.TryRead(box, out var cells)) return false;
        foreach (var v in cells)
            if (Solid(v) && v.Material != current.Material) return true;
        return false;
    }

    // ---- Replace ----

    private async Task ReplaceCore(EntityId player, ReplaceRequest m)
    {
        // The material the player would build with now, read before anything waits.
        var current = selection.Read(player);
        if (!current.Building)
        {
            tell(player, "Open build mode and pick a material first.", ToastKind.Info);
            return;
        }
        if (current.Material == 0)
        {
            tell(player, "Pick a material in build mode first.", ToastKind.Info);
            return;
        }
        if (!Enum.IsDefined(m.Mode)) return;
        var to = current.Material;
        var creative = Creative.IsOn(player);
        var toItem = blocks.ItemFor(to);
        if (!creative && toItem is null)
        {
            tell(player, $"{NameOf(to)} can't be built with, so it can't be used outside creative mode.", ToastKind.Warning);
            return;
        }

        var picked = m.Mode == ReplaceMode.Connected
            ? await PickConnected(player, m, to, creative)
            : await PickPreview(player, current, to, creative);
        if (picked is not { } p) return;
        if (Refusal(player, p.Where) is { } no)
        {
            LogFound(player, p);
            tell(player, no, ToastKind.Warning);
            return;
        }
        await Commit(player, p, to, toItem, creative, m.ToChests);
    }

    // ---- Who may ----

    /// <summary>Why the player may not replace blocks at <paramref name="at"/>, or null when they may.</summary>
    private string? Refusal(EntityId player, WorldPosition at)
    {
        if (Bases.At(at) is not null && Players.Find(player) is { PermissionsKnown: true } p && !p.Can(PlayerPermissions.EditBase))
            return "You don't have the right to edit this base.";
        if (Gameplay.IsDenied(player, at, GameplayActions.Build | GameplayActions.Break, out _))
            return "This place is protected.";
        return null;
    }

    /// <summary>The Magic chests the player may pay from and fill: those of the base at <paramref name="at"/>, when the
    /// player may open its inventories and no zone keeps them from the chest. Empty outside a base.</summary>
    private List<EntityId> ChestsFor(EntityId player, WorldPosition at, bool deposit)
    {
        var here = Bases.At(at)?.Id is { IsNone: false } found ? found : (BaseId?)null;
        // Paying, when the world allows it: the player's other bases' magic chests after this base's.
        var others = !deposit && limits().OtherBases ? OtherBasesChests(player, here) : [];
        if (here is not { } id) return others;
        if (Players.Find(player) is { PermissionsKnown: true } p && !p.Can(PlayerPermissions.AccessInventories)) return [];
        return Bases.Storage(id, deposit)
            .Where(chest => World.Position(chest) is not { } where || !Gameplay.IsDenied(player, where, GameplayActions.Interact, out _))
            .Concat(others)
            .ToList();
    }

    /// <summary>
    /// The magic chests of the player's other bases, to take materials from after their bag and the base they're in:
    /// those of every base but <paramref name="except"/> the player may build in, when they may open inventories, and
    /// that no zone keeps them from. Kiln reads a far base's chests too (checked at 5.4 km). Server, tick thread.
    /// </summary>
    public static List<EntityId> OtherBasesChests(EntityId player, BaseId? except)
    {
        var chests = new List<EntityId>();
        if (!Bases.Available) return chests;
        var who = Players.Find(player);
        if (who is { PermissionsKnown: true } && !who.Can(PlayerPermissions.AccessInventories)) return chests;
        foreach (var b in Bases.All)
        {
            if (except is { } x && b.Id.Equals(x)) continue;
            if (Bases.MayBuildAvailable && who is not null && !Bases.MayBuild(who, b).Allowed) continue;
            foreach (var chest in Bases.Storage(b.Id))
                if (World.Position(chest) is not { } where || !Gameplay.IsDenied(player, where, GameplayActions.Interact, out _))
                    chests.Add(chest);
        }
        return chests;
    }


    /// <summary>The cells a replace takes (<see cref="Mask"/>), and which of them are the world's own (<see cref="World"/>:
    /// paid for, giving back what digging them would: nothing for a ruin's block).
    /// <see cref="More"/>: Replace All stopped at the world's limit, and there are more blocks to replace.
    /// <see cref="Found"/>: Replace All's line for the log, what it found and how long it looked.</summary>
    private readonly record struct Picked(CellBox Box, Voxel[] Before, bool[] Mask, bool[] World, WorldPosition Where, bool More = false,
        string? Found = null);

    /// <summary>Replace All's line for the log, when a replace stops before it's written.</summary>
    private void LogFound(EntityId player, Picked p)
    {
        if (p.Found is { } found) log.Info($"player {player.Value}: {found}");
    }

    /// <summary>Whether a block the world placed may be taken here: the world's settings allow it and it's in a base.</summary>
    private bool WorldBlockAllowed(WorldPosition at) => limits().ReplaceWorldBlocks && Bases.At(at) is not null;

    private string WorldBlocksRefused => limits().ReplaceWorldBlocks
        ? "The world's own blocks can only be replaced inside a base."
        : "Only blocks you built can be replaced, not the world's own.";

    /// <summary>Replace Material: every block and all terrain in the blueprint preview but the selected material.</summary>
    private async Task<Picked?> PickPreview(EntityId player, BuildSelection.Current current, byte to, bool creative)
    {
        if (Preview(current) is not { } preview)
        {
            log.Info($"player {player.Value}: no blueprint preview (shape {current.Shape ?? "none"}, cursor entity {current.Cursor})");
            tell(player, "Can't find the blueprint to replace with. Point the hammer at what you want to replace.", ToastKind.Info);
            return null;
        }
        log.Info($"player {player.Value}: blueprint {preview.How}");
        var box = CellBox.FromCorners(preview.Lo, preview.Hi);
        var middle = Build.CenterOf(new CellPos((preview.Lo.X + preview.Hi.X) / 2, (preview.Lo.Y + preview.Hi.Y) / 2, (preview.Lo.Z + preview.Hi.Z) / 2));
        if (TooFar(player, middle)) return null;
        if (!await Build.Load(box, TimeSpan.FromSeconds(5)) || !Build.TryRead(box, out var before))
        {
            tell(player, "That part of the world isn't loaded yet. Try again.", ToastKind.Warning);
            return null;
        }

        var mask = new bool[before.Length];
        var world = new bool[before.Length];
        int count = 0, ruins = 0, unsure = 0;
        for (var z = 0; z < box.SizeZ; z++)
        for (var y = 0; y < box.SizeY; y++)
        for (var x = 0; x < box.SizeX; x++)
        {
            var i = box.Index(x, y, z);
            if (!Solid(before[i]) || before[i].Material == to) continue;
            if (!creative)
            {
                var provenance = ProvenanceOf(box, (x, y, z));
                if (provenance == BlockProvenance.Natural)
                {
                    if (!WorldBlockAllowed(CellCentre(box, (x, y, z)))) { ruins++; continue; }
                    world[i] = true;
                }
                else if (provenance != BlockProvenance.PlayerPlaced) { unsure++; continue; }
            }
            mask[i] = true;
            count++;
        }
        log.Info($"player {player.Value}: blueprint takes {count} blocks ({world.Count(w => w)} the world's own); " +
                 $"left alone: {ruins} the world's own, {unsure} unknown");
        LogMap(player, box, to);
        if (count == 0)
        {
            tell(player,
                unsure > 0 ? "Kiln can't tell whether you built these blocks, so they weren't replaced."
                : ruins > 0 ? WorldBlocksRefused
                : $"Nothing in the blueprint to replace with {NameOf(to)}.", ToastKind.Info);
            return null;
        }
        return new Picked(box, before, mask, world, middle);
    }

    /// <summary>
    /// For testing the shapes' boxes: the cells in and around the blueprint's box, 2 cells past it each way, a line per
    /// layer from the bottom up, rows from low z to high, x left to right. In the box: # a block it takes, = one already
    /// the selected material, - empty. Outside: o a block, . empty. Read with the box, so nothing waits in between.
    /// </summary>
    private void LogMap(EntityId player, CellBox box, byte to)
    {
        const int m = 2;
        var around = new CellBox(box.X - m, box.Y - m, box.Z - m, box.SizeX + 2 * m, box.SizeY + 2 * m, box.SizeZ + 2 * m);
        if (!Build.TryRead(around, out var cells))
        {
            log.Info($"player {player.Value}: map: the cells around {box} can't be read");
            return;
        }
        log.Info($"player {player.Value}: map of {around} around the box {box} (# takes, = already it, - empty in the box; o block, . empty outside)");
        var line = new System.Text.StringBuilder();
        for (var y = 0; y < around.SizeY; y++)
        {
            line.Clear().Append($"y {around.Y + y}:");
            for (var z = 0; z < around.SizeZ; z++)
            {
                line.Append(' ');
                for (var x = 0; x < around.SizeX; x++)
                {
                    var v = cells[around.Index(x, y, z)];
                    var inside = box.Contains(new CellPos(around.X + x, around.Y + y, around.Z + z));
                    line.Append(!Solid(v) ? inside ? '-' : '.' : !inside ? 'o' : v.Material == to ? '=' : '#');
                }
            }
            log.Info($"player {player.Value}: map {line}");
        }
    }

    /// <summary>Replace All: the aimed block or terrain and everything of its material touching it, within the reach, in
    /// the aimed cell's base and not protected.</summary>
    private async Task<Picked?> PickConnected(EntityId player, ReplaceRequest m, byte to, bool creative)
    {
        if (m.From == 0 || !double.IsFinite(m.At.X) || !double.IsFinite(m.At.Y) || !double.IsFinite(m.At.Z))
        {
            tell(player, "Aim at a block first.", ToastKind.Info);
            return null;
        }
        if (m.From == to)
        {
            tell(player, $"That's already {NameOf(to)}.", ToastKind.Info);
            return null;
        }
        if (TooFar(player, m.At)) return null;

        // How far to look: the player's setting, held to the world's limit.
        var limit = limits();
        var reach = float.IsFinite(m.Reach) && m.Reach > 0 ? m.Reach : DefaultReach;
        var allowed = Math.Min(limit.MaxReach, MaxSpread);
        var asked = reach > allowed ? $" (asked for {reach:0.#})" : "";
        reach = Math.Min(reach, allowed);

        var normal = new Vector3(m.NormalX, m.NormalY, m.NormalZ);
        normal = float.IsFinite(normal.LengthSquared()) && normal.LengthSquared() > 0.01f ? Vector3.Normalize(normal) : Vector3.UnitY;
        var inside = new WorldPosition(m.At.X - normal.X * 0.2, m.At.Y - normal.Y * 0.2, m.At.Z - normal.Z * 0.2);
        var box = CellBox.FromCorners(
            Build.CellOf(new WorldPosition(inside.X - reach, inside.Y - reach, inside.Z - reach)),
            Build.CellOf(new WorldPosition(inside.X + reach, inside.Y + reach, inside.Z + reach)));
        if (!await Build.Load(box, TimeSpan.FromSeconds(5)) || !Build.TryRead(box, out var before))
        {
            tell(player, "That part of the world isn't loaded yet. Try again.", ToastKind.Warning);
            return null;
        }

        // The aimed block: the nearest block of its material to the point just inside the surface.
        var seed = (X: -1, Y: -1, Z: -1);
        var nearest = double.MaxValue;
        var r = (int)Math.Ceiling(AimSearch * 2) + 1;
        var centre = Build.CellOf(inside);
        for (var z = centre.Z - r; z <= centre.Z + r; z++)
        for (var y = centre.Y - r; y <= centre.Y + r; y++)
        for (var x = centre.X - r; x <= centre.X + r; x++)
        {
            var (bx, by, bz) = (x - box.X, y - box.Y, z - box.Z);
            if (bx < 0 || by < 0 || bz < 0 || bx >= box.SizeX || by >= box.SizeY || bz >= box.SizeZ) continue;
            if (before[box.Index(bx, by, bz)] is var v && (v.Material != m.From || !Solid(v))) continue;
            var distance = Distance(Build.CenterOf(new CellPos(x, y, z)), inside);
            if (distance <= AimSearch && distance < nearest) (seed, nearest) = ((bx, by, bz), distance);
        }
        if (seed.X < 0)
        {
            tell(player, "Nothing to replace there.", ToastKind.Info);
            return null;
        }
        var own = creative ? BlockProvenance.PlayerPlaced : ProvenanceOf(box, seed);
        if (own == BlockProvenance.Unknown || own == BlockProvenance.Natural && !WorldBlockAllowed(CellCentre(box, seed)))
        {
            tell(player, own == BlockProvenance.Natural
                ? WorldBlocksRefused
                : "Kiln can't tell whether you built this block, so it wasn't replaced.", ToastKind.Info);
            return null;
        }

        var home = Bases.At(CellCentre(box, seed))?.Id ?? BaseId.None;
        log.Info($"player {player.Value}: Replace All on {NameOf(m.From)} at ({m.At.X:0.00}, {m.At.Y:0.00}, {m.At.Z:0.00}), " +
                 $"reach {reach:0.#} m{asked}, {(home.IsNone ? "in no base" : $"in base {home.Value.ToString()[..8]}")}");
        var mask = new bool[before.Length];
        var world = new bool[before.Length];
        var seedIsWorld = own == BlockProvenance.Natural;
        world[box.Index(seed.X, seed.Y, seed.Z)] = seedIsWorld;
        var skips = new Skips();
        var count = 1;
        var worldCount = seedIsWorld ? 1 : 0;
        var tooMany = false;
        var neighbours = m.Diagonals ? AllNeighbours : FaceNeighbours;
        var (lo, hi) = (seed, seed);   // the smallest box around the cells taken

        // Spread through touching blocks of the same material, nearest first, up to the world's limit. A cell of that
        // material is checked once (check), so one left alone isn't checked again from each of its neighbours. The spread
        // looks for SliceMs a tick and then waits for the next, so a large one doesn't stall the world.
        var queue = new Queue<(int X, int Y, int Z)>();
        var check = new bool[before.Length];
        check[box.Index(seed.X, seed.Y, seed.Z)] = true;
        mask[box.Index(seed.X, seed.Y, seed.Z)] = true;
        queue.Enqueue(seed);
        var slice = Stopwatch.StartNew();
        double working = 0;   // ms, the looking alone, without the waits between ticks
        var ticks = 1;
        while (!tooMany && queue.TryDequeue(out var c))
        {
            if (slice.Elapsed.TotalMilliseconds >= SliceMs)
            {
                working += slice.Elapsed.TotalMilliseconds;
                await scheduler.NextTick();
                ticks++;
                slice.Restart();
            }
            for (var k = 0; k < neighbours.Length; k++)
            {
                var (dx, dy, dz) = neighbours[k];
                var n = (X: c.X + dx, Y: c.Y + dy, Z: c.Z + dz);
                if (n.X < 0 || n.Y < 0 || n.Z < 0 || n.X >= box.SizeX || n.Y >= box.SizeY || n.Z >= box.SizeZ) continue;
                var j = box.Index(n.X, n.Y, n.Z);
                if (check[j] || before[j].Material != m.From || !Solid(before[j])) continue;
                check[j] = true;
                if (Keep(player, box, n, home, creative, skips) is not { } isWorld) continue;
                if (count >= limit.MaxBlocks)
                {
                    tooMany = true;   // one more than the limit: there are more
                    break;
                }
                count++;
                mask[j] = true;
                world[j] = isWorld;
                if (isWorld) worldCount++;
                lo = (Math.Min(lo.X, n.X), Math.Min(lo.Y, n.Y), Math.Min(lo.Z, n.Z));
                hi = (Math.Max(hi.X, n.X), Math.Max(hi.Y, n.Y), Math.Max(hi.Z, n.Z));
                queue.Enqueue(n);
            }
        }
        working += slice.Elapsed.TotalMilliseconds;
        var leftAlone = string.Join(", ", new[] { (skips.NotBuilt, "not built by players"), (skips.OtherBase, "in another base or none"),
            (skips.Protected, "protected") }.Where(w => w.Item1 > 0).Select(w => $"{w.Item1} {w.Item2}"));
        var found = $"{count} blocks{(tooMany ? ", the limit (there are more)" : "")} ({worldCount} the world's own)" +
                    (leftAlone.Length > 0 ? $", {skips.NotBuilt + skips.OtherBase + skips.Protected} left alone ({leftAlone})" : "") +
                    $", found in {working:0} ms over {ticks} ticks";
        if (tooMany && !m.UpToLimit)
        {
            log.Info($"player {player.Value}: {found}");
            tell(player, $"That's more than {limit.MaxBlocks} blocks, too many for one replace. " +
                         "Turn on Replace Up To Limit to replace them in parts, or switch to Replace Material.", ToastKind.Warning);
            return null;
        }
        if (ticks > 1 && Players.Find(player) is null) return null;   // left while it looked
        if (skips.OtherBase + skips.Protected > 0)
            tell(player, $"Blocks in another base or a protected place were left alone ({skips.OtherBase + skips.Protected}).", ToastKind.Info);
        return Fresh(player, Shrink(new Picked(box, before, mask, world, m.At, tooMany, found), lo, hi), m.From);
    }

    private sealed class Skips
    {
        public int NotBuilt, OtherBase, Protected;
    }

    /// <summary>Whether Replace All may take this cell: a block players built (or, where the world's settings allow, one
    /// the world placed, in a base; any block in creative mode), in the same base as the aimed block (or, like it, in
    /// none), where no protection zone forbids building. Null when it may not; else whether it's the world's own.</summary>
    private bool? Keep(EntityId player, CellBox box, (int X, int Y, int Z) c, BaseId home, bool creative, Skips skips)
    {
        var own = creative ? BlockProvenance.PlayerPlaced : ProvenanceOf(box, c);
        var isWorld = own == BlockProvenance.Natural && limits().ReplaceWorldBlocks && !home.IsNone;
        if (own != BlockProvenance.PlayerPlaced && !isWorld) { skips.NotBuilt++; return null; }
        var at = CellCentre(box, c);
        if (!(Bases.At(at)?.Id ?? BaseId.None).Equals(home)) { skips.OtherBase++; return null; }
        if (Gameplay.IsDenied(player, at, GameplayActions.Build | GameplayActions.Break, out _)) { skips.Protected++; return null; }
        return isWorld;
    }

    /// <summary>The pick against the world as it is now, since Replace All may look over several ticks: the box read again,
    /// and a cell left out where it no longer holds the aimed material (someone built there meanwhile). Null when none is
    /// left.</summary>
    private Picked? Fresh(EntityId player, Picked p, byte from)
    {
        if (!Build.TryRead(p.Box, out var now))
        {
            tell(player, "That part of the world isn't loaded any more. Try again.", ToastKind.Warning);
            return null;
        }
        var mask = (bool[])p.Mask.Clone();
        var gone = 0;
        for (var i = 0; i < mask.Length; i++)
            if (mask[i] && (now[i].Material != from || !Solid(now[i]))) { mask[i] = false; gone++; }
        if (gone > 0) log.Info($"player {player.Value}: {gone} blocks changed while Replace All looked, left out");
        if (gone > 0 && Array.IndexOf(mask, true) < 0)
        {
            tell(player, "Something changed there. Try again.", ToastKind.Warning);
            return null;
        }
        return p with { Before = now, Mask = mask };
    }

    /// <summary>The same pick in the smallest box around the cells it changes (<paramref name="lo"/> to <paramref name="hi"/>,
    /// in the pick's box), so a replace writes, journals and undoes
    /// only that box and not the whole space it looked through.</summary>
    private static Picked Shrink(Picked p, (int X, int Y, int Z) lo, (int X, int Y, int Z) hi)
    {
        var b = p.Box;
        var (x0, y0, z0) = lo;
        var (x1, y1, z1) = hi;
        var s = CellBox.FromCorners(new CellPos(b.X + x0, b.Y + y0, b.Z + z0), new CellPos(b.X + x1, b.Y + y1, b.Z + z1));
        var before = new Voxel[s.Count];
        var mask = new bool[s.Count];
        var world = new bool[s.Count];
        for (var z = 0; z < s.SizeZ; z++)
        for (var y = 0; y < s.SizeY; y++)
        for (var x = 0; x < s.SizeX; x++)
        {
            var from = b.Index(x + x0, y + y0, z + z0);
            before[s.Index(x, y, z)] = p.Before[from];
            mask[s.Index(x, y, z)] = p.Mask[from];
            world[s.Index(x, y, z)] = p.World[from];
        }
        return p with { Box = s, Before = before, Mask = mask, World = world };
    }

    /// <summary>Gives the old materials back (what digging them would give), pays, writes and remembers it for undo; on
    /// any failure every item goes back.</summary>
    private async Task Commit(EntityId player, Picked p, byte to, ItemInfo? toItem, bool creative, bool toChests)
    {
        var (box, before, mask, world, at) = (p.Box, p.Before, p.Mask, p.World, p.Where);
        var clock = Stopwatch.StartNew();
        long paid = 0, written = 0;
        var after = (Voxel[])before.Clone();
        var cells = new List<Cell>();
        for (var i = 0; i < before.Length; i++)
        {
            if (!mask[i]) continue;
            after[i] = Becomes(before[i], to);
            cells.Add(new Cell(i, before[i], after[i], world[i]));
        }
        var price = PriceOf(cells);
        var take = price.Take.GetValueOrDefault(to);

        var ledger = new Ledger(log);
        var options = new BuildOptions { Actor = player, Flags = BuildFlags.InBases | BuildFlags.RespectZones, Label = Label };
        var owner = Build.JournalOwner(options);
        var newestBefore = Newest(owner);
        var changed = new List<Cell>();
        try
        {
            if (!creative)
            {
                // The old materials first: once they all have a place, paying can't strand any of them. A material no
                // item places gives nothing back.
                foreach (var (material, n) in price.Give)
                {
                    if (blocks.ItemFor(material) is not { } oldItem) continue;
                    var left = await ledger.Put(player, ChestsFor(player, at, deposit: true), oldItem.Id, n, toChests);
                    if (left > 0)
                    {
                        await ledger.Rollback();
                        LogFound(player, p);
                        tell(player, $"Make room for {n} {NameOf(material)} first, in your bag or the base's chests.", ToastKind.Warning);
                        return;
                    }
                }
                var short_ = await ledger.Take(player, ChestsFor(player, at, deposit: false), toItem!.Id, take);
                if (short_ != 0)
                {
                    await ledger.Rollback();
                    LogFound(player, p);
                    tell(player, short_ < 0
                        ? "Couldn't take the blocks to pay with. Try again."
                        : $"You need {take} {NameOf(to)} for that, and you're {short_} short.", ToastKind.Warning);
                    return;
                }
            }

            paid = clock.ElapsedMilliseconds;
            var result = Build.WriteIfUnchanged(box, after, expected: before, options, mask);
            written = clock.ElapsedMilliseconds;
            if (!result.Changed)
            {
                await ledger.Rollback();
                LogFound(player, p);
                tell(player, result.Refused ? $"Couldn't replace here: {result.Reason}" : "Something changed there. Try again.", ToastKind.Warning);
                return;
            }

            // What really changed, cell by cell, read back.
            var readBack = Build.TryRead(box, out var now);
            foreach (var c in cells)
                if (!readBack || now[c.Index].Material == to) changed.Add(c);
        }
        catch
        {
            await ledger.Rollback();
            throw;
        }

        // Fewer cells changed than were paid for: trade back the difference.
        var settled = price;
        if (!creative && changed.Count < cells.Count)
        {
            settled = PriceOf(changed);
            foreach (var (material, n) in Less(price.Take, settled.Take))
                if (blocks.ItemFor(material) is { } item)
                    await ledger.Put(player, ChestsFor(player, at, deposit: true), item.Id, n, toChests, notify: false);
            foreach (var (material, n) in Less(price.Give, settled.Give))
                if (blocks.ItemFor(material) is { } item)
                    await ledger.Take(player, ChestsFor(player, at, deposit: false), item.Id, n);
        }

        // The journal entry of this write: the newest of ours, and newer than any before it.
        if (Build.History(owner).FirstOrDefault(e => e.Label == Label) is { } journal && journal.Id > newestBefore)
            Remember(player, new Done(journal.Id, box, [.. changed], to, !creative, at));
        else
            log.Warn($"player {player.Value}: the replace wasn't journaled, so it can't be undone");

        var used = settled.Take.GetValueOrDefault(to);
        var gave = string.Join(", ", settled.Give.Select(e => $"{e.Value} {NameOf(e.Key)}"));
        log.Info($"player {player.Value}: {p.Found ?? $"{cells.Count} blocks"}, " +
                 (creative ? "creative, " : $"took {used} {NameOf(to)}, gave back {(gave.Length > 0 ? gave : "nothing")}, ") +
                 $"paid in {paid} ms, written in {written - paid} ms");

        var from = changed.Select(c => c.Old.Material).Distinct().ToArray();
        var what = from.Length == 1 ? NameOf(from[0]) : "blocks";
        // A block costs one item a cell; terrain doesn't, so it says how many it used.
        var cost = creative ? "" : !IsBlock(to) ? $" ({used} used)" : changed.Count == 1 ? "" : $" ({changed.Count} blocks)";
        tell(player, p.More
            ? $"Replaced {what} with {NameOf(to)} ({changed.Count} blocks, the most the world allows at once). Replace All again for the rest."
            : $"Replaced {what} with {NameOf(to)}{cost}.", ToastKind.Success);
    }

    private static long Newest(string owner) => Build.History(owner).FirstOrDefault(e => e.Label == Label)?.Id ?? 0;

    // ---- Undo ----

    private async Task UndoCore(EntityId player, bool toChests)
    {
        if (!_done.TryGetValue(player, out var list) || list.Count == 0)
        {
            tell(player, "Nothing to undo.", ToastKind.Info);
            return;
        }
        if (NewestOther(player) is { } other)
        {
            log.Info($"player {player.Value}: undo pressed, but their newest change is journal {other.Id} \"{other.Label}\", not a replace: left to its mod");
            return;
        }
        var last = list[^1];

        // Only cells that still hold the replaced material are this replace's to undo: one built over since stays.
        var ours = Build.TryRead(last.Box, out var before)
            ? last.Cells.Where(c => before[c.Index].Material == last.To).ToArray()
            : last.Cells;
        var price = PriceOf(ours);

        var ledger = new Ledger(log);
        UndoResult? undone;
        try
        {
            if (last.Paid && ours.Length > 0)
            {
                // The old materials go back in place, the new ones come out: take back what was given, make room for
                // what was paid.
                foreach (var (material, n) in price.Give)
                {
                    if (blocks.ItemFor(material) is not { } oldItem) continue;
                    var short_ = await ledger.Take(player, ChestsFor(player, last.At, deposit: false), oldItem.Id, n);
                    if (short_ != 0)
                    {
                        await ledger.Rollback();
                        tell(player, short_ < 0
                            ? "Couldn't take the blocks back. Try again."
                            : $"To undo, you need the {n} {NameOf(material)} you got back. You're {short_} short.", ToastKind.Warning);
                        return;
                    }
                }
                foreach (var (material, n) in price.Take)
                {
                    if (blocks.ItemFor(material) is not { } toItem) continue;
                    if (await ledger.Put(player, ChestsFor(player, last.At, deposit: true), toItem.Id, n, toChests) > 0)
                    {
                        await ledger.Rollback();
                        tell(player, $"Make room for {n} {NameOf(material)} first, in your bag or the base's chests.", ToastKind.Warning);
                        return;
                    }
                }
            }
            undone = await Build.UndoEntry(last.JournalId);
        }
        catch
        {
            await ledger.Rollback();
            throw;
        }

        list.RemoveAt(list.Count - 1);
        if (undone is null)
        {
            await ledger.Rollback();
            tell(player, "That replace can't be undone any more.", ToastKind.Info);
            return;
        }

        if (last.Paid)
        {
            // Settle by what the undo really put back: cells of ours that hold their old material now.
            var restored = Build.TryRead(last.Box, out var now)
                ? ours.Where(c => now[c.Index].Material == c.Old.Material).ToArray()
                : ours;
            if (restored.Length < ours.Length)
            {
                var back = PriceOf(restored);
                foreach (var (material, n) in Less(price.Give, back.Give))
                    if (blocks.ItemFor(material) is { } oldItem)
                        await ledger.Put(player, ChestsFor(player, last.At, deposit: true), oldItem.Id, n, toChests, notify: false);
                foreach (var (material, n) in Less(price.Take, back.Take))
                    if (blocks.ItemFor(material) is { } toItem)
                        await ledger.Take(player, ChestsFor(player, last.At, deposit: false), toItem.Id, n);
            }
        }
        tell(player, ours.Length < last.Cells.Length || undone.CellsKept > 0 ? "Undone, except where you've built since." : "Undone.", ToastKind.Success);
    }

    // ---- Helpers ----

    private static readonly (int, int, int)[] FaceNeighbours = [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];

    /// <summary>The 26 cells around a cell: the 6 sharing a face first, then the 12 sharing an edge, then the 8 sharing
    /// only a corner (the pick's log counts joins by that order).</summary>
    private static readonly (int, int, int)[] AllNeighbours =
    [
        .. FaceNeighbours,
        (1, 1, 0), (1, -1, 0), (-1, 1, 0), (-1, -1, 0),
        (1, 0, 1), (1, 0, -1), (-1, 0, 1), (-1, 0, -1),
        (0, 1, 1), (0, 1, -1), (0, -1, 1), (0, -1, -1),
        (1, 1, 1), (1, 1, -1), (1, -1, 1), (1, -1, -1),
        (-1, 1, 1), (-1, 1, -1), (-1, -1, 1), (-1, -1, -1),
    ];

    private bool TooFar(EntityId player, WorldPosition at)
    {
        if (Players.Find(player)?.Position is not { } stand || Distance(stand, at) <= MaxReach) return false;
        tell(player, "That's too far away.", ToastKind.Warning);
        return true;
    }

    private void Remember(EntityId player, Done done)
    {
        if (!_done.TryGetValue(player, out var list)) _done[player] = list = [];
        list.Add(done);
        if (list.Count > UndoDepth) list.RemoveAt(0);
    }

    private static BlockProvenance ProvenanceOf(CellBox box, (int X, int Y, int Z) c) =>
        Build.BlockAt(CellCentre(box, c)).Info?.Provenance ?? BlockProvenance.Unknown;

    private static WorldPosition CellCentre(CellBox box, (int X, int Y, int Z) c) =>
        Build.CenterOf(new CellPos(box.X + c.X, box.Y + c.Y, box.Z + c.Z));

    private static double Yaw(Quaternion q) =>
        Math.Atan2(2 * (q.W * q.Y + q.X * q.Z), 1 - 2 * (q.Y * q.Y + q.X * q.X)) * 180 / Math.PI;

    /// <summary>Materials 128 to 255 are building blocks; below that is terrain.</summary>
    public static bool IsBlock(byte material) => material >= 128;

    /// <summary>Whether a cell holds something to replace: a building block (whatever its fill, which is its paint) or
    /// terrain that fills it at least partly.</summary>
    private static bool Solid(Voxel v) => IsBlock(v.Material) || v.Material != 0 && v.Fill > 0;

    /// <summary>
    /// What a cell becomes. A block keeps its paint; terrain keeps how full it is, so slopes keep their shape. A block
    /// turned to terrain fills its cell, and terrain turned to a block is a whole block, unpainted.
    /// </summary>
    private static Voxel Becomes(Voxel old, byte to) =>
        IsBlock(to) == IsBlock(old.Material) ? Voxel.Of(to, old.Fill) : Voxel.Of(to, IsBlock(to) ? (byte)0 : (byte)255);

    /// <summary>
    /// What replacing these cells costs, like building by hand: the items of the new material it takes, and of the old
    /// materials it gives back, by material. A block is one item. Terrain goes by how full its cells are, 16 full cells
    /// an item: rounded up to pay (at least one) and down to give back. The world's own blocks give nothing back, and its
    /// ground one item per 64 cells, as digging it does.
    /// </summary>
    private static (Dictionary<byte, int> Take, Dictionary<byte, int> Give) PriceOf(IEnumerable<Cell> cells)
    {
        var take = new Dictionary<byte, int>();
        var give = new Dictionary<byte, int>();
        var newFill = new Dictionary<byte, long>();
        var oldFill = new Dictionary<byte, long>();
        var oldWorldFill = new Dictionary<byte, long>();
        foreach (var c in cells)
        {
            var (to, from) = (c.New.Material, c.Old.Material);
            if (IsBlock(to)) take[to] = take.GetValueOrDefault(to) + 1;
            else newFill[to] = newFill.GetValueOrDefault(to) + c.New.Fill;
            if (IsBlock(from)) { if (!c.World) give[from] = give.GetValueOrDefault(from) + 1; }
            else if (c.World) oldWorldFill[from] = oldWorldFill.GetValueOrDefault(from) + c.Old.Fill;
            else oldFill[from] = oldFill.GetValueOrDefault(from) + c.Old.Fill;
        }
        const long Full = 255;
        foreach (var (m, fill) in newFill)
            if (fill > 0) take[m] = take.GetValueOrDefault(m) + (int)Math.Max(1, (fill + Full * TerrainCellsPerItem - 1) / (Full * TerrainCellsPerItem));
        foreach (var (m, fill) in oldFill)
            give[m] = give.GetValueOrDefault(m) + (int)(fill / (Full * TerrainCellsPerItem));
        foreach (var (m, fill) in oldWorldFill)
            give[m] = give.GetValueOrDefault(m) + (int)(fill / (Full * WorldTerrainCellsPerItem));
        foreach (var m in give.Where(e => e.Value == 0).Select(e => e.Key).ToList()) give.Remove(m);
        return (take, give);
    }

    /// <summary>What <paramref name="a"/> has more of than <paramref name="b"/>, by material.</summary>
    private static Dictionary<byte, int> Less(Dictionary<byte, int> a, Dictionary<byte, int> b) =>
        a.Select(e => (e.Key, Value: e.Value - b.GetValueOrDefault(e.Key))).Where(e => e.Value > 0).ToDictionary(e => e.Key, e => e.Value);

    private static double Distance(WorldPosition a, WorldPosition b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}
