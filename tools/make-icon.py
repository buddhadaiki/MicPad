"""Gera o ícone do MicPad: app/MicPad.ico (16 a 256 px) e docs/icon.png (256 px).

Uso:  python tools/make-icon.py        (precisa do Pillow e do Microsoft Edge, que já vem no Windows)

O desenho: um microfone dando gargalhada. O suporte em U é o sorriso, a cápsula é a cabeça jogada
para trás e os olhos são dois pads. A fonte são os SVGs de docs/logo:

  micpad.svg            30 px ou mais: inclinado e com a língua
  micpad-24/20/16.svg   desenhados na grade de pixels de cada tamanho, em pé e sem a língua

Tem 30 e 36 px porque a barra de tarefas usa esses tamanhos com a tela em 125% e 150%.

O Edge desenha cada tamanho direto do SVG, sem reduzir do 256. No .ico, o 256 vai em PNG e os
outros em BMP de 32 bits, que é o formato que todo leitor de ícone aceita.
"""
import base64
import io
import os
import pathlib
import struct
import subprocess
import tempfile

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LOGO = os.path.join(ROOT, "docs", "logo")
SIZES = [256, 128, 96, 64, 48, 40, 36, 32, 30, 24, 20, 16]
OWN_DRAWING = (24, 20, 16)


def find_edge():
    for var in ("ProgramFiles(x86)", "ProgramFiles"):
        path = os.path.join(os.environ.get(var, ""), "Microsoft", "Edge", "Application", "msedge.exe")
        if os.path.exists(path):
            return path
    raise SystemExit("Não achei o Microsoft Edge, que desenha os SVGs.")


def render_all():
    """Desenha todos os tamanhos numa página só, um embaixo do outro, e recorta."""
    tags, tops, y = [], [], 0
    for size in SIZES:
        name = f"micpad-{size}.svg" if size in OWN_DRAWING else "micpad.svg"
        with open(os.path.join(LOGO, name), "rb") as fh:
            data = base64.b64encode(fh.read()).decode()
        tags.append(f'<img src="data:image/svg+xml;base64,{data}" width="{size}" height="{size}" '
                    f'style="position:absolute;left:0;top:{y}px">')
        tops.append(y)
        y += size + 8
    # ignore_cleanup_errors: o Edge pode soltar os arquivos do perfil um instante depois de sair.
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
        page = pathlib.Path(tmp, "icones.html")
        page.write_text("<!doctype html><body>" + "".join(tags), encoding="utf-8")
        shot = os.path.join(tmp, "icones.png")
        subprocess.run([find_edge(), "--headless=new", "--disable-gpu", "--hide-scrollbars", "--no-first-run",
                        "--force-device-scale-factor=1", "--default-background-color=00000000",
                        f"--user-data-dir={os.path.join(tmp, 'perfil')}", f"--window-size=600,{y + 100}",
                        f"--screenshot={shot}", page.as_uri()],
                       check=True, capture_output=True, timeout=60)
        with Image.open(shot) as im:
            sheet = im.convert("RGBA")
    images = [sheet.crop((0, top, size, top + size)) for size, top in zip(SIZES, tops)]
    for size, im in zip(SIZES, images):
        if im.getpixel((0, 0))[3] != 0 or im.getbbox() is None:
            raise SystemExit(f"O desenho de {size} px saiu vazio ou sem fundo transparente.")
    return images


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
    images = render_all()
    ico = os.path.join(ROOT, "app", "MicPad.ico")
    write_ico(ico, images)
    os.makedirs(os.path.join(ROOT, "docs"), exist_ok=True)
    png = os.path.join(ROOT, "docs", "icon.png")
    images[0].save(png, optimize=True)
    print(f"{ico} ({os.path.getsize(ico)} bytes, {len(images)} tamanhos)")
    print(png)


if __name__ == "__main__":
    main()
