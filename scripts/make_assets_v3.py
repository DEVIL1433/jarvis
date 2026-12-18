#!/usr/bin/env python3
"""V3: brighter glass card/pill/chip assets from target.
Text is removed by diffusion inpainting (mask = bright pixels in interior),
preserving glass gradient, sheen and glowing edges. No dark cover paint."""
from PIL import Image, ImageDraw, ImageFilter, ImageEnhance
import numpy as np, os

SRC = os.path.expanduser('~/workspace/jarvis-particle-design/target-design-photo.png')
OUT = os.path.expanduser('~/workspace/jarvis-new/src/Jarvis.App/Assets')
t = Image.open(SRC).convert('RGB')
S = 1920 / t.width  # 1.711 horizontal design scale

def scaled(box):
    c = t.crop(box)
    return c.resize((round(c.width*S), round(c.height*S*0.84)), Image.LANCZOS)

def dilate(mask, it=2):
    m = mask.copy()
    for _ in range(it):
        m = m | np.roll(m,1,0) | np.roll(m,-1,0) | np.roll(m,1,1) | np.roll(m,-1,1)
    return m

def inpaint(img, mask, iters=260):
    """Laplace diffusion fill of masked pixels."""
    a = np.asarray(img).astype(np.float32)
    m = mask
    # init masked with mean of unmasked
    a[m] = a[~m].mean(axis=0)
    for _ in range(iters):
        avg = (np.roll(a,1,0)+np.roll(a,-1,0)+np.roll(a,1,1)+np.roll(a,-1,1))/4
        a[m] = avg[m]
    return Image.fromarray(np.clip(a,0,255).astype(np.uint8))

def clean_text(img, border=16, thresh=78):
    """Mask bright interior pixels (text/icons), inpaint, keep glass."""
    a = np.asarray(img).astype(np.int16)
    lum = a.max(axis=2)
    mask = lum > thresh
    mask[:border,:]=False; mask[-border:,:]=False; mask[:,:border]=False; mask[:,-border:]=False
    mask = dilate(mask, 2)
    out = inpaint(img, mask)
    # restore original edge band (glowing frame) exactly
    out = np.array(out); orig = np.asarray(img)
    out[:border,:,:]=orig[:border,:,:]; out[-border:,:,:]=orig[-border:,:,:]
    out[:,:border,:]=orig[:,:border,:]; out[:,-border:,:]=orig[:,-border:,:]
    return Image.fromarray(out)

def poly_alpha(img, pts, blur=2):
    img = img.convert('RGBA')
    m = Image.new('L', img.size, 0)
    ImageDraw.Draw(m).polygon(pts, fill=255)
    img.putalpha(m.filter(ImageFilter.GaussianBlur(blur)))
    return img

def brighten(img, f=1.22, color=1.12):
    img = ImageEnhance.Brightness(img).enhance(f)
    img = ImageEnhance.Color(img).enhance(color)
    return img

cards = {
 'card-clock':  ((88,32,278,168),  [(30,2),(188,24),(170,134),(2,114)]),
 'card-agenda': ((42,272,278,492), [(26,4),(234,32),(216,218),(2,194)]),
 'card-memory': ((882,172,1098,362),[(14,20),(216,2),(212,188),(4,168)]),
 'card-system': ((848,348,1098,492),[(18,12),(250,0),(244,130),(2,118)]),
}
for name,(box,pts) in cards.items():
    c = scaled(box)
    c = clean_text(c, border=15, thresh=72)
    c = brighten(c, 1.14, 1.10)
    # diagonal sheen band for glass highlight
    sheen = Image.new('RGBA', c.size, (0,0,0,0))
    d = ImageDraw.Draw(sheen)
    w,h = c.size
    d.polygon([(w*0.08,0),(w*0.42,0),(w*0.18,h),(0,h*0.72)], fill=(255,225,190,3))
    d.polygon([(w*0.55,0),(w*0.72,0),(w*0.5,h),(w*0.38,h)], fill=(210,225,255,2))
    sheen = sheen.filter(ImageFilter.GaussianBlur(9))
    c = Image.alpha_composite(c.convert('RGBA'), sheen).convert('RGB')
    pts_s = [(round(px*S), round(py*S*0.84)) for px,py in pts]
    poly_alpha(c, pts_s, 2).save(f'{OUT}/{name}.png')
    print(name, c.size)

# pill: inpaint only text zone, keep translucent gradient + circles
pill = scaled((332,660,792,722))
a = np.asarray(pill).astype(np.int16)
mask = np.zeros(a.shape[:2], bool)
# text zone in scaled coords approx x 95..610, y 28..78 ; bright pixels there
sub = a[2:64, 100:520].max(axis=2) > 88
mask[2:64, 100:520] = sub
mask = dilate(mask, 2)
pill = inpaint(pill, mask, 200)
# clone clean glass strip (x 545..625) over text zone, feathered
_arr = np.array(pill).astype(np.float32)
_strip = _arr[:, 545:625].mean(axis=1, keepdims=True)
_zone = np.repeat(_strip, 430, axis=1)
_fade = np.clip(np.minimum(np.arange(430), 430-np.arange(430))/36, 0, 1)[None,:,None]
_arr[:, 98:528] = _arr[:, 98:528]*(1-_fade) + _zone*_fade
pill = Image.fromarray(np.clip(_arr,0,255).astype(np.uint8))
pill = brighten(pill, 1.18, 1.1)
w,h = pill.size
pill = poly_alpha(pill, [(42,4),(w-42,4),(w-4,h//2),(w-42,h-4),(42,h-4),(4,h//2)], 3)
pill.save(f'{OUT}/pill.png'); print('pill', pill.size)

# chips: several photoreal crops from target, alpha from polygon+luminance
chip_boxes = [(302,122,350,170),(452,134,500,178),(650,140,700,190),
              (728,298,772,356),(698,428,756,482),(172,308,222,356),
              (398,476,452,524),(538,490,596,542)]
for i,box in enumerate(chip_boxes,1):
    c = t.crop(box)
    c = c.resize((round(c.width*S*0.82), round(c.height*S*0.82)), Image.LANCZOS)
    c = brighten(c, 1.45, 1.35)
    arr = np.asarray(c).astype(np.float32)
    lum = arr.max(axis=2)/255.0
    red = arr[:,:,0]/255.0; alpha = np.clip(np.maximum((red-0.04)*2.2,(lum-0.30)*2.0),0,1)
    # feather border
    yy,xx = np.mgrid[0:c.height,0:c.width]
    edge = np.clip(np.minimum(np.minimum(xx,c.width-xx),np.minimum(yy,c.height-yy))/5,0,1)
    rgba = np.dstack([arr, alpha*edge*255]).astype(np.uint8)
    Image.fromarray(rgba).save(f'{OUT}/chip{i}.png')
    print(f'chip{i}', c.size)
# chip.png = best single (compat)
Image.open(f'{OUT}/chip8.png').save(f'{OUT}/chip.png')
print('v3 assets done')

# bg pill ghost v3: dark gradient over baked pill/text ghost above live pill
bg = Image.open(f'{OUT}/scene-bg.png').convert('RGB')
arr = np.array(bg).astype(np.float32)
for yy in range(898, 952):
    f = np.clip((yy-898)/22,0,1) * np.clip((952-yy)/14,0,1)
    arr[yy, 545:1375] = arr[yy, 545:1375]*(1-f*0.94) + np.array([7,6,6])*f*0.94
Image.fromarray(np.clip(arr,0,255).astype(np.uint8)).save(f'{OUT}/scene-bg.png')
print('bg pill ghost v3 painted')
