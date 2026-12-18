#!/usr/bin/env python3
"""v2.3 blue theme assets.
- scene-base-blue.png: exact accepted base scene, warm orange hues rotated
  to cyan/blue (layout/cards/platform/pill/reflections unchanged).
- core-blue.png: the user's blue J.A.R.V.I.S MARK II core, square crop,
  circular alpha mask + luminance alpha so black square edges vanish.
"""
import colorsys, os
import numpy as np
from PIL import Image, ImageFilter

ROOT = os.path.dirname(os.path.abspath(__file__))
ASSETS = os.path.join(ROOT, "src/Jarvis.App/Assets")
CORE_SRC = os.path.expanduser("~/workspace/user/media_library/image/image-53d9b737.png")

def blue_base():
    im = Image.open(os.path.join(ASSETS, "scene-base.png")).convert("RGB")
    a = np.asarray(im).astype(np.float32) / 255.0
    # vectorised HSV via matplotlib-free conversion
    mx = a.max(axis=2); mn = a.min(axis=2); d = mx - mn
    hue = np.zeros_like(mx)
    m = d > 1e-6
    r, g, b = a[...,0], a[...,1], a[...,2]
    idx = m & (mx == r); hue[idx] = ((g - b)[idx] / d[idx]) % 6
    idx = m & (mx == g); hue[idx] = (b - r)[idx] / d[idx] + 2
    idx = m & (mx == b); hue[idx] = (r - g)[idx] / d[idx] + 4
    hue *= 60.0
    sat = np.where(mx > 0, d / np.maximum(mx, 1e-6), 0)
    val = mx
    # warm pixels (orange/red/gold): rotate hue +188deg -> cyan/blue.
    warm = ((hue < 75) | (hue > 325)) & (sat > 0.10)
    strength = np.clip((sat - 0.045) / 0.10, 0, 1) * warm  # full shift, no green midway
    hue2 = (hue + 188.0 * strength) % 360.0
    sat2 = np.clip(sat * (1 + 0.18 * strength), 0, 1)
    # HSV->RGB vectorised
    h = hue2 / 60.0; i = np.floor(h).astype(int) % 6; f = h - np.floor(h)
    p = val * (1 - sat2); q = val * (1 - sat2 * f); t = val * (1 - sat2 * (1 - f))
    out = np.zeros_like(a)
    conds = [i == 0, i == 1, i == 2, i == 3, i == 4, i == 5]
    vals = [(val, t, p), (q, val, p), (p, val, t), (p, q, val), (t, p, val), (val, p, q)]
    for c, (rr, gg, bb) in zip(conds, vals):
        out[...,0] = np.where(c, rr, out[...,0])
        out[...,1] = np.where(c, gg, out[...,1])
        out[...,2] = np.where(c, bb, out[...,2])
    # cool the near-neutral dark room slightly blue (shadows only)
    shadow = np.clip(1 - val * 2.2, 0, 1) * 0.35
    out[...,0] *= (1 - 0.25 * shadow)
    out[...,2] = np.clip(out[...,2] + 0.05 * shadow * val, 0, 1)
    res = Image.fromarray((np.clip(out, 0, 1) * 255).astype(np.uint8))
    res.save(os.path.join(ASSETS, "scene-base-blue.png"), optimize=True)
    print("scene-base-blue.png", res.size)
    return res

def blue_core():
    im = Image.open(CORE_SRC).convert("RGB")  # 1024x700, centre ~(512,350)
    # square crop around centre; outer faint ring radius ~345
    crop = im.crop((512 - 350, 0, 512 + 350, 700)).resize((900, 900), Image.LANCZOS)
    a = np.asarray(crop).astype(np.float32)
    lum = a.sum(axis=2) / 3.0
    yy, xx = np.mgrid[0:900, 0:900]
    dist = np.sqrt((xx - 450) ** 2 + (yy - 450) ** 2)
    # circular mask, feathered edge (no black square corners)
    mask = np.clip((446 - dist) / 26.0, 0, 1)
    # luminance alpha: pure black inside circle becomes transparent,
    # bright rings/text/disc stay. Floor keeps faint dotted texture.
    la = np.clip((lum - 9) / 62.0, 0, 1) ** 0.72
    alpha = mask * np.maximum(la, 0.10 * mask * np.clip(lum / 28.0, 0, 1))
    rgba = np.dstack([a, alpha * 255]).astype(np.uint8)
    res = Image.fromarray(rgba, "RGBA")
    res.save(os.path.join(ASSETS, "core-blue.png"), optimize=True)
    print("core-blue.png", res.size, "alpha>128 px", int((alpha > 0.5).sum()))
    return res

if __name__ == "__main__":
    blue_base(); blue_core()
