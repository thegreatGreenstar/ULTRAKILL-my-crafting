#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read the UKMC frame mapping and write it as a PNG.

Header (little-endian): magic 8s, version u32, width u32, height u32,
format u32, row_order u32, frame u64, timestamp u64, scene 64s.
Pixels follow, then the footer magic. row_order 0 means rows are bottom-up.

Usage: read_frame.py [MAPPING] [OUTPUT]
"""
import struct
import sys
import zlib

MAPPING = "/dev/shm/ukmc-frame.bin"
OUTPUT = "ukmc-frame.png"


def chunk(kind, data):
    return (struct.pack(">I", len(data)) + kind + data
            + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF))


def main(path=MAPPING, out=OUTPUT):
    with open(path, "rb") as handle:
        blob = handle.read()
    if len(blob) < 108 + 8 or blob[:8] != b"UKMCFRM1" or blob[-8:] != b"UKMCEND!":
        raise SystemExit("not a complete UKMC frame: %d bytes" % len(blob))

    version, width, height, fmt, order = struct.unpack_from("<IIIII", blob, 8)
    frame, _timestamp = struct.unpack_from("<QQ", blob, 28)
    scene = blob[44:108].split(b"\0")[0].decode("utf-8", "replace")
    pixels = blob[108:-8]
    if version != 1 or fmt != 1 or len(pixels) != width * height * 4:
        raise SystemExit("bad frame: version=%d format=%d bytes=%d" % (version, fmt, len(pixels)))

    stride = width * 4
    rows = [pixels[y * stride:(y + 1) * stride] for y in range(height)]
    if order == 0:
        rows.reverse()
    raw = b"".join(b"\0" + row for row in rows)
    png = (b"\x89PNG\r\n\x1a\n"
           + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))
           + chunk(b"IDAT", zlib.compress(raw, 6))
           + chunk(b"IEND", b""))
    with open(out, "wb") as handle:
        handle.write(png)
    print("frame=%d scene=%s size=%dx%d rows=%s -> %s"
          % (frame, scene, width, height, "bottom-up" if order == 0 else "top-down", out))


if __name__ == "__main__":
    main(*sys.argv[1:])
