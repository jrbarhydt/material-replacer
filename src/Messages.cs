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
/// that limit instead of none.</summary>
public sealed record ReplaceRequest(WorldPosition At, float NormalX, float NormalY, float NormalZ, byte From, ReplaceMode Mode, float Reach,
    bool Diagonals, bool UpToLimit)
    : INetMessage<ReplaceRequest>
{
    public void Encode(NetWriter w) =>
        w.Position(At).Single(NormalX).Single(NormalY).Single(NormalZ).Byte(From).Byte((byte)Mode).Single(Reach).Bool(Diagonals).Bool(UpToLimit);
    public static ReplaceRequest Decode(ref NetReader r) =>
        new(r.Position3(), r.Single(), r.Single(), r.Single(), r.Byte(), (ReplaceMode)r.Byte(), r.Single(), r.Bool(), r.Bool());
}

/// <summary>Player to server: undo my last replace.</summary>
public sealed record UndoRequest(byte Reserved) : INetMessage<UndoRequest>
{
    public void Encode(NetWriter w) => w.Byte(Reserved);
    public static UndoRequest Decode(ref NetReader r) => new(r.Byte());
}

/// <summary>Server to player: a line to show on screen.</summary>
public sealed record Notice(string Text, byte Kind) : INetMessage<Notice>
{
    public void Encode(NetWriter w) => w.String(Text).Byte(Kind);
    public static Notice Decode(ref NetReader r) => new(r.String(300), r.Byte());
}

/// <summary>Server to player: show the aimed material's number under the crosshair (while the test grid of materials
/// no item places is up), or stop.</summary>
public sealed record ShowMaterials(bool On) : INetMessage<ShowMaterials>
{
    public void Encode(NetWriter w) => w.Bool(On);
    public static ShowMaterials Decode(ref NetReader r) => new(r.Bool());
}

/// <summary>Server to player, when it changes: whether they're in build mode, the block material selected there,
/// whether the blueprint preview holds blocks Replace Material would change, how many replaces they can undo, whether
/// they may pick a restricted material (creative mode, and the world allows it) and whether the material is one.</summary>
public sealed record Selection(bool Building, byte Material, string Name, bool PreviewHasBlocks, byte Undos, bool RestrictedAllowed,
    bool Restricted) : INetMessage<Selection>
{
    public void Encode(NetWriter w) =>
        w.Bool(Building).Byte(Material).String(Name).Bool(PreviewHasBlocks).Byte(Undos).Bool(RestrictedAllowed).Bool(Restricted);
    public static Selection Decode(ref NetReader r) => new(r.Bool(), r.Byte(), r.String(120), r.Bool(), r.Byte(), r.Bool(), r.Bool());
}

/// <summary>Player to server: replace with this restricted material from now on, or with 0 go back to the build menu's.</summary>
public sealed record PickMaterial(byte Material) : INetMessage<PickMaterial>
{
    public void Encode(NetWriter w) => w.Byte(Material);
    public static PickMaterial Decode(ref NetReader r) => new(r.Byte());
}
