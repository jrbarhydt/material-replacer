"""Paints the pictures for the materials no item has one for: art/material-<number>.png, 96 x 96, in the shape of the
game's block icons. Run: python tools/make_material_icons.py (needs numpy and Pillow)."""
from pathlib import Path

import numpy as np
from PIL import Image, ImageFilter

OUT = Path(__file__).resolve().parent.parent / "art"
N = 192      # a face's texture
BIG = 384    # drawn four times as large, then made smaller


def noise(rng, *cells):
    """Smooth noise from 0 to 1, a layer for each number of cells."""
    total = np.zeros((N, N))
    for i, c in enumerate(cells):
        grid = Image.fromarray((rng.random((c, c)) * 255).astype("uint8")).resize((N, N), Image.BICUBIC)
        total += np.asarray(grid, float) / 255 / 2**i
    total -= total.min()
    return total / total.max()


def mix(a, b, t):
    t = np.clip(t, 0, 1)[..., None]
    return np.array(a) * (1 - t) + np.array(b) * t


def bedrock(rng, face):
    y, x = np.mgrid[0:N, 0:N]
    line = np.sin((x + y * 0.7) / 7 + noise(rng, 5, 11) * 9)
    rock = mix((12, 26, 23), (44, 68, 61), noise(rng, 7, 20, 50))
    rock = mix(rock, (150, 172, 166), (line - 0.86) * 5 * noise(rng, 9, 24))
    return mix(rock, (40, 165, 205), (np.sin((x + y * 0.7) / 23 + noise(rng, 4, 9) * 8) - 0.985) * 60)


def shroud_lava(rng, face):
    return mix(mix((92, 8, 16), (196, 24, 14), noise(rng, 5, 12, 30)), (255, 92, 48), (noise(rng, 6, 16) - 0.72) * 4)


def lava(rng, face):
    crust = mix((26, 14, 13), (74, 34, 24), noise(rng, 10, 26, 60))
    crack = 1 - np.abs(noise(rng, 5, 12, 25) - 0.5) * 11
    return mix(mix(crust, (226, 70, 10), crack * 1.5), (255, 206, 84), crack * 2 - 1.1)


def plain(color):
    return lambda rng, face: mix(np.array(color) * 0.86, color, noise(rng, 8, 30))


def planks(color, count=4):
    def draw(rng, face):
        y, x = np.mgrid[0:N, 0:N]
        grain = np.asarray(Image.fromarray((rng.random((N, 6)) * 255).astype("uint8")).resize((N, N), Image.BICUBIC), float) / 255
        wood = mix(np.array(color) * 0.62, color, grain)
        return wood * np.where(y % (N // count) < 5, 0.35, 1)[..., None]
    return draw


def crate(rng, face):
    wood = planks((128, 84, 52), 5)(rng, face)
    y, x = np.mgrid[0:N, 0:N]
    edge = np.minimum(np.minimum(x, N - 1 - x), np.minimum(y, N - 1 - y))
    frame = mix((112, 26, 18), (158, 38, 26), noise(rng, 6, 24)) if face != "top" else mix((92, 58, 36), (116, 76, 48), noise(rng, 6, 24))
    bar = (edge < 26) | (np.abs(x - y) < 15)
    return np.where(bar[..., None], frame, wood) * np.where((edge > 25) & (edge < 30), 0.4, 1)[..., None]


MATERIALS = {
    5: bedrock, 16: shroud_lava, 34: lava,
    129: plain((34, 46, 214)), 131: plain((44, 205, 52)), 134: plain((236, 236, 236)),
    137: planks((206, 40, 32)), 139: crate, 156: plain((212, 36, 32)),
}

# The corners of a block as the game's icons show it, in 96ths: top left, top right, front bottom and so on.
A, B, C, D = (4, 17), (37, 5), (92, 11), (69, 26)      # the top: left, back, right, front
E, F, G = (9, 75), (66, 92), (89, 68)                  # the bottom: left, front, right
FACES = [("left", (A, D, F, E), 0.86), ("right", (D, C, G, F), 0.56), ("top", (A, B, C, D), 1.12)]


def warp(texture, quad):
    """The texture drawn into four corners (top left, top right, bottom right, bottom left)."""
    size = BIG / 96
    rows, right = [], []
    for (x, y), (u, v) in zip(quad, ((0, 0), (N, 0), (N, N), (0, N))):
        x, y = x * size, y * size
        rows += [[x, y, 1, 0, 0, 0, -u * x, -u * y], [0, 0, 0, x, y, 1, -v * x, -v * y]]
        right += [u, v]
    image = Image.fromarray(np.clip(texture, 0, 255).astype("uint8")).convert("RGBA")
    return image.transform((BIG, BIG), Image.PERSPECTIVE, np.linalg.solve(np.array(rows, float), np.array(right, float)), Image.BICUBIC)


OUT.mkdir(exist_ok=True)
for number, paint in MATERIALS.items():
    rng = np.random.default_rng(number)
    block = Image.new("RGBA", (BIG, BIG))
    for face, quad, light in FACES:
        block.alpha_composite(warp(paint(rng, face) * light, quad))
    block.resize((96, 96), Image.LANCZOS).filter(ImageFilter.UnsharpMask(1, 60, 0)).save(OUT / f"material-{number}.png", optimize=True)
print(f"{len(MATERIALS)} pictures in {OUT}")
