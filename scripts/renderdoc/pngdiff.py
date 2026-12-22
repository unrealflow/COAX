# -*- coding: utf-8 -*-
"""两张 PNG 的像素差对比（MAE / 最大差 / >2 / >8 像素数与 bbox）。

依赖：Python 3 + Pillow（pip install pillow）。
用法：python pngdiff.py <a.png> <b.png>
"""
import sys
from PIL import Image, ImageChops


def main():
    if len(sys.argv) < 3:
        print("usage: python pngdiff.py <a.png> <b.png>")
        return 2
    a_path, b_path = sys.argv[1], sys.argv[2]
    a = Image.open(a_path).convert("RGBA")
    b = Image.open(b_path).convert("RGBA")
    if a.size != b.size:
        print("SIZE-MISMATCH", a.size, b.size)
        return 2
    diff = ImageChops.difference(a, b)
    px = diff.load()
    w, h = diff.size
    tot = 0
    n = 0
    over2 = 0
    over8 = 0
    mx = 0
    bbox = [w, h, 0, 0]
    for y in range(h):
        for x in range(w):
            r, g, bb, al = px[x, y]
            m = max(r, g, bb, al)
            tot += r + g + bb + al
            n += 4
            if m > 2:
                over2 += 1
            if m > 8:
                over8 += 1
                if x < bbox[0]:
                    bbox[0] = x
                if y < bbox[1]:
                    bbox[1] = y
                if x > bbox[2]:
                    bbox[2] = x
                if y > bbox[3]:
                    bbox[3] = y
            if m > mx:
                mx = m
    print("size=%dx%d MAE=%.4f max=%d px_diff>2=%d (%.3f%%) px_diff>8=%d (%.3f%%) bbox_gt8=%s" % (
        w, h, tot / n, mx, over2, 100.0 * over2 / (w * h), over8, 100.0 * over8 / (w * h), bbox))
    split = int(h * 0.65)
    for y0, y1, label in [(split, h, 'bottom'), (0, split, 'top')]:
        s = 0
        c = 0
        for y in range(y0, min(y1, h)):
            for x in range(w):
                r, g, bb, al = px[x, y]
                s += r + g + bb + al
                c += 4
        print("  %s MAE=%.4f" % (label, s / max(1, c)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
