#!/usr/bin/env python3
"""v1.8.1 clean-up of scene-base.png inpaint artifacts (the user live shot):
- bright ghost-text specks at top inside MEMORY card
- dark blurred rectangle smudge inside Ask pill + below it
Method: feathered blend toward a strongly blurred copy, restricted to
small masks, so glass edges/mic/send/core are untouched.
Run once; keeps scene-base-v15.png backup next to the asset if absent.
"""
from PIL import Image, ImageDraw, ImageFilter
import os

P = os.path.join(os.path.dirname(__file__), "src/Jarvis.App/Assets/scene-base.png")
BAK = P.replace("scene-base.png", "scene-base-v15.png")
im = Image.open(P).convert("RGB")
if not os.path.exists(BAK):
    im.save(BAK)
blur = im.filter(ImageFilter.GaussianBlur(22))

mask = Image.new("L", im.size, 0)
d = ImageDraw.Draw(mask)
# MEMORY top specks (absolute px in 1920x1080 base)
d.ellipse([1600, 248, 1745, 300], fill=235)
# Ask pill interior smudge (avoid mic ~633 and send ~1293 circles)
d.ellipse([700, 914, 1230, 994], fill=200)
# smudge spill below pill
d.ellipse([730, 992, 1200, 1065], fill=170)
mask = mask.filter(ImageFilter.GaussianBlur(16))

out = Image.composite(blur, im, mask)
out.save(P)
print("cleaned", P, out.size)
