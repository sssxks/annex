"""Renders the Annex logo (picture-in-picture) to app.ico, PNGs and SVGs.

Run from the repo root:  python assets/make-logo.py
Sizes up to 32 px use the same mark with slightly thicker strokes so the lines stay visible in the taskbar/tray.
"""
from io import BytesIO
from pathlib import Path
import struct
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
FRAME = (0x89, 0xB4, 0xFA)
GRAD_A, GRAD_B = (0x89, 0xB4, 0xFA), (0x7D, 0x82, 0xD9)

# Geometry on a 64-unit canvas: (x, y, w, h, radius)
# SMALL keeps an extra 1-unit margin so thicker 5-unit strokes never clip against 16-32 px icon edges.
FULL = dict(frame=(4, 10, 56, 44, 8), stroke=4, inner=(30, 30, 24, 18, 4), lines=[(10, 16, 14, 3), (10, 22, 9, 3)], line_alpha=140)
SMALL = dict(frame=(5, 11, 54, 42, 8), stroke=5, inner=(30, 30, 23, 17, 4), lines=[(11, 17, 14, 4), (11, 24, 9, 4)], line_alpha=190)


def render(size, spec, ss=16):
    s = size * ss / 64
    img = Image.new('RGBA', (size * ss,) * 2, (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    x, y, w, h, r = spec['frame']
    half = spec['stroke'] / 2
    d.rounded_rectangle([(x - half) * s, (y - half) * s, (x + w + half) * s - 1, (y + h + half) * s - 1], radius=(r + half) * s,
                        outline=FRAME, width=round(spec['stroke'] * s))
    for lx, ly, lw, lh in spec['lines']:
        d.rounded_rectangle([lx * s, ly * s, (lx + lw) * s - 1, (ly + lh) * s - 1], radius=lh / 2 * s, fill=FRAME + (spec['line_alpha'],))
    # gradient-filled inner window
    x, y, w, h, r = spec['inner']
    box = [round(x * s), round(y * s), round((x + w) * s), round((y + h) * s)]
    bw, bh = box[2] - box[0], box[3] - box[1]
    grad = Image.new('RGBA', (bw, bh))
    gp = grad.load()
    for j in range(bh):
        for i in range(bw):
            t = (i / bw + j / bh) / 2
            gp[i, j] = tuple(round(a + (b - a) * t) for a, b in zip(GRAD_A, GRAD_B)) + (255,)
    mask = Image.new('L', (bw, bh), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, bw - 1, bh - 1], radius=r * s, fill=255)
    img.paste(grad, box[:2], mask)
    return img.resize((size, size), Image.LANCZOS)


def encode_dib_icon_frame(img):
    """Encodes an RGBA image as a standard Windows 32bpp BGRA DIB + 1bpp AND mask."""
    rgba = img.convert('RGBA')
    w, h = rgba.size
    px = rgba.load()
    xor_rows = bytearray()
    and_stride = ((w + 31) // 32) * 4
    and_rows = bytearray()
    for y in range(h - 1, -1, -1):
        row_mask = bytearray(and_stride)
        for x in range(w):
            r, g, b, a = px[x, y]
            xor_rows.extend((b, g, r, a))
            if a == 0:
                row_mask[x >> 3] |= 0x80 >> (x & 7)
        and_rows.extend(row_mask)
    header = struct.pack('<IiiHHIIiiII', 40, w, h * 2, 1, 32, 0, len(xor_rows) + len(and_rows), 0, 0, 0, 0)
    return header + bytes(xor_rows) + bytes(and_rows)


def encode_png_icon_frame(img):
    buf = BytesIO()
    img.save(buf, format='PNG', optimize=True)
    return buf.getvalue()


def save_windows_ico(path, frames_by_size):
    """Writes a standard Windows ICO: 32bpp BMP/DIB for <256px, PNG for 256px, planes=1."""
    sizes = sorted(frames_by_size)
    payloads = [encode_png_icon_frame(frames_by_size[n]) if n >= 256 else encode_dib_icon_frame(frames_by_size[n]) for n in sizes]
    offset = 6 + 16 * len(sizes)
    header = bytearray(struct.pack('<HHH', 0, 1, len(sizes)))
    for n, payload in zip(sizes, payloads):
        dim = 0 if n >= 256 else n
        header.extend(struct.pack('<BBBBHHII', dim, dim, 0, 0, 1, 32, len(payload), offset))
        offset += len(payload)
    path.write_bytes(bytes(header) + b''.join(payloads))


def svg(spec):
    x, y, w, h, r = spec['frame']
    ix, iy, iw, ih, ir = spec['inner']
    lines = ''.join(f'\n  <rect x="{lx}" y="{ly}" width="{lw}" height="{lh}" rx="{lh / 2:g}" fill="#89B4FA" opacity=".55"/>' for lx, ly, lw, lh in spec['lines'])
    return f'''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">
  <defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#89B4FA"/><stop offset="1" stop-color="#7D82D9"/></linearGradient></defs>
  <rect x="{x}" y="{y}" width="{w}" height="{h}" rx="{r}" fill="none" stroke="#89B4FA" stroke-width="{spec['stroke']}"/>{lines}
  <rect x="{ix}" y="{iy}" width="{iw}" height="{ih}" rx="{ir}" fill="url(#g)"/>
</svg>
'''


if __name__ == '__main__':
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    frames = {n: render(n, SMALL if n <= 32 else FULL) for n in sizes}
    save_windows_ico(ROOT / 'app.ico', frames)
    out = ROOT / 'assets'
    render(512, FULL).save(out / 'logo-512.png')
    frames[256].save(out / 'logo-256.png')
    (out / 'logo.svg').write_text(svg(FULL), encoding='utf-8')
    (out / 'logo-small.svg').write_text(svg(SMALL), encoding='utf-8')
    print('wrote app.ico and assets/logo*.{png,svg}')
