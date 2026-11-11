"""Gera o ícone do MicPad: app/MicPad.ico (16 a 256 px) e docs/icon.png (256 px).

Uso:  python tools/make-icon.py        (precisa do Pillow: pip install pillow)

O desenho: um microfone branco num quadrado azul (o azul de destaque do app, #4C8DFF), com a
cápsula feita de "pads" (os botões de um soundboard), um deles aceso em verde (a cor de
"efeito ativo"). Abaixo de 48 px os pads somem e o microfone fica mais grosso, para continuar
legível na barra de tarefas e no Explorer.

Cada tamanho é desenhado de novo (com 8x de superamostragem), não reduzido do 256. No .ico, o
256 vai em PNG e os outros em BMP de 32 bits, que é o formato que todo leitor de ícone aceita.
"""
import io
import os
import struct

from PIL import Image, ImageDraw

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SIZES = [256, 128, 96, 64, 48, 40, 32, 24, 20, 16]
SS = 8  # superamostragem

TILE_TOP = (0x5C, 0x9D, 0xFF)
TILE_BOTTOM = (0x2E, 0x63, 0xD9)
MIC = (0xFF, 0xFF, 0xFF, 255)
PAD = (0x3F, 0x78, 0xEC, 255)
PAD_LIT = (0x3D, 0xD6, 0x8C, 255)

# Geometria num quadro de 256 x 256.
DETAILED = dict(cap=(88, 36, 168, 156), holder_c=(128, 116), holder_r=64, arm=12, sw=16, stem_end=216,
                base=(92, 164), pads=True)
SIMPLE = dict(cap=(82, 26, 174, 146), holder_c=(128, 106), holder_r=72, arm=8, sw=24, stem_end=216,
              base=(84, 172), pads=False)


def render(size):
    g = DETAILED if size >= 48 else SIMPLE
    w = size * SS
    k = w / 256.0

    def p(v):
        return v * k

    img = Image.new("RGBA", (w, w), (0, 0, 0, 0))

    # Quadrado com cantos arredondados e degradê vertical.
    margin = p(8) if size >= 48 else p(4)
    radius = p(52)
    grad = Image.new("RGBA", (w, w))
    gd = ImageDraw.Draw(grad)
    for y in range(w):
        t = y / (w - 1)
        c = tuple(round(a + (b - a) * t) for a, b in zip(TILE_TOP, TILE_BOTTOM))
        gd.line([(0, y), (w, y)], fill=c + (255,))
    mask = Image.new("L", (w, w), 0)
    ImageDraw.Draw(mask).rounded_rectangle([margin, margin, w - margin, w - margin], radius=radius, fill=255)
    img.paste(grad, (0, 0), mask)

    d = ImageDraw.Draw(img)
    sw = p(g["sw"])

    def dot(x, y):
        d.ellipse([x - sw / 2, y - sw / 2, x + sw / 2, y + sw / 2], fill=MIC)

    def line(x0, y0, x1, y1):
        d.line([(x0, y0), (x1, y1)], fill=MIC, width=round(sw))
        dot(x0, y0)
        dot(x1, y1)

    # Cápsula.
    x0, y0, x1, y1 = (p(v) for v in g["cap"])
    d.rounded_rectangle([x0, y0, x1, y1], radius=(x1 - x0) / 2, fill=MIC)

    # Pads dentro da cápsula (2 colunas x 3 linhas), um aceso.
    if g["pads"]:
        pad, gap = 22, 8
        left = 128 - (2 * pad + gap) / 2
        top = 55
        for row in range(3):
            for col in range(2):
                px0 = left + col * (pad + gap)
                py0 = top + row * (pad + gap)
                lit = row == 0 and col == 1
                d.rounded_rectangle([p(px0), p(py0), p(px0 + pad), p(py0 + pad)], radius=p(5),
                                    fill=PAD_LIT if lit else PAD)

    # Suporte em U, haste e base.
    cx, cy = g["holder_c"]
    r = g["holder_r"]
    d.arc([p(cx - r) - sw / 2, p(cy - r) - sw / 2, p(cx + r) + sw / 2, p(cy + r) + sw / 2],
          start=0, end=180, fill=MIC, width=round(sw))
    line(p(cx - r), p(cy), p(cx - r), p(cy - g["arm"]))
    line(p(cx + r), p(cy), p(cx + r), p(cy - g["arm"]))
    line(p(cx), p(cy + r), p(cx), p(g["stem_end"]))
    line(p(g["base"][0]), p(g["stem_end"]), p(g["base"][1]), p(g["stem_end"]))

    # Reduz com alfa pré-multiplicado para não sobrar franja escura nas bordas.
    return img.convert("RGBa").resize((size, size), Image.LANCZOS).convert("RGBA")


def ico_entry(im):
    w, h = im.size
    if w >= 256:
        buf = io.BytesIO()
        im.save(buf, "PNG", optimize=True)
        return buf.getvalue()
    px = im.tobytes("raw", "BGRA")
    rows = [px[y * w * 4:(y + 1) * w * 4] for y in range(h)]
    xor = b"".join(reversed(rows))  # BMP é de baixo para cima
    and_mask = bytes(((w + 31) // 32) * 4 * h)  # transparência vem do alfa
    header = struct.pack("<IiiHHIIiiII", 40, w, h * 2, 1, 32, 0, len(xor) + len(and_mask), 0, 0, 0, 0)
    return header + xor + and_mask


def write_ico(path, images):
    blobs = [ico_entry(im) for im in images]
    out = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    for im, blob in zip(images, blobs):
        w, h = im.size
        out += struct.pack("<BBBBHHII", w % 256, h % 256, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)
    with open(path, "wb") as fh:
        fh.write(out + b"".join(blobs))


def main():
    images = [render(s) for s in SIZES]
    ico = os.path.join(ROOT, "app", "MicPad.ico")
    write_ico(ico, images)
    os.makedirs(os.path.join(ROOT, "docs"), exist_ok=True)
    png = os.path.join(ROOT, "docs", "icon.png")
    images[0].save(png, optimize=True)
    print(f"{ico} ({os.path.getsize(ico)} bytes, {len(images)} tamanhos)")
    print(png)


if __name__ == "__main__":
    main()
