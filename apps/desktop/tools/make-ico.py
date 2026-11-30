#!/usr/bin/env python3
"""Builds src/Synclet.Windows.App/Assets/synclet.ico from the macOS app icon PNGs (macOS only: sips resizes).

Frames: 16/32 (tray, small Explorer views), 48 (Explorer list/medium), 64, 128, 256 (large views, installer).
Every frame is stored as PNG. Run from anywhere: python3 apps/desktop/tools/make-ico.py
"""
import pathlib, struct, subprocess, tempfile

root = pathlib.Path(__file__).resolve().parents[2]
icons = root / "macos/Synclet/Resources/Assets.xcassets/AppIcon.appiconset"
out = root / "desktop/src/Synclet.Windows.App/Assets/synclet.ico"
sizes = [16, 32, 48, 64, 128, 256]

def frame(size: int, tmp: pathlib.Path) -> bytes:
    src = icons / f"icon_{size}.png"
    if src.exists():
        return src.read_bytes()
    dst = tmp / f"icon_{size}.png"  # no such PNG: scale the 256 px one down
    subprocess.run(["sips", "-z", str(size), str(size), str(icons / "icon_256.png"), "--out", str(dst)],
                   check=True, capture_output=True)
    return dst.read_bytes()

with tempfile.TemporaryDirectory() as t:
    frames = [(s, frame(s, pathlib.Path(t))) for s in sizes]
head = struct.pack("<HHH", 0, 1, len(frames))
offset = 6 + 16 * len(frames)
entries, data = b"", b""
for size, png in frames:
    b = 0 if size == 256 else size
    entries += struct.pack("<BBBBHHII", b, b, 0, 0, 1, 32, len(png), offset + len(data))
    data += png
out.write_bytes(head + entries + data)
print(f"wrote {out} with frames {sizes}")
