using Kiln;

namespace MaterialReplacer;

/// <summary>
/// The hints follow the device the player used last: the game's pictures of the controller's buttons after a controller
/// press, the keyboard's keys after a key or a mouse click. Presses are heard during play too, where Kiln's own reading
/// (UiWidgets.Input, for its windows) doesn't change.
/// </summary>
internal static class PadHints
{
    private static volatile bool _pad;
    private static long _padAt;         // the last controller press, Environment.TickCount64 (the listener's thread)
    private static KeyListener? _listener;

    /// <summary>A controller was used last.</summary>
    public static bool Pad => _pad;

    public static void Start(Logger log)
    {
        try
        {
            _listener = KeyInput.Listen(p =>
            {
                if (!p.Down || p.Repeat) return false;
                var now = Environment.TickCount64;
                if (p.IsPad) _padAt = now;
                if (p.IsPad == _pad) return false;
                // Closing a Kiln screen with the controller brings a keyboard or mouse press of its own: one that came
                // while a screen had the input, or just after a controller press, isn't the player changing device.
                var press = $"{p.Chord} (code 0x{p.VirtualKey:x}{(p.IsMouse ? ", mouse" : "")}{(p.Captured ? ", in a Kiln screen" : "")})";
                if (!p.IsPad && (p.Captured || now - _padAt < 500))
                {
                    log.Info($"hints: {press} kept the controller's");
                    return false;
                }
                _pad = p.IsPad;
                log.Info($"hints: {(_pad ? "controller" : "keyboard and mouse")}, after {press}");
                return false;
            }, KeyListenFlags.Pad | KeyListenFlags.Mouse);
            if (!_listener.Ok) log.Info($"hints: keyboard keys only ({_listener.Reason})");
        }
        catch (Exception e) { log.Info($"hints: keyboard keys only ({e.GetType().Name}: {e.Message})"); }
    }

    /// <summary>
    /// The keys a hint shows for a binding, one per cap: its controller button while a controller is in use and it has
    /// one ("RT", "LB"), else its keyboard key ("Shift", "F").
    /// </summary>
    /// <summary>A hint line shows with the keyboard, and with a controller only when its action has a button there.</summary>
    public static bool Shown(KeyBinding? binding) => !_pad || binding is { PadKey.IsNone: false };

    /// <summary>
    /// A controller button beside the binding's keyboard key, once: the file in the mod's data folder lists the bindings
    /// already given one. A button the player set stays, and after that their choice on the Keys page stands, unbinding
    /// included. (Kiln registers a binding with one default key, so Reset there leaves the controller column empty.)
    /// </summary>
    public static void GiveDefault(Logger log, string dataDir, KeyBinding? binding, string pad)
    {
        if (binding is null) return;
        try
        {
            var file = Path.Combine(dataDir, "pad-keys-given.txt");
            if (File.Exists(file) && File.ReadAllLines(file).Contains(binding.Id))
            {
                log.Info($"keys: {binding.Id}: {binding.KeyboardKey} and {binding.PadKey}");
                return;
            }
            if (binding.PadKey.IsNone)
            {
                var ok = KeyBindings.Rebind(binding.Id, pad);
                log.Info($"keys: {binding.Id}: controller button {pad} {(ok ? "given" : "refused")}; now {binding.KeyboardKey} and {binding.PadKey}");
            }
            else log.Info($"keys: {binding.Id}: the player's controller button {binding.PadKey} stays");
            Directory.CreateDirectory(dataDir);
            File.AppendAllLines(file, [binding.Id]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Info($"keys: {binding.Id}: no controller button ({e.GetType().Name}: {e.Message})");
        }
    }

    public static (string[] Keys, bool IsPad) Keys(KeyBinding? binding, string fallback)
    {
        if (_pad && binding is { PadKey.IsNone: false } b) return (Split(b.PadKey.ToString()), true);
        if (binding is { KeyboardKey.IsNone: false } k) return (Split(k.KeyboardKey.ToString()), false);
        var key = binding?.Key.ToString() ?? fallback;
        return (Split(key), key.StartsWith("Pad", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>"Shift+F" as SHIFT and F; "Pad:RT+LB" as RT and LB.</summary>
    private static string[] Split(string chord) => chord
        .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(k => k.StartsWith("Pad:", StringComparison.OrdinalIgnoreCase) ? k[4..] : k.StartsWith("Pad", StringComparison.OrdinalIgnoreCase) && k.Length > 3 ? k[3..] : k)
        .ToArray();

    /// <summary>
    /// The game's picture of a controller button, <paramref name="height"/> tall, from <paramref name="x"/>, centred on
    /// <paramref name="mid"/>. Returns its width; 0 with no picture (not loaded yet, or an unknown name).
    /// </summary>
    public static float Glyph(RenderFrameEvent e, string key, float x, float mid, float height, bool draw)
    {
        if (Button(key) is not { } button) return 0;
        if (UiGameLook.PadGlyph(UiPadFamily.Current, button) is not { State: UiArtState.Ready, Width: > 0, Height: > 0, Image: { } image } art) return 0;
        var width = height * art.Width / art.Height;
        if (draw) e.Draw.Image(image, x, mid - height / 2, x + width, mid + height / 2);
        return width;
    }

    private static UiPadButton? Button(string key) => key.ToUpperInvariant() switch
    {
        "A" => UiPadButton.FaceBottom,
        "B" => UiPadButton.FaceRight,
        "X" => UiPadButton.FaceLeft,
        "Y" => UiPadButton.FaceTop,
        "LB" => UiPadButton.ShoulderLeft,
        "RB" => UiPadButton.ShoulderRight,
        "LT" => UiPadButton.TriggerLeft,
        "RT" => UiPadButton.TriggerRight,
        "LS" => UiPadButton.LeftStickPress,
        "RS" => UiPadButton.RightStickPress,
        "START" => UiPadButton.Menu,
        "BACK" => UiPadButton.View,
        "UP" => UiPadButton.DpadUp,
        "DOWN" => UiPadButton.DpadDown,
        "LEFT" => UiPadButton.DpadLeft,
        "RIGHT" => UiPadButton.DpadRight,
        _ => null,
    };
}
