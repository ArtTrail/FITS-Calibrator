"""Generates Assets/FITSCalibrator_logo.png (1024 px) and Assets/FITSCalibrator.ico (16–256 px):
a brass micrometer over a night starfield, a bright star held between anvil and spindle.
Palette matches StarFix's logo (brass #f2d78d/#dab565/#c39a46/#a87e32, night #2b3346/#202737/#141924).
Run:  python tools/make_icon.py"""
import math, random
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter

S = 2048                      # supersampled canvas
OUT = Path(__file__).resolve().parent.parent / "Assets"
BRASS = [(242, 215, 141), (218, 181, 101), (195, 154, 70), (168, 126, 50)]
DARK = (92, 66, 24)

def lerp(a, b, t): return tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(3))

def background():
    img = Image.new("RGB", (S, S))
    px = img.load()
    c0, c1, c2 = (43, 51, 70), (32, 39, 55), (20, 25, 36)
    for y in range(S):
        for x in range(0, S):
            d = math.hypot(x - S * 0.42, y - S * 0.30) / (S * 1.05)
            px[x, y] = lerp(c0, c1, min(1, d * 1.6)) if d < 0.62 else lerp(c1, c2, min(1, (d - 0.62) * 2.4))
    img = img.convert("RGBA")
    rnd = random.Random(7)
    stars = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(stars)
    for _ in range(420):
        x, y = rnd.uniform(0, S), rnd.uniform(0, S)
        r = rnd.choice([1.5, 2, 2.5, 3, 3.5, 5]) * (1.6 if rnd.random() < 0.06 else 1)
        a = rnd.randint(90, 230)
        d.ellipse([x - r, y - r, x + r, y + r], fill=(235, 240, 255, a))
    glow = stars.filter(ImageFilter.GaussianBlur(6))
    img.alpha_composite(glow); img.alpha_composite(stars)
    return img

def brass_fill(mask, top, bottom):
    """Vertical brass gradient over a mask (light at the top)."""
    grad = Image.new("RGBA", (S, S))
    gd = ImageDraw.Draw(grad)
    for y in range(S):
        t = min(1, max(0, (y - top) / max(1, bottom - top)))
        col = lerp(BRASS[0], BRASS[1], t / 0.45) if t < 0.45 else lerp(BRASS[1], BRASS[3], (t - 0.45) / 0.55)
        gd.line([(0, y), (S, y)], fill=col + (255,))
    out = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    out.paste(grad, (0, 0), mask)
    return out

def micrometer():
    k = S / 1024
    def R(*v): return [c * k for c in v]
    m = Image.new("L", (S, S), 0)
    d = ImageDraw.Draw(m)
    # C-frame: a thick U, anvil end on the left, spindle end on the right
    cx, cy, ro, ri = 400, 455, 240, 150
    d.pieslice(R(cx - ro, cy - ro, cx + ro, cy + ro), 0, 180, fill=255)
    d.pieslice(R(cx - ri, cy - ri, cx + ri, cy + ri), 0, 180, fill=0)
    d.rectangle(R(cx - ro, 330, cx - ri, cy + 2), fill=255)          # left arm
    d.rectangle(R(cx + ri, 330, cx + ro, cy + 2), fill=255)          # right arm
    d.rounded_rectangle(R(cx - ro - 6, 300, cx - ri + 6, 356), radius=14 * k, fill=255)   # left arm cap
    d.rounded_rectangle(R(cx + ri - 6, 300, cx + ro + 6, 356), radius=14 * k, fill=255)   # right arm cap
    d.rectangle(R(cx - ri, 306, 330, 350), fill=255)                 # anvil
    d.rectangle(R(452, 310, cx + ri + 2, 346), fill=255)             # spindle
    d.rectangle(R(cx + ro, 296, 800, 360), fill=255)                 # sleeve (barrel)
    d.rounded_rectangle(R(790, 272, 905, 384), radius=16 * k, fill=255)   # thimble
    d.rounded_rectangle(R(900, 296, 958, 360), radius=10 * k, fill=255)   # ratchet
    layer = brass_fill(m, 272 * k, 700 * k)

    ld = ImageDraw.Draw(layer)
    w = max(2, int(5 * k))
    # sleeve: reference line + main scale ticks
    ld.line(R(cx + ro + 10, 328, 790, 328), fill=DARK + (255,), width=w)
    for i, x in enumerate(range(cx + ro + 18, 790, 22)):
        ld.line(R(x, 328, x, 306 if i % 5 == 0 else 314), fill=DARK + (255,), width=w)
    # thimble: scale ticks + knurl
    for i, y in enumerate(range(288, 372, 12)):
        ld.line(R(796, y, 812 if i % 5 == 0 else 806, y), fill=DARK + (255,), width=w)
    for x in range(830, 900, 12):
        ld.line(R(x, 280, x, 376), fill=DARK + (150,), width=max(1, int(3 * k)))
    # ratchet knurl
    for x in range(910, 952, 10):
        ld.line(R(x, 302, x, 354), fill=DARK + (170,), width=max(1, int(3 * k)))
    # outline for crispness at small sizes
    edge = m.filter(ImageFilter.FIND_EDGES).point(lambda v: 255 if v > 40 else 0)
    outline = Image.new("RGBA", (S, S), (70, 50, 18, 255))
    o = Image.new("RGBA", (S, S), (0, 0, 0, 0)); o.paste(outline, (0, 0), edge.filter(ImageFilter.MaxFilter(5)))
    layer.alpha_composite(o)
    shadow = Image.new("RGBA", (S, S), (0, 0, 0, 0)); shadow.paste((0, 0, 0, 150), (0, 0), m)
    shadow = shadow.filter(ImageFilter.GaussianBlur(18 * k / 2))
    return layer, shadow, (391 * k, 328 * k)

def star(img, x, y, scale):
    g = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(g)
    for r, a in ((70, 40), (46, 80), (30, 140)):
        rr = r * scale
        d.ellipse([x - rr, y - rr, x + rr, y + rr], fill=(200, 225, 255, a))
    g = g.filter(ImageFilter.GaussianBlur(14 * scale))
    img.alpha_composite(g)
    d = ImageDraw.Draw(img)
    L, t = 84 * scale, 5 * scale
    d.polygon([(x - L, y), (x, y - t), (x + L, y), (x, y + t)], fill=(240, 246, 255, 235))
    d.polygon([(x, y - L), (x + t, y), (x, y + L), (x - t, y)], fill=(240, 246, 255, 235))
    r = 17 * scale
    d.ellipse([x - r, y - r, x + r, y + r], fill=(255, 255, 255, 255))

def main():
    bg = background()
    layer, shadow, (sx, sy) = micrometer()
    angle = 24
    # A marker where the star goes, carried through the same rotation as the instrument.
    marker = Image.new("L", (S, S), 0)
    ImageDraw.Draw(marker).ellipse([sx - 8, sy - 8, sx + 8, sy + 8], fill=255)
    rot = lambda im: im.rotate(angle, resample=Image.BICUBIC, center=(S / 2, S / 2))
    layer, shadow, marker = rot(layer), rot(shadow), rot(marker)
    # Fit the instrument to ~84% of the canvas, centred (optically: a touch low).
    l, t_, r, b = layer.getbbox()
    scale = 0.84 * S / max(r - l, b - t_)
    nw, nh = int((r - l) * scale), int((b - t_) * scale)
    ox, oy = (S - nw) // 2, (S - nh) // 2 + int(0.01 * S)
    def fit(im):
        c = Image.new(im.mode, (S, S), 0 if im.mode == "L" else (0, 0, 0, 0))
        c.paste(im.crop((l, t_, r, b)).resize((nw, nh), Image.LANCZOS), (ox, oy))
        return c
    layer, shadow, marker = fit(layer), fit(shadow), fit(marker)
    bg.alpha_composite(shadow.transform(shadow.size, Image.AFFINE, (1, 0, -10, 0, 1, -16)))
    bg.alpha_composite(layer)
    mb = marker.getbbox()
    star(bg, (mb[0] + mb[2]) / 2, (mb[1] + mb[3]) / 2, scale * S / 1024 * 0.8)
    logo = bg.resize((1024, 1024), Image.LANCZOS)
    OUT.mkdir(exist_ok=True)
    logo.save(OUT / "FITSCalibrator_logo.png")
    sizes = [256, 128, 64, 48, 32, 24, 16]
    logo.save(OUT / "FITSCalibrator.ico", sizes=[(s, s) for s in sizes])
    print("wrote", OUT / "FITSCalibrator_logo.png", "and .ico", sizes)

if __name__ == "__main__":
    main()
