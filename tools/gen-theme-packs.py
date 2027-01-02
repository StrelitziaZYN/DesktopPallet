#!/usr/bin/env python3
"""生成主题包（图标包 / 背景包）zip 到 publish/theme/。

产物（文件名 <id>.zip，结构见 docs/theme-spec-v1.md）：
  publish/theme/icons/dp.fluent-ui-icons.zip       Fluent UI 图标包（默认）
  publish/theme/icons/dp.chrome-icons.zip          Material Symbols 图标包（原内置图标集原样重打包）
  publish/theme/backgrounds/dp.fluent-ui-background.zip  Fluent UI 背景包（默认）
  publish/theme/backgrounds/dp.liquid-glass.zip    默认面板外观的静态背景图
  publish/theme/backgrounds/dp.pure-color.zip      纯色明暗背景（纯白 / 纯黑按系统明暗切换，不透明度 90%）

dp.fluent-ui-icons 图标源：Microsoft Fluent UI System Icons
（https://github.com/microsoft/fluentui-system-icons，MIT License），
24px（个别仅 16/20px）regular SVG 经 resvg 光栅化为 32 / @2x 64 / @3x 96
单色透明蒙版 PNG（与 dp.chrome-icons 同构，宿主按主题色正片叠底着色）。

前置依赖（仅重新生成 Fluent 图标时需要）：
  1) 官方 SVG：npm pack @fluentui/svg-icons && 解压 package/icons
  2) resvg：npm install @resvg/resvg-js
默认去工作区 environments/.tmp 下查找，可用参数覆盖。

用法：
  python tools/gen-theme-packs.py [--fluent-icons-dir DIR] [--resvg-modules DIR]
                                  [--deploy-dir DIR]
"""
from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import tempfile
import zipfile
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageOps

REPO = Path(__file__).resolve().parent.parent
WS = REPO.parent
DEFAULT_FLUENT_DIR = WS / "environments" / ".tmp" / "fluent-svg" / "package" / "icons"
DEFAULT_RESVG_MODULES = WS / "environments" / ".tmp" / "svgrender" / "node_modules"
DEFAULT_DEPLOY_DIR = Path(r"E:\系统工具\DesktopPallet")

OUT_ROOT = REPO / "publish" / "theme"
CHROME_SRC = REPO / "publish" / "builtin" / "dp.chrome-icons"

SIZES = [("", 32), ("@2x", 64), ("@3x", 96)]
ZIP_DATE = (2026, 1, 1, 0, 0, 0)

# 内置图标基名 -> Fluent UI System Icons 的 24px regular 文件名（不含 _regular.svg）。
# 个别图标官方仅提供 16/20px（如 memory），按 viewBox 等比缩放至同一画布。
FLUENT_ICONS = {
    "add": "add_24",
    "back": "arrow_left_24",
    "battery": "battery_10_24",
    "browse": "folder_open_24",
    "calendar": "calendar_24",
    "chart": "data_area_24",
    "chevron-down": "chevron_down_24",
    "chevron-left": "chevron_left_24",
    "chevron-right": "chevron_right_24",
    "close": "dismiss_24",
    "copy": "copy_24",
    "cpu": "developer_board_24",
    "delete": "delete_24",
    "disk": "hard_drive_24",
    "edit": "edit_24",
    "fallback": "question_circle_24",
    "folder": "folder_24",
    "gpu": "desktop_24",
    "media": "music_note_2_24",
    "memory": "ram_20",
    "net": "wifi_1_24",
    "next": "next_24",
    "note": "note_24",
    "paste": "clipboard_paste_24",
    "pause": "pause_24",
    "play": "play_24",
    "prev": "previous_24",
    "refresh": "arrow_clockwise_24",
    "save": "save_24",
    "service": "wrench_24",
    "settings": "settings_24",
    "time": "clock_24",
    "volume": "speaker_2_24",
}


# ---------------------------------------------------------------- 通用工具

def write_zip(zip_path: Path, manifest: dict, files: dict[str, bytes]) -> None:
    """确定性打包：manifest.json 在首，其余按路径排序，固定时间戳。"""
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        def put(name: str, data: bytes) -> None:
            zi = zipfile.ZipInfo(name, date_time=ZIP_DATE)
            zi.compress_type = zipfile.ZIP_DEFLATED
            zi.external_attr = 0o644 << 16
            z.writestr(zi, data)

        put("manifest.json", (json.dumps(manifest, ensure_ascii=False, indent=2) + "\n").encode("utf-8"))
        for name in sorted(files):
            put(name, files[name])


def chrome_aliases() -> dict[str, str]:
    """读取现有内置图标包别名表（剔除不可覆盖的 dp.app）。"""
    manifest = json.loads((CHROME_SRC / "manifest.json").read_text(encoding="utf-8"))
    return {k: v for k, v in manifest["icons"].items() if k != "dp.app"}


def base_name(asset: str) -> str:
    """assets/icons/back.png -> back"""
    return Path(asset).stem


# ---------------------------------------------------------------- 图标包

def white_mask_from_render(png_bytes_path: Path, out_path: Path) -> None:
    """把黑/彩色字形 PNG 转为白色 RGB + 原 alpha 的单色蒙版。"""
    im = Image.open(png_bytes_path).convert("RGBA")
    alpha = im.getchannel("A")
    out = Image.new("RGBA", im.size, (255, 255, 255, 0))
    out.putalpha(alpha)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out.save(out_path, optimize=True)


def build_fluent_icons(fluent_dir: Path, resvg_modules: Path, build_dir: Path) -> dict[str, bytes]:
    missing = [f"{v}_regular.svg" for v in FLUENT_ICONS.values() if not (fluent_dir / f"{v}_regular.svg").is_file()]
    if missing:
        raise SystemExit(f"缺少 Fluent SVG：{missing}（目录 {fluent_dir}）")

    raw_dir = build_dir / "raw"
    raw_dir.mkdir(parents=True, exist_ok=True)
    jobs = []
    for base, svg in FLUENT_ICONS.items():
        for suffix, size in SIZES:
            jobs.append({
                "svg": str(fluent_dir / f"{svg}_regular.svg"),
                "out": str(raw_dir / f"{base}{suffix}.png"),
                "size": size,
            })
    jobs_path = build_dir / "render-jobs.json"
    jobs_path.write_text(json.dumps(jobs), encoding="utf-8")
    env = dict(os.environ)
    env["NODE_PATH"] = str(resvg_modules)
    subprocess.run(["node", str(REPO / "tools" / "render-svg.cjs"), str(jobs_path)], check=True, env=env)

    files: dict[str, bytes] = {}
    out_dir = build_dir / "fluent-assets"
    for base in FLUENT_ICONS:
        for suffix, _ in SIZES:
            out_path = out_dir / f"{base}{suffix}.png"
            white_mask_from_render(raw_dir / f"{base}{suffix}.png", out_path)
            files[f"assets/icons/{base}{suffix}.png"] = out_path.read_bytes()
    return files


def build_fluent_icons_zip(fluent_dir: Path, resvg_modules: Path, build_dir: Path) -> Path:
    files = build_fluent_icons(fluent_dir, resvg_modules, build_dir)
    aliases = chrome_aliases()
    icons: dict[str, str] = {}
    for alias, src_asset in aliases.items():
        base = base_name(src_asset)
        if base not in FLUENT_ICONS:
            raise SystemExit(f"别名 {alias} 指向的图标 {base} 未在 FLUENT_ICONS 中映射")
        icons[alias] = f"assets/icons/{base}.png"
    manifest = {
        "schemaVersion": 1,
        "kind": "icons",
        "id": "dp.fluent-ui-icons",
        "name": "Fluent UI 图标",
        "version": "1.0.0",
        "description": "Fluent 2 风格单色蒙版图标集（源自 microsoft/fluentui-system-icons，MIT License）",
        "author": "DesktopPallet",
        "icons": icons,
    }
    out = OUT_ROOT / "icons" / "dp.fluent-ui-icons.zip"
    write_zip(out, manifest, files)
    return out


def build_chrome_icons_zip() -> Path:
    aliases = chrome_aliases()
    icons: dict[str, str] = {}
    files: dict[str, bytes] = {}
    for alias, asset in aliases.items():
        p = CHROME_SRC / asset
        if not p.is_file():
            raise SystemExit(f"内置图标资源缺失：{p}")
        icons[alias] = asset
        files[asset] = p.read_bytes()
    manifest = {
        "schemaVersion": 1,
        "kind": "icons",
        "id": "dp.chrome-icons",
        "name": "Material Symbols",
        "version": "1.0.0",
        "description": "Material Symbols Outlined 单色蒙版图标集（Google Material Symbols，Apache-2.0）",
        "author": "DesktopPallet",
        "icons": icons,
    }
    out = OUT_ROOT / "icons" / "dp.chrome-icons.zip"
    write_zip(out, manifest, files)
    return out


# ---------------------------------------------------------------- 背景包

SMALL = (160, 100)
FULL = (1600, 1000)


def _linear(size: tuple[int, int], c0: tuple[int, int, int], c1: tuple[int, int, int], angle: float) -> Image.Image:
    g = Image.linear_gradient("L").resize(size, Image.BICUBIC)
    if angle:
        g = Image.linear_gradient("L").rotate(angle, resample=Image.BICUBIC).resize(size, Image.BICUBIC)
    return ImageOps.colorize(g, c0, c1).convert("RGB")


def render_background(base_top, base_bottom, blobs, blur: float = 0.0) -> Image.Image:
    """blobs: [(cx, cy, rx, ry, (r,g,b), opacity)]，比例均为相对画布宽高。
    先在小画布上用高斯模糊椭圆叠加出柔和色团，再上采样到 1600x1000，避免色带与硬边。"""
    w, h = SMALL
    img = _linear(SMALL, base_top, base_bottom, 0.0)
    for cx, cy, rx, ry, color, opacity in blobs:
        mask = Image.new("L", SMALL, 0)
        ImageDraw.Draw(mask).ellipse(
            [(cx - rx) * w, (cy - ry) * h, (cx + rx) * w, (cy + ry) * h],
            fill=int(255 * opacity),
        )
        mask = mask.filter(ImageFilter.GaussianBlur(radius=max(4.0, min(rx * w, ry * h) * 0.6)))
        img = Image.composite(Image.new("RGB", SMALL, color), img, mask)
    img = img.resize(FULL, Image.BICUBIC)
    if blur > 0:
        img = img.filter(ImageFilter.GaussianBlur(blur))
    return img


def jpeg_bytes(img: Image.Image) -> bytes:
    from io import BytesIO
    buf = BytesIO()
    img.save(buf, "JPEG", quality=88, optimize=True, progressive=True)
    return buf.getvalue()


def build_fluent_background_zip() -> Path:
    # 浅色：柔和马卡龙渐变（蓝 / 紫 / 青 / 暖杏），低饱和保证面板前景可读
    light = render_background(
        (241, 245, 252), (229, 236, 248),
        [
            (0.08, 0.05, 0.46, 0.52, (150, 194, 255), 0.70),
            (0.92, 0.06, 0.40, 0.48, (188, 168, 255), 0.45),
            (0.86, 0.95, 0.42, 0.46, (140, 222, 246), 0.38),
            (0.06, 0.96, 0.38, 0.42, (255, 214, 176), 0.32),
        ],
    )
    # 深色：深海军蓝底 + 少量冷色辉光
    dark = render_background(
        (13, 18, 29), (22, 28, 42),
        [
            (0.12, 0.08, 0.48, 0.55, (42, 92, 198), 0.50),
            (0.90, 0.10, 0.42, 0.50, (96, 70, 178), 0.40),
            (0.82, 0.94, 0.42, 0.46, (26, 118, 148), 0.30),
            (0.08, 0.94, 0.36, 0.40, (142, 92, 50), 0.22),
        ],
    )
    files = {
        "assets/bg.jpg": jpeg_bytes(light),
        "assets/bg.dark.jpg": jpeg_bytes(dark),
    }
    manifest = {
        "schemaVersion": 1,
        "kind": "background",
        "id": "dp.fluent-ui-background",
        "name": "Fluent UI 背景",
        "version": "1.0.0",
        "description": "Fluent 2 风格柔和渐变背景（按深浅色自动切换变体）",
        "author": "DesktopPallet",
        "background": {
            "asset": "assets/bg.jpg",
            "fit": "cover",
            "align": "center",
            "opacity": 0.90,
            "dim": 0.35,
        },
    }
    out = OUT_ROOT / "backgrounds" / "dp.fluent-ui-background.zip"
    write_zip(out, manifest, files)
    return out


def build_liquid_glass_zip() -> Path:
    # 浅色：近白玻璃底 + 左上高光 + 右下浅蓝灰收边
    light = render_background(
        (252, 253, 255), (233, 239, 248),
        [
            (0.12, 0.02, 0.50, 0.50, (255, 255, 255), 0.90),
            (0.92, 0.10, 0.36, 0.44, (228, 238, 253), 0.50),
            (0.90, 0.98, 0.40, 0.42, (208, 220, 240), 0.50),
            (0.42, 0.45, 0.34, 0.40, (255, 255, 255), 0.28),
        ],
    )
    # 深色：石墨蓝黑 + 顶部微光
    dark = render_background(
        (34, 38, 47), (19, 22, 28),
        [
            (0.14, 0.02, 0.48, 0.50, (70, 78, 96), 0.50),
            (0.90, 0.96, 0.42, 0.44, (10, 13, 20), 0.50),
            (0.44, 0.40, 0.32, 0.36, (54, 60, 74), 0.28),
        ],
    )
    files = {
        "assets/glass.jpg": jpeg_bytes(light),
        "assets/glass.dark.jpg": jpeg_bytes(dark),
    }
    manifest = {
        "schemaVersion": 1,
        "kind": "background",
        "id": "dp.liquid-glass",
        "name": "Liquid Glass",
        "version": "1.0.0",
        "description": "默认面板外观的静态背景图（高光玻璃质感，按深浅色切换变体）",
        "author": "DesktopPallet",
        "background": {
            "asset": "assets/glass.jpg",
            "fit": "stretch",
            "align": "center",
            "opacity": 0.90,
            "dim": 0.0,
        },
    }
    out = OUT_ROOT / "backgrounds" / "dp.liquid-glass.zip"
    write_zip(out, manifest, files)
    return out


def build_pure_color_background_zip() -> Path:
    """纯色背景包（明暗双变体）：assets/bg.png 纯黑（深色默认）、assets/bg.light.png 纯白（浅色变体）；
    宿主按当前明暗选择变体（PackageAssetStore.ResolveVariant：*.light.* / *.dark.*），
    托盘右键菜单切换深浅色后自动换用对应底色。不透明度由 manifest 的 opacity 控制（0.90 = 90%）。"""
    from io import BytesIO

    def solid(rgb: tuple[int, int, int]) -> bytes:
        buf = BytesIO()
        Image.new("RGB", (64, 64), rgb).save(buf, "PNG", optimize=True)
        return buf.getvalue()

    files = {
        "assets/bg.png": solid((0, 0, 0)),       # 深色默认：纯黑底
        "assets/bg.light.png": solid((255, 255, 255)),  # 浅色变体：纯白底
    }
    manifest = {
        "schemaVersion": 1,
        "kind": "background",
        "id": "dp.pure-color",
        "name": "纯色背景",
        "version": "1.0.0",
        "description": "纯白 / 纯黑纯色背景（按明暗切换，不透明度 90%）",
        "author": "DesktopPallet",
        "background": {
            "asset": "assets/bg.png",
            "fit": "cover",
            "align": "center",
            "opacity": 0.90,
            "dim": 0.0,
        },
    }
    out = OUT_ROOT / "backgrounds" / "dp.pure-color.zip"
    write_zip(out, manifest, files)
    return out


# ---------------------------------------------------------------- 入口

def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--fluent-icons-dir", default=str(DEFAULT_FLUENT_DIR))
    ap.add_argument("--resvg-modules", default=str(DEFAULT_RESVG_MODULES))
    ap.add_argument("--deploy-dir", default="", help="可选：复制 zip 到 <dir>/theme/icons 与 <dir>/theme/backgrounds")
    args = ap.parse_args()

    with tempfile.TemporaryDirectory(prefix="dp-theme-") as tmp:
        fluent_zip = build_fluent_icons_zip(Path(args.fluent_icons_dir), Path(args.resvg_modules), Path(tmp))
    chrome_zip = build_chrome_icons_zip()
    fluent_bg = build_fluent_background_zip()
    glass_bg = build_liquid_glass_zip()
    pure_bg = build_pure_color_background_zip()
    # 旧的两个独立纯色包已合并为 dp.pure-color（明暗双变体），清理旧产物避免重复列出。
    for old_name in ("dp.pure-white.zip", "dp.pure-black.zip"):
        old_path = OUT_ROOT / "backgrounds" / old_name
        if old_path.exists():
            old_path.unlink()
    outs = [fluent_zip, chrome_zip, fluent_bg, glass_bg, pure_bg]
    for p in outs:
        print(f"{p.relative_to(REPO)}  {p.stat().st_size} B")

    if args.deploy_dir:
        deploy = Path(args.deploy_dir)
        # 合并后的旧纯色包从部署目录移除（与 publish 保持一致）
        for old_name in ("dp.pure-white.zip", "dp.pure-black.zip"):
            old_dst = deploy / "theme" / "backgrounds" / old_name
            if old_dst.exists():
                old_dst.unlink()
                print(f"removed -> {old_dst}")
        for p in outs:
            kind = p.parent.name  # icons / backgrounds
            dst = deploy / "theme" / kind / p.name
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(p, dst)
            print(f"deployed -> {dst}")


if __name__ == "__main__":
    main()
