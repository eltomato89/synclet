#!/usr/bin/env python3
"""Generates the tray icons (Assets/Tray/*.ico) from Assets/synclet.ico: the app icon with a status badge.

Standard library only. Run from anywhere: python3 tools/make-tray-icons.py
"""
import math
import os
import struct
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))
ASSETS = os.path.join(HERE, "..", "Assets")
SIZES = (16, 32, 64)


def read_ico(path):
    data = open(path, "rb").read()
    count = struct.unpack("<HHH", data[:6])[2]
    images = {}
    for i in range(count):
        w, h, _, _, _, _, size, off = struct.unpack("<BBBBHHII", data[6 + 16 * i:22 + 16 * i])
        images[w or 256] = data[off:off + size]
    return images


def decode_png(png):
    assert png[:8] == b"\x89PNG\r\n\x1a\n"
    pos, idat, width, height = 8, b"", 0, 0
    while pos < len(png):
        length, kind = struct.unpack(">I4s", png[pos:pos + 8])
        body = png[pos + 8:pos + 8 + length]
        if kind == b"IHDR":
            width, height, depth, color, _, _, interlace = struct.unpack(">IIBBBBB", body)
            assert depth == 8 and color == 6 and interlace == 0, "RGBA8 non-interlaced expected"
        elif kind == b"IDAT":
            idat += body
        pos += 12 + length
    raw = zlib.decompress(idat)
    stride = width * 4
    rows, prev, i = [], bytearray(stride), 0
    for _ in range(height):
        f = raw[i]
        line = bytearray(raw[i + 1:i + 1 + stride])
        i += 1 + stride
        for x in range(stride):
            a = line[x - 4] if x >= 4 else 0
            b = prev[x]
            c = prev[x - 4] if x >= 4 else 0
            if f == 1:
                line[x] = (line[x] + a) & 255
            elif f == 2:
                line[x] = (line[x] + b) & 255
            elif f == 3:
                line[x] = (line[x] + (a + b) // 2) & 255
            elif f == 4:
                p = a + b - c
                pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                line[x] = (line[x] + (a if pa <= pb and pa <= pc else b if pb <= pc else c)) & 255
        rows.append(line)
        prev = line
    return width, height, [[list(r[x * 4:x * 4 + 4]) for x in range(width)] for r in rows]


def encode_png(width, height, pixels):
    raw = b"".join(b"\x00" + bytes(v for p in row for v in p) for row in pixels)

    def chunk(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body) & 0xFFFFFFFF)

    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b""))


def write_ico(path, pngs):
    header = struct.pack("<HHH", 0, 1, len(pngs))
    entries, blobs, off = b"", b"", 6 + 16 * len(pngs)
    for size, png in pngs:
        entries += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(png), off)
        blobs += png
        off += len(png)
    open(path, "wb").write(header + entries + blobs)


def seg_dist(px, py, ax, ay, bx, by):
    dx, dy = bx - ax, by - ay
    t = max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / (dx * dx + dy * dy)))
    return math.hypot(px - (ax + t * dx), py - (ay + t * dy))


# Glyphs in badge coordinates (-1..1, y down): True where the white glyph covers the point.
def glyph_syncing(x, y):
    r = math.hypot(x, y)
    angle = math.degrees(math.atan2(y, x)) % 360
    ring = 0.32 <= r <= 0.58 and not (300 <= angle <= 345 or 120 <= angle <= 165)
    # Arrow heads at the two gaps.
    head1 = seg_dist(x, y, 0.45 * math.cos(math.radians(300)), 0.45 * math.sin(math.radians(300)),
                     0.45 * math.cos(math.radians(300)) + 0.1, 0.45 * math.sin(math.radians(300)) - 0.35) < 0.14
    head2 = seg_dist(x, y, 0.45 * math.cos(math.radians(120)), 0.45 * math.sin(math.radians(120)),
                     0.45 * math.cos(math.radians(120)) - 0.1, 0.45 * math.sin(math.radians(120)) + 0.35) < 0.14
    return ring or head1 or head2


def glyph_offline(x, y):
    return seg_dist(x, y, -0.45, 0, 0.45, 0) < 0.16


def glyph_error(x, y):
    return seg_dist(x, y, 0, -0.5, 0, 0.1) < 0.15 or math.hypot(x, y - 0.45) < 0.16


def glyph_signin(x, y):
    head = math.hypot(x, y + 0.22) < 0.24
    body = y > 0.12 and math.hypot(x, y - 0.62) < 0.46 and y < 0.62
    return head or body


BADGES = {
    "syncing": ((0x25, 0x63, 0xEB), glyph_syncing),
    "offline": ((0x6B, 0x72, 0x80), glyph_offline),
    "error": ((0xDC, 0x26, 0x26), glyph_error),
    "signin": ((0xD9, 0x77, 0x06), glyph_signin),
}


def badge(width, height, pixels, color, glyph):
    out = [[list(p) for p in row] for row in pixels]
    radius = width * 0.30
    cx, cy = width - radius - width * 0.02, height - radius - height * 0.02
    gap = max(1.0, width * 0.06)
    n = 4  # supersampling per axis
    for py in range(height):
        for px in range(width):
            cover = fill = white = 0
            for sy in range(n):
                for sx in range(n):
                    x, y = px + (sx + 0.5) / n, py + (sy + 0.5) / n
                    d = math.hypot(x - cx, y - cy)
                    if d <= radius + gap:
                        cover += 1
                    if d <= radius:
                        fill += 1
                        if glyph((x - cx) / radius, (y - cy) / radius):
                            white += 1
            if cover == 0:
                continue
            total = n * n
            r, g, b, a = out[py][px]
            # Cut a transparent ring around the badge so it stands out from the icon.
            a = a * (1 - (cover - fill) / total) if fill < cover else a
            a = a * (1 - fill / total)
            fr, fg, fb = color
            fa = fill / total
            wa = white / max(fill, 1)
            br = fr + (255 - fr) * wa
            bg = fg + (255 - fg) * wa
            bb = fb + (255 - fb) * wa
            alpha = fa + a / 255 * (1 - fa)
            if alpha <= 0:
                out[py][px] = [0, 0, 0, 0]
                continue
            mix = lambda badge_c, icon_c: (badge_c * fa + icon_c * (a / 255) * (1 - fa)) / alpha
            out[py][px] = [round(mix(br, r)), round(mix(bg, g)), round(mix(bb, b)), round(alpha * 255)]
    return out


def main():
    source = read_ico(os.path.join(ASSETS, "synclet.ico"))
    target = os.path.join(ASSETS, "Tray")
    os.makedirs(target, exist_ok=True)
    base = {s: decode_png(source[s]) for s in SIZES}
    write_ico(os.path.join(target, "tray-synced.ico"), [(s, source[s]) for s in SIZES])
    for name, (color, glyph) in BADGES.items():
        pngs = []
        for s in SIZES:
            w, h, px = base[s]
            pngs.append((s, encode_png(w, h, badge(w, h, px, color, glyph))))
        write_ico(os.path.join(target, f"tray-{name}.ico"), pngs)
        open(os.path.join(HERE, f"preview-{name}.png"), "wb").write(pngs[-1][1]) if os.environ.get("PREVIEW") else None


if __name__ == "__main__":
    main()
