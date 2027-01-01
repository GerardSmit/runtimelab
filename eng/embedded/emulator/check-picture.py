#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Checks a picture of samples/ConsoleGame.

The input is the screen file of Xvfb (-fbdir), an XWD image, or a PPM image. The script writes it as a PNG file, finds the
background, the paddle and the ball by their colors in Program.cs, and prints the place of the ball as its last line. With
the place of an earlier picture, the ball has to be somewhere else.

Usage: check-picture.py <screen file> <png file> [<place of the ball>]

EMULATOR_SCREEN_LINES is the number of lines of the console's screen, if it is not a multiple of 96 and the emulator can
show it larger.
"""

import os
import struct
import sys
import zlib

BACKGROUND = (0x10, 0x20, 0x40)
PADDLE = (0xF8, 0xC0, 0x20)
BALL = (0xE8, 0x30, 0x28)
# The DS has 5 or 6 bits for a color.
TOLERANCE = 10


def read_xwd(path):
    with open(path, "rb") as file:
        data = file.read()
    if data.startswith(b"P6"):
        return read_ppm(data)
    header = struct.unpack(">25I", data[:100])
    size, width, height, big_endian, bits, line, colors = (header[i] for i in (0, 4, 5, 7, 11, 12, 19))
    if bits != 32:
        sys.exit(f"error: expected 32 bits for a pixel, not {bits}")
    start = size + colors * 12
    # A pixel is 0x00RRGGBB.
    order = (1, 2, 3) if big_endian else (2, 1, 0)
    rows = []
    for y in range(height):
        row = data[start + y * line:start + y * line + width * 4]
        pixels = bytearray(width * 3)
        for channel in range(3):
            pixels[channel::3] = row[order[channel]::4]
        rows.append(bytes(pixels))
    return width, height, rows


def read_ppm(data):
    _, size, _, pixels = data.split(b"\n", 3)
    width, height = map(int, size.split())
    return width, height, [pixels[y * width * 3:(y + 1) * width * 3] for y in range(height)]


def write_png(path, width, height, rows):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))

    with open(path, "wb") as file:
        file.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)))
        file.write(chunk(b"IDAT", zlib.compress(b"".join(b"\0" + row for row in rows))) + chunk(b"IEND", b""))


def find(rows, width, color, name, minimum):
    """Returns the box around the pixels of a color: left, top, right, bottom."""
    count, left, top, right, bottom = 0, width, len(rows), -1, -1
    for y, row in enumerate(rows):
        for x in range(width):
            pixel = row[x * 3:x * 3 + 3]
            if all(abs(a - b) <= TOLERANCE for a, b in zip(pixel, color)):
                count += 1
                left, right = min(left, x), max(right, x)
                top, bottom = min(top, y), max(bottom, y)
    print(f"{name}: {count} pixels in {left},{top} - {right},{bottom}")
    if count < minimum:
        sys.exit(f"error: expected at least {minimum} pixels of the {name}")
    return left, top, right + 1, bottom + 1


def main():
    width, height, rows = read_xwd(sys.argv[1])
    write_png(sys.argv[2], width, height, rows)
    screen = find(rows, width, BACKGROUND, "background", 256 * 192 // 2)
    paddle = find(rows, width, PADDLE, "paddle", 200)
    ball = find(rows, width, BALL, "ball", 80)

    # The paddle is 24 x 4 units in a screen of 96 units, and the ball is 8 x 8.
    # The game makes a unit a whole number of the console's pixels.
    shown = screen[3] - screen[1]
    lines = int(os.environ.get("EMULATOR_SCREEN_LINES") or shown)
    unit = (lines // 96) * shown / lines if lines % 96 else shown / 96
    for name, box, size in (("paddle", paddle, (24, 4)), ("ball", ball, (8, 8))):
        for actual, expected in ((box[2] - box[0], size[0] * unit), (box[3] - box[1], size[1] * unit)):
            if abs(actual - expected) > 2:
                sys.exit(f"error: a side of the {name} has {actual} pixels, expected {expected}")
    place = f"{ball[0]},{ball[1]}"
    if len(sys.argv) > 3 and sys.argv[3] == place:
        sys.exit(f"error: the ball stays at {place}")
    print(place)


main()
