"""Генератор app.ico для VoxaSquad Client — микрофон на тёмном фоне.

Чистый Python (struct+zlib), без зависимостей: ICO с PNG- payload'ами
(Vista+ формат). Повторный запуск пересоздаёт иконку: python tools/make-icon.py
"""
import struct
import zlib
from pathlib import Path

SIZES = [16, 24, 32, 48, 64, 128, 256]
SS = 3  # суперсэмплинг для гладких краёв

BG = (31, 36, 41)        # тёмный фон как у UI
GLYPH = (23, 162, 184)   # бирюзовый акцент UI


def in_rrect(x, y, x0, y0, x1, y1, r):
    """Точка внутри скруглённого прямоугольника."""
    qx = min(max(x, x0 + r), x1 - r)
    qy = min(max(y, y0 + r), y1 - r)
    if qx == x and qy == y:
        return True
    dx, dy = x - qx, y - qy
    return dx * dx + dy * dy <= r * r


def glyph(x, y):
    """Силуэт микрофона: капсула + чашка (дуга) + стойка + основание."""
    # капсула
    if in_rrect(x, y, 0.36, 0.14, 0.64, 0.56, 0.14):
        return True
    # чашка: нижняя половина кольца вокруг (0.5, 0.42)
    dx, dy = x - 0.5, y - 0.42
    d = (dx * dx + dy * dy) ** 0.5
    if dy > 0 and 0.24 <= d <= 0.30:
        return True
    # стойка
    if 0.47 <= x <= 0.53 and 0.69 <= y <= 0.80:
        return True
    # основание
    if in_rrect(x, y, 0.32, 0.79, 0.68, 0.86, 0.03):
        return True
    return False


def render(size):
    rows = []
    for py in range(size):
        row = bytearray()
        for px in range(size):
            r = g = b = a = 0
            n = SS * SS
            for sy in range(SS):
                for sx in range(SS):
                    x = (px + (sx + 0.5) / SS) / size
                    y = (py + (sy + 0.5) / SS) / size
                    if not in_rrect(x, y, 0.0, 0.0, 1.0, 1.0, 0.18):
                        continue  # прозрачный угол скруглённого квадрата
                    col = GLYPH if glyph(x, y) else BG
                    r += col[0]
                    g += col[1]
                    b += col[2]
                    a += 255
            row += bytes((r // n, g // n, b // n, a // n))
        rows.append(bytes(row))
    return rows


def png_chunk(tag, data):
    c = tag + data
    return struct.pack('>I', len(data)) + c + struct.pack('>I', zlib.crc32(c) & 0xffffffff)


def write_png(w, h, rows):
    raw = b''.join(b'\x00' + row for row in rows)  # filter type 0 на каждую строку
    ihdr = struct.pack('>IIBBBBB', w, h, 8, 6, 0, 0, 0)
    return (b'\x89PNG\r\n\x1a\n' + png_chunk(b'IHDR', ihdr)
            + png_chunk(b'IDAT', zlib.compress(raw, 9)) + png_chunk(b'IEND', b''))


def main():
    blobs = []
    for size in SIZES:
        blobs.append((size, write_png(size, size, render(size))))

    count = len(blobs)
    offset = 6 + 16 * count
    entries = b''
    payload = b''
    for w, data in blobs:
        bw = 0 if w >= 256 else w  # 0 означает 256 в ICO-заголовце
        entries += struct.pack('<BBBBHHII', bw, bw, 0, 0, 1, 32, len(data), offset)
        payload += data
        offset += len(data)

    ico = struct.pack('<HHH', 0, 1, count) + entries + payload
    out = Path(__file__).resolve().parent.parent / 'src/client/VoxaSquad.Client/app.ico'
    out.write_bytes(ico)
    print(f'{out} — {len(ico)} bytes, sizes: {SIZES}')


if __name__ == '__main__':
    main()