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
///   All materials (Ctrl+L, creative mode): a list of every material of the game (<see cref="MaterialList"/>), also those
///   no item places, such as lava and bedrock, when the world allows it. The one picked is used instead of the build
///   menu's, by Replace and by the hammer itself. The game's F (Sample Material) picks what's aimed at too, as the game's
///   own sample can't take every material.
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
    private KeyBinding? _replaceKey, _modeKey, _undoKey, _restrictedKey;
    private UiWindow? _restrictedWindow;
    private string _search = "";                          // the list's search, render thread only
    private volatile int[] _recent = [];                  // the materials picked last, newest first
    private volatile bool _samplePressed;                 // F went down: the draw looks at what's aimed at
    private volatile bool _sampleHeld;                    // and isn't up yet
    private volatile int _unnamed;                        // the material the server said has no name for this player, or 0
    private int _nameAsked;                               // the material asked about while F is held, render thread only
    private EntityId? _objectLogged;                      // the object without a material F was held on, render thread only
    private KeyListener? _sampleListener, _escapeListener;
    private readonly Dictionary<byte, UiImage?> _pictures = [];   // the mod's own pictures of materials, render thread only
    private const int RecentCount = 6;
    private VoxelMaterialCatalog? _materials;            // read once, for the list's names
    private MenuMaterials? _menu;                         // the game's build menu, in the player's game
    private uint _currentSession;                         // the client world _current is from

    public override void OnLoad()
    {
        var blocks = new BlockCatalog(Log);
        var limits = Config.Register<ServerSettings>(ConfigKind.Server);
        _selection = new BuildSelection(blocks, () => limits.Value.RestrictedMaterials, Log);
        _selection.Picked += (player, entry, kind, hammer) => Tell(player,
            $"{(hammer ? "You now build" : "Shift+F now replaces")} {KindName(kind)} with {entry.Name}. Pick a material in the build menu to go back.",
            ToastKind.Info);
        _replacer = new Replacer(blocks, _selection, () => limits.Value, Tell, Context.Scheduler, Log);
        _ = LoadMaterials();

        // Raise the version when a message changes.
        _channel = Network.Channel(ChannelName, "17")
            .Register<ReplaceRequest>((m, ctx) => _ = _replacer.Replace(ctx.Player, m), NetDirection.ToServer)
            .Register<UndoRequest>((m, ctx) => _ = _replacer.Undo(ctx.Player, m.ToChests), NetDirection.ToServer)
            .Register<Notice>((m, _) => Hud.Toast(m.Text, (ToastKind)m.Kind), NetDirection.ToClient)
            .Register<Selection>((m, _) => (_current, _currentSession) = (m, Client.ClientWorldSession), NetDirection.ToClient)
            .Register<PickMaterial>((m, ctx) => Context.Scheduler.Post(() => Choose(ctx.Player, m)), NetDirection.ToServer)
            .Register<AskName>((m, ctx) => Context.Scheduler.Post(() => AnswerName(ctx.Player, m.Material)), NetDirection.ToServer)
            .Register<NameKnown>((m, _) => _unnamed = m.Known ? 0 : m.Material, NetDirection.ToClient);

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
            _restrictedKey = KeyBindings.Register("material-replacer.restricted", "Ctrl+L", ToggleList,
                "Pick any material of the game to build and replace with (creative mode)");
            _restrictedWindow = Ui.Window("All Materials", DrawMaterials, new UiWindowOptions
            {
                Width = 600, Height = 760, StartOpen = false, RememberPlacement = true, PlacementId = "all-materials-list",
            });
            // Build mode is a game screen of its own, where Kiln holds back letter keys unless asked. UpdateKeys
            // switches the keys on only while building, so they never take a key from chat or the rest of the game.
            foreach (var key in Keys)
            {
                key.OnGameScreens = true;
                key.Enabled = false;
            }
            // On the controller, with RT held as for the game's own build combinations: Replace on R3 (the right stick
            // pressed) and Undo on L3, which the game leaves free in build mode.
            PadHints.GiveDefault(Log, Context.DataDirectory, _replaceKey, "Pad:RT+RS");
            PadHints.GiveDefault(Log, Context.DataDirectory, _undoKey, "Pad:RT+LS");
            _menu = new MenuMaterials(Log);
            Events.On<RenderFrameEvent>(DrawHint);
            PadHints.Start(Log);
            _recent = LoadRecent();
            // The game's F (Sample Material) can't take a material no item places. Listen to it, without taking it from
            // the game, and pick what's aimed at (Sample).
            _sampleListener = KeyInput.Listen(p =>
            {
                if (p.VirtualKey != 0x46) return false;
                if (!p.Down) _sampleHeld = false;
                else if (!p.Repeat && !p.TextInput && p.Mods == KeyMods.None) _samplePressed = _sampleHeld = true;
                return false;
            }, KeyListenFlags.None);
            if (!_sampleListener.Ok) Log.Warn($"F won't pick the material aimed at: {_sampleListener.Reason}");
            // Escape closes the list, and the game doesn't see it. With one of Kiln's screens open over the list, it's for that.
            _escapeListener = KeyInput.Listen(p =>
            {
                if (!p.Down || p.Repeat || p.Owned || p.VirtualKey != 0x1B) return false;
                if (_restrictedWindow is not { Open: true } list || Ui.OpenScreens.Count > 0) return false;
                list.Hide();
                return true;
            }, KeyListenFlags.Own);
            if (!_escapeListener.Ok) Log.Warn($"Escape won't close the material list: {_escapeListener.Reason}");
        }
    }

    [Subscribe]
    private void OnLeft(PlayerLeftEvent e)
    {
        _replacer?.Forget(e.Player.Entity);
        _selection?.Forget(e.Player.Entity);
        _told.Remove(e.Player.Entity);
    }

    /// <summary>The game's materials, with names where Kiln has them, for the list.</summary>
    private async Task LoadMaterials()
    {
        try
        {
            var catalog = await Content.LoadVoxelMaterialsAsync();
            if (!catalog.Available) Log.Warn($"the game's materials can't be read: {catalog.Reason}");
            else
            {
                _materials = catalog;
                var all = MaterialList.List(catalog);
                Log.Info($"material list: {all.Count} materials, " +
                         $"{all.Count(e => !e.Restricted && e.Group == MaterialList.Group.Blocks)} blocks, " +
                         $"{all.Count(e => !e.Restricted && e.Group == MaterialList.Group.Terrain)} terrain, {all.Count(e => e.Restricted)} restricted, " +
                         $"roofs: {string.Join(", ", all.Where(e => !e.Restricted && e.Group == MaterialList.Group.Roofs).Select(e => $"{e.Cell} {e.Name}"))}; " +
                         $"hammer materials {(HammerMaterials.Available ? "on" : "off")}");
            }
        }
        catch (Exception e) { Log.Warn($"the game's materials can't be read: {e.GetType().Name}: {e.Message}"); }
    }

    /// <summary>A pick from the list or with F (0: back to the build menu's material). The hint shows it.</summary>
    private void Choose(EntityId player, PickMaterial m)
    {
        if (_selection!.Choose(player, m.Material, m.Sampled) is { } no) Tell(player, no, ToastKind.Warning);
    }

    private void AnswerName(EntityId player, byte material)
    {
        var known = BuildSelection.PickedUp(player, material);
        Log.Info($"player {player.Value}: F held on material {material}: {(known ? "picked up before, the game names it" : "never picked up, the mod names it")}");
        _channel!.SendTo(player, new NameKnown(material, known));
    }

    private static string KindName(ShapeKind kind) => kind switch
    {
        ShapeKind.Roofs => "roofs",
        ShapeKind.Terrain => "terrain",
        _ => "walls and floors",
    };

    /// <summary>Logged while testing: what the game (or this mod's <see cref="SelectInMenu"/>) sends when a material is
    /// picked in the build menu.</summary>
    [Subscribe]
    private void OnClientAction(PlayerClientActionEvent e)
    {
        if (e.Name != "buildingStockCycleAction" || e.Payload.Length < 20) return;
        Log.Info($"player {e.Player.Entity.Value}: material action: terrain {Of(4)}, wall {Of(8)}, roof {Of(12)}, overgrowth {Of(16)}");

        string Of(int at) => BitConverter.ToUInt32(e.Payload, at) is not 0 and var id ? Items.Get(new ItemId(id))?.Name ?? $"{id:x8}" : "none";
    }

    /// <summary>What the hammer placed while the player has a material from the list: how many of the cells round the
    /// place hold it, to see that the hammer really built with it.</summary>
    [Subscribe]
    private void OnBuild(BuildEvent e)
    {
        if (e.Kind != BuildKind.PlaceBlock || _selection is not { } selection || selection.HammerOf(e.Player) is not (not 0 and var picked)) return;
        var found = new Dictionary<byte, int>();
        for (var x = -1; x <= 1; x++)
        for (var y = -1; y <= 1; y++)
        for (var z = -1; z <= 1; z++)
        {
            var q = Build.BlockAt(new WorldPosition(e.Position.X + x * 0.5, e.Position.Y + y * 0.5, e.Position.Z + z * 0.5));
            var there = q.Ok && q.Info is { } b ? b.Material : (byte)0;
            found[there] = found.GetValueOrDefault(there) + 1;
        }
        Log.Info($"player {e.Player.Value}: hammer placed {Items.Get(new ItemId(e.ItemId))?.Name ?? $"{e.ItemId:x8}"} at {e.Position}: {e.Outcome}; " +
                 $"picked {picked} {_replacer!.NameOf(picked)}; cells round there: " +
                 string.Join(", ", found.OrderByDescending(f => f.Value).Select(f => $"{f.Value} x {(f.Key == 0 ? "empty" : $"{f.Key} {_replacer.NameOf(f.Key)}")}")));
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
                now.Building && _replacer!.PreviewHasBlocks(now), (byte)Math.Min(255, _replacer!.UndoCount(player.Entity)),
                now.PickAllowed, now.RestrictedAllowed, now.Picked, now.Kind, now.ShapeItem, now.Slot);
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
        Send(new ReplaceRequest(at, normal.Item1, normal.Item2, normal.Item3, material, mode, Reach, diagonals, upToLimit, ToChests));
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

    private void Undo() => Send(new UndoRequest(ToChests));

    private bool ToChests => _settings?.Value.GiveBackToChests == true;

    /// <summary>Build mode: the hammer's own screen, which Tab opens. Not the hammer just held, chat, menus or the material catalog.</summary>
    private static bool BuildingScreen(HudScreen hud) => hud is HudScreen.BlueprintMultiTool;

    /// <summary>The block or terrain under the crosshair, or null after telling the player why not. Terrain goes to the
    /// server too, which logs its cells (to plan replacing terrain) and then says to aim at a block.</summary>
    private (WorldPosition At, (float X, float Y, float Z) Normal, byte Material)? Aim(bool complain)
    {
        if (!Crosshair.Available)
        {
            Log.Info("replace pressed: the crosshair can't be read on this build");
            if (complain) Hud.Toast("This Kiln can't tell what you're aiming at. Try updating Kiln.", ToastKind.Warning);
            return null;
        }
        if (!Crosshair.TryGet(out var hit) || !hit.IsHit || hit.Position is not { } at || hit.VoxelMaterial is not { } material
            || material == 0)
        {
            if (complain)
            {
                Log.Info($"replace pressed: not aiming at a block (hit {hit.IsHit}, material {hit.VoxelMaterial?.ToString() ?? "none"})");
                Hud.Toast("Aim at a block first.");
            }
            return null;
        }
        if (!Replacer.IsBlock(material)) Log.Info($"replace pressed: aiming at terrain, material {material}");
        var normal = hit.Normal is { } n ? ((float)n.X, (float)n.Y, (float)n.Z) : (0f, 1f, 0f);
        return (at, normal, material);
    }

    private void Send<T>(T message) where T : INetMessage<T>
    {
        if (_channel!.SendToServer(message)) return;
        var why = WhyNotSent();
        Log.Info($"not sent: {why}");
        Hud.Toast(why, ToastKind.Warning);
    }

    /// <summary>Players without the mod may join, so a player with another version of it can be on the world too.</summary>
    private string WhyNotSent()
    {
        if (!Network.ServerHasKiln) return "Material Replacer needs Kiln on the world you're in.";
        var mine = Context.Info;
        var theirs = Network.Server?.Mods?.FirstOrDefault(m => m.Id == mine.Id);
        if (theirs is null) return "This world doesn't have Material Replacer.";
        if (theirs.Version != mine.Version)
            return $"This world runs Material Replacer {theirs.Version} and you have {mine.Version}. Use the same version.";
        return "Material Replacer can't reach the world. Try joining again.";
    }

    private IEnumerable<KeyBinding> Keys => new[] { _replaceKey, _modeKey, _undoKey, _restrictedKey }.OfType<KeyBinding>();

    /// <summary>The keys work only while building (the list's only while it may be used), and the log says
    /// when that changes. The list closes when it may no longer be used.</summary>
    private void UpdateKeys(bool building, HudScreen hud)
    {
        var listOn = building && _current?.PickAllowed == true;
        if (!listOn && _restrictedWindow is { Open: true } window) window.Hide();
        if (_replaceKey is not { } replace || replace.Enabled == building && (_restrictedKey?.Enabled ?? listOn) == listOn) return;
        foreach (var key in new[] { _replaceKey, _modeKey, _undoKey }.OfType<KeyBinding>()) key.Enabled = building;
        if (_restrictedKey is { } list) list.Enabled = listOn;
        Log.Info($"keys {(building ? "on" : "off")}{(listOn ? ", material list on" : "")}: screen {hud}, building {_current?.Building ?? false}, " +
                 $"material {_current?.Name ?? "none"}");
    }

    private int _tab;    // the list's open tab, render thread only
    private volatile bool _tabToShape;   // the list was just opened: show the tab of the shape in hand
    private static readonly string[] Tabs = ["Blocks", "Roofs", "Terrain"];
    private static readonly string[] TabsRestricted = [.. Tabs, "Restricted"];

    private void ToggleList()
    {
        if (_restrictedWindow is not { } window) return;
        if (!window.Open) _tabToShape = true;
        window.Toggle();
    }

    /// <summary>The list: a tab for each group of materials (it opens on the one for the shape in hand), with sections that
    /// fold away, the recent picks first and then one for each biome, and a search through all of them. Only the rows scroll. A
    /// pick is for the kind of shape in hand; it goes to the server and closes the list.</summary>
    private void DrawMaterials(UiDraw ui)
    {
        if (_current is not { PickAllowed: true } current)
        {
            ui.TextWrapped("Picking any material needs creative mode.");
            return;
        }
        if (_materials is not { } catalog)
        {
            ui.TextDisabled("The game's materials aren't read yet.");
            return;
        }
        if (_tabToShape)
        {
            _tabToShape = false;
            _search = "";
            _tab = current.Kind switch { ShapeKind.Roofs => 1, ShapeKind.Terrain => 2, _ => 0 };
        }
        ui.Text($"For {KindName(current.Kind)}: {(current.Picked ? current.Name : "the build menu's material")}");
        ui.TextDisabled("Search");
        ui.SameLine();
        ui.NextItemWidth(ui.Cursor.AvailWidth);
        ui.InputText("##search", ref _search, 64);

        var tabs = current.RestrictedAllowed ? TabsRestricted : Tabs;
        if (_tab >= tabs.Length) _tab = 0;
        var search = _search.Trim();
        if (search.Length == 0) ui.TabStrip("groups", tabs, ref _tab);
        bool InTab(MaterialList.Entry e) => _tab == 3 ? e.Restricted : !e.Restricted && (int)e.Group == _tab;

        if (ui.BeginChild("rows"))
        {
            if (current.Picked && ui.Selectable("Back to the build menu's material")) Pick(0);
            var all = MaterialList.List(catalog).Where(e => !e.Restricted || current.RestrictedAllowed);
            if (search.Length > 0)
            {
                var found = all.Where(e => e.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
                if (found.Count == 0) ui.TextDisabled("No material has that in its name.");
                foreach (var e in found) Row(e, "found");
            }
            else
            {
                var recent = _recent.Select(c => MaterialList.Get(catalog, (byte)c)).OfType<MaterialList.Entry>().Where(InTab).ToList();
                if (recent.Count > 0 && ui.CollapsingHeader($"Recent ({recent.Count})##{tabs[_tab]}Recent", defaultOpen: true))
                    foreach (var e in recent) Row(e, "recent");
                var shown = all.Where(InTab).ToLookup(e => e.Biome);
                foreach (var biome in MaterialList.Biomes)
                {
                    if (!shown.Contains(biome)) continue;
                    if (!ui.CollapsingHeader($"{biome} ({shown[biome].Count()})##{tabs[_tab]}{biome}", defaultOpen: true)) continue;
                    foreach (var e in shown[biome].OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)) Row(e, "all");
                }
            }
        }
        ui.EndChild();

        // A picture and the name.
        void Row(MaterialList.Entry e, string list)
        {
            var size = 34 * ui.Scale;
            if (ItemFor(catalog, e.Cell) is { } item)
            {
                ui.ItemIcon(item, size);
                ui.SameLine();
            }
            else if (PictureOf(e.Cell) is { } picture)
            {
                ui.Image(picture, size, size);
                ui.SameLine();
            }
            using (ui.PushVar(UiStyleVar.SelectableTextAlign, 0, 0.5f))
                if (ui.Selectable($"{e.Name}##{list}{e.Cell}", current.Picked && current.Material == e.Cell, 0, size)) Pick(e.Cell);
        }
    }

    /// <summary>The item to show for a material: the one that places it (one with a name players see, if there is one), else
    /// what digging it gives (Copper Ore).</summary>
    internal static ItemId? ItemFor(VoxelMaterialCatalog catalog, byte cell)
    {
        if (catalog.Get(cell) is not { } material) return null;
        if (material.PlacingItems is not { Count: > 0 } items) return material.LootItem.Value == 0 ? null : material.LootItem;
        foreach (var i in items)
            if (Items.DisplayName(i) is not null) return i;
        return items[0];
    }

    /// <summary>The mod's own picture of a material that has no item at all (tools/make_material_icons.py paints them), or
    /// null.</summary>
    private UiImage? PictureOf(byte cell)
    {
        if (_pictures.TryGetValue(cell, out var known)) return known;
        using var stream = typeof(MaterialReplacerMod).Assembly.GetManifestResourceStream($"material-{cell}.png");
        if (stream is null) return _pictures[cell] = null;
        var png = new byte[stream.Length];
        stream.ReadExactly(png);
        return _pictures[cell] = Ui.LoadImage(png);
    }

    private BuildingInputRequest? _select;   // main thread and render thread: only its state is read

    /// <summary>Kiln's Select changes only the held shape's own material since 0.2.0-dev.33.44; before, it also changed the
    /// player's wall or terrain material, and never the roof one.</summary>
    private static readonly bool SelectWorks =
        System.Text.RegularExpressions.Regex.Match(Game.KilnVersion, @"^0\.2\.0-dev\.(\d+)\.(\d+)") is not { Success: true } m
        || (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)).CompareTo((33, 44)) >= 0;

    /// <summary>
    /// Picks the material in the game's build menu too, as the player's own input, so the menu and the preview show it.
    /// Only a material of the shape's own type: with another one selected there's no preview and nothing is placed, so the
    /// menu keeps its material and the hammer alone gets the pick. The game keeps the selection only when its list has the
    /// material: what the player has, or what <see cref="MenuMaterials"/> added. The input also names the shape and its
    /// action bar slot: the ones in hand, so nothing changes there.
    /// </summary>
    private void SelectInMenu(byte cell)
    {
        if (_current is not { Slot: not BuildSelection.NoSlot, Shape: not 0 } now || _materials is not { } catalog
            || MaterialList.Get(catalog, cell) is not { Restricted: false } e || !BuildSelection.Fits(now.Kind, e.Group)
            || ItemFor(catalog, cell) is not { } item) return;
        if (!SelectWorks)
        {
            Log.Info($"build menu not changed: that needs Kiln 0.2.0-dev.33.44, this is {Game.KilnVersion}");
            return;
        }
        try
        {
            if (!BuildingInput.Available)
            {
                Log.Info("build menu not changed: Kiln's building input is off");
                return;
            }
            var r = BuildingInput.Select(new ItemId(now.Shape), now.Slot, item);
            Log.Info($"build menu: selecting {e.Name} ({item.Value:x8}, {e.Group}) with shape {now.Shape:x8} ({now.Kind}) in bar {now.Slot}: " +
                     $"{(r.Ok ? "sent" : $"{r.Refusal}: {r.Reason}")}");
            _select = r.Ok ? r.Request : null;
        }
        catch (KilnUnavailableException ex) { Log.Info($"build menu not changed: {ex.Message}"); }
    }

    /// <summary>Logs how the last <see cref="SelectInMenu"/> ended, once.</summary>
    private void LogSelect()
    {
        if (_select is not { } request || request.State is BuildingInputState.Queued or BuildingInputState.Pressed) return;
        Log.Info($"build menu: the selection ended {request.State}");
        _select = null;
    }

    /// <summary>F in build mode: pick the material aimed at, as the game's own sample can't take every one. Each press is
    /// logged, to find out for which materials the game shows a question mark for a name.</summary>
    private void Sample()
    {
        if (_current is not { } current || _materials is not { } catalog) return;
        if (!Crosshair.TryGet(out var hit) || !hit.IsHit || hit.VoxelMaterial is not { } cell || cell == 0)
        {
            Log.Info("F: not aimed at a block or terrain");
            return;
        }
        if (MaterialList.Get(catalog, cell) is not { } e)
        {
            Log.Info($"F on material {cell}: the game's materials don't list it");
            return;
        }
        Log.Info($"F on material {cell} {e.Name} ({e.Group}{(e.Restricted ? ", no item places it" : "")}), placed by " +
                 $"{(catalog.Get(cell) is { PlacingItems: { Count: > 0 } items } ? string.Join(", ", items.Select(i => $"{i.Value:x8} \"{Items.DisplayName(i) ?? "no name"}\"")) : "nothing")}; " +
                 $"had {(current.Picked ? "picked " : "")}{current.Material} {current.Name}");
        if (!current.PickAllowed || e.Restricted && (!current.RestrictedAllowed || current.Picked && current.Material == cell)) return;
        if (e.Restricted) Pick(cell, sampled: true);
        // Not one of the list's recent picks. The game's own F may not take a material the player has none of, so it's
        // selected in the build menu too, for the menu and the preview to show it.
        else Client.Post(() =>
        {
            Send(new PickMaterial(cell, true));
            SelectInMenu(cell);
        });
    }

    private void Pick(byte material, bool sampled = false)
    {
        Log.Info($"material list: picked {(material == 0 ? "the build menu's material" : $"material {material}")}");
        _restrictedWindow?.Hide();
        if (material != 0)
        {
            var recent = _recent.Where(c => c != material).Prepend(material).Take(RecentCount).ToArray();
            _recent = recent;
            Client.Post(() => SaveRecent(recent));
        }
        Client.Post(() =>
        {
            Send(new PickMaterial(material, sampled));
            if (material != 0) SelectInMenu(material);
        });
    }

    private string RecentFile => Path.Combine(Context.DataDirectory, "recent-restricted.txt");

    /// <summary>The materials picked last, from the mod's data folder: numbers, newest first.</summary>
    private int[] LoadRecent()
    {
        try
        {
            return File.Exists(RecentFile)
                ? File.ReadAllText(RecentFile).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(t => int.TryParse(t, out var c) ? c : 0).Where(c => c is > 0 and < 256).Distinct().Take(RecentCount).ToArray()
                : [];
        }
        catch (Exception e)
        {
            Log.Warn($"recent materials not read: {e.GetType().Name}: {e.Message}");
            return [];
        }
    }

    private void SaveRecent(int[] recent)
    {
        try
        {
            Directory.CreateDirectory(Context.DataDirectory);
            File.WriteAllText(RecentFile, string.Join(",", recent));
        }
        catch (Exception e) { Log.Warn($"recent materials not saved: {e.GetType().Name}: {e.Message}"); }
    }

    // ---- The hints (render thread) ----

    // Measured on the game's build hints at 2560 x 1440, in screen heights: the hints column starts HintLeft right of the
    // screen's middle (the left of the "F" key of the game's "Sample Material"). Our lines are a panel in that column whose
    // bottom is PanelBottom up, clear of "Sample Material" below and of the game's own list to the right. The lines are
    // about 3/4 the size of the game's hints (the game's: a 28 px cap, 21 px text, rows 41 px apart).
    private const float HintLeft = 0.2951f;
    private const float PanelBottom = 0.2318f;
    private const float PanelPad = 0.0075f;     // inside the panel, round the lines
    private const float WithMax = 0.2750f;      // the "Building with" line: as wide as fits before the game's hints on the right
    private const float PanelRound = 0.0070f;
    private const float RowStep = 0.0222f;
    private const float CapHeight = 0.0152f;
    private const float CapRound = 0.0022f;
    private const float CapLetters = 0.0148f;
    private const float CapPad = 0.0027f;       // beside the letters in a wide cap ("ALT", "TAB")
    private const float TextSize = 0.0218f;
    private const float TextGap = 0.0081f;      // from a cap to its text
    private const float Bold = 0.0006f;         // the game's text is heavier than Kiln's font: draw it twice, this far apart

    private static readonly Color White = new(255, 255, 255, 255);
    private static readonly Color Grey = new(255, 255, 255, 115);
    private static readonly Color Gold = new(255, 205, 110, 255);
    private static readonly Color CapInk = new(0, 4, 19, 255);
    private static readonly Color PanelFill = new(8, 12, 22, 165);
    private static readonly Color PanelEdge = new(255, 255, 255, 45);

    // The panel is a Kiln HUD panel ("hints"): Kiln keeps its box where the player puts it with Kiln's HUD editor, and
    // fits it to a small screen. By default the box is where the panel always was. It's registered on the first frame,
    // with room for its most lines and its widest, and the lines grow up from its bottom. While the HUD editor is open the
    // panel shows a sample of its lines in the box. Until Kiln has measured the box, and where Kiln has no HUD panels,
    // the panel is drawn at its old place.
    private HudPanel? _hintPanel;
    private UiRect _hintBox;    // the box last logged
    private bool _arranging;    // the HUD editor was open last frame

    /// <summary>Registers the panel once, with room for <paramref name="widest"/> (in pixels at unit
    /// <paramref name="u"/>) and <paramref name="mostLines"/>.</summary>
    private void RegisterHints(RenderFrameEvent e, Func<float, float> widest, int mostLines, string title, float offsetX, float pivotX)
    {
        if (_hintPanel is not null || !Hud.Available || e.Height <= 0) return;
        var width = widest(e.Height) / e.Height + 2 * PanelPad;
        var height = 2 * PanelPad + mostLines * RowStep;
        _hintPanel = Hud.Panel("hints", new HudPanelOptions
        {
            Title = title, Units = HudPanelUnits.Canvas1080, Anchor = HudAnchor.BottomCenter,
            PivotX = pivotX, PivotY = 1, OffsetX = offsetX * 1080, OffsetY = -PanelBottom * 1080,
            Width = width * 1080, Height = height * 1080, PlayHudOnly = true,
        });
        Log.Info($"hints: HUD panel \"{title}\" registered, {width * 1080:0} x {height * 1080:0} (1080p units)");
    }

    /// <summary>Kiln's HUD editor is open: the panel shows a sample of its lines, whatever the player is doing.</summary>
    private bool HintsArranging()
    {
        var now = _hintPanel is { IsArranging: true };
        if (now != _arranging)
        {
            _arranging = now;
            Log.Info(now ? "hints: the HUD editor is open, the panel shows a sample" : "hints: the HUD editor closed");
        }
        return now;
    }

    /// <summary>The panel's unit (a screen height at the default size) and where its box is, from Kiln once measured.</summary>
    private (float Unit, UiRect? Box) HintBox(RenderFrameEvent e)
    {
        if (_hintPanel is not { } panel) return (e.Height, null);
        panel.Visible = true;
        if (panel.Scale <= 0 || panel.Rect.Width <= 0) return (e.Height, null);
        var box = panel.Rect;
        if (!box.Equals(_hintBox))
        {
            _hintBox = box;
            Log.Info($"hints: Kiln's box at {box.X:0},{box.Y:0}, {box.Width:0} x {box.Height:0} px, scale {panel.Scale:0.###}, shown {panel.IsVisible}");
        }
        return (1080 * panel.Scale, box);
    }

    /// <summary>Nothing to show this frame: Kiln leaves no room for the panel.</summary>
    private void HintsHidden()
    {
        if (_hintPanel is { } panel) panel.Visible = false;
    }

    /// <summary>
    /// A panel, from the top: "[SHIFT] + [F]  Replace Material" (or Replace All), "[CTRL] + [M]  Replace Mode" and
    /// "[CTRL] + [Z]  Undo Replace". Replace is greyed while it would do nothing, and Undo while there's nothing to undo,
    /// the way the game greys "Undo Build Action". Without a second mode there's no mode line.
    /// </summary>
    private void DrawHint(RenderFrameEvent e)
    {
        LogScreen(e.Screen.Hud);
        LogSelect();
        // Without a material in the build menu there's still the list to pick from, in creative mode.
        var building = _current is { Building: true } c0 && (c0.Material != 0 || c0.PickAllowed) && e.Screen.InGame && BuildingScreen(e.Screen.Hud);
        UpdateKeys(building, e.Screen.Hud);
        // Not tied to the screen: taking the materials out would lose one selected there that the player doesn't have.
        _menu?.Update(_current is { PickAllowed: true } && Client.ClientWorldSession == _currentSession, _materials);
        _menu?.Check(building ? _current!.Kind : ShapeKind.None);
        if (_samplePressed)
        {
            _samplePressed = false;
            if (building && !e.MenuOpen && !e.Capturing) Sample();
        }
        DrawSampleName(e, building && !e.MenuOpen && !e.Capturing);
        RegisterHints(e, u => HintsWidth(e, u), 3, "Material Replacer keys", HintLeft - PanelPad, 0);
        var arranging = HintsArranging();
        if (!arranging && (!building || _current is null || e.MenuOpen || e.Capturing))
        {
            HintsHidden();
            return;
        }
        // In the HUD editor, without a selection: the panel as it shows while building.
        var current = _current ?? new Selection(true, 0, "", true, 0, false, false, false, ShapeKind.Walls, 0, BuildSelection.NoSlot);

        var mode = Mode;
        var useful = mode == ReplaceMode.Shape
            ? current.PreviewHasBlocks
            : Crosshair.TryGet(out var hit) && hit.IsHit && hit.VoxelMaterial is { } aimed && aimed != 0 && aimed != current.Material;
        var action = mode == ReplaceMode.Connected ? "Replace All" : "Replace Material";
        var lines = new List<(KeyBinding? Key, string Fallback, string Text, bool Bright)> { (_undoKey, "Ctrl+Z", "Undo Replace", current.Undos > 0) };
        if (Modes.Length > 1) lines.Add((_modeKey, "Ctrl+M", "Replace Mode", true));
        if (current.PickAllowed) lines.Add((_restrictedKey, "Ctrl+L", "All Materials", true));
        lines.Add((_replaceKey, "Shift+F", action, useful));
        lines.RemoveAll(l => !PadHints.Shown(l.Key));
        if (lines.Count == 0)
        {
            HintsHidden();
            return;
        }

        // A material picked from the list: the game's menu and preview may show another, so say what gets built.
        // A long name gets a line of its own, and smaller letters if it's still too wide: the game's own hints are to the right.
        var (h, box) = HintBox(e);
        float WithWidth(string text) => Write(e, h, 0, 0, text, TextSize * h, Gold, draw: false);
        string[] with = !current.Picked ? [] : [$"Building with: {current.Name}"];
        if (with.Length > 0 && WithWidth(with[0]) > WithMax * h) with = ["Building with:", current.Name];
        var withSize = TextSize * h * Math.Min(1f, with.Length == 0 ? 1f : WithMax * h / Math.Max(1f, with.Max(WithWidth)));

        // Its width is the widest any of its lines can be, so it doesn't jump when the mode changes.
        float Widest(float u)
        {
            var w = lines.Max(l => Line(e, u, 0, 0, l.Key, l.Fallback, l.Text, l.Bright, draw: false));
            if (PadHints.Shown(_replaceKey))
            {
                w = Math.Max(w, Line(e, u, 0, 0, _replaceKey, "Shift+F", "Replace Material", true, draw: false));
                w = Math.Max(w, Line(e, u, 0, 0, _replaceKey, "Shift+F", "Replace All", true, draw: false));
            }
            foreach (var text in with) w = Math.Max(w, Write(e, u, 0, 0, text, withSize, Gold, draw: false));
            return w;
        }
        if (_hintPanel is { IsVisible: false } && box is not null && !arranging) return;
        var widest = Widest(h);
        var left = box is { } b ? b.X + PanelPad * h : e.Width / 2f + HintLeft * h;
        var bottom = box is { } c ? c.Y + c.Height : e.Height - PanelBottom * h;
        var top = bottom - (2 * PanelPad + (lines.Count + with.Length) * RowStep) * h;
        e.Draw.FillRect(left - PanelPad * h, top, left + widest + PanelPad * h, bottom, PanelFill, PanelRound * h);
        e.Draw.Rect(left - PanelPad * h, top, left + widest + PanelPad * h, bottom, PanelEdge, 1f, PanelRound * h);
        for (var i = 0; i < lines.Count; i++)
            Line(e, h, left, bottom - (PanelPad + RowStep / 2 + i * RowStep) * h, lines[i].Key, lines[i].Fallback, lines[i].Text, lines[i].Bright, draw: true);
        for (var i = 0; i < with.Length; i++)
            Write(e, h, left, bottom - (PanelPad + RowStep / 2 + (lines.Count + with.Length - 1 - i) * RowStep) * h, with[i], withSize, Gold);
    }

    // The game's "???" at 1440 high starts 140 px right of the screen's middle, level with it.
    private const float NameLeft = 0.097f;
    private const float NameHeight = 0.034f;
    private static readonly Color NameFill = new(8, 12, 22, 240);

    /// <summary>The game writes "???" by the crosshair for a material the character never picked up. While F is held, its
    /// name goes over that, or "Not a block" on an object. It's only drawn: nothing of the character changes, so no block or
    /// recipe unlocks.</summary>
    private void DrawSampleName(RenderFrameEvent e, bool building)
    {
        if (!_sampleHeld || !building || _materials is not { } catalog || !Crosshair.TryGet(out var hit) || !hit.IsHit)
        {
            (_nameAsked, _unnamed, _objectLogged) = (0, 0, null);
            return;
        }
        // An object, such as a stone pedestal of the world's: it isn't made of a material, so there's nothing to sample.
        if (hit.VoxelMaterial is not { } cell || cell == 0)
        {
            (_nameAsked, _unnamed) = (0, 0);
            if (_objectLogged != hit.Entity)
            {
                _objectLogged = hit.Entity;
                LogObject(hit.Entity);
            }
            DrawOverName(e, "Not a block");
            return;
        }
        if (_nameAsked != cell)
        {
            _nameAsked = cell;
            Client.Post(() => Send(new AskName(cell)));
        }
        if (_unnamed == cell && MaterialList.Get(catalog, cell) is { } entry) DrawOverName(e, entry.Name);
    }

    /// <summary>Logged while testing: what the object is, where this game runs the world.</summary>
    private void LogObject(EntityId entity) => Context.Scheduler.Post(() =>
    {
        try
        {
            // Part of the world's scenery has no entity.
            var what = entity == EntityId.None || !World.Available ? "" : Build.Prop(entity) is { } p ? $": {p.DisplayName} ({p.TemplateName})" : ": not a prop";
            Log.Info($"F held on an object without a material, entity {entity.Value}{what}");
        }
        catch (Exception ex) { Log.Info($"F held on an object without a material, entity {entity.Value}: {ex.GetType().Name}: {ex.Message}"); }
    });

    private static void DrawOverName(RenderFrameEvent e, string name)
    {
        float h = e.Height, size = TextSize * h * 1.15f, left = e.Width / 2f + NameLeft * h, mid = e.Height / 2f;
        var width = e.Draw.MeasureText(name, size).Width;
        e.Draw.FillRect(left - PanelPad * h, mid - NameHeight / 2 * h, left + width + 2 * PanelPad * h, mid + NameHeight / 2 * h, NameFill, PanelRound * h);
        Write(e, h, left, mid, name, size, White);
    }

    /// <summary>Room for the panel's usual three lines, for its box in Kiln's HUD layout. In creative mode the All
    /// Materials line and the "Building with" line can reach past it.</summary>
    private float HintsWidth(RenderFrameEvent e, float u) => new[]
    {
        Line(e, u, 0, 0, _undoKey, "Ctrl+Z", "Undo Replace", true, draw: false),
        Line(e, u, 0, 0, _modeKey, "Ctrl+M", "Replace Mode", true, draw: false),
        Line(e, u, 0, 0, _replaceKey, "Shift+F", "Replace Material", true, draw: false),
        Line(e, u, 0, 0, _replaceKey, "Shift+F", "Replace All", true, draw: false),
    }.Max();

    private HudScreen _loggedHud;   // render thread only

    /// <summary>Logged to plan replacing terrain: which of the game's build screens is open (the hammer's, its material
    /// catalog, the terrain menu, …), when it changes to or from one of them.</summary>
    private void LogScreen(HudScreen hud)
    {
        if (hud == _loggedHud) return;
        static bool Builds(HudScreen s) => s.ToString() is var n && (n.Contains("MultiTool") || n.Contains("Terraforming"));
        if (Builds(hud) || Builds(_loggedHud))
            Log.Info($"screen: {hud}, building {_current?.Building ?? false}, material {_current?.Name ?? "none"}");
        _loggedHud = hud;
    }

    /// <summary>
    /// One hint at <paramref name="left"/>: a cap per key of the chord with "+" between them, as the game writes
    /// "Z + SPACE", then the text. Returns its width; with <paramref name="draw"/> off it only measures.
    /// </summary>
    private static float Line(RenderFrameEvent e, float h, float left, float mid, KeyBinding? binding, string fallback, string text, bool bright, bool draw)
    {
        var x = left;
        var cap = CapHeight * h;
        var colour = bright ? White : Grey;

        // With a controller in use, its buttons: the game's pictures of them.
        var (keys, pad) = PadHints.Keys(binding, fallback);
        for (var k = 0; k < keys.Length; k++)
        {
            if (k > 0) x = Write(e, h, x + TextGap * h * 0.5f, mid, "+", TextSize * h, colour, draw) + TextGap * h * 0.5f;
            if (pad && PadHints.Glyph(e, keys[k], x, mid, cap * 1.3f, draw) is > 0 and var glyph)
            {
                x += glyph;
                continue;
            }
            var label = keys[k].ToUpperInvariant();
            var letters = e.Draw.MeasureText(label, CapLetters * h);
            var width = Math.Max(cap, letters.Width + 2 * CapPad * h);
            if (draw)
            {
                e.Draw.FillRect(x, mid - cap / 2, x + width, mid + cap / 2, colour, CapRound * h);
                Write(e, h, x + (width - letters.Width) / 2, mid, label, CapLetters * h, CapInk, draw);
            }
            x += width;
        }
        return Write(e, h, x + TextGap * h, mid, text, TextSize * h, colour, draw) - left;
    }

    /// <summary>Heavier text, centred on <paramref name="mid"/>; returns where it ends.</summary>
    private static float Write(RenderFrameEvent e, float h, float x, float mid, string text, float size, Color colour, bool draw = true)
    {
        var measured = e.Draw.MeasureText(text, size);
        var top = mid - measured.Height / 2;
        var bold = Math.Max(1f, Bold * h);
        if (!draw) return x + measured.Width + bold;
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

    [Comment("The blocks a replace or an undo gives back go into the base's magic chests first (one that holds them already, as the game's own deposit does), and into your bag only when the chests are full. Off: your bag first.")]
    public bool GiveBackToChests { get; set; }
}

/// <summary>The world's limits (kiln/config/material-replacer-server.json), set by whoever runs the world.</summary>
public sealed class ServerSettings
{
    [Comment("The farthest Replace All may spread from the aimed block, in metres, whatever a player's setting says. 40 at most."), Range(1, 40, 1)]
    public float MaxReach { get; set; } = 40;

    [Comment("The most blocks one replace may change, terrain counted in half-metre cells. Outside creative mode each block costs one block of the new material, and terrain one item per 16 cells."), Range(100, 100000, 100)]
    public int MaxBlocks { get; set; } = 50000;

    [Comment("In creative mode, the list of all materials (Ctrl+L in build mode) also has the ones no item places: the world's lava, shroud lava and bedrock, ores, slime and a few unused building materials. Lava burns and shroud lava drains your shroud timer, as in the world. Bedrock can't be dug, only replaced again.")]
    public bool RestrictedMaterials { get; set; }

    [Comment("Players may also replace the world's own blocks and ground, such as ruins and the soil under a base, inside a base. They cost the same; ruins give nothing back, and ground gives back what digging it would. Creative mode can always.")]
    public bool ReplaceWorldBlocks { get; set; } = true;

    [Comment("Players may also take materials from the magic chests of their other bases, after their bag and the base they're in: a replace takes the new material from them. What a replace gives back still goes to the bag and the base it's in. Only bases they may build in count.")]
    public bool OtherBases { get; set; } = true;
}
