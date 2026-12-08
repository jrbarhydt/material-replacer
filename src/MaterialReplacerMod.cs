using Kiln;

namespace MaterialReplacer;

/// <summary>
/// Replace the material of blocks that are already built, with the material selected in build mode.
///
/// In the player's game:
///   Replace (Shift+F): blocks become the material you'd build with now.
///   Mode (Ctrl+M): every block inside the blueprint preview (Replace Material), or the aimed block and every block of
///   its material touching it (Replace All).
///   Undo (Ctrl+Z): put back your last replace.
///   The keys work in build mode only, where hints for them sit under the game's own "F  Sample Material".
///   Ctrl doesn't make the character dodge in build mode.
/// The keys can be changed in the Kiln menu (Insert), Keys tab. The mode, which modes Ctrl+M offers, and how far Replace
/// All reaches are the mod's settings (<see cref="Settings"/>); the world's limits are <see cref="ServerSettings"/>.
/// On the server: <see cref="BuildSelection"/> reads what the player has selected, <see cref="Replacer"/> does the
/// replace, the payment and the undo.
/// </summary>
public sealed class MaterialReplacerMod : Mod
{
    private const string ChannelName = "material-replacer:main";
    private const ulong SelectionEverySteps = 6;   // about four times a second

    private NetChannel? _channel;
    private BuildSelection? _selection;
    private Replacer? _replacer;

    // On the server: what each player's game was last told.
    private readonly Dictionary<EntityId, Selection> _told = [];

    // In the player's game. Written on the main thread, read on the render thread: one reference, swapped whole.
    private volatile Selection? _current;
    private ModConfig<Settings>? _settings;
    private KeyBinding? _replaceKey, _modeKey, _undoKey;

    public override void OnLoad()
    {
        var blocks = new BlockCatalog(Log);
        var limits = Config.Register<ServerSettings>(ConfigKind.Server);
        _selection = new BuildSelection(blocks, Log);
        _replacer = new Replacer(blocks, _selection, () => limits.Value, Tell, Context.Scheduler, Log);

        // Raise the version when a message changes.
        _channel = Network.Channel(ChannelName, "8")
            .Register<ReplaceRequest>((m, ctx) => _ = _replacer.Replace(ctx.Player, m), NetDirection.ToServer)
            .Register<UndoRequest>((m, ctx) => _ = _replacer.Undo(ctx.Player), NetDirection.ToServer)
            .Register<Notice>((m, _) => Hud.Toast(m.Text, (ToastKind)m.Kind), NetDirection.ToClient)
            .Register<Selection>((m, _) => _current = m, NetDirection.ToClient);

        Context.Tick.Post += (in TickInfo tick) =>
        {
            if (tick.Step % SelectionEverySteps == 0) TellSelections();
        };

        if (Ui.Available)
        {
            _settings = Config.Register<Settings>(ConfigKind.Client);
            _replaceKey = KeyBindings.Register("material-replacer.replace", "Shift+F", Replace, "Replace what you're aiming at with your building material");
            _modeKey = KeyBindings.Register("material-replacer.mode", "Ctrl+M", NextMode, "Switch between Replace Material and Replace All");
            _undoKey = KeyBindings.Register("material-replacer.undo", "Ctrl+Z", Undo, "Undo your last replace");
            // Build mode is a game screen of its own, where Kiln holds back letter keys unless asked. UpdateKeys
            // switches the keys on only while building, so they never take a key from chat or the rest of the game.
            foreach (var key in Keys)
            {
                key.OnGameScreens = true;
                key.Enabled = false;
            }
            Events.On<RenderFrameEvent>(DrawHint);
        }
    }

    [Subscribe]
    private void OnLeft(PlayerLeftEvent e)
    {
        _replacer?.Forget(e.Player.Entity);
        _selection?.Forget(e.Player.Entity);
        _told.Remove(e.Player.Entity);
    }

    private void Tell(EntityId player, string text, ToastKind kind)
    {
        Log.Info($"player {player.Value}: told \"{text}\"");
        _channel!.SendTo(player, new Notice(text, (byte)kind));
    }

    // ---- On the server ----

    /// <summary>Tells each player's game what they'd build with, when it changes, so the hint can name it.</summary>
    private void TellSelections()
    {
        foreach (var player in Players.All)
        {
            var now = _selection!.Read(player.Entity);
            var message = new Selection(now.Building, now.Material, now.Material == 0 ? "" : _replacer!.NameOf(now.Material),
                now.Building && _replacer!.PreviewHasBlocks(now), (byte)Math.Min(255, _replacer!.UndoCount(player.Entity)));
            if (_told.TryGetValue(player.Entity, out var had) && had == message) continue;
            if (_channel!.SendTo(player.Entity, message)) _told[player.Entity] = message;
        }
    }

    // ---- In the player's game ----

    /// <summary>The modes switched on in the settings, in Ctrl+M's order. Replace Material when none is.</summary>
    private ReplaceMode[] Modes
    {
        get
        {
            if (_settings?.Value is not { } s) return [ReplaceMode.Shape];
            var on = new List<ReplaceMode>(2);
            if (s.ReplaceMaterialOn) on.Add(ReplaceMode.Shape);
            if (s.ReplaceAllOn) on.Add(ReplaceMode.Connected);
            return on.Count > 0 ? [.. on] : [ReplaceMode.Shape];
        }
    }

    /// <summary>The saved mode when it's switched on, else the first mode that is.</summary>
    private ReplaceMode Mode
    {
        get
        {
            var modes = Modes;
            return _settings?.Value.Mode is { } mode && Array.IndexOf(modes, mode) >= 0 ? mode : modes[0];
        }
    }

    /// <summary>How far Replace All spreads, in metres, from the settings. Replace Material uses the blueprint instead.</summary>
    private float Reach => Mode == ReplaceMode.Connected ? _settings?.Value.ReplaceAllReach ?? 12 : 0;

    private void Replace()
    {
        // Replace Material works on the blueprint preview, which the server reads: no block needs to be under the crosshair.
        var mode = Mode;
        var aimed = mode != ReplaceMode.Shape;
        var aim = Aim(complain: aimed);
        if (aim is null && aimed) return;
        var (at, normal, material) = aim ?? (default, (0f, 1f, 0f), (byte)0);
        var diagonals = _settings?.Value.ReplaceDiagonals ?? true;
        var upToLimit = _settings?.Value.ReplaceUpToLimit ?? true;
        Log.Info(mode == ReplaceMode.Connected
            ? $"replace pressed: Replace All, reach {Reach:0.#} m, diagonals {(diagonals ? "on" : "off")}, up to the limit {(upToLimit ? "on" : "off")}"
            : "replace pressed: Replace Material");
        Send(new ReplaceRequest(at, normal.Item1, normal.Item2, normal.Item3, material, mode, Reach, diagonals, upToLimit));
    }

    /// <summary>Moves to the next mode that's switched on; the hint's label shows which. Saving a config is for the tick thread.</summary>
    private void NextMode()
    {
        if (_settings is not { } settings) return;
        var modes = Modes;
        settings.Value.Mode = modes[(Array.IndexOf(modes, Mode) + 1) % modes.Length];
        Log.Info($"mode: {settings.Value.Mode}");
        Context.Scheduler.Post(settings.Save);
    }

    private void Undo() => Send(new UndoRequest(0));

    /// <summary>Build mode: the hammer's own screen, which Tab opens. Not the hammer just held, chat, menus or the material catalog.</summary>
    private static bool BuildingScreen(HudScreen hud) => hud is HudScreen.BlueprintMultiTool;

    /// <summary>The building block under the crosshair, or null after telling the player why not.</summary>
    private (WorldPosition At, (float X, float Y, float Z) Normal, byte Material)? Aim(bool complain)
    {
        if (!Crosshair.Available)
        {
            Log.Info("replace pressed: the crosshair can't be read on this build");
            if (complain) Hud.Toast("This Kiln can't tell what you're aiming at. Try updating Kiln.", ToastKind.Warning);
            return null;
        }
        if (!Crosshair.TryGet(out var hit) || !hit.IsHit || hit.Position is not { } at || hit.VoxelMaterial is not { } material
            || !Replacer.IsBlock(material))
        {
            if (complain)
            {
                Log.Info($"replace pressed: not aiming at a building block (hit {hit.IsHit}, material {hit.VoxelMaterial?.ToString() ?? "none"})");
                Hud.Toast("Aim at a block first.");
            }
            return null;
        }
        var normal = hit.Normal is { } n ? ((float)n.X, (float)n.Y, (float)n.Z) : (0f, 1f, 0f);
        return (at, normal, material);
    }

    private void Send<T>(T message) where T : INetMessage<T>
    {
        if (_channel!.SendToServer(message)) return;
        Hud.Toast(Network.ServerHasKiln
            ? "This world doesn't have Material Replacer."
            : "Material Replacer needs Kiln on the world you're in.", ToastKind.Warning);
    }

    private IEnumerable<KeyBinding> Keys => new[] { _replaceKey, _modeKey, _undoKey }.OfType<KeyBinding>();

    /// <summary>The keys work only while building, and the log says when that changes.</summary>
    private void UpdateKeys(bool building, HudScreen hud)
    {
        if (_replaceKey is not { } replace || replace.Enabled == building) return;
        foreach (var key in Keys) key.Enabled = building;
        Log.Info($"keys {(building ? "on" : "off")}: screen {hud}, building {_current?.Building ?? false}, material {_current?.Name ?? "none"}");
    }

    // ---- The hints (render thread) ----

    // Measured on the game's build hints at 2560 x 1440, in screen heights: from the middle of the screen to the left
    // of the "F" key of "Sample Material", and from the bottom of the screen to the middle of each of our lines.
    // Replace sits just under "Sample Material", whose key it shares. The Ctrl lines stack above "Sample Material",
    // spaced like the game's list on the right ("First Person Mode", "Fly Mode"), clear of the hotbar below and of the
    // game's own list to the right.
    private const float HintLeft = 0.2951f;
    private const float ReplaceRow = 0.1542f;
    private const float UndoRow = 0.2153f;
    private const float ModeRow = 0.2438f;
    private const float CapHeight = 0.0194f;    // a key cap: 28 px
    private const float CapRound = 0.0028f;
    private const float CapLetters = 0.0190f;   // the font size that makes a cap's letters 14 px high
    private const float CapPad = 0.0035f;       // beside the letters in a wide cap ("ALT", "TAB")
    private const float TextSize = 0.0280f;     // the font size that makes "Sample Material" 21 px high
    private const float TextGap = 0.0104f;      // from a cap to its text
    private const float Bold = 0.0007f;         // the game's text is heavier than Kiln's font: draw it twice, this far apart

    private static readonly Color White = new(255, 255, 255, 255);
    private static readonly Color Grey = new(255, 255, 255, 115);
    private static readonly Color CapInk = new(0, 4, 19, 255);

    /// <summary>
    /// "[SHIFT] + [F]  Replace Material", "[CTRL] + [M]  Replace Mode" and "[CTRL] + [Z]  Undo Replace" in the game's
    /// style, under its own "F  Sample Material". Replace is greyed while it would do nothing, and Undo while there's
    /// nothing to undo, the way the game greys "Undo Build Action". Without a second mode, Undo moves up a row.
    /// </summary>
    private void DrawHint(RenderFrameEvent e)
    {
        var building = _current is { Building: true, Material: not 0 } && e.Screen.InGame && BuildingScreen(e.Screen.Hud);
        UpdateKeys(building, e.Screen.Hud);
        if (!building || _current is not { } current) return;
        if (e.MenuOpen || e.Capturing) return;

        var mode = Mode;
        var useful = mode == ReplaceMode.Shape
            ? current.PreviewHasBlocks
            : Crosshair.TryGet(out var hit) && hit.IsHit && hit.VoxelMaterial is { } aimed && Replacer.IsBlock(aimed) && aimed != current.Material;
        var action = mode == ReplaceMode.Connected ? "Replace All" : "Replace Material";
        Line(e, ReplaceRow, _replaceKey, "Shift+F", action, useful);
        Line(e, UndoRow, _undoKey, "Ctrl+Z", "Undo Replace", current.Undos > 0);
        if (Modes.Length > 1) Line(e, ModeRow, _modeKey, "Ctrl+M", "Replace Mode", true);
    }

    /// <summary>One hint: a cap per key of the chord with "+" between them, as the game writes "Z + SPACE", then the text.</summary>
    private static void Line(RenderFrameEvent e, float row, KeyBinding? binding, string fallback, string text, bool bright)
    {
        var h = e.Height;
        var x = e.Width / 2f + HintLeft * h;
        var mid = h - row * h;
        var cap = CapHeight * h;
        var colour = bright ? White : Grey;

        var keys = (binding?.Key.ToString() ?? fallback).Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var k = 0; k < keys.Length; k++)
        {
            if (k > 0) x = Write(e, x + TextGap * h * 0.5f, mid, "+", TextSize * h, colour) + TextGap * h * 0.5f;
            var label = keys[k].ToUpperInvariant();
            var letters = e.Draw.MeasureText(label, CapLetters * h);
            var width = Math.Max(cap, letters.Width + 2 * CapPad * h);
            e.Draw.FillRect(x, mid - cap / 2, x + width, mid + cap / 2, colour, CapRound * h);
            Write(e, x + (width - letters.Width) / 2, mid, label, CapLetters * h, CapInk);
            x += width;
        }
        Write(e, x + TextGap * h, mid, text, TextSize * h, colour);
    }

    /// <summary>Heavier text, centred on <paramref name="mid"/>; returns where it ends.</summary>
    private static float Write(RenderFrameEvent e, float x, float mid, string text, float size, Color colour)
    {
        var measured = e.Draw.MeasureText(text, size);
        var top = mid - measured.Height / 2;
        var bold = Math.Max(1f, Bold * e.Height);
        e.Draw.Text(x, top, text, colour, size, TextAlign.Left, TextStyle.Plain, false);
        e.Draw.Text(x + bold, top, text, colour, size, TextAlign.Left, TextStyle.Plain, false);
        return x + measured.Width + bold;
    }
}

/// <summary>The mod's settings in the player's game (kiln/config/material-replacer-client.json, and the Kiln menu).</summary>
public sealed class Settings
{
    [Comment("What Shift+F replaces: Shape (every block inside the blueprint preview) or Connected (the block you aim at and every touching block of its material). Ctrl+M switches it.")]
    public ReplaceMode Mode { get; set; } = ReplaceMode.Shape;

    [Comment("Ctrl+M offers Replace Material: every block inside the blueprint preview.")]
    public bool ReplaceMaterialOn { get; set; } = true;

    [Comment("Ctrl+M offers Replace All: the block you aim at and every touching block of its material.")]
    public bool ReplaceAllOn { get; set; } = true;

    [Comment("How far Replace All spreads from the block you aim at, in metres. The world may allow less."), Range(1, 40, 1)]
    public float ReplaceAllReach { get; set; } = 12;

    [Comment("Replace All also takes blocks that touch only at an edge or a corner, such as the steps of a roof or stairs.")]
    public bool ReplaceDiagonals { get; set; } = true;

    [Comment("When Replace All finds more blocks than the world allows in one go, it replaces the nearest ones up to that limit instead of none. Replace All again for the rest.")]
    public bool ReplaceUpToLimit { get; set; } = true;
}

/// <summary>The world's limits (kiln/config/material-replacer-server.json), set by whoever runs the world.</summary>
public sealed class ServerSettings
{
    [Comment("The farthest Replace All may spread from the aimed block, in metres, whatever a player's setting says. 40 at most."), Range(1, 40, 1)]
    public float MaxReach { get; set; } = 40;

    [Comment("The most blocks one replace may change. Each block costs one block of the new material outside creative mode."), Range(100, 100000, 100)]
    public int MaxBlocks { get; set; } = 50000;

    [Comment("Players may also replace the world's own blocks, such as ruins, inside a base. Each costs one block of the new material and gives nothing back. Creative mode can always.")]
    public bool ReplaceWorldBlocks { get; set; } = true;
}
