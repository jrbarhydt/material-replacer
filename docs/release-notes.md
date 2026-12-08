Material Replacer 0.2.4: Replace All takes whole roofs and stairs, and much bigger builds.

- Replace All now spreads to blocks that touch only at an edge or a corner, so a sloped roof or a staircase changes whole instead of one row. Turn off "Replace Diagonals" in the settings to keep it to blocks touching face to face. Thanks to Marabetha for reporting it.
- Replace All can change up to 50,000 blocks at once (was 4,000), and spreads the work out so a large build doesn't make the game stutter. Thanks to raigdmg for asking.
- When a build has more blocks than the world allows at once, Replace All replaces the nearest ones; press it again for the rest. Turn off "Replace Up To Limit" to replace none instead, as before.
- The world's farthest reach is now 40 m (was 24 m), and 40 m at most: 48 m didn't work. Your own reach still starts at 12 m; raise it in the settings for a large build.
- Already have a `material-replacer-server.json`? It keeps its old numbers. Raise `maxBlocks` and `maxReach` there or in the Kiln menu.

The host and every player who joins need this version.

Tested on Kiln 0.2.0-dev.32.29. Add the zip in the Kiln Launcher, or unpack it into `<Enshrouded>\kiln\mods\`.
