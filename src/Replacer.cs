using System.Diagnostics;
using System.Numerics;
using Kiln;

namespace MaterialReplacer;

/// <summary>
/// The server side: replaces, payment and undo. Runs on the tick thread (network handlers and their continuations).
///
/// What a replace takes:
///   Replace Material (<see cref="ReplaceMode.Shape"/>): every built block inside the blueprint preview, the shape the
///   game shows where left-click would build. Any material but the one selected.
///   Replace All (<see cref="ReplaceMode.Connected"/>): the aimed block and every block of its material touching it,
///   by a face, or also by an edge or a corner when the player's setting says so (the steps of roofs and stairs touch
///   only there), within the player's reach setting. It stays inside the aimed block's base (or outside every base) and skips
///   protected places, so it never spreads into someone else's base. The world's settings cap the reach and the blocks
///   per replace.
/// What it costs:
///   Creative mode (/creative): nothing, and any block can be replaced.
///   Normal play: like building by hand. Each block costs one block of the new material, from your bag first and then the
///   base's Magic chests, and gives back one block of its old material. Only blocks players built are replaced; the
///   world's ruins are left alone, unless the world's settings allow them (<see cref="ServerSettings.ReplaceWorldBlocks"/>):
///   then inside a base they cost the same and give nothing back. Undo trades the blocks back.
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

    /// <summary>One replace, so undo can trade the blocks back: each changed cell (its index in the box) and its old
    /// material, whether it was the world's own (nothing was given back for it), and where it was (its base is looked up
    /// again at undo: a base's id changes when its altars do).</summary>
    private sealed record Done(long JournalId, CellBox Box, (int Index, byte Old, bool World)[] Cells, byte To, bool Paid, WorldPosition At);

    private readonly Dictionary<EntityId, List<Done>> _done = [];
    private readonly HashSet<EntityId> _busy = [];

    public void Forget(EntityId player)
    {
        _done.Remove(player);
        _busy.Remove(player);
    }

    public string NameOf(byte material) => blocks.NameOf(material);

    /// <summary>How many of the player's replaces can be undone (at most <see cref="UndoDepth"/>).</summary>
    public int UndoCount(EntityId player) => _done.TryGetValue(player, out var list) ? list.Count : 0;

    public Task Replace(EntityId player, ReplaceRequest m)
    {
        log.Info($"player {player.Value}: {m.Mode}, aiming at {(IsBlock(m.From) ? NameOf(m.From) : "no block")} " +
                 $"at ({m.At.X:0.00}, {m.At.Y:0.00}, {m.At.Z:0.00}), surface facing ({m.NormalX:0.00}, {m.NormalY:0.00}, {m.NormalZ:0.00})");
        TraceCursors(player);
        return Once(player, () => ReplaceCore(player, m));
    }

    /// <summary>
    /// For the fly-mode test: the three places a replace could aim from, side by side. The cursor entity (the blueprint
    /// preview Replace Material uses), the cursor the player's game sent this step (<c>PlayerInput.fromClient.cursorInput</c>,
    /// what the game builds at), and, in the line before, the crosshair point Replace All uses.
    /// </summary>
    private void TraceCursors(EntityId player)
    {
        try
        {
            var who = Players.Find(player);
            var flying = who is not null && (who.Is(PlayerStateId.LocomotionBuildingFlying) || who.Is(PlayerStateId.InputBuildingModeFly));
            var current = selection.Read(player);
            var entity = current.Cursor != 0 && World.TryRead<Ecs.CurrentTransform>(new EntityId(current.Cursor), "CurrentTransform", out var t)
                ? Describe(t.transform)
                : "none";
            var sent = World.TryRead<Ecs.PlayerInput>(player, "PlayerInput", out var input)
                ? $"primary {Describe(input.fromClient.cursorInput.primaryTransform)} flags {input.fromClient.cursorInput.primaryFlags}, " +
                  $"secondary {Describe(input.fromClient.cursorInput.secondaryTransform)}, " +
                  $"hovered material {input.fromClient.cursorInput.hoveredVoxelMaterialId}"
                : "unreadable";
            log.Info($"player {player.Value}: cursors ({(flying ? "flying" : "not flying")}, shape {current.Shape ?? "none"}): " +
                     $"cursor entity {entity}; sent cursor {sent}");
        }
        catch (Exception e)
        {
            log.Info($"player {player.Value}: cursors unreadable: {e.GetType().Name}: {e.Message}");
        }
    }

    private static string Describe(Ecs.WorldTransform t)
    {
        var q = new Quaternion(t.orientation.x, t.orientation.y, t.orientation.z, t.orientation.w);
        var yaw = float.IsFinite(q.W) && q.LengthSquared() > 1e-6f ? Yaw(Quaternion.Normalize(q)) : 0;
        return $"({t.position.x / FixedOne:0.00}, {t.position.y / FixedOne:0.00}, {t.position.z / FixedOne:0.00}) turned {yaw:0}°";
    }

    public Task Undo(EntityId player)
    {
        log.Info($"player {player.Value}: undo");
        return Once(player, () => UndoCore(player));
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
        if (Shapes.SizeOf(current.Shape) is not { } size || current.Cursor == 0) return null;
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
        var how = $"{current.Shape} {size.X:0.#} x {size.Y:0.#} x {size.Z:0.#} m at ({corner.X:0.00}, {corner.Y:0.00}, {corner.Z:0.00}) " +
                  $"turned {Yaw(rotation):0}°, cells {lo} to {hi}";
        return (lo, hi, how);
    }

    /// <summary>Whether the preview holds a built block that isn't the selected material (for the hint; the world's
    /// ruins count too, so the hint may light where a replace will then say no).</summary>
    public bool PreviewHasBlocks(BuildSelection.Current current)
    {
        if (current.Material == 0 || Preview(current) is not { } preview) return false;
        var box = CellBox.FromCorners(preview.Lo, preview.Hi);
        if (!Build.TryRead(box, out var cells)) return false;
        foreach (var v in cells)
            if (IsBlock(v.Material) && v.Material != current.Material) return true;
        return false;
    }

    // ---- Replace ----

    private async Task ReplaceCore(EntityId player, ReplaceRequest m)
    {
        // The material the player would build with now, read before anything waits.
        var current = selection.Read(player);
        if (!current.Building)
        {
            tell(player, "Open build mode and pick a block material first.", ToastKind.Info);
            return;
        }
        if (current.Material == 0)
        {
            tell(player, "Pick a block material in build mode first.", ToastKind.Info);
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
            tell(player, no, ToastKind.Warning);
            return;
        }
        await Commit(player, p, to, toItem, creative);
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
    private static List<EntityId> ChestsFor(EntityId player, WorldPosition at, bool deposit)
    {
        if (Bases.At(at)?.Id is not { IsNone: false } id) return [];
        if (Players.Find(player) is { PermissionsKnown: true } p && !p.Can(PlayerPermissions.AccessInventories)) return [];
        return Bases.Storage(id, deposit)
            .Where(chest => World.Position(chest) is not { } where || !Gameplay.IsDenied(player, where, GameplayActions.Interact, out _))
            .ToList();
    }

    /// <summary>The cells a replace takes (<see cref="Mask"/>), and which of them are the world's own (<see cref="World"/>:
    /// paid for, but nothing given back).
    /// <see cref="More"/>: Replace All stopped at the world's limit, and there are more blocks to replace.</summary>
    private readonly record struct Picked(CellBox Box, Voxel[] Before, bool[] Mask, bool[] World, WorldPosition Where, bool More = false);

    /// <summary>Whether a block the world placed may be taken here: the world's settings allow it and it's in a base.</summary>
    private bool WorldBlockAllowed(WorldPosition at) => limits().ReplaceWorldBlocks && Bases.At(at) is not null;

    private string WorldBlocksRefused => limits().ReplaceWorldBlocks
        ? "The world's own blocks can only be replaced inside a base."
        : "Only blocks you built can be replaced, not the world's own.";

    /// <summary>Replace Material: every built block in the blueprint preview but the selected material.</summary>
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
            var material = before[i].Material;
            if (!IsBlock(material) || material == to) continue;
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

    /// <summary>Replace All: the aimed block and every block of its material touching it, within the reach, in the
    /// aimed block's base and not protected.</summary>
    private async Task<Picked?> PickConnected(EntityId player, ReplaceRequest m, byte to, bool creative)
    {
        if (!IsBlock(m.From) || !double.IsFinite(m.At.X) || !double.IsFinite(m.At.Y) || !double.IsFinite(m.At.Z))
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
        if (reach > allowed)
        {
            log.Info($"player {player.Value}: asked for {reach:0.#} m, the world allows {allowed:0.#} m");
            reach = allowed;
        }
        var clock = Stopwatch.StartNew();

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
        var loaded = clock.ElapsedMilliseconds;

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
            if (before[box.Index(bx, by, bz)].Material != m.From) continue;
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
        double longestSlice = 0, working = 0;
        var ticks = 1;
        while (!tooMany && queue.TryDequeue(out var c))
        {
            if (slice.Elapsed.TotalMilliseconds >= SliceMs)
            {
                longestSlice = Math.Max(longestSlice, slice.Elapsed.TotalMilliseconds);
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
                skips.Looked++;
                if (check[j] || before[j].Material != m.From) continue;
                check[j] = true;
                skips.Kept++;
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
                skips.JoinedBy[k < 6 ? 0 : k < 18 ? 1 : 2]++;
                lo = (Math.Min(lo.X, n.X), Math.Min(lo.Y, n.Y), Math.Min(lo.Z, n.Z));
                hi = (Math.Max(hi.X, n.X), Math.Max(hi.Y, n.Y), Math.Max(hi.Z, n.Z));
                queue.Enqueue(n);
            }
        }
        longestSlice = Math.Max(longestSlice, slice.Elapsed.TotalMilliseconds);
        working += slice.Elapsed.TotalMilliseconds;
        var picked = clock.ElapsedMilliseconds - loaded;
        log.Info($"player {player.Value}: {m.Mode} {reach:0.#} m in {(home.IsNone ? "no base" : $"base {home.Value}")}, " +
                 $"diagonals {(m.Diagonals ? "on" : "off")}: " +
                 $"{count} blocks{(tooMany ? $" (the limit, {limit.MaxBlocks}; there are more)" : "")} ({worldCount} the world's own); " +
                 $"joined by a face {skips.JoinedBy[0]}, an edge {skips.JoinedBy[1]}, a corner {skips.JoinedBy[2]}; " +
                 $"left alone: {skips.NotBuilt} not built by players, " +
                 $"{skips.OtherBase} in another base or none, {skips.Protected} protected; box {box.SizeX}x{box.SizeY}x{box.SizeZ}, " +
                 $"loaded in {loaded} ms, picked in {picked} ms");
        log.Info($"player {player.Value}: pick timing: {skips.Looked} neighbours looked at, {skips.Kept} checked; " +
                 $"provenance {skips.Provenance}, base {skips.Base}, zone {skips.Zone}; " +
                 $"the rest {working - skips.Provenance.Ms - skips.Base.Ms - skips.Zone.Ms:0.0} ms; " +
                 $"{working:0.0} ms of work over {ticks} ticks, the longest look {longestSlice:0.0} ms");
        if (tooMany && !m.UpToLimit)
        {
            tell(player, $"That's more than {limit.MaxBlocks} blocks, too many for one replace. " +
                         "Turn on Replace Up To Limit to replace them in parts, or switch to Replace Material.", ToastKind.Warning);
            return null;
        }
        if (ticks > 1 && Players.Find(player) is null) return null;   // left while it looked
        if (skips.OtherBase + skips.Protected > 0)
            tell(player, $"Blocks in another base or a protected place were left alone ({skips.OtherBase + skips.Protected}).", ToastKind.Info);
        return Fresh(player, Shrink(new Picked(box, before, mask, world, m.At, tooMany), lo, hi), m.From);
    }

    private sealed class Skips
    {
        public int NotBuilt, OtherBase, Protected;
        public long Looked, Kept;
        public readonly int[] JoinedBy = new int[3];   // by a face, an edge, a corner
        public readonly Timer Provenance = new(), Base = new(), Zone = new();
    }

    /// <summary>How often a call ran and how long it took in all, for the timing lines in the log.</summary>
    private sealed class Timer
    {
        private long _calls, _ticks;
        public long Start() => Stopwatch.GetTimestamp();
        public void Stop(long started) { _calls++; _ticks += Stopwatch.GetTimestamp() - started; }
        public double Ms => _ticks * 1000.0 / Stopwatch.Frequency;
        public override string ToString() => $"{_calls} in {Ms:0.0} ms";
    }

    /// <summary>Whether Replace All may take this cell: a block players built (or, where the world's settings allow, one
    /// the world placed, in a base; any block in creative mode), in the same base as the aimed block (or, like it, in
    /// none), where no protection zone forbids building. Null when it may not; else whether it's the world's own.</summary>
    private bool? Keep(EntityId player, CellBox box, (int X, int Y, int Z) c, BaseId home, bool creative, Skips skips)
    {
        var t = skips.Provenance.Start();
        var own = creative ? BlockProvenance.PlayerPlaced : ProvenanceOf(box, c);
        if (!creative) skips.Provenance.Stop(t);
        var isWorld = own == BlockProvenance.Natural && limits().ReplaceWorldBlocks && !home.IsNone;
        if (own != BlockProvenance.PlayerPlaced && !isWorld) { skips.NotBuilt++; return null; }
        var at = CellCentre(box, c);
        t = skips.Base.Start();
        var here = Bases.At(at)?.Id ?? BaseId.None;
        skips.Base.Stop(t);
        if (!here.Equals(home)) { skips.OtherBase++; return null; }
        t = skips.Zone.Start();
        var denied = Gameplay.IsDenied(player, at, GameplayActions.Build | GameplayActions.Break, out _);
        skips.Zone.Stop(t);
        if (denied) { skips.Protected++; return null; }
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
            if (mask[i] && now[i].Material != from) { mask[i] = false; gone++; }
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

    /// <summary>Gives the old blocks back (not the world's own), pays, writes and remembers it for undo; on any failure
    /// every item goes back.</summary>
    private async Task Commit(EntityId player, Picked p, byte to, ItemInfo? toItem, bool creative)
    {
        var (box, before, mask, world, at) = (p.Box, p.Before, p.Mask, p.World, p.Where);
        var clock = Stopwatch.StartNew();
        long paid = 0, written = 0, readBackAt = 0;
        var after = (Voxel[])before.Clone();
        var olds = new Dictionary<byte, int>();
        var count = 0;
        for (var i = 0; i < before.Length; i++)
        {
            if (!mask[i]) continue;
            after[i] = Voxel.Of(to, before[i].Fill);   // a building block's fill is its paint: keep it
            if (!world[i]) olds[before[i].Material] = olds.GetValueOrDefault(before[i].Material) + 1;
            count++;
        }

        var ledger = new Ledger(log);
        var options = new BuildOptions { Actor = player, Flags = BuildFlags.InBases | BuildFlags.RespectZones, Label = Label };
        var owner = Build.JournalOwner(options);
        var newestBefore = Newest(owner);
        var changed = new List<(int Index, byte Old, bool World)>();
        try
        {
            if (!creative)
            {
                // The old blocks first: once they all have a place, paying can't strand any of them.
                foreach (var (material, n) in olds)
                {
                    if (blocks.ItemFor(material) is not { } oldItem)
                    {
                        await ledger.Rollback();
                        tell(player, $"{NameOf(material)} can't be built with, so it can't be replaced outside creative mode.", ToastKind.Warning);
                        return;
                    }
                    var left = await ledger.Put(player, ChestsFor(player, at, deposit: true), oldItem.Id, n);
                    if (left > 0)
                    {
                        await ledger.Rollback();
                        tell(player, $"Make room for {n} {NameOf(material)} first, in your bag or the base's chests.", ToastKind.Warning);
                        return;
                    }
                }
                var short_ = await ledger.Take(player, ChestsFor(player, at, deposit: false), toItem!.Id, count);
                if (short_ != 0)
                {
                    await ledger.Rollback();
                    tell(player, short_ < 0
                        ? "Couldn't take the blocks to pay with. Try again."
                        : $"You need {count} {NameOf(to)} for that, and you're {short_} short.", ToastKind.Warning);
                    return;
                }
            }

            paid = clock.ElapsedMilliseconds;
            var result = Build.WriteIfUnchanged(box, after, expected: before, options, mask);
            written = clock.ElapsedMilliseconds;
            if (!result.Changed)
            {
                await ledger.Rollback();
                tell(player, result.Refused ? $"Couldn't replace here: {result.Reason}" : "Something changed there. Try again.", ToastKind.Warning);
                return;
            }

            // What really changed, cell by cell, read back.
            var readBack = Build.TryRead(box, out var now);
            for (var i = 0; i < mask.Length; i++)
                if (mask[i] && (!readBack || now[i].Material == to)) changed.Add((i, before[i].Material, world[i]));
            readBackAt = clock.ElapsedMilliseconds;
        }
        catch
        {
            await ledger.Rollback();
            throw;
        }

        // Fewer cells changed than were paid for: trade back the difference.
        if (!creative && changed.Count < count)
        {
            var chests = ChestsFor(player, at, deposit: true);
            await ledger.Put(player, chests, toItem!.Id, count - changed.Count, notify: false);
            foreach (var (material, n) in olds)
            {
                var extra = n - changed.Count(c => c.Old == material && !c.World);
                if (extra > 0 && blocks.ItemFor(material) is { } oldItem)
                    await ledger.Take(player, ChestsFor(player, at, deposit: false), oldItem.Id, extra);
            }
        }

        // The journal entry of this write: the newest of ours, and newer than any before it.
        if (Build.History(owner).FirstOrDefault(e => e.Label == Label) is { } journal && journal.Id > newestBefore)
            Remember(player, new Done(journal.Id, box, [.. changed], to, !creative, at));
        else
            log.Warn($"player {player.Value}: the replace wasn't journaled, so it can't be undone");

        log.Info($"player {player.Value}: commit timing: {count} blocks in box {box.SizeX}x{box.SizeY}x{box.SizeZ}; " +
                 $"paid in {paid} ms, written in {written - paid} ms, read back in {readBackAt - written} ms, " +
                 $"settled and journaled in {clock.ElapsedMilliseconds - readBackAt} ms");

        var from = changed.Select(c => c.Old).Distinct().ToArray();
        var what = from.Length == 1 ? NameOf(from[0]) : "blocks";
        var cost = creative || changed.Count == 1 ? "" : $" ({changed.Count} blocks)";
        tell(player, p.More
            ? $"Replaced {what} with {NameOf(to)} ({changed.Count} blocks, the most the world allows at once). Replace All again for the rest."
            : $"Replaced {what} with {NameOf(to)}{cost}.", ToastKind.Success);
    }

    private static long Newest(string owner) => Build.History(owner).FirstOrDefault(e => e.Label == Label)?.Id ?? 0;

    // ---- Undo ----

    private async Task UndoCore(EntityId player)
    {
        if (!_done.TryGetValue(player, out var list) || list.Count == 0)
        {
            tell(player, "Nothing to undo.", ToastKind.Info);
            return;
        }
        var last = list[^1];

        // Only cells that still hold the replaced material are this replace's to undo: one built over since stays.
        var ours = Build.TryRead(last.Box, out var before)
            ? last.Cells.Where(c => before[c.Index].Material == last.To).ToArray()
            : last.Cells;

        var ledger = new Ledger(log);
        UndoResult? undone;
        try
        {
            if (last.Paid && ours.Length > 0)
            {
                // The old blocks go back into the wall, the new ones come out of it: take the old (not the world's own:
                // those weren't given), make room for the new.
                foreach (var group in ours.Where(c => !c.World).GroupBy(c => c.Old))
                {
                    if (blocks.ItemFor(group.Key) is not { } oldItem) continue;
                    var short_ = await ledger.Take(player, ChestsFor(player, last.At, deposit: false), oldItem.Id, group.Count());
                    if (short_ != 0)
                    {
                        await ledger.Rollback();
                        tell(player, short_ < 0
                            ? "Couldn't take the blocks back. Try again."
                            : $"To undo, you need the {group.Count()} {NameOf(group.Key)} you got back. You're {short_} short.", ToastKind.Warning);
                        return;
                    }
                }
                if (blocks.ItemFor(last.To) is { } toItem
                    && await ledger.Put(player, ChestsFor(player, last.At, deposit: true), toItem.Id, ours.Length) > 0)
                {
                    await ledger.Rollback();
                    tell(player, $"Make room for {ours.Length} {NameOf(last.To)} first, in your bag or the base's chests.", ToastKind.Warning);
                    return;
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
                ? ours.Where(c => now[c.Index].Material == c.Old).ToArray()
                : ours;
            if (restored.Length < ours.Length)
            {
                foreach (var group in ours.Where(c => !c.World).GroupBy(c => c.Old))
                {
                    var back = group.Count() - restored.Count(c => c.Old == group.Key && !c.World);
                    if (back > 0 && blocks.ItemFor(group.Key) is { } oldItem)
                        await ledger.Put(player, ChestsFor(player, last.At, deposit: true), oldItem.Id, back, notify: false);
                }
                if (blocks.ItemFor(last.To) is { } toItem)
                    await ledger.Take(player, ChestsFor(player, last.At, deposit: false), toItem.Id, ours.Length - restored.Length);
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

    private static double Distance(WorldPosition a, WorldPosition b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}
