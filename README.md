# Material Replacer

An Enshrouded mod for [Kiln](https://github.com/frostdev-ops/kiln). Change the material of blocks you've already built, without tearing them down.

In build mode, pick a shape and a material as usual, put the blueprint over blocks of another material and press **Shift+F**. They become the material you have selected. Hints for the keys show under the game's own build hints.

| Key | What it does |
|---|---|
| Shift+F | Replace with your selected material |
| Ctrl+M | Switch between Replace Material, Replace All and Replace Area |
| Ctrl+Z | Undo your last replace |

- **Replace Material** (the default): every block inside the blueprint, the shape the game shows where left-click would build. Stairs, roofs and walls with a door or window take the whole box around them.
- **Replace All**: the block you aim at and every touching block of its material, like a whole wall or floor.
- **Replace Area**: every block of the aimed block's material within a radius, touching or not. Good for turning a whole building from one material into another.

Replace All and Replace Area stay inside the base of the block you aim at, so they never reach into someone else's base.

The keys work in build mode only. You can change them in the Kiln menu (Insert), Keys tab.

## Settings

In the Kiln menu (Insert), or in `kiln\config\material-replacer-client.json`:

- Which modes Ctrl+M switches between. Turn off the ones you don't use.
- How far Replace All spreads (12 m to start with).
- The radius of Replace Area (6 m to start with).

Whoever runs the world sets its limits in `kiln\config\material-replacer-server.json`: the farthest reach (24 m) and the most blocks one replace may change (4,000).

## Cost

It works like building by hand. Each block you replace costs one block of the new material, taken from your bag first and then the base's Magic chests. You get the old block back. Only blocks you built can be replaced, not the world's ruins. Undo trades the blocks back too.

Inside a base, you need the server's right to edit bases, and Kiln's protected bases keep strangers out. The base's chests are used only if you may open its inventories. If anything goes wrong halfway, every block goes back where it came from.

In Kiln's creative mode, replacing is free and works on any block.

## Install

The world needs Kiln and this mod, and so does every player who wants to replace blocks. Players without it can still join and see the result.

Copy `MaterialReplacer.dll`, `MaterialReplacer.pdb` and `kiln.mod.json` into `<Enshrouded>\kiln\mods\material-replacer\`.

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
