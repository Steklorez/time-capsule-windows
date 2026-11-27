"""Draws the program icon: src/TimeCapsuleDrive/app.ico (and a PNG preview next to this script).

Run:  python docs/make-icon.py
A white rounded box with a status light (a network disk seen from the front) on a blue tile.
Small sizes are drawn separately, with thicker shapes, so the icon stays readable at 16 pixels.
"""
import os
from PIL import Image, ImageDraw

HERE = os.path.dirname(os.path.abspath(__file__))
SS = 8  # supersampling factor


def tile(size):
    n = size * SS
    img = Image.new("RGBA", (n, n), (0, 0, 0, 0))

    # Blue tile with a soft top-to-bottom gradient.
    grad = Image.new("RGBA", (n, n))
    gd = ImageDraw.Draw(grad)
    top, bottom = (58, 141, 232), (26, 92, 190)
    for y in range(n):
        t = y / (n - 1)
        gd.line([(0, y), (n, y)], fill=tuple(round(a + (b - a) * t) for a, b in zip(top, bottom)) + (255,))
    mask = Image.new("L", (n, n), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, n - 1, n - 1], radius=round(n * 0.22), fill=255)
    img.paste(grad, (0, 0), mask)

    d = ImageDraw.Draw(img)
    small = size <= 24
    # The box: wide and low, like the device seen from the front.
    left, right = n * (0.14 if small else 0.16), n * (0.86 if small else 0.84)
    box_top, box_bottom = n * (0.30 if small else 0.33), n * (0.70 if small else 0.67)
    if not small:
        shadow = Image.new("RGBA", (n, n), (0, 0, 0, 0))
        ImageDraw.Draw(shadow).rounded_rectangle([left, box_top + n * 0.035, right, box_bottom + n * 0.035],
                                                 radius=n * 0.085, fill=(10, 40, 100, 90))
        img.alpha_composite(shadow)
    d.rounded_rectangle([left, box_top, right, box_bottom], radius=n * (0.07 if small else 0.085), fill=(255, 255, 255, 255))
    if not small:
        # A faint lower edge gives the box some depth.
        d.rounded_rectangle([left, box_bottom - n * 0.075, right, box_bottom], radius=n * 0.06, fill=(226, 232, 240, 255))
        d.rectangle([left, box_bottom - n * 0.075, right, box_bottom - n * 0.045], fill=(255, 255, 255, 255))
    # Status light.
    r = n * (0.075 if small else 0.045)
    cx, cy = n * 0.5, (box_top + box_bottom) / 2 - (0 if small else n * 0.012)
    d.ellipse([cx - r, cy - r, cx + r, cy + r], fill=(46, 184, 92, 255))
    return img.resize((size, size), Image.LANCZOS)


sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
images = [tile(s) for s in sizes]
ico = os.path.join(HERE, "..", "src", "TimeCapsuleDrive", "app.ico")
images[-1].save(ico, format="ICO", append_images=images[:-1], sizes=[(s, s) for s in sizes])
images[-1].save(os.path.join(HERE, "icon.png"))

# Contact sheet for checking every size by eye.
sheet = Image.new("RGBA", (sum(sizes) + 12 * (len(sizes) + 1), 256 + 24), (252, 252, 251, 255))
x = 12
for im in images:
    sheet.alpha_composite(im, (x, 12))
    x += im.width + 12
sheet.save(os.path.join(HERE, "..", "research", "icon-sheet.png"))
print(os.path.normpath(ico), os.path.getsize(ico))
