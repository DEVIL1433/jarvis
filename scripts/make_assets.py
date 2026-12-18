#!/usr/bin/env python3
"""Derive cinematic scene layers from the user's locked target mockup.
Layers (1920x1080 design space):
 scene-bg.png  room+floor, cards/core/pill/platform painted out
 platform.png  glass disc + blocks (RGBA, feathered)
 core-layer.png photoreal core texture (RGBA radial feather)
 card-*.png    photoreal glass card textures (RGBA)
 chip.png      orbiting chip texture
 pill.png      ask pill texture
Live text/animation is drawn over these in Scene.cs."""
from PIL import Image, ImageDraw, ImageFilter, ImageEnhance
import numpy as np, os

SRC = os.path.expanduser('~/workspace/jarvis-particle-design/target-design-photo.png')
OUT = os.path.expanduser('~/workspace/jarvis-new/src/Jarvis.App/Assets')
os.makedirs(OUT, exist_ok=True)
t = Image.open(SRC).convert('RGB')          # 1122x754
W, H = 1920, 1080
S = W / t.width                              # 1.711

def scaled(box):
    """crop in target coords -> image at design scale"""
    c = t.crop(box)
    return c.resize((round(c.width*S), round(c.height*S)), Image.LANCZOS)

def feather_alpha(img, mask):
    img = img.convert('RGBA'); img.putalpha(mask); return img

def radial_mask(w, h, inner=0.72, outer=1.0):
    y, x = np.mgrid[0:h, 0:w]
    d = np.sqrt(((x-w/2)/(w/2))**2 + ((y-h/2)/(h/2))**2)
    a = np.clip((outer-d)/(outer-inner), 0, 1)**1.5 * 255
    return Image.fromarray(a.astype(np.uint8))

def poly_mask(w, h, pts, blur=3):
    m = Image.new('L', (w, h), 0)
    ImageDraw.Draw(m).polygon(pts, fill=255)
    return m.filter(ImageFilter.GaussianBlur(blur))

# ---------- background room/floor ----------
# uniform scale, crop vertical band that keeps floor; then paint out
# cards/core/pill/platform with dark feathered patches sampled from room.
big = t.resize((W, round(t.height*S)), Image.LANCZOS)   # 1920x1290
crop = big.crop((0, 95, W, 95+H))
# room base: heavily blurred/darkened target for depth, ghosts become soft glow
soft = ImageEnhance.Brightness(crop.filter(ImageFilter.GaussianBlur(26))).enhance(0.5)
bg = Image.blend(Image.new('RGB', (W,H), (5,5,7)), soft, 0.72)

def paint_out(img, box, color, blur=42):
    x0,y0,x1,y1 = box
    x0,y0 = max(0,x0), max(0,y0); x1,y1 = min(img.width,x1), min(img.height,y1)
    patch = Image.new('RGB', (x1-x0, y1-y0), color)
    arr = np.asarray(patch).astype(np.int16)
    grad = np.linspace(10, -8, y1-y0)[:, None, None]
    noise = np.random.default_rng(3).normal(0, 2.5, arr.shape)
    patch = Image.fromarray(np.clip(arr+grad+noise,0,255).astype(np.uint8))
    # mask fills whole box, feathered by blur (edges fade outside box via paste offset)
    pad = blur*2
    mask = Image.new('L', (x1-x0+pad*2, y1-y0+pad*2), 0)
    ImageDraw.Draw(mask).rectangle([pad,pad,pad+x1-x0,pad+y1-y0], fill=255)
    mask = mask.filter(ImageFilter.GaussianBlur(blur))
    big_patch = Image.new('RGB', mask.size, color)
    big_patch.paste(patch, (pad,pad))
    img.paste(big_patch, (x0-pad, y0-pad), mask)
    return img

# design-space regions (cards, core, platform, pill) in bg crop coords
# bg crop offset: design y = target_y*S - 95
def dy(ty): return round(ty*S-95)
def dx(tx): return round(tx*S)
# upper ghosts are soft glow only (blurred base); sharp layers cover them
# restore floor grid/reflection corners from original bottom strip, feathered top
floor = big.crop((0, 95+700, W, 95+H))
fmask = Image.new('L', (W, H-700), 0)
ImageDraw.Draw(fmask).rectangle([0,60,W,H-700], fill=255)
fmask = fmask.filter(ImageFilter.GaussianBlur(36))
# paint platform/pill ghosts out of floor strip first
floor = paint_out(floor, (300,0,1620,300), (10,8,7), blur=42)
floor = paint_out(floor, (480,215,1440,380), (7,6,6), blur=36)
bg.paste(floor, (0,700), fmask)
bg = bg.filter(ImageFilter.GaussianBlur(0.6))
bg.save(f'{OUT}/scene-bg.png')

# ---------- platform ----------
plat = scaled((185, 500, 940, 665))          # disc + glass blocks
# alpha: keep blocks (top) + ellipse disc
w,h = plat.size
y,x = np.mgrid[0:h,0:w]
ellipse = ((x-w/2)/(w*0.495))**2 + ((y-h*0.62)/(h*0.40))**2
a = np.clip((1.0-ellipse)/0.06,0,1)
blocks = (y < h*0.34) & (x > w*0.06) & (x < w*0.94)
a = np.maximum(a, blocks*np.clip((h*0.34-y)/18,0,1))
a *= np.clip(y/64,0,1)                      # feather top edge (no seam)
a *= np.clip(np.minimum(x, w-x)/40,0,1)     # feather sides
# fade very dark pixels at edges
lum = np.asarray(plat).max(axis=2)/255.0
a = a*np.clip(lum*2.2,0.25,1)
feather_alpha(plat, Image.fromarray((a*255).astype(np.uint8))).save(f'{OUT}/platform.png')

# ---------- core ----------
core = scaled((360, 105, 775, 520))          # core disc + inner rings
core = feather_alpha(core, radial_mask(core.width, core.height, 0.80, 0.99))
core.save(f'{OUT}/core-layer.png')

# ---------- cards (photoreal glass textures) ----------
cards = {
 'card-clock':  ((88,32,278,168),  [(28,4),(186,26),(168,132),(4,112)]),
 'card-agenda': ((42,272,278,492), [(26,6),(232,34),(214,216),(4,192)]),
 'card-memory': ((882,172,1098,362),[(14,22),(214,4),(210,184),(6,166)]),
 'card-system': ((848,348,1098,492),[(18,14),(248,2),(242,126),(4,114)]),
}
for name,(box,pts) in cards.items():
    c = scaled(box)
    pts_s = [(round(px*S), round(py*S)) for px,py in pts]
    feather_alpha(c, poly_mask(c.width, c.height, pts_s, 2)).save(f'{OUT}/{name}.png')

# ---------- chip ----------
chip = scaled((543,498,592,536))
feather_alpha(chip, poly_mask(chip.width, chip.height,
    [(6,6),(chip.width-4,2),(chip.width-2,chip.height-6),(2,chip.height-2)],2)).save(f'{OUT}/chip.png')

# ---------- pill ----------
pill = scaled((332,656,792,728))
feather_alpha(pill, poly_mask(pill.width, pill.height,
    [(40,6),(pill.width-40,6),(pill.width-6,pill.height//2),(pill.width-40,pill.height-6),(40,pill.height-6),(6,pill.height//2)],3)).save(f'{OUT}/pill.png')

for f in sorted(os.listdir(OUT)):
    p=os.path.join(OUT,f); print(f, os.path.getsize(p))

# --- v2: paint sample text out of card textures (keep glass frame/glow),
#         chip alpha from luminance (no black shards) ---
from PIL import ImageDraw as _D
for name in ['card-clock','card-agenda','card-memory','card-system']:
    im = Image.open(f'{OUT}/{name}.png').convert('RGBA')
    w,h = im.size
    inner = Image.new('RGBA',(w,h),(0,0,0,0))
    d=_D.Draw(inner)
    m=13
    d.rounded_rectangle([m,m,w-m,h-m],10,fill=(15,14,16,255))
    for i in range(1,6): d.line([w*i/6,m,w*i/6-6,h-m],fill=(255,220,190,14),width=1)
    for i in range(1,5): d.line([m,h*i/5,w-m,h*i/5+3],fill=(255,220,190,11),width=1)
    inner=inner.filter(ImageFilter.GaussianBlur(3))
    im.alpha_composite(inner)
    im.save(f'{OUT}/{name}.png')
chip = Image.open(f'{OUT}/chip.png').convert('RGBA')
arr=np.asarray(chip).astype(np.float32)
lum=arr[:,:,:3].max(axis=2)/255.0
arr[:,:,3]=np.clip((lum-0.10)*3.2,0,1)*255
Image.fromarray(arr.astype(np.uint8)).save(f'{OUT}/chip.png')
print('v2 card/chip cleanup done')
# pill: paint baked text out, keep mic/send circles + glow frame
pill = Image.open(f'{OUT}/pill.png').convert('RGBA')
d=_D.Draw(pill)
d.rounded_rectangle([118,3,pill.width-118,pill.height-10],34,fill=(20,18,16,255))
pill=pill.filter(ImageFilter.GaussianBlur(1.2))
pill.save(f'{OUT}/pill.png')
print('pill cleanup done')
# bg: fully paint pill ghost/reflection area (pill layer drawn over it)
bg2 = Image.open(f'{OUT}/scene-bg.png').convert('RGB')
bg2 = paint_out(bg2, (520,895,1400,1045), (8,7,7), blur=24)
bg2.save(f'{OUT}/scene-bg.png')
print('bg pill ghost painted')
