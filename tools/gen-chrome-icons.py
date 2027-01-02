#!/usr/bin/env python3
"""生成内置图标包 dp.chrome-icons 的单色透明蒙版图标（base/@2x/@3x）。

图标来源：Material Symbols Outlined（Google，Apache-2.0），与 Noto Sans 同属
Google 字体/图标体系，线性风格一致。子集 TTF 与许可证存于 tools/fonts/，
通过 PUA 码位直接从字体栅格化（无需系统字体、无需连字引擎），
可离线复现，且运行期只分发 PNG，不依赖任何字体文件。

输出目录：publish/builtin/dp.chrome-icons/assets/icons/
"""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "publish" / "builtin" / "dp.chrome-icons" / "assets" / "icons"
FONT = ROOT / "tools" / "fonts" / "MaterialSymbolsOutlined-subset.ttf"
SIZES = [("", 32), ("@2x", 64), ("@3x", 96)]
SS = 4  # 超采样倍数
INK_RATIO = 0.95  # Material Symbols 24px em 内墨迹约占 0.83em，使成图墨迹比例与原版接近

# 名称 -> Material Symbols PUA 码位（由子集字体 GSUB 提取，与 tools/fonts/NOTICE.txt 一致）
GLYPHS = {
    "close": 0xE5CD,          # close
    "back": 0xE5C4,           # arrow_back
    "chevron-left": 0xE5CB,   # chevron_left
    "chevron-right": 0xE5CC,  # chevron_right
    "chevron-down": 0xE5CF,   # expand_more
    "settings": 0xE8B8,       # settings
    "service": 0xF8CD,        # build
    "edit": 0xF097,           # edit
    "folder": 0xE2C7,         # folder
    "browse": 0xE2C8,         # folder_open
    "save": 0xE161,           # save
    "calendar": 0xEBCC,       # calendar_month
    "fallback": 0xE8FD,       # help
    "cpu": 0xE30D,            # developer_board
    "memory": 0xE322,         # memory
    "gpu": 0xE30D,            # developer_board
    "disk": 0xF20E,           # database
    "net": 0xE63E,            # wifi
    "time": 0xEFD6,           # schedule
    "volume": 0xE050,         # volume_up
    "battery": 0xE1A5,        # battery_full
    "chart": 0xF190,          # monitoring
    "media": 0xE405,          # music_note
    "play": 0xE037,           # play_arrow
    "pause": 0xE034,          # pause
    "prev": 0xE045,           # skip_previous
    "next": 0xE044,           # skip_next
    "copy": 0xE14D,           # content_copy
    "paste": 0xE14F,          # content_paste
    "add": 0xE145,            # add
    "delete": 0xE92E,         # delete
    "refresh": 0xE5D5,        # refresh
    "note": 0xE873,           # description
}


def render(name, size):
    """在 size×size 画布中按居中行框绘制字形，输出白色 RGB + 透明蒙版。"""
    S = size * SS
    font = ImageFont.truetype(str(FONT), max(8, int(round(S * INK_RATIO))))
    ch = chr(GLYPHS[name])
    img = Image.new("L", (S, S), 0)
    d = ImageDraw.Draw(img)
    ascent, descent = font.getmetrics()
    baseline = (S - (ascent + descent)) / 2.0 + ascent
    x = (S - font.getlength(ch)) / 2.0
    d.text((x, baseline), ch, font=font, fill=255, anchor="ls")
    img = img.resize((size, size), Image.LANCZOS)
    rgba = Image.new("RGBA", (size, size), (255, 255, 255, 0))
    rgba.putalpha(img)
    return rgba


def main():
    OUT.mkdir(parents=True, exist_ok=True)
    for name in GLYPHS:
        for suffix, size in SIZES:
            render(name, size).save(OUT / f"{name}{suffix}.png")
    # 应用标识为原色 PNG（不经着色），与 app.ico / 任务栏托盘图标同源
    app_icon = ROOT / "preview" / "desktop-pallet-icon.png"
    if app_icon.exists():
        (OUT / "dp.app.png").write_bytes(app_icon.read_bytes())
    print(f"generated {len(GLYPHS) * len(SIZES)} icons from Material Symbols Outlined -> {OUT}")


if __name__ == "__main__":
    main()
