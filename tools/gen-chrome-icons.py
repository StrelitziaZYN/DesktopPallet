#!/usr/bin/env python3
"""生成内置图标包 dp.chrome-icons 的单色透明蒙版图标（base/@2x/@3x）。

每个图标在 32 逻辑像素坐标系中声明，4 倍超采样后用 Lanczos 缩小到目标尺寸。
输出目录：publish/builtin/dp.chrome-icons/assets/icons/
"""
from pathlib import Path
from PIL import Image, ImageDraw

OUT = Path(__file__).resolve().parent.parent / "publish" / "builtin" / "dp.chrome-icons" / "assets" / "icons"
SIZES = [("", 32), ("@2x", 64), ("@3x", 96)]
SS = 4  # 超采样倍数


def T(S, pts):
    k = S / 32.0
    return [(x * k, y * k) for x, y in pts]


def line(d, S, pts, w=2.4, closed=False):
    pts = T(S, pts)
    if closed:
        pts = pts + [pts[0]]
    d.line(pts, fill=255, width=max(1, int(round(w * S / 32.0))), joint="curve")
    r = w * S / 32.0 / 2.0
    for x, y in pts:
        d.ellipse((x - r, y - r, x + r, y + r), fill=255)


def poly(d, S, pts):
    d.polygon(T(S, pts), fill=255)


def circle(d, S, cx, cy, r, fill=False, w=2.4):
    k = S / 32.0
    x, y, rr = cx * k, cy * k, r * k
    if fill:
        d.ellipse((x - rr, y - rr, x + rr, y + rr), fill=255)
    else:
        d.ellipse((x - rr, y - rr, x + rr, y + rr), outline=255, width=max(1, int(round(w * k))))


def ring(d, S, cx, cy, r_out, r_in):
    k = S / 32.0
    d.ellipse(((cx - r_out) * k, (cy - r_out) * k, (cx + r_out) * k, (cy + r_out) * k), fill=255)
    d.ellipse(((cx - r_in) * k, (cy - r_in) * k, (cx + r_in) * k, (cy + r_in) * k), fill=0)


def rrect(d, S, x, y, w, h, r, width=None):
    k = S / 32.0
    box = (x * k, y * k, (x + w) * k, (y + h) * k)
    if width is None:
        d.rounded_rectangle(box, radius=r * k, fill=255)
    else:
        d.rounded_rectangle(box, radius=r * k, outline=255, width=max(1, int(round(width * k))))


def draw_icon(name, d, S):
    if name == "close":
        line(d, S, [(8, 8), (24, 24)], 2.8)
        line(d, S, [(24, 8), (8, 24)], 2.8)
    elif name == "back":
        line(d, S, [(26, 16), (6, 16)], 2.6)
        line(d, S, [(14, 8), (6, 16), (14, 24)], 2.6)
    elif name == "chevron-left":
        line(d, S, [(20, 7), (11, 16), (20, 25)], 2.8)
    elif name == "chevron-right":
        line(d, S, [(12, 7), (21, 16), (12, 25)], 2.8)
    elif name == "chevron-down":
        line(d, S, [(7, 12), (16, 21), (25, 12)], 2.8)
    elif name == "settings":
        ring(d, S, 16, 16, 8.5, 4.2)
        for i in range(8):
            import math
            a = i * math.pi / 4
            x1, y1 = 16 + math.cos(a) * 9.6, 16 + math.sin(a) * 9.6
            x2, y2 = 16 + math.cos(a) * 12.2, 16 + math.sin(a) * 12.2
            line(d, S, [(x1, y1), (x2, y2)], 3.0)
    elif name == "service":
        # 扳手：斜柄 + 开口端
        line(d, S, [(7, 25), (19, 13)], 3.4)
        circle(d, S, 22, 10, 5.2, fill=False, w=3.2)
        poly(d, S, [(17.5, 9.5), (22, 5), (26, 5), (26, 9), (23.5, 10.5), (20, 8)])
        circle(d, S, 22, 10, 2.0, fill=True)
    elif name == "edit":
        poly(d, S, [(7, 25), (9, 18.5), (21.5, 6), (26, 10.5), (13.5, 23)])
        line(d, S, [(19, 8.5), (23.5, 13)], 1.8)
        line(d, S, [(7, 25), (9, 18.5)], 2.4)
    elif name == "folder":
        poly(d, S, [(4, 9), (12.5, 9), (15, 11.5), (28, 11.5), (28, 25), (4, 25)])
        rrect(d, S, 4, 9, 24, 16, 2.5)
        d.rectangle((int(4.8 * S / 32), int(13.5 * S / 32), int(27.2 * S / 32), int(16 * S / 32)), fill=0)
        line(d, S, [(5.5, 11.5), (12, 11.5), (14, 9.5), (26.5, 9.5)], 2.2)
    elif name == "browse":
        # 打开文件夹：带向右箭头
        poly(d, S, [(3.5, 10), (11, 10), (13.5, 12.5), (24, 12.5), (24, 24), (3.5, 24)])
        line(d, S, [(5.5, 12.5), (24, 12.5)], 2.4)
        line(d, S, [(13, 17.5), (21, 17.5)], 2.2)
        line(d, S, [(18, 14), (21.5, 17.5), (18, 21)], 2.2)
    elif name == "save":
        rrect(d, S, 5, 5, 22, 22, 3)
        d.rectangle((int(9 * S / 32), int(5 * S / 32), int(21 * S / 32), int(12.5 * S / 32)), fill=0)
        rrect(d, S, 9.5, 6.5, 11, 5.5, 1.2)
        rrect(d, S, 9, 16.5, 14, 8.5, 1.5)
        d.rectangle((int(11.5 * S / 32), int(18.5 * S / 32), int(20.5 * S / 32), int(22.5 * S / 32)), fill=0)
    elif name == "calendar":
        rrect(d, S, 4.5, 7, 23, 20.5, 3)
        d.rectangle((int(5.2 * S / 32), int(13 * S / 32), int(27.8 * S / 32), int(15 * S / 32)), fill=0)
        line(d, S, [(11, 4), (11, 9)], 2.6)
        line(d, S, [(21, 4), (21, 9)], 2.6)
        for gx in (10, 15.5, 21):
            for gy in (18.5, 23):
                circle(d, S, gx, gy, 1.35, fill=True)
    elif name == "fallback":
        circle(d, S, 16, 16, 10.5, fill=False, w=2.4)
        circle(d, S, 16, 16, 3.2, fill=True)
    elif name == "cpu":
        rrect(d, S, 9, 9, 14, 14, 2.5)
        d.rectangle((int(12.5 * S / 32), int(12.5 * S / 32), int(19.5 * S / 32), int(19.5 * S / 32)), fill=0)
        for p in (11, 15, 20, 24):
            line(d, S, [(p, 4.5), (p, 8)], 2.0)
            line(d, S, [(p, 24), (p, 27.5)], 2.0)
            line(d, S, [(4.5, p), (8, p)], 2.0)
            line(d, S, [(24, p), (27.5, p)], 2.0)
    elif name == "memory":
        # 内存条：长条 + 金手指缺口
        rrect(d, S, 3.5, 10, 25, 12, 2.2)
        d.rectangle((int(6 * S / 32), int(13 * S / 32), int(11 * S / 32), int(19 * S / 32)), fill=0)
        d.rectangle((int(12.5 * S / 32), int(13 * S / 32), int(17.5 * S / 32), int(19 * S / 32)), fill=0)
        d.rectangle((int(19 * S / 32), int(13 * S / 32), int(24 * S / 32), int(19 * S / 32)), fill=0)
        for x in (7, 12, 20, 25):
            line(d, S, [(x, 22), (x, 25.5)], 2.0)
    elif name == "gpu":
        rrect(d, S, 3, 8, 26, 15, 2.5)
        circle(d, S, 14, 15.5, 5.2, fill=False, w=2.4)
        circle(d, S, 14, 15.5, 1.8, fill=True)
        line(d, S, [(22, 12), (26, 12)], 2.0)
        line(d, S, [(22, 16), (26, 16)], 2.0)
        line(d, S, [(22, 20), (26, 20)], 2.0)
        line(d, S, [(8, 23), (8, 26)], 2.2)
        line(d, S, [(14, 23), (14, 26)], 2.2)
    elif name == "disk":
        rrect(d, S, 6, 4, 20, 24, 3)
        circle(d, S, 16, 14.5, 5.2, fill=False, w=2.3)
        circle(d, S, 16, 14.5, 1.4, fill=True)
        circle(d, S, 16, 24, 1.5, fill=True)
    elif name == "net":
        # 三弧 wifi
        for r in (12.5, 8.5, 4.5):
            k = S / 32.0
            box = ((16 - r) * k, (22 - r) * k, (16 + r) * k, (22 + r) * k)
            d.arc(box, start=225, end=315, fill=255, width=max(1, int(round(2.4 * k))))
        circle(d, S, 16, 22.5, 2.0, fill=True)
    elif name == "time":
        circle(d, S, 16, 16, 11.5, fill=False, w=2.6)
        line(d, S, [(16, 9.5), (16, 16), (21, 19)], 2.6)
    elif name == "volume":
        poly(d, S, [(4, 12.5), (9, 12.5), (15, 7), (15, 25), (9, 19.5), (4, 19.5)])
        k = S / 32.0
        d.arc(((18 - 7) * k, (16 - 7) * k, (18 + 7) * k, (16 + 7) * k), start=-55, end=55, fill=255, width=max(1, int(round(2.4 * k))))
        d.arc(((18 - 11) * k, (16 - 11) * k, (18 + 11) * k, (16 + 11) * k), start=-55, end=55, fill=255, width=max(1, int(round(2.4 * k))))
    elif name == "battery":
        rrect(d, S, 4, 9, 22, 14, 3, width=2.6)
        rrect(d, S, 27, 13, 2.5, 6, 1.2)
        rrect(d, S, 7.5, 12.5, 10, 7, 1.2)
    elif name == "chart":
        rrect(d, S, 5, 18, 4.5, 9, 1)
        rrect(d, S, 13.5, 11, 4.5, 16, 1)
        rrect(d, S, 22, 5, 4.5, 22, 1)
    elif name == "media":
        poly(d, S, [(12, 8), (25, 7), (25, 11.5), (12, 12.5)])
        line(d, S, [(12, 10), (12, 22)], 2.6)
        line(d, S, [(25, 9.5), (25, 20)], 2.6)
        circle(d, S, 9, 22.5, 3.6, fill=True)
        circle(d, S, 22, 20.5, 3.6, fill=True)
    elif name == "play":
        poly(d, S, [(9, 6), (26, 16), (9, 26)])
    elif name == "pause":
        rrect(d, S, 7.5, 6.5, 6, 19, 1.5)
        rrect(d, S, 18.5, 6.5, 6, 19, 1.5)
    elif name == "prev":
        rrect(d, S, 6, 7, 3.5, 18, 1)
        poly(d, S, [(26, 7), (26, 25), (11, 16)])
    elif name == "next":
        rrect(d, S, 22.5, 7, 3.5, 18, 1)
        poly(d, S, [(6, 7), (6, 25), (21, 16)])
    elif name == "copy":
        rrect(d, S, 10, 5, 17, 19, 2.5, width=2.4)
        rrect(d, S, 5, 10, 17, 18, 2.5)
        d.rectangle((int(8 * S / 32), int(13 * S / 32), int(19 * S / 32), int(25 * S / 32)), fill=0)
    elif name == "paste":
        rrect(d, S, 6, 6, 20, 22, 3, width=2.4)
        rrect(d, S, 11, 3.5, 10, 5.5, 1.8)
        line(d, S, [(10, 15), (22, 15)], 2.0)
        line(d, S, [(10, 20), (19, 20)], 2.0)
    elif name == "add":
        line(d, S, [(16, 6), (16, 26)], 2.8)
        line(d, S, [(6, 16), (26, 16)], 2.8)
    elif name == "delete":
        line(d, S, [(6, 9.5), (26, 9.5)], 2.4)
        line(d, S, [(12, 6), (20, 6)], 2.4)
        line(d, S, [(8.5, 9.5), (10, 26), (22, 26), (23.5, 9.5)], 2.4, closed=True)
        line(d, S, [(13, 13.5), (13, 22)], 2.0)
        line(d, S, [(19, 13.5), (19, 22)], 2.0)
    elif name == "refresh":
        k = S / 32.0
        d.arc((5.5 * k, 5.5 * k, 26.5 * k, 26.5 * k), start=30, end=310, fill=255, width=max(1, int(round(2.6 * k))))
        poly(d, S, [(23.5, 4.5), (27, 12.5), (18.5, 11.5)])
    elif name == "note":
        rrect(d, S, 6, 4, 20, 24, 3, width=2.4)
        line(d, S, [(10.5, 11), (21.5, 11)], 2.0)
        line(d, S, [(10.5, 16), (21.5, 16)], 2.0)
        line(d, S, [(10.5, 21), (17.5, 21)], 2.0)
    else:
        raise KeyError(name)


ICONS = [
    "close", "back", "chevron-left", "chevron-right", "chevron-down", "settings", "service",
    "edit", "folder", "browse", "save", "calendar", "fallback", "cpu", "memory", "gpu",
    "disk", "net", "time", "volume", "battery", "chart", "media", "play", "pause",
    "prev", "next", "copy", "paste", "add", "delete", "refresh", "note",
]


def render(name, size):
    S = size * SS
    img = Image.new("L", (S, S), 0)
    d = ImageDraw.Draw(img)
    draw_icon(name, d, S)
    img = img.resize((size, size), Image.LANCZOS)
    rgba = Image.new("RGBA", (size, size), (255, 255, 255, 0))
    rgba.putalpha(img)
    # RGB 固定白色，透明通道承载形状；着色由宿主按主题正片叠底完成
    white = Image.new("RGBA", (size, size), (255, 255, 255, 0))
    white.putalpha(img)
    return white


def main():
    OUT.mkdir(parents=True, exist_ok=True)
    for name in ICONS:
        for suffix, size in SIZES:
            render(name, size).save(OUT / f"{name}{suffix}.png")
    print(f"generated {len(ICONS) * len(SIZES)} icons -> {OUT}")


if __name__ == "__main__":
    main()
