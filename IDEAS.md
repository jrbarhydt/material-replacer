# Ideas

- **Replace the hovered piece.** A third mode for the soft highlight: the whole piece "Remove" would take. The server knows which piece it is (`ServerCursor.hoveredObjectId`, a SnappingBox id), but the game keeps those boxes outside its entities and Kiln can't read one by id yet.
- **Exact shape cells.** Replace Material uses the box around the shape. Reading the game's own shape cells would make stairs, roofs and door walls exact. Kiln reads the shape table to add shapes, but doesn't offer it to mods yet.
- **Move hints.** Register the hint panel as a Kiln HUD panel (`Hud.Panel`, Kiln 32.38), so players can move, resize and hide it with Kiln's HUD editor. Kiln's editor is in PR #288, not yet released (33.6). Default place: where the panel is drawn now.
- **Check the cost in game.** Kiln says the game takes one block per cell a placement fills. Compare a replace's cost with building the same wall by hand.
- **Patch holes.** Fill the empty cells of a damaged wall or a ruin inside the blueprint with the selected material, so a broken wall can be mended without rebuilding it. It's building more than replacing, so maybe its own mode or key.
- **Damaged or clean.** Let players choose whether replaced blocks come out damaged or clean, to make ruined walls or tidy ones. Walls sometimes come out damaged now, which may be a bug. A cell is a material and a second byte Kiln calls "paint"; block to block keeps the old paint, terrain to block writes 0 (Kiln: building supports use 0). Find out what the paint values look like in game (a clean wall, a ruin's wall, terrain turned to a block) before deciding.
- **Feedback.** Play the game's own build sound and dust where blocks changed, so a replace feels like building. Check Kiln's audio and VFX services.
- **Controller buttons for Ctrl+M and Ctrl+L.** Switching modes and the restricted list have no controller button yet. Kiln bindings take one (`PadKey`, as Replace and Undo have).
