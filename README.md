# Material Replacer

An Enshrouded mod for [Kiln](https://github.com/frostdev-ops/kiln). Change the material of blocks and terrain you've already built, without tearing them down.

In build mode, pick a shape and a material as usual, put the blueprint over blocks of another material and press **Shift+F**. They become the material you have selected. With a shape from the terrain row, they become the terrain material you have selected: turn farm soil into fertilised soil without digging it up, or a wall into soil. Hints for the keys show in a small panel above the game's own build hints.

| Key | Controller | What it does |
|---|---|---|
| Shift+F | RT+R3 | Replace with your selected material |
| Ctrl+M | | Switch between Replace Material and Replace All |
| Ctrl+Z | RT+L3 | Undo your last replace |
| Ctrl+L | | All Materials: pick any material of the game (creative mode) |
| F | | The game's own Sample Material. In creative mode it also picks a material of another type than your shape, or a restricted one |

On a controller, hold RT and press a stick in: the right one (R3) replaces, the left one (L3) undoes. The hints show the controller's buttons once you use it. Needs Kiln 0.2.0-dev.33.1 or later.

- **Replace Material** (the default): changes every block and all terrain inside the blueprint preview, the ghost shape the game shows before you build. For stairs, roofs, ramps and walls with a door or window, it covers the whole box around the shape.
- **Replace All**: changes the block or terrain you're aiming at and everything connected to it of the same material, such as a whole wall, floor or soil plot. It stops at the edge of that base, so it never spreads into someone else's.

The keys work in build mode only. You can change them in the Kiln menu (Insert), Keys tab, except F, which follows the game's.

## Any material (creative mode)

In creative mode the build menu lists every material that suits the shape in your hand, also ones you have none of: every block for walls and floors, every roof material for roofs, and every terrain for terrain shapes. Pick them there as usual. Needs Kiln 0.2.0-dev.33.45 or later.

Where the game shows "???" for a material your character never picked up, holding F shows its name. Nothing is unlocked by it. On an object that isn't made of a building material, it says "Not a block".

The game's menu can't mix types, such as a roof out of stone blocks or a wall out of soil. For that, press **Ctrl+L** in build mode and pick the material from the All Materials list, or aim at it in the world and press F. Your hammer then builds with it, and Shift+F replaces with it. The build menu and the preview still show the material selected there, so look at the "Building with:" line in the hint. Picking another material in the build menu, or leaving creative mode, goes back.

The list is sorted into blocks, roofs and terrain, with a section for each biome, your recent picks on top and a search.

### Restricted materials

No item places these, so the build menu never has them: lava, shroud lava, bedrock, ores, slime and a few unused building materials. Whoever runs the world turns them on (Restricted Materials, below); they're then in the list too. They act as they do in the world: lava burns, shroud lava drains your shroud timer, and bedrock can't be dug, only replaced again.

## Settings

In the Kiln menu (Insert), or in `material-replacer-client.json` in Kiln's config folder (`kiln\config`, or your launcher profile's config folder):

- Which modes Ctrl+M switches between. Turn one off to keep to the other.
- How far Replace All spreads (12 m to start with).
- Whether Replace All also takes blocks that touch only at an edge or a corner, such as the steps of a roof or stairs (on). Turn it off if it spreads into pieces you meant to keep apart.
- Whether Replace All, when it finds more blocks than the world allows at once, replaces the nearest ones up to that limit (on). Replace All again for the rest. Off, it replaces none.
- Whether the blocks a replace or an undo gives back go into the base's Magic chests first, and into your bag only when they're full (off).

Whoever runs the world sets its limits in `material-replacer-server.json`, in the same folder: the farthest reach (40 m, also the most it can be), the most blocks one replace may change (50,000), whether players may replace the world's own blocks and ground, such as ruins (on), whether players in creative mode may use restricted materials (off), and whether players may also pay from the Magic chests of their other bases, the ones they may build in (on).

## Cost

It works like building by hand. Each block you replace costs one block of the new material, taken from your bag first, then the base's Magic chests, then your other bases' Magic chests. You get the old block back. Terrain costs what the game charges for it, one terrain block for every 16 half-metre cells (a 2 m cube costs 4), and gives back what digging it would. Undo trades the blocks back too.

The world's own blocks and ground can be replaced too, but only inside a base, unless the world turns that off. They cost the same. You get nothing back for ruins, and for the world's ground what digging it gives (a quarter of what it gives for terrain you placed). Terrain you laid where there was ground counts as the world's.

Inside a base, you need the server's right to edit bases, and Kiln's protected bases keep strangers out. The base's chests are used only if you may open its inventories. If anything goes wrong halfway, every block goes back where it came from.

In Kiln's creative mode, replacing is free and works on any block.

## Install

The world needs Kiln and this mod. Players need it only to replace blocks: others can join without it and see the changed blocks as usual. In the Kiln Launcher, a world's modpack offers it to players who join without it. Players who use it need the same version as the world.

To require the world's mods from every player, whoever runs the world sets `modSync` to `refuse` in Kiln's `network.json`.

Add the zip in the Kiln Launcher, or unpack it into `<Enshrouded>\kiln\mods\`, so the files end up in `kiln\mods\material-replacer\`.

## Build

You need the .NET 10 SDK and Kiln installed in the game.

```powershell
dotnet build -c Release
```

The mod ends up in `bin\Release\`. To copy it into the game (`kiln\mods\material-replacer\`):

```powershell
dotnet build -c Release -t:Deploy
```

If Enshrouded isn't at `J:\SteamLibrary\steamapps\common\Enshrouded`, add `-p:KilnDir="<your Enshrouded folder>\kiln"`.

Ideas for what's next are in [IDEAS.md](IDEAS.md).
