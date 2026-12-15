using Kiln;

namespace MaterialReplacer;

/// <summary>
/// A test grid, to name the materials no item places (lava, bedrock, …): "/mr samples" in creative mode builds a 1 m cube
/// of each, floating in rows beside the player, and logs each one; the player's game then shows the aimed material's number
/// under the crosshair. The same command again takes the grid down. Runs on the tick thread (commands run there).
/// </summary>
internal sealed class Samples(Action<EntityId, bool> show, Logger log)
{
    private const int Side = 2;       // cells a cube: 1 m
    private const int Stride = 4;     // cells from one cube to the next: 2 m
    private const int Columns = 8;

    private readonly Dictionary<EntityId, long> _built = [];   // the grid's journal entry, per player

    public void Forget(EntityId player) => _built.Remove(player);

    public async Task Toggle(CommandContext c)
    {
        var player = c.Source.Player;
        if (!c.Source.IsPlayer || player.IsNone)
        {
            c.Reply("Run this in game, as a player.");
            return;
        }
        if (_built.Remove(player, out var journalId))
        {
            var undone = await Build.UndoEntry(journalId);
            show(player, false);
            log.Info($"player {player.Value}: samples taken down ({(undone is null ? "already gone" : $"{undone.CellsKept} cells kept")})");
            c.Reply(undone is null ? "The samples were already gone." : "Samples taken down.");
            return;
        }
        if (!Creative.IsOn(player))
        {
            c.Reply("Turn on creative mode first (/creative).");
            return;
        }
        if (Content.TryGetVoxelMaterials() is not { Available: true } catalog)
        {
            _ = Content.LoadVoxelMaterialsAsync();
            c.Reply("The game's materials aren't read yet. Try again in a moment.");
            return;
        }
        if (Players.Find(player)?.Position is not { } stand)
        {
            c.Reply("Couldn't find where you are.");
            return;
        }

        // Every material no item places: the ones the build menu can't offer.
        var materials = catalog.Where(m => m.CellId is > 0 and < 256 && m.PlacingItems.Count == 0).OrderBy(m => m.CellId).ToList();
        if (materials.Count == 0)
        {
            c.Reply("Every material has an item.");
            return;
        }

        // Rows of cubes starting 3 m along +X from the player, a metre above their feet so terrain doesn't blend into the ground.
        var rows = (materials.Count + Columns - 1) / Columns;
        var feet = Build.CellOf(stand);
        var box = new CellBox(feet.X + 6, feet.Y + 2, feet.Z - (rows * Stride) / 2, Columns * Stride - (Stride - Side), Side,
            rows * Stride - (Stride - Side));
        if (!Build.TryRead(box, out var before))
        {
            c.Reply("Couldn't read the world there. Move somewhere else and try again.");
            return;
        }
        var after = (Voxel[])before.Clone();
        var mask = new bool[before.Length];
        for (var i = 0; i < materials.Count; i++)
        {
            var m = materials[i];
            var material = (byte)m.CellId;
            var (x0, z0) = (i % Columns * Stride, i / Columns * Stride);
            for (var x = x0; x < x0 + Side; x++)
            for (var y = 0; y < Side; y++)
            for (var z = z0; z < z0 + Side; z++)
            {
                var at = box.Index(x, y, z);
                after[at] = Voxel.Of(material, Replacer.IsBlock(material) ? (byte)0 : (byte)255);
                mask[at] = true;
            }
            var centre = Build.CenterOf(new CellPos(box.X + x0, box.Y, box.Z + z0));
            log.Info($"sample {i + 1}: material {m.CellId} {m.Kind} {m.Name}, label \"{m.Label}\" ({m.LabelSource}), {m.Hardness}, " +
                     $"{m.HealthPoints} HP, loot {(m.LootItem.Value == 0 ? "none" : $"{Items.Get(m.LootItem)?.Name ?? m.LootItem.ToString()} per {m.ExchangeRate} cells")}, " +
                     $"at ({centre.X:0.0}, {centre.Y:0.0}, {centre.Z:0.0})");
        }

        var options = new BuildOptions { Actor = player, Flags = BuildFlags.InBases | BuildFlags.RespectZones, Label = Replacer.Label };
        var owner = Build.JournalOwner(options);
        var newestBefore = Build.History(owner).FirstOrDefault(e => e.Label == Replacer.Label)?.Id ?? 0;
        var result = Build.WriteIfUnchanged(box, after, expected: before, options, mask);
        if (!result.Changed)
        {
            log.Info($"player {player.Value}: samples not built: {result.Reason}");
            c.Reply(result.Refused ? $"Couldn't build the samples here: {result.Reason}" : "Something changed there. Try again.");
            return;
        }

        // How many cubes really hold their material, read back.
        var built = 0;
        if (Build.TryRead(box, out var now))
            for (var i = 0; i < materials.Count; i++)
                if (now[box.Index(i % Columns * Stride, 0, i / Columns * Stride)].Material == materials[i].CellId) built++;
        if (Build.History(owner).FirstOrDefault(e => e.Label == Replacer.Label) is { } journal && journal.Id > newestBefore)
            _built[player] = journal.Id;
        else
            log.Warn($"player {player.Value}: the samples weren't journaled, so /mr samples can't take them down");
        show(player, true);
        log.Info($"player {player.Value}: {built} of {materials.Count} samples built in {box}, player at ({stand.X:0.0}, {stand.Y:0.0}, {stand.Z:0.0})");
        c.Reply($"Built {built} of {materials.Count} samples, in rows floating 3 m to one side of you. Aim at one to see its number. /mr samples again takes them down.");
    }
}
