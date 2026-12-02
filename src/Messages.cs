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
    /// <summary>Replace Area: every block of the aimed material within a radius of the aimed one, touching or not.</summary>
    Area,
}

/// <summary>Player to server: replace blocks of <see cref="From"/> at <see cref="At"/> (the point on the surface the
/// crosshair hits, with the surface's <see cref="Normal"/>) with the material selected in build mode. <see cref="Reach"/>
/// is how far Replace All and Replace Area look, in metres; the server holds it to the world's limit.</summary>
public sealed record ReplaceRequest(WorldPosition At, float NormalX, float NormalY, float NormalZ, byte From, ReplaceMode Mode, float Reach)
    : INetMessage<ReplaceRequest>
{
    public void Encode(NetWriter w) => w.Position(At).Single(NormalX).Single(NormalY).Single(NormalZ).Byte(From).Byte((byte)Mode).Single(Reach);
    public static ReplaceRequest Decode(ref NetReader r) =>
        new(r.Position3(), r.Single(), r.Single(), r.Single(), r.Byte(), (ReplaceMode)r.Byte(), r.Single());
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

/// <summary>Server to player, when it changes: whether they're in build mode, the block material selected there, and
/// whether the blueprint preview holds blocks Replace Material would change.</summary>
public sealed record Selection(bool Building, byte Material, string Name, bool PreviewHasBlocks) : INetMessage<Selection>
{
    public void Encode(NetWriter w) => w.Bool(Building).Byte(Material).String(Name).Bool(PreviewHasBlocks);
    public static Selection Decode(ref NetReader r) => new(r.Bool(), r.Byte(), r.String(120), r.Bool());
}
