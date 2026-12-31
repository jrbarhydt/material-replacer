using Kiln;

namespace MaterialReplacer;

/// <summary>
/// Holding F (Sample Material), the game names the material aimed at, but writes "???" while the world doesn't know it yet:
/// each material waits for something found in that world, such as the Mason's tools for refined stone. This tells the game's
/// label that it's known, so it shows the name in its own look. Only the label reads that, on this player's screen: what the
/// world and the character know, recipes and saves stay as they are.
/// </summary>
internal static class SampleName
{
    private const string Site = "material-replacer/SampleNameKnown";   // sigdb/client.json

    private static int _named;   // the material last named this way, for the log

    /// <summary>Where the game's code has changed, after an update, the label stays the game's.</summary>
    public static void Start(Logger log)
    {
        try
        {
            if (!Hooks.Available)
            {
                log.Warn("Sample Material keeps the game's \"???\": Kiln's hooks are off here");
                return;
            }
            Symbols.LoadShipped();
            if (!Symbols.TryGet(Site, out _))
            {
                log.Warn("Sample Material keeps the game's \"???\": this game version's label isn't known yet");
                return;
            }
            Hooks.Mid(Site, (ref Registers r) =>
            {
                // al: known or not. dil: the material.
                if ((r.Rax & 0xFF) != 0) return;
                r.Rax |= 1;
                var material = (int)(r.Rdi & 0xFF);
                if (Interlocked.Exchange(ref _named, material) != material) log.Info($"F held on material {material}, which this world doesn't know yet: its name shows");
            });
            log.Info("Sample Material shows the name of materials this world does not know yet");
        }
        catch (Exception e) { log.Warn($"Sample Material keeps the game's \"???\": {e.GetType().Name}: {e.Message}"); }
    }
}
