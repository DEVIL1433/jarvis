#!/usr/bin/env python3
"""Premium Jarvis blue-core icon from the user's blue core reference.
Master 1024: dark navy rounded square, his exact core (tight crop) in a
glowing cyan ring. Small sizes use a tighter crop + stronger contrast so
16px still reads as a blue core. Output multi-size ICO 16..256."""
from PIL import Image, ImageDraw, ImageFilter, ImageEnhance
import os

SRC = os.path.expanduser("~/workspace/user/media_library/image/image-53d9b737.png")
OUT_ICO = os.path.expanduser("~/workspace/jarvis-new/src/Jarvis.App/Assets/jarvis.ico")
OUT_PNG = os.path.expanduser("~/workspace/jarvis-new/icon-1024.png")
PREVIEW = os.path.expanduser("~/workspace/jarvis-new/icon-preview.png")
SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]

src = Image.open(SRC).convert("RGB")  # 1024x700, core centre ~(510,350)

def core_crop(half):
    cx, cy = 510, 350
    box = (cx - half, cy - half, cx + half, cy + half)
    return src.crop(box)

def render(size, tight=False):
    S = 1024
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    # dark navy rounded-square tile with subtle vertical gradient
    tile = Image.new("RGBA", (S, S))
    td = ImageDraw.Draw(tile)
    for y in range(S):
        t = y / S
        td.line([(0, y), (S, y)], fill=(int(4 + 6 * t), int(14 + 18 * t), int(34 + 40 * t), 255))
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle([8, 8, S - 8, S - 8], radius=210, fill=255)
    img.paste(tile, (0, 0), mask)
    # cyan edge glow
    glow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.rounded_rectangle([14, 14, S - 14, S - 14], radius=200, outline=(0, 200, 255, 200), width=10)
    img.alpha_composite(glow.filter(ImageFilter.GaussianBlur(14)))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle([14, 14, S - 14, S - 14], radius=200, outline=(80, 220, 255, 255), width=6)
    # his exact core, circular mask, fills most of tile
    half = 175 if tight else 215
    core = core_crop(half).resize((S - 90, S - 90), Image.LANCZOS)
    core = ImageEnhance.Color(core).enhance(1.25)
    core = ImageEnhance.Contrast(core).enhance(1.12)
    core = ImageEnhance.Brightness(core).enhance(1.08)
    cmask = Image.new("L", core.size, 0)
    ImageDraw.Draw(cmask).ellipse([0, 0, core.size[0], core.size[1]], fill=255)
    cmask = cmask.filter(ImageFilter.GaussianBlur(3))
    img.paste(core, (45, 45), cmask)
    # bright inner ring over core edge
    d = ImageDraw.Draw(img)
    d.ellipse([45, 45, S - 45, S - 45], outline=(120, 235, 255, 220), width=7)
    return img.resize((size, size), Image.LANCZOS)

master = render(1024)
master.save(OUT_PNG)
icons = [render(s, tight=(s <= 48)) for s in SIZES]
icons[-1].save(OUT_ICO, format="ICO", sizes=[(s, s) for s in SIZES],
               append_images=icons[:-1])
print("ico", OUT_ICO, os.path.getsize(OUT_ICO), "sizes", SIZES)

# preview sheet: sizes on dark + light, labelled by scale
sheet = Image.new("RGB", (1180, 560), (18, 22, 32))
sd = ImageDraw.Draw(sheet)
x = 30
for s in [256, 128, 64, 48, 32, 24, 16]:
    ic = render(s, tight=(s <= 48))
    sheet.paste(ic, (x, 40), ic)
    sd.text((x, 40 + s + 8), f"{s}px", fill=(200, 230, 255))
    x += s + 36
sheet.paste(master.resize((256, 256), Image.LANCZOS), (30, 290),
            master.resize((256, 256), Image.LANCZOS))
sd.text((310, 400), "Jarvis New icon v3.2.1 - blue core, dark tile, cyan ring",
        fill=(200, 230, 255))
sheet.save(PREVIEW)
print("preview", PREVIEW)
