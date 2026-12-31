using Kiln;

namespace MaterialReplacer;

/// <summary>What a held shape is made of, as the game sorts it: each kind has its own material in the build menu.</summary>
public enum ShapeKind : byte { None, Walls, Roofs, Terrain }

/// <summary>
/// What a player has selected in build mode, read from the game's own components on the server:
/// <c>NetworkCursor.currentBuildingItemId</c> (the shape in the hammer; none outside build mode) and
/// <c>SlotSelection.materialSelection</c> (the material picked for walls and floors, the one for roofs and the one for
/// terrain).
/// A material the player picked from the list (<see cref="Choose"/>, creative mode) takes the place of the build menu's,
/// for the kind of shape held at that moment only: the build menu has a material for each kind too. It counts for this
/// mod's replaces, and through Kiln's HammerMaterials for what the player's hammer places. It lasts until the player picks
/// another material of that kind in the build menu, or creative mode goes off, or for a restricted one the world's setting
/// (<paramref name="restrictedOn"/>).
/// The mod selects the pick in the build menu too (MaterialReplacerMod.SelectInMenu), when the material is of the shape's
/// type. The game keeps it only when its list has it: what's in the bag and the base's Magic chests, and in creative mode
/// every material (MenuMaterials).
/// </summary>
internal sealed class BuildSelection(BlockCatalog blocks, Func<bool> restrictedOn, Logger log)
{
    public const byte NoSlot = 255;

    /// <summary>What the player would build: the material, the shape's item name, the game's cursor entity (the preview of
    /// the shape, which other players see too), whether the material is one they picked from the list, whether they may
    /// pick one, and whether also a restricted one, the kind of shape, and the action bar slot that holds the shape
    /// (<see cref="NoSlot"/> when it can't be told).</summary>
    public readonly record struct Current(bool Building, byte Material, string? Shape = null, uint Cursor = 0, bool Picked = false,
        bool PickAllowed = false, bool RestrictedAllowed = false, uint ShapeItem = 0, ShapeKind Kind = ShapeKind.None, byte Slot = NoSlot);

    /// <summary>A material picked from the list, and the build menu's last known one of that kind (an item): another one
    /// there ends the pick, but not before <see cref="AdoptUntil"/>, as the pick itself may change it.</summary>
    private readonly record struct Pick(byte Material, bool Restricted, uint MenuItem, long AdoptUntil);

    /// <summary>F on a material the build menu can hold: the menu gets until <see cref="Due"/> to take it.</summary>
    private readonly record struct Sample(byte Material, long Due);

    /// <summary>One player's picks, and what their hammer was told.</summary>
    private sealed class State
    {
        public readonly Dictionary<ShapeKind, Pick> Picks = [];
        public ShapeKind Kind;
        public long KindSince;
        public Sample? Sample;
        public byte Hammer;         // the material the hammer has from this mod, 0 for none
        public int HammerFails;
        public long HammerRetryAt;
        public string Logged = "";
    }

    private const int AdoptMs = 1500;    // after a pick, the build menu's material may still change because of it
    private const int SwitchMs = 1000;   // after another kind of shape, the game fills in that kind's material
    private const int SampleMs = 1000;   // how long the game's own F may take
    private const int HammerTries = 3;

    private readonly Dictionary<EntityId, State> _states = [];

    private State Of(EntityId player) => _states.TryGetValue(player, out var s) ? s : _states[player] = new State();

    /// <summary>Picks a material for the kind of shape the player holds, or with 0 goes back to the build menu's. Null when
    /// done, else why not. With <paramref name="sampled"/> (F) the game's own Sample Material comes first, and the pick is
    /// made only when the build menu doesn't take the material.</summary>
    public string? Choose(EntityId player, byte material, bool sampled)
    {
        var state = Of(player);
        if (material == 0)
        {
            if (state.Picks.ContainsKey(state.Kind)) End(player, state, state.Kind, "asked for it");
            Read(player);
            return null;
        }
        if (!Creative.IsOn(player)) return "Picking any material needs creative mode.";
        if (Content.TryGetVoxelMaterials() is not { Available: true } catalog) return "The game's materials aren't read yet. Try again in a moment.";
        if (MaterialList.Get(catalog, material) is not { } entry) return "That material isn't on the list.";
        if (entry.Restricted && !restrictedOn()) return $"This world doesn't allow restricted materials such as {entry.Name}.";
        var now = Read(player);
        if (now.Kind == ShapeKind.None) return "Take a building shape first.";
        if (sampled && !entry.Restricted)
        {
            // To find out when the game shows "???" for a material: perhaps while the player never picked its item up.
            log.Info($"player {player.Value}: F on {entry.Name}: what the player knows of its item: " +
                     string.Join(", ", catalog.Get(material)!.PlacingItems.Select(i => KnownOf(player, i))));
            if (now.Picked && now.Material == material) return null;
            // The game's own F never takes a material of another type than the shape's ("Unsuitable material").
            if (Fits(now.Kind, entry.Group))
            {
                state.Sample = new Sample(material, Environment.TickCount64 + SampleMs);
                return null;
            }
        }
        Set(player, state, now.Kind, entry, sampled ? "F" : "the list");
        return null;
    }

    /// <summary>Whether the player's character ever picked up an item that places this material. A material no item places
    /// never was. When that can't be read, yes: the game's own label is left alone.</summary>
    public static bool PickedUp(EntityId player, byte material)
    {
        if (!Knowledge.Available || Content.TryGetVoxelMaterials() is not { Available: true } catalog || catalog.Get(material) is not { } m) return true;
        return m.PlacingItems.Any(i => ((Knowledge.Get(player, i.Value)?.Value ?? 0) & 1) != 0);
    }

    /// <summary>Whether the game itself builds this kind of shape with this type of material.</summary>
    public static bool Fits(ShapeKind kind, MaterialList.Group group) => (kind, group) is (ShapeKind.Walls, MaterialList.Group.Blocks)
        or (ShapeKind.Roofs, MaterialList.Group.Roofs) or (ShapeKind.Terrain, MaterialList.Group.Terrain);

    private void Set(EntityId player, State state, ShapeKind kind, MaterialList.Entry entry, string from)
    {
        state.Sample = null;
        state.HammerFails = 0;
        state.HammerRetryAt = 0;
        state.Picks[kind] = new Pick(entry.Cell, entry.Restricted, MenuItem(player, kind), Environment.TickCount64 + AdoptMs);
        log.Info($"player {player.Value}: picked material {entry.Cell} {entry.Name} ({entry.Group}{(entry.Restricted ? ", restricted" : "")}) " +
                 $"for {kind}, from {from}");
        Read(player);
        Picked?.Invoke(player, entry, kind, state.Hammer == entry.Cell);
    }

    /// <summary>A pick was made: the player, the material, the kind of shape it's for, and whether the hammer builds with it
    /// too (else only this mod's replaces do).</summary>
    public event Action<EntityId, MaterialList.Entry, ShapeKind, bool>? Picked;

    /// <summary>The material the player's hammer builds with instead of the build menu's, or 0.</summary>
    public byte HammerOf(EntityId player) => _states.TryGetValue(player, out var s) ? s.Hammer : (byte)0;

    private void End(EntityId player, State state, ShapeKind kind, string why)
    {
        if (state.Picks.Remove(kind)) log.Info($"player {player.Value}: {kind} back to the build menu's material ({why})");
    }

    /// <summary>Makes the player's hammer place the material, or with 0 the build menu's again.</summary>
    private void TellHammer(EntityId player, State state, byte material)
    {
        if (state.Hammer == material) return;
        try
        {
            if (material == 0)
            {
                if (HammerMaterials.Available) HammerMaterials.Clear(player);
                state.Hammer = 0;
                return;
            }
            if (state.HammerFails >= HammerTries || Environment.TickCount64 < state.HammerRetryAt) return;
            var why = !HammerMaterials.Available ? "Kiln's hammer materials are off on this build"
                : HammerMaterials.Set(player, material) is { Ok: false } r ? r.Reason ?? "refused" : null;
            if (why is null)
            {
                state.Hammer = material;
                state.HammerFails = 0;
                return;
            }
            Failed(why);
        }
        catch (KilnUnavailableException e) { Failed(e.Message); }

        // The hammer mustn't go on with an earlier pick.
        void Failed(string why)
        {
            state.HammerFails++;
            state.HammerRetryAt = Environment.TickCount64 + 1100;
            log.Warn($"player {player.Value}: the hammer doesn't take material {material}: {why}");
            if (material == 0 || state.Hammer == 0) return;
            try { HammerMaterials.Clear(player); } catch (KilnUnavailableException) { }
            state.Hammer = 0;
        }
    }

    private static uint MenuItem(EntityId player, ShapeKind kind) =>
        !World.TryRead<Ecs.SlotSelection>(player, "SlotSelection", out var slots) ? 0
        : kind switch
        {
            ShapeKind.Terrain => slots.materialSelection.terrainMaterialItemId,
            ShapeKind.Roofs => slots.materialSelection.blueprintMaterialRoofItemId,
            _ => slots.materialSelection.blueprintMaterialDefaultItemId,
        };

    /// <summary>A terrain shape (the terrain menu's row, Blueprint_Terrain_*) builds with the terrain material, a roof shape
    /// with the roof material, every other building shape with the wall and floor one.</summary>
    private static ShapeKind KindOf(string? shape) =>
        shape is null || !shape.StartsWith("Blueprint_", StringComparison.OrdinalIgnoreCase) ? ShapeKind.None
        : shape.StartsWith("Blueprint_Terrain_", StringComparison.OrdinalIgnoreCase) ? ShapeKind.Terrain
        : shape.Contains("Roof", StringComparison.OrdinalIgnoreCase) ? ShapeKind.Roofs
        : ShapeKind.Walls;

    public Current Read(EntityId player)
    {
        if (!World.Available) return default;
        var hasCursor = World.TryRead<Ecs.NetworkCursor>(player, "NetworkCursor", out var cursor);
        var hasSlots = World.TryRead<Ecs.SlotSelection>(player, "SlotSelection", out var slots);

        uint shape = hasCursor ? cursor.currentBuildingItemId : 0;
        uint wallItem = hasSlots ? slots.materialSelection.blueprintMaterialDefaultItemId : 0;
        uint roofItem = hasSlots ? slots.materialSelection.blueprintMaterialRoofItemId : 0;
        uint terrainItem = hasSlots ? slots.materialSelection.terrainMaterialItemId : 0;

        var shapeName = shape == 0 ? null : Items.Get(new ItemId(shape))?.Name;
        var kind = hasCursor ? KindOf(shapeName) : ShapeKind.Walls;
        var kindItem = kind switch { ShapeKind.Terrain => terrainItem, ShapeKind.Roofs => roofItem, _ => wallItem };
        var item = kind == ShapeKind.Roofs && roofItem == 0 ? wallItem : kindItem;
        var material = item == 0 ? (byte)0 : (byte)Build.MaterialOf(item);

        var state = Of(player);
        var time = Environment.TickCount64;
        if (kind != state.Kind)
        {
            state.Kind = kind;
            state.KindSince = time;
            state.Sample = null;
        }

        var allowed = Creative.IsOn(player);
        var restrictedAllowed = allowed && restrictedOn();
        foreach (var (k, p) in state.Picks.ToArray())
        {
            if (!allowed) End(player, state, k, "creative mode is off");
            else if (p.Restricted && !restrictedAllowed) End(player, state, k, "the world's setting is off");
        }

        // F on a material the build menu can hold: once the menu has it, that's what the player builds with.
        if (state.Sample is { } sample && allowed)
        {
            if (kindItem != 0 && (byte)Build.MaterialOf(kindItem) == sample.Material)
            {
                state.Sample = null;
                End(player, state, kind, "F, and the menu took it");
                log.Info($"player {player.Value}: F: the build menu has material {sample.Material} for {kind}");
            }
            else if (time >= sample.Due)
            {
                state.Sample = null;
                log.Info($"player {player.Value}: F: the build menu didn't take material {sample.Material} for {kind} (it has {Describe(kindItem)})");
                if (Content.TryGetVoxelMaterials() is { Available: true } catalog && MaterialList.Get(catalog, sample.Material) is { } entry)
                {
                    Set(player, state, kind, entry, "F, which the game didn't take");
                    return Read(player);
                }
            }
        }

        // The picked material, while the build menu's own of this kind stays as it was. The game empties and fills these as
        // the held shape changes, so an empty one says nothing.
        var picked = false;
        if (state.Picks.TryGetValue(kind, out var pick))
        {
            var other = kindItem != 0 && pick.MenuItem != 0 && kindItem != pick.MenuItem;
            if (other && time > pick.AdoptUntil && time > state.KindSince + SwitchMs) End(player, state, kind, "picked one there");
            else
            {
                if (other) log.Info($"player {player.Value}: the build menu's material for {kind} changed to {Describe(kindItem)} by itself; the pick stays");
                if (kindItem != 0) state.Picks[kind] = pick with { MenuItem = kindItem };
                (material, picked) = (pick.Material, true);
            }
        }
        TellHammer(player, state, picked ? material : (byte)0);

        // Without the cursor component we can't tell build mode apart, so count a selected material as enough.
        var building = hasCursor ? shape != 0 : material != 0;

        var slot = kind == ShapeKind.None || !hasSlots ? NoSlot : SlotWith(player, slots, shape);

        var line = $"cursor {(hasCursor ? $"{shape:x8} {shapeName}" : "unreadable")} ({kind}, bar {(slot == NoSlot ? "?" : slot)}), " +
                   $"menu {(hasSlots ? $"wall {Describe(wallItem)}, roof {Describe(roofItem)}, terrain {Describe(terrainItem)}" : "unreadable")} -> " +
                   $"{(building ? "building" : "not building")} with {(picked ? "picked " : "")}{blocks.NameOf(material)}";
        if (state.Logged != line)
        {
            state.Logged = line;
            log.Info($"player {player.Value}: {line}");
        }
        return new Current(building, material, shapeName,
            hasCursor ? cursor.cursorEntityId.id : 0, picked, allowed, restrictedAllowed, shape, kind, slot);
    }

    /// <summary>The selected action bar slot, when it really holds this shape: a selection sent for another slot would
    /// put the shape in it.</summary>
    private static byte SlotWith(EntityId player, Ecs.SlotSelection s, uint shape)
    {
        int index = s.actionbarSlotSelection.index;
        uint b0 = s.actionbarEntityIds[0].id, b1 = s.actionbarEntityIds[1].id;
        var slots = Items.Read(player)?.Slots ?? [];
        var bar = slots.Where(x => b0 != 0 && x.Slot.Inventory.Value == b0).OrderBy(x => x.Slot.Index)
            .Concat(slots.Where(x => b1 != 0 && x.Slot.Inventory.Value == b1).OrderBy(x => x.Slot.Index)).ToList();
        return index < bar.Count && index < 16 && !bar[index].IsEmpty && bar[index].Item.Value == shape ? (byte)index : NoSlot;
    }

    /// <summary>For the log: the game's marks of an item for this player (picked up 1, used 2, inspected 4).</summary>
    private static string KnownOf(EntityId player, ItemId item)
    {
        if (!Knowledge.Available) return "can't be read";
        var marks = Knowledge.Get(player, item.Value)?.Value ?? 0;
        return $"{item.Value:x8} {marks} ({((marks & 1) != 0 ? "" : "not ")}picked up, {((marks & 2) != 0 ? "" : "not ")}used, " +
               $"{((marks & 4) != 0 ? "" : "not ")}inspected)";
    }

    /// <summary>An item for the log: its id, its name and the material it places.</summary>
    private static string Describe(uint item) =>
        item == 0 ? "none" : $"{item:x8} {Items.Get(new ItemId(item))?.Name ?? "?"} ({Build.MaterialOf(item)})";

    public void Forget(EntityId player)
    {
        if (_states.Remove(player, out var state)) TellHammer(player, state, 0);
    }
}
