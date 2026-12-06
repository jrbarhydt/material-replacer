# Material Replacer

An Enshrouded mod for [Kiln](https://github.com/frostdev-ops/kiln). Change the material of blocks you've already built, without tearing them down.

In build mode, pick a shape and a material as usual, put the blueprint over blocks of another material and press **Shift+F**. They become the material you have selected. Hints for the keys show under the game's own build hints.

| Key | What it does |
|---|---|
| Shift+F | Replace with your selected material |
| Ctrl+M | Switch between Replace Material and Replace All |
| Ctrl+Z | Undo your last replace |

- **Replace Material** (the default): every block inside the blueprint, the shape the game shows where left-click would build. Stairs, roofs and walls with a door or window take the whole box around them.
- **Replace All**: the block you aim at and every touching block of its material, like a whole wall or floor.

Replace All stays inside the base of the block you aim at, so it never spreads into someone else's base.

The keys work in build mode only. You can change them in the Kiln menu (Insert), Keys tab.

## Settings

In the Kiln menu (Insert), or in `material-replacer-client.json` in Kiln's config folder (`kiln\config`, or your launcher profile's config folder):

- Which modes Ctrl+M switches between. Turn one off to keep to the other.
- How far Replace All spreads (12 m to start with).

Whoever runs the world sets its limits in `material-replacer-server.json`, in the same folder: the farthest reach (24 m) and the most blocks one replace may change (4,000).

## Cost

It works like building by hand. Each block you replace costs one block of the new material, taken from your bag first and then the base's Magic chests. You get the old block back. Only blocks you built can be replaced, not the world's ruins. Undo trades the blocks back too.

Inside a base, you need the server's right to edit bases, and Kiln's protected bases keep strangers out. The base's chests are used only if you may open its inventories. If anything goes wrong halfway, every block goes back where it came from.

In Kiln's creative mode, replacing is free and works on any block.

## Install

The world and every player who joins it need Kiln and this mod.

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
