using Kiln;

namespace MaterialReplacer;

// Every message is read back field by field with limits: what arrives comes from another machine.
// Both sides register them in the same order (MaterialReplacerMod.OnLoad); raise the channel version when a field changes.

/// <summary>How much one press replaces.</summary>
public enum ReplaceMode : byte
{
    /// <summary>Replace Material: every built block inside the blueprint preview.</summary>
    Shape,
    /// <summary>Replace All: every block of the aimed material connected to the aimed one.</summary>
    Connected,
}

/// <summary>Player to server: replace blocks of <see cref="From"/> at <see cref="At"/> (the point on the surface the
/// crosshair hits, with the surface's <see cref="Normal"/>) with the material selected in build mode. <see cref="Reach"/>
/// is how far Replace All spreads, in metres; the server holds it to the world's limit. <see cref="Diagonals"/>: Replace
/// All also spreads to blocks that touch only at an edge or a corner, such as the steps of a roof or stairs.
/// <see cref="UpToLimit"/>: when Replace All finds more blocks than the world allows, it replaces the nearest ones up to
/// that limit instead of none. <see cref="ToChests"/>: the blocks it gives back go into the base's chests first.</summary>
public sealed record ReplaceRequest(WorldPosition At, float NormalX, float NormalY, float NormalZ, byte From, ReplaceMode Mode, float Reach,
    bool Diagonals, bool UpToLimit, bool ToChests)
    : INetMessage<ReplaceRequest>
{
    public void Encode(NetWriter w) =>
        w.Position(At).Single(NormalX).Single(NormalY).Single(NormalZ).Byte(From).Byte((byte)Mode).Single(Reach).Bool(Diagonals).Bool(UpToLimit)
            .Bool(ToChests);
    public static ReplaceRequest Decode(ref NetReader r) =>
        new(r.Position3(), r.Single(), r.Single(), r.Single(), r.Byte(), (ReplaceMode)r.Byte(), r.Single(), r.Bool(), r.Bool(), r.Bool());
}

/// <summary>Player to server: undo my last replace; <see cref="ToChests"/>: the blocks it gives back go into the base's
/// chests first.</summary>
public sealed record UndoRequest(bool ToChests) : INetMessage<UndoRequest>
{
    public void Encode(NetWriter w) => w.Bool(ToChests);
    public static UndoRequest Decode(ref NetReader r) => new(r.Bool());
}

/// <summary>Server to player: a line to show on screen.</summary>
public sealed record Notice(string Text, byte Kind) : INetMessage<Notice>
{
    public void Encode(NetWriter w) => w.String(Text).Byte(Kind);
    public static Notice Decode(ref NetReader r) => new(r.String(300), r.Byte());
}

/// <summary>Server to player, when it changes: whether they're in build mode, the block material selected there,
/// whether the blueprint preview holds blocks Replace Material would change, how many replaces they can undo, whether
/// they may pick any material from the list (creative mode), also the restricted ones (when the world allows it), and
/// whether the material is one they picked there. The shape held: its kind, its item and the action bar slot it's in
/// (<see cref="BuildSelection.NoSlot"/> when that can't be told).</summary>
public sealed record Selection(bool Building, byte Material, string Name, bool PreviewHasBlocks, byte Undos, bool PickAllowed,
    bool RestrictedAllowed, bool Picked, ShapeKind Kind, uint Shape, byte Slot) : INetMessage<Selection>
{
    public void Encode(NetWriter w) =>
        w.Bool(Building).Byte(Material).String(Name).Bool(PreviewHasBlocks).Byte(Undos).Bool(PickAllowed)
            .Bool(RestrictedAllowed).Bool(Picked).Byte((byte)Kind).UInt32(Shape).Byte(Slot);
    public static Selection Decode(ref NetReader r) => new(r.Bool(), r.Byte(), r.String(120), r.Bool(), r.Byte(), r.Bool(), r.Bool(), r.Bool(),
        (ShapeKind)r.Byte(), r.UInt32(), r.Byte());
}

/// <summary>Player to server: build and replace with this material from now on, or with 0 go back to the build menu's.
/// <see cref="Sampled"/>: picked with F in the world, which the game answers too, with its own Sample Material.</summary>
public sealed record PickMaterial(byte Material, bool Sampled) : INetMessage<PickMaterial>
{
    public void Encode(NetWriter w) => w.Byte(Material).Bool(Sampled);
    public static PickMaterial Decode(ref NetReader r) => new(r.Byte(), r.Bool());
}

/// <summary>Player to server, while F is held: did my character ever pick up what places this material?</summary>
public sealed record AskName(byte Material) : INetMessage<AskName>
{
    public void Encode(NetWriter w) => w.Byte(Material);
    public static AskName Decode(ref NetReader r) => new(r.Byte());
}

/// <summary>Server to player: the answer. Where it's no, the game writes "???" for the name.</summary>
public sealed record NameKnown(byte Material, bool Known) : INetMessage<NameKnown>
{
    public void Encode(NetWriter w) => w.Byte(Material).Bool(Known);
    public static NameKnown Decode(ref NetReader r) => new(r.Byte(), r.Bool());
}
