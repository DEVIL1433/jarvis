#!/usr/bin/env python3
"""V4 (Jarvis New 1.2.0.0): exact-geometry bright glass assets from target.
Target 1122x754 -> design 1920x1080: x*1.711, y*1.432.
Measured target geometry (target px -> design px):
 clock  bbox (88,32)-(278,168)   -> (150,46) 325x195
 agenda bbox (42,272)-(278,492)  -> (72,390) 404x315
 memory bbox (882,172)-(1098,362)-> (1509,246) 370x272
 system bbox (848,348)-(1098,492)-> (1451,498) 428x206
 core   crop (360,105)-(775,520) centre (567,312)->(970,447), 710x594
 platform crop (185,478)-(940,640) -> (316,685) 1292x232, disc centre ~(967,810)
 pill   bbox (332,656)-(792,728) -> (568,940) 787x103, mic centre (633,990)
 chips  ~46x46 target -> ~79x66 design
Cards: sample text diffusion-inpainted out, then gamma-lifted bright
translucent glass + warm sheen + baked glowing edge. No dark covers."""
from PIL import Image, ImageDraw, ImageFilter, ImageEnhance
import numpy as np, os

SRC = os.path.expanduser('~/workspace/jarvis-particle-design/target-design-photo.png')
OUT = os.path.expanduser('~/workspace/jarvis-new/src/Jarvis.App/Assets')
t = Image.open(SRC).convert('RGB')
SX, SY = 1920/t.width, 1080/t.height

def scaled(box):
    c = t.crop(box)
    return c.resize((round(c.width*SX), round(c.height*SY)), Image.LANCZOS)

def dilate(mask, it=2):
    m = mask.copy()
    for _ in range(it):
        m = m | np.roll(m,1,0) | np.roll(m,-1,0) | np.roll(m,1,1) | np.roll(m,-1,1)
    return m

def inpaint(img, mask, iters=280):
    a = np.asarray(img).astype(np.float32); m = mask
    a[m] = a[~m].mean(axis=0)
    for _ in range(iters):
        avg = (np.roll(a,1,0)+np.roll(a,-1,0)+np.roll(a,1,1)+np.roll(a,-1,1))/4
        a[m] = avg[m]
    return Image.fromarray(np.clip(a,0,255).astype(np.uint8))

def clean_text(img, border=15, thresh=70):
    a = np.asarray(img).astype(np.int16); lum = a.max(axis=2)
    mask = lum > thresh
    mask[:border,:]=False; mask[-border:,:]=False; mask[:,:border]=False; mask[:,-border:]=False
    out = np.array(inpaint(img, dilate(mask,2))); orig = np.asarray(img)
    out[:border]=orig[:border]; out[-border:]=orig[-border:]
    out[:,:border]=orig[:,:border]; out[:,-border:]=orig[:,-border:]
    return Image.fromarray(out)

def gamma_lift(img, gamma=0.58, gain=1.06, warm=14):
    a = np.asarray(img).astype(np.float32)/255.0
    a = np.clip(a**gamma*gain, 0, 1)*255
    a[:,:,0] = np.clip(a[:,:,0]+warm,0,255); a[:,:,1] = np.clip(a[:,:,1]+warm*0.45,0,255)
    return Image.fromarray(a.astype(np.uint8))

def poly_alpha(img, pts, blur=2):
    img = img.convert('RGBA'); m = Image.new('L', img.size, 0)
    ImageDraw.Draw(m).polygon(pts, fill=255)
    img.putalpha(m.filter(ImageFilter.GaussianBlur(blur))); return img

def glass_finish(c, pts_s):
    """warm translucent gradient + diagonal sheen + glowing edge, baked."""
    w,h = c.size
    grad = np.zeros((h,w,4), np.float32)
    yy,xx = np.mgrid[0:h,0:w]
    f = 1-(xx/w*0.55+yy/h*0.45)
    grad[:,:,0]=255; grad[:,:,1]=178; grad[:,:,2]=105; grad[:,:,3]=f*12
    c = Image.alpha_composite(c.convert('RGBA'), Image.fromarray(grad.astype(np.uint8)))
    sheen = Image.new('RGBA',(w,h),(0,0,0,0)); d=ImageDraw.Draw(sheen)
    d.polygon([(w*0.06,0),(w*0.44,0),(w*0.20,h),(0,h*0.74)], fill=(255,232,200,9))
    d.polygon([(w*0.58,0),(w*0.76,0),(w*0.54,h),(w*0.40,h)], fill=(215,230,255,10))
    c = Image.alpha_composite(c, sheen.filter(ImageFilter.GaussianBlur(10)))
    edge = Image.new('RGBA',(w,h),(0,0,0,0)); d=ImageDraw.Draw(edge)
    d.line(pts_s+[pts_s[0]], fill=(255,190,115,255), width=6, joint='curve')
    c = Image.alpha_composite(c, edge.filter(ImageFilter.GaussianBlur(3.5)))
    d=ImageDraw.Draw(c); d.line(pts_s+[pts_s[0]], fill=(255,224,178,255), width=2, joint='curve')
    return c

# ---------- background: exact room/floor, elements painted out ----------
bg = t.resize((1920,1080), Image.LANCZOS)
soft = ImageEnhance.Brightness(bg.filter(ImageFilter.GaussianBlur(55))).enhance(0.58)
mask = Image.new('L',(1920,1080),0)
ImageDraw.Draw(mask).ellipse([970-505,447-362,970+505,447+362],fill=255)
mask = mask.filter(ImageFilter.GaussianBlur(72))
bg.paste(soft,(0,0),mask)
for box in [(135,30,490,255),(55,380,490,720),(1490,230,1890,535),(1380,490,1890,720),(550,925,1380,1055)]:
    x0,y0,x1,y1=box; m=Image.new('L',(1920,1080),0)
    ImageDraw.Draw(m).rectangle(box,fill=255); m=m.filter(ImageFilter.GaussianBlur(30))
    dark=Image.new('RGB',(1920,1080),(9,8,9))
    bg.paste(dark,(0,0),m)
bg = ImageEnhance.Brightness(bg).enhance(1.06)
bg = ImageEnhance.Color(bg).enhance(1.08)
bg.save(f'{OUT}/scene-bg.png'); print('bg', bg.size)

# ---------- platform ----------
plat = scaled((185,478,940,640)); w,h = plat.size
y,x = np.mgrid[0:h,0:w]
ellipse = ((x-w/2)/(w*0.495))**2 + ((y-h*0.66)/(h*0.36))**2
a = np.clip((1.0-ellipse)/0.05,0,1)
blocks = (y < h*0.30) & (x > w*0.07) & (x < w*0.93)
a = np.maximum(a, blocks*np.clip((h*0.30-y)/14,0,1))
a *= np.clip(y/40,0,1); a *= np.clip(np.minimum(x,w-x)/36,0,1)
lum = np.asarray(plat).max(axis=2)/255.0
a = a*np.clip(lum*2.4,0.30,1)
plat = gamma_lift(plat, 0.84, 1.06, 8).convert('RGBA')
plat.putalpha(Image.fromarray((a*255).astype(np.uint8)))
plat.save(f'{OUT}/platform.png'); print('platform', plat.size)

# ---------- core ----------
core = scaled((360,105,775,520)); w,h = core.size
y,x = np.mgrid[0:h,0:w]
d = np.sqrt(((x-w/2)/(w/2))**2+((y-h/2)/(h/2))**2)
alpha = np.clip((0.99-d)/0.19,0,1)**1.5*255
core = ImageEnhance.Brightness(core).enhance(1.10).convert('RGBA')
core.putalpha(Image.fromarray(alpha.astype(np.uint8)))
core.save(f'{OUT}/core-layer.png'); print('core', core.size)

# ---------- cards ----------
cards = {
 'card-clock':  ((88,32,278,168),  [(30,6),(180,50),(164,130),(4,100)]),
 'card-agenda': ((42,272,278,492), [(16,10),(216,48),(226,206),(6,170)]),
 'card-memory': ((882,172,1098,362),[(16,26),(212,8),(208,184),(8,170)]),
 'card-system': ((848,348,1098,492),[(18,18),(248,4),(236,130),(8,112)]),
}
for name,(box,pts) in cards.items():
    c = gamma_lift(clean_text(scaled(box)), 1.08, 0.98, 6)
    pts_s = [(round(px*SX), round(py*SY)) for px,py in pts]
    c = glass_finish(c, pts_s)
    poly_alpha(c, pts_s, 2).save(f'{OUT}/{name}.png'); print(name, c.size)

# ---------- pill ----------
pill = scaled((332,656,792,728))
a = np.asarray(pill).astype(np.int16); mask = np.zeros(a.shape[:2], bool)
mask[2:76,100:540] = a[2:76,100:540].max(axis=2) > 75
pill = inpaint(pill, dilate(mask,2), 220)
_a=np.asarray(pill).astype(np.float32); _orig=_a.copy()
_col=np.median(np.concatenate([_a[:,120:150],_a[:,630:660]],axis=1),axis=1)
_a[:,105:680]=_col[:,None,:]
_yy,_xx=np.mgrid[0:_a.shape[0],0:_a.shape[1]]
_keep=((_xx-66)**2+(_yy-46)**2<52**2)|((_xx-722)**2+(_yy-46)**2<52**2)
_a[_keep]=_orig[_keep]
_im=Image.fromarray(np.clip(_a,0,255).astype(np.uint8))
_blur=_im.filter(ImageFilter.GaussianBlur(7)); _b=np.asarray(_blur).astype(np.float32)
_a2=np.asarray(_im).astype(np.float32); _a2[:,105:680]=_b[:,105:680]; _a2[_keep]=_orig[_keep]
pill=gamma_lift(Image.fromarray(np.clip(_a2,0,255).astype(np.uint8)),0.92,1.05,7)
w,h = pill.size
pill = pill.convert('RGBA')
edge = Image.new('RGBA',(w,h),(0,0,0,0)); d=ImageDraw.Draw(edge)
d.rounded_rectangle([5,5,w-6,90],42,outline=(255,205,150,235),width=4)
pill = Image.alpha_composite(pill, edge.filter(ImageFilter.GaussianBlur(2)))
d=ImageDraw.Draw(pill); d.rounded_rectangle([5,5,w-6,90],42,outline=(255,228,190,255),width=2)
mask = Image.new('L',(w,h),0); ImageDraw.Draw(mask).rounded_rectangle([3,3,w-4,92],44,fill=255)
pill.putalpha(mask.filter(ImageFilter.GaussianBlur(2)))
pill.save(f'{OUT}/pill.png'); print('pill', pill.size)

# ---------- chips: larger, bright orange glass ----------
chip_boxes = [(302,122,350,170),(452,134,500,178),(650,140,700,190),
              (728,298,772,356),(698,428,756,482),(172,308,222,356),
              (398,476,452,524),(538,490,596,542)]
for i,box in enumerate(chip_boxes,1):
    c = scaled(box)
    c = ImageEnhance.Color(ImageEnhance.Brightness(c).enhance(1.55)).enhance(1.45)
    arr = np.asarray(c).astype(np.float32)
    lum = np.clip(arr.max(axis=2)/255.0,0,1)
    out = np.zeros_like(arr)
    out[:,:,0]=58+197*lum; out[:,:,1]=18+118*lum**1.4; out[:,:,2]=6+62*lum**2.2
    m=Image.new('L',c.size,0); ImageDraw.Draw(m).rounded_rectangle([3,3,c.width-4,c.height-4],9,fill=255)
    alpha=np.asarray(m.filter(ImageFilter.GaussianBlur(2))).astype(np.float32)/255*0.96
    Image.fromarray(np.dstack([out,alpha*255]).astype(np.uint8)).save(f'{OUT}/chip{i}.png')
    print(f'chip{i}', c.size)
Image.open(f'{OUT}/chip8.png').save(f'{OUT}/chip.png')
print('v4 assets done')
