# Ideas

- **Replace the hovered piece.** A third mode for the soft highlight: the whole piece "Remove" would take. The server knows which piece it is (`ServerCursor.hoveredObjectId`, a SnappingBox id), but the game keeps those boxes outside its entities and Kiln can't read one by id yet.
- **Exact shape cells.** Replace Material uses the box around the shape. Reading the game's own shape cells would make stairs, roofs and door walls exact. Kiln reads the shape table to add shapes, but doesn't offer it to mods yet.
- **Check the cost in game.** Kiln says the game takes one block per cell a placement fills. Compare a replace's cost with building the same wall by hand.
