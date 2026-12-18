#!/usr/bin/env python3
"""V5 (Jarvis New 1.5.0.0): EXACT BASE SCENE.
The user: "make it like this, you are the one who give me this design".
Research conclusion: vector/Win2D drawing cannot reach the photoreal
mockup; frosted-glass D3D11 (blur+SDF+refraction) is Milestone 5.
Method: the target design image itself is the full-screen base layer
(room/core/platform/cards glass/pill/chips/reflections pixel-match).
Only the baked sample TEXT is removed: bright text pixels inside inset
card polygons are diffusion-inpainted from surrounding glass, so glass
brightness/gradient/edges stay exact (no dark rectangles, no ghosts).
Live text + subtle animation are drawn over it in Scene.cs.
Target 1122x754 -> design 1920x1080 (x*1.711, y*1.432, same mapping
as v1.2 measured geometry)."""
from PIL import Image, ImageDraw, ImageFilter, ImageEnhance
import numpy as np, os

SRC = os.path.expanduser('~/workspace/jarvis-particle-design/target-design-photo.png')
OUT = os.path.expanduser('~/workspace/jarvis-new/src/Jarvis.App/Assets')
t = Image.open(SRC).convert('RGB')
W, H = t.size

# Card quads in target px (v1.2 measured bboxes + local corners)
quads = {
 'clock':  [(118,38),(268,82),(252,162),(92,132)],
 'agenda': [(58,282),(258,320),(268,478),(48,442)],
 'memory': [(898,198),(1094,180),(1090,356),(890,342)],
 'system': [(866,366),(1096,352),(1084,478),(856,460)],
}
def shrink(pts, f):
    cx = sum(p[0] for p in pts)/4; cy = sum(p[1] for p in pts)/4
    return [(cx+(x-cx)*(1-f), cy+(y-cy)*(1-f)) for x, y in pts]

# mask = bright pixels (text/icons/divider) inside inset card polygons
# + pill text band between mic and send circles. Per-card thresholds:
# agenda glass sheen is bright, so higher threshold there.
a = np.asarray(t).astype(np.int16)
lum = a.max(axis=2)
mask = np.zeros((H, W), bool)
thresh = {'clock': 45, 'agenda': 112, 'memory': 30, 'system': 48}
for name, pts in quads.items():
    r = Image.new('L', (W, H), 0)
    ImageDraw.Draw(r).polygon(shrink(pts, 0.018), fill=255)
    mask |= (np.asarray(r) > 0) & (lum > thresh[name])
r = Image.new('L', (W, H), 0)
ImageDraw.Draw(r).rectangle([390, 657, 736, 720], fill=255)
mask |= (np.asarray(r) > 0) & (lum > 68)
region = mask.copy()
m = mask.copy()
for _ in range(2):
    m = m | np.roll(m,1,0) | np.roll(m,-1,0) | np.roll(m,1,1) | np.roll(m,-1,1)
# keep dilation inside cards/pill band only
keep = Image.new('L', (W, H), 0); kd = ImageDraw.Draw(keep)
for pts in quads.values():
    kd.polygon(shrink(pts, 0.008), fill=255)
kd.rectangle([388, 652, 750, 728], fill=255)
mask = m & (np.asarray(keep) > 0)
print('text pixels masked:', int(mask.sum()))

# diffusion inpaint from surrounding glass (keeps local gradient)
img = np.asarray(t).astype(np.float32)
img[mask] = img[~mask].mean(axis=0)
for i in range(1100):
    avg = (np.roll(img,1,0)+np.roll(img,-1,0)+np.roll(img,1,1)+np.roll(img,-1,1))/4
    img[mask] = avg[mask]
base = Image.fromarray(np.clip(img, 0, 255).astype(np.uint8))

# upscale to design space + gentle enhance (no brightness/gamma shift:
# base must stay pixel-close to the design the user was given)
base = base.resize((1920, 1080), Image.LANCZOS)
base = base.filter(ImageFilter.UnsharpMask(radius=2.2, percent=42, threshold=2))
base = ImageEnhance.Contrast(base).enhance(1.02)
base = ImageEnhance.Color(base).enhance(1.03)
base.save(f'{OUT}/scene-base.png')
print('scene-base', base.size)

# diff check vs stretched target: only text areas should differ
tgt = t.resize((1920, 1080), Image.LANCZOS)
d = np.abs(np.asarray(base).astype(np.int16) - np.asarray(tgt).astype(np.int16)).mean(axis=2)
print(f'diff mean={d.mean():.2f} p95={np.percentile(d,95):.1f} frac>25={(d>25).mean()*100:.2f}%')
