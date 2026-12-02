using Kiln;

namespace MaterialReplacer;

/// <summary>
/// Replace the material of blocks that are already built, with the material selected in build mode.
///
/// In the player's game:
///   Replace (Shift+F): blocks become the material you'd build with now.
///   Mode (Ctrl+M): every block inside the blueprint preview (Replace Material), the aimed block and every block of its
///   material touching it (Replace All), or every block of the aimed material within a radius (Replace Area).
///   Undo (Ctrl+Z): put back your last replace.
///   The keys work in build mode only, where hints for them sit under the game's own "F  Sample Material".
///   Ctrl doesn't make the character dodge in build mode.
/// The keys can be changed in the Kiln menu (Insert), Keys tab. The mode, which modes Ctrl+M offers, and how far Replace
/// All and Replace Area reach are the mod's settings (<see cref="Settings"/>); the world's limits are <see cref="ServerSettings"/>.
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
        _replacer = new Replacer(blocks, _selection, () => limits.Value, Tell, Log);

        // Raise the version when a message changes.
        _channel = Network.Channel(ChannelName, "5")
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
            _modeKey = KeyBindings.Register("material-replacer.mode", "Ctrl+M", NextMode, "Switch between Replace Material, Replace All and Replace Area");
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
                now.Building && _replacer!.PreviewHasBlocks(now));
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
            var on = new List<ReplaceMode>(3);
            if (s.ReplaceMaterialOn) on.Add(ReplaceMode.Shape);
            if (s.ReplaceAllOn) on.Add(ReplaceMode.Connected);
            if (s.ReplaceAreaOn) on.Add(ReplaceMode.Area);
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

    /// <summary>How far the mode looks, in metres, from the settings. Replace Material uses the blueprint instead.</summary>
    private float Reach => Mode switch
    {
        ReplaceMode.Connected => _settings?.Value.ReplaceAllReach ?? 12,
        ReplaceMode.Area => _settings?.Value.ReplaceAreaRadius ?? 6,
        _ => 0,
    };

    private void Replace()
    {
        // Replace Material works on the blueprint preview, which the server reads: no block needs to be under the crosshair.
        var mode = Mode;
        var aimed = mode != ReplaceMode.Shape;
        var aim = Aim(complain: aimed);
        if (aim is null && aimed) return;
        var (at, normal, material) = aim ?? (default, (0f, 1f, 0f), (byte)0);
        Log.Info($"replace pressed: {mode}, reach {Reach:0.#} m, aiming at material {material} at ({at.X:0.00}, {at.Y:0.00}, {at.Z:0.00})");
        Send(new ReplaceRequest(at, normal.Item1, normal.Item2, normal.Item3, material, mode, Reach));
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
    // of the "F" key of "Sample Material", and from the bottom of the screen to the middle of each of our two lines.
    // The lines are spaced like the game's list on the right ("First Person Mode", "Fly Mode").
    private const float HintLeft = 0.2951f;
    private static readonly float[] HintRows = [0.1458f, 0.1174f];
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
    /// "[SHIFT] + [F]  Replace Material" and "[CTRL] + [M]  Replace Mode" in the game's style, under its own
    /// "F  Sample Material". The first is greyed while it would do nothing, the way the game greys "Undo Build Action".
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
        var action = mode switch
        {
            ReplaceMode.Connected => "Replace All",
            ReplaceMode.Area => $"Replace Area ({Reach:0.#} m)",
            _ => "Replace Material",
        };
        Line(e, HintRows[0], _replaceKey, "Shift+F", action, useful);
        if (Modes.Length > 1) Line(e, HintRows[1], _modeKey, "Ctrl+M", "Replace Mode", true);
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
    [Comment("What Shift+F replaces: Shape (every block inside the blueprint preview), Connected (the block you aim at and every touching block of its material) or Area (every block of the aimed material within the radius). Ctrl+M switches it.")]
    public ReplaceMode Mode { get; set; } = ReplaceMode.Shape;

    [Comment("Ctrl+M offers Replace Material: every block inside the blueprint preview.")]
    public bool ReplaceMaterialOn { get; set; } = true;

    [Comment("Ctrl+M offers Replace All: the block you aim at and every touching block of its material.")]
    public bool ReplaceAllOn { get; set; } = true;

    [Comment("Ctrl+M offers Replace Area: every block of the aimed material within the radius, touching or not.")]
    public bool ReplaceAreaOn { get; set; } = true;

    [Comment("How far Replace All spreads from the block you aim at, in metres. The world may allow less."), Range(1, 48, 1)]
    public float ReplaceAllReach { get; set; } = 12;

    [Comment("The radius of Replace Area around the block you aim at, in metres. The world may allow less."), Range(1, 48, 0.5)]
    public float ReplaceAreaRadius { get; set; } = 6;
}

/// <summary>The world's limits (kiln/config/material-replacer-server.json), set by whoever runs the world.</summary>
public sealed class ServerSettings
{
    [Comment("The farthest Replace All and Replace Area may reach from the aimed block, in metres, whatever a player's setting says."), Range(1, 48, 1)]
    public float MaxReach { get; set; } = 24;

    [Comment("The most blocks one replace may change. Each block costs one block of the new material outside creative mode."), Range(100, 20000, 100)]
    public int MaxBlocks { get; set; } = 4000;
}
