#!/usr/bin/env python3
"""Generate the Android launcher icon from the genuine upstream Wasabi artwork.

Source of truth: Contrib/Assets/WasabiLogo256.png of the pinned upstream commit
(WalletWasabi/WalletWasabi @ 0d5de0c8). Nothing is redrawn by hand; the glyph is extracted
from the upstream PNG, so the app icon is the project's own logo, not an imitation of it.

Produces, under src/Wasabi.Android/Resources/:
  mipmap-<density>/ic_launcher.png              legacy icon (Android < 8.0)
  mipmap-<density>/ic_launcher_round.png        legacy round icon
  mipmap-<density>/ic_launcher_foreground.png   adaptive foreground (API 26+, safe zone respected)
  mipmap-<density>/ic_launcher_monochrome.png   themed icon (API 33+)
  mipmap-anydpi-v26/ic_launcher{,_round}.xml    adaptive icon descriptors
  values/colors.xml                             background colour

Usage: make-launcher-icon.py <path to WasabiLogo256.png>
"""
import os
import sys

from PIL import Image, ImageDraw

DENSITIES = {"mdpi": 1.0, "hdpi": 1.5, "xhdpi": 2.0, "xxhdpi": 3.0, "xxxhdpi": 4.0}
LEGACY_DP = 48          # legacy launcher icon size
ADAPTIVE_DP = 108       # adaptive icon canvas
GLYPH_FRACTION = 0.58   # glyph size inside the canvas: stays inside the 66dp safe zone
ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src", "Wasabi.Android", "Resources")


def extract_glyph(src):
    """Return the upstream glyph on transparency (background and its anti-aliasing removed)."""
    img = src.convert("RGBA")
    w, h = img.size
    px = img.load()
    out = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    opx = out.load()
    for y in range(h):
        for x in range(w):
            r, g, b, a = px[x, y]
            if a == 0:
                continue
            spread = max(r, g, b) - min(r, g, b)
            lum = 0.299 * r + 0.587 * g + 0.114 * b
            if spread < 20 and lum < 140:      # background, or grey edge of the rounded square
                continue
            alpha = 255 if (lum > 200 or spread >= 20) else int(min(255, (lum - 140) * 4))
            if alpha <= 8:
                continue
            opx[x, y] = (r, g, b, alpha)
    return out.crop(out.getbbox())


def circle_mask(size):
    mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(mask).ellipse((0, 0, size - 1, size - 1), fill=255)
    return mask


def paste_centered(canvas, glyph, fraction):
    target = int(round(canvas.size[0] * fraction))
    gw, gh = glyph.size
    scale = min(target / gw, target / gh)
    size = (max(1, int(round(gw * scale))), max(1, int(round(gh * scale))))
    resized = glyph.resize(size, Image.LANCZOS)
    canvas.alpha_composite(resized, ((canvas.size[0] - size[0]) // 2, (canvas.size[1] - size[1]) // 2))
    return canvas


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    source = Image.open(sys.argv[1]).convert("RGBA")
    glyph = extract_glyph(source)
    bg = source.getpixel((source.size[0] // 2, 4))[:3]
    bg_hex = "#%02X%02X%02X" % bg

    for density, factor in DENSITIES.items():
        directory = os.path.join(ROOT, "mipmap-" + density)
        os.makedirs(directory, exist_ok=True)

        legacy_px = int(round(LEGACY_DP * factor))
        legacy = source.resize((legacy_px, legacy_px), Image.LANCZOS)
        legacy.save(os.path.join(directory, "ic_launcher.png"))
        legacy_round = legacy.copy()
        legacy_round.putalpha(circle_mask(legacy_px))
        legacy_round.save(os.path.join(directory, "ic_launcher_round.png"))

        adaptive_px = int(round(ADAPTIVE_DP * factor))
        paste_centered(Image.new("RGBA", (adaptive_px, adaptive_px), (0, 0, 0, 0)), glyph,
                       GLYPH_FRACTION).save(os.path.join(directory, "ic_launcher_foreground.png"))

        mono = Image.new("RGBA", glyph.size, (255, 255, 255, 0))
        mono.putalpha(glyph.getchannel("A"))
        paste_centered(Image.new("RGBA", (adaptive_px, adaptive_px), (0, 0, 0, 0)), mono,
                       GLYPH_FRACTION).save(os.path.join(directory, "ic_launcher_monochrome.png"))

    anydpi = os.path.join(ROOT, "mipmap-anydpi-v26")
    os.makedirs(anydpi, exist_ok=True)
    xml = """<?xml version="1.0" encoding="utf-8"?>
<!-- Adaptive icon: the upstream Wasabi glyph on the upstream background colour. -->
<adaptive-icon xmlns:android="http://schemas.android.com/apk/res/android">
    <background android:drawable="@color/ic_launcher_background" />
    <foreground android:drawable="@mipmap/ic_launcher_foreground" />
    <monochrome android:drawable="@mipmap/ic_launcher_monochrome" />
</adaptive-icon>
"""
    for name in ("ic_launcher", "ic_launcher_round"):
        with open(os.path.join(anydpi, name + ".xml"), "w", encoding="utf-8") as handle:
            handle.write(xml)

    values = os.path.join(ROOT, "values")
    os.makedirs(values, exist_ok=True)
    with open(os.path.join(values, "colors.xml"), "w", encoding="utf-8") as handle:
        handle.write('<?xml version="1.0" encoding="utf-8"?>\n'
                     '<resources>\n'
                     '    <!-- Sampled from the upstream logo background. -->\n'
                     '    <color name="ic_launcher_background">%s</color>\n'
                     '</resources>\n' % bg_hex)

    print("icon background", bg_hex)
    for density, factor in DENSITIES.items():
        print(" ", density, int(round(LEGACY_DP * factor)), "px legacy,",
              int(round(ADAPTIVE_DP * factor)), "px adaptive")


if __name__ == "__main__":
    main()
