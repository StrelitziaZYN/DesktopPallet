#!/usr/bin/env python3
"""DesktopPallet V3.0 界面回归验证。

以 WinApp CLI (winapp run / winapp ui) 为主：用 UI Automation 断言窗口、AutomationId
与按钮行为；UIA 覆盖不到的真实输入（双击、拖拽、滚轮、右键）由 mouse.py 补测。
测试使用临时 DESKTOPPALLET_HOME 隔离，不改真实配置与部署目录。

用法（Git Bash / PowerShell 均可，需 Python 3 + WinApp CLI v0.8+）：
  python verification/verify.py
  python verification/verify.py --exe <path-to-DesktopPallet.exe>
  python verification/verify.py --widgets <dir-with-*.zip> --keep
"""
import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "src" / "DesktopPallet.WinUI" / "DesktopPallet.WinUI.csproj"
MOUSE = Path(__file__).with_name("mouse.py")
DEFAULT_WIDGETS = ROOT / "publish" / "widget-v3"
WINAPP = shutil.which("winapp") or "winapp"
ENV = os.environ.copy()
# winapp run 项目模式会调用 dotnet build，需指向工作区的 .NET 10 SDK
DOTNET10 = ROOT.parent / ".tools" / "dotnet10"
if (DOTNET10 / "dotnet.exe").exists():
    ENV["DOTNET_ROOT"] = str(DOTNET10)
    ENV["PATH"] = str(DOTNET10) + os.pathsep + ENV.get("PATH", "")

PASS, FAIL, WARN = "[PASS]", "[FAIL]", "[WARN]"
_results = []


def cli(*args, timeout=90):
    cmd = '"' + str(WINAPP) + '" ' + " ".join(
        ('"' + str(a) + '"') if " " in str(a) else str(a) for a in args
    )
    return subprocess.run(cmd, shell=True, capture_output=True, text=True,
                          timeout=timeout, env=ENV)


def python(*args):
    return subprocess.run([sys.executable, str(MOUSE), *[str(a) for a in args]],
                          capture_output=True, text=True, timeout=60, env=ENV)


def check(name, ok, detail=""):
    _results.append((name, bool(ok)))
    print(f"{PASS if ok else FAIL} {name}" + (f" — {detail}" if detail else ""))
    return ok


def warn(name, detail=""):
    print(f"{WARN} {name}" + (f" — {detail}" if detail else ""))


def ui_windows():
    r = cli("ui", "list-windows", "--json")
    try:
        return json.loads(r.stdout)
    except Exception:
        return []


def ui_inspect(hwnd, depth=4):
    r = cli("ui", "inspect", "-w", str(hwnd), "--depth", str(depth))
    out = r.stdout
    elements = {}
    pat = re.compile(r'^\s*(\S+)\s+(\S+)(?:\s+"(.*)")?\s+\((-?\d+),(-?\d+)\s+(\d+)x(\d+)\)', re.M)
    for m in pat.finditer(out):
        sid, ctype, label, x, y, w, h = m.groups()
        elements[sid] = dict(type=ctype, label=label or "", x=int(x), y=int(y),
                             w=int(w), h=int(h))
    return elements, out


def empty_point(elements, inspect_text):
    """从窗口矩形中选一个不落在任何已知控件上的点（用于空区拖动）。"""
    m = re.search(r'^\s*\S+\s+Pane\s+"DesktopPallet Tray"\s+\((-?\d+),(-?\d+)\s+(\d+)x(\d+)\)',
                  inspect_text, re.M)
    if not m:
        return None
    left, top, w, h = (int(v) for v in m.groups())
    occupied = [(v["x"], v["y"], v["w"], v["h"]) for k, v in elements.items()
                if k.startswith(("tray-item", "tray-title", "tray-settings",
                                 "tray-close", "tray-slot"))]
    for fy in (0.35, 0.5, 0.65, 0.8, 0.25):
        for fx in (0.2, 0.5, 0.8, 0.35, 0.65):
            x, y = left + int(w * fx), top + int(h * fy)
            if not any(ax <= x < ax + aw and ay <= y < ay + ah
                       for ax, ay, aw, ah in occupied):
                return x, y
    return None


def wait_for(predicate, seconds=20, interval=0.5):
    end = time.time() + seconds
    while time.time() < end:
        value = predicate()
        if value:
            return value
        time.sleep(interval)
    return None


def bounds(e):
    return e["x"] + e["w"] // 2, e["y"] + e["h"] // 2


class Verifier:
    def __init__(self, args):
        self.args = args
        self.home = Path(tempfile.mkdtemp(prefix="dp-verify-"))
        self.pids = set()
        self.log = self.home / "host.log"
        ENV["DESKTOPPALLET_HOME"] = str(self.home)

    def prepare(self):
        widgets = Path(self.args.widgets)
        (self.home / "widgets").mkdir(parents=True, exist_ok=True)
        (self.home / "config").mkdir(parents=True, exist_ok=True)
        zips = sorted(widgets.glob("*.zip"))
        for z in zips:
            shutil.copy2(z, self.home / "widgets" / z.name)
        folder = self.home / "testfolder"
        (folder / "sub").mkdir(parents=True, exist_ok=True)
        (folder / "a.txt").write_text("a", encoding="utf-8")
        (folder / "b.md").write_text("b", encoding="utf-8")
        cfg = {
            "schemaVersion": 2,
            "startWithWindows": False,
            "hasCreatedWidget": True,
            "themeMode": "system",
            "widgets": [
                {"id": "11111111111111111111111111111111", "kind": "folder-tray",
                 "widgetId": "dp.folder-tray", "folderPath": str(folder).replace("\\", "/"),
                 "displayName": "验证文件夹", "form": 0, "columns": 4, "rows": 4,
                 "x": 403, "y": 103, "visible": True, "isTray": False, "isFolder": False},
                {"id": "22222222222222222222222222222222", "kind": "system-resource",
                 "widgetId": "sample.system-resource", "folderPath": "",
                 "displayName": "系统资源", "form": 0, "columns": 4, "rows": 2,
                 "x": 160, "y": 700, "visible": True, "isTray": False, "isFolder": False},
            ],
        }
        (self.home / "config" / "config.json").write_text(
            json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")
        return check("隔离环境就绪（widgets 包 + 2 个实例配置）", len(zips) >= 2,
                     ", ".join(z.name for z in zips))

    def start(self):
        if self.args.exe:
            exe = Path(self.args.exe)
            subprocess.Popen([str(exe)], cwd=str(exe.parent), env=ENV)
            check("启动方式", True, "直接启动 " + exe.name)
        else:
            r = cli("run", str(PROJECT), "--detach")
            check("winapp run 启动", r.returncode == 0,
                  (r.stdout or r.stderr).strip().splitlines()[-1] if (r.stdout or r.stderr).strip() else "")
        windows = wait_for(lambda: [w for w in ui_windows()
                                    if w.get("title") == "DesktopPallet Tray"])
        if windows:
            self.pids = {w["processId"] for w in windows}
        return windows

    def assert_trays(self, windows):
        check("两个托盘窗口", len(windows) == 2,
              ", ".join(f"hwnd={w['hwnd']} {w['width']}x{w['height']}" for w in windows))
        folder = max(windows, key=lambda w: w["height"])
        sysres = min(windows, key=lambda w: w["height"])
        fe, _ = ui_inspect(folder["hwnd"])
        se, _ = ui_inspect(sysres["hwnd"])
        expected_folder = {"tray-item-0", "tray-item-1", "tray-item-2",
                           "tray-close", "tray-settings", "tray-title"}
        check("文件夹托盘 AutomationId（条目/关闭/设置/标题）",
              expected_folder.issubset(fe.keys()),
              ", ".join(sorted(k for k in fe if k.startswith("tray-"))))
        check("Shell 图标与标题文本",
              fe.get("tray-title", {}).get("label") == "验证文件夹"
              and any(v["type"] == "Image" for v in fe.values()))
        check("系统资源托盘 AutomationId",
              "tray-close" in se and "tray-settings" in se
              and sum(1 for k in se if k.startswith("tray-item-")) >= 4,
              ", ".join(sorted(k for k in se if k.startswith("tray-"))))
        return folder, sysres, fe, se

    def assert_commands(self, folder, sysres, fe, se):
        # UIA InvokePattern 进入系统资源设置帧
        r = cli("ui", "invoke", "tray-settings", "-w", str(sysres["hwnd"]))
        check("invoke tray-settings", r.returncode == 0)
        time.sleep(0.8)
        se2, _ = ui_inspect(sysres["hwnd"])
        self.assert_log("UIA 设置命令进入脚本组件", "tray-settings-requested")
        check("设置帧展开（左上返回槽位出现）", "tray-slot-topLeft" in se2,
              ", ".join(sorted(k for k in se2 if k.startswith("tray-slot"))))
        # 真实鼠标：双击文件夹条目 -> ShellExecute（日志 tray-open-item）
        item = fe.get("tray-item-0")
        if item:
            x, y = bounds(item)
            python("click", x, y, "left", 2)
            time.sleep(0.8)
            self.assert_log("真实鼠标双击打开条目", "tray-open-item")
        # 真实鼠标：滚轮整格滚动（设置帧条目位置变化）
        first = next((v for k, v in se2.items() if k == "tray-item-0"), None)
        if first:
            x, y = bounds(first)
            python("wheel", x, y, -1)
            time.sleep(0.6)
            se3, _ = ui_inspect(sysres["hwnd"])
            moved = "tray-item-0" not in se3 or se3["tray-item-0"]["y"] != first["y"]
            check("真实鼠标滚轮整格滚动", moved,
                  f"y {first['y']} -> {se3.get('tray-item-0', {}).get('y', 'offscreen')}")
        # 真实鼠标：空区拖动移动托盘并写入配置
        _, ftext = ui_inspect(folder["hwnd"])
        pt = empty_point(fe, ftext)
        if pt:
            python("drag", pt[0], pt[1], pt[0] + 112, pt[1] + 112)
            time.sleep(1.0)
            self.assert_log("真实鼠标拖动移动并提交位置", "tray-move-commit")
        else:
            warn("真实鼠标拖动移动", "未能从 UIA 推断窗口矩形，跳过")
        # UIA invoke 关闭托盘
        r = cli("ui", "invoke", "tray-close", "-w", str(folder["hwnd"]))
        check("invoke tray-close", r.returncode == 0)
        gone = wait_for(lambda: folder["hwnd"] not in
                        [w["hwnd"] for w in ui_windows()
                         if w.get("title") == "DesktopPallet Tray"], seconds=8)
        check("关闭后托盘窗口消失", gone is not None)

    def assert_manager(self):
        """托盘菜单 → 组件管理 → 关闭实例 → 重新启动（曾被重建列表清空选择打断）。"""
        import ctypes
        u = ctypes.windll.user32
        u.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
        host = u.FindWindowW("DesktopPalletTrayHost", None)
        if host:
            u.PostMessageW(host, 0x8014, 1, 0x205)  # WM_TRAY + WM_RBUTTONUP
            time.sleep(1.2)
        r = cli("ui", "invoke", "tray-menu-manager", "-a", "DesktopPallet")
        check("托盘菜单打开组件管理", r.returncode == 0)
        mgr = wait_for(lambda: next((w for w in ui_windows()
                                     if w.get("title") == "组件管理"), None), seconds=10)
        if not check("组件管理对话框出现", mgr is not None):
            return
        _, text = ui_inspect(mgr["hwnd"], 6)
        check("组件/实例两栏 AutomationId",
              "manager-components" in text and "manager-instances" in text)
        m = re.search(r"instance-action:([0-9a-fA-F]+)", text)
        if not check("实例管理含操作按钮", m is not None):
            return
        action = "instance-action:" + m.group(1)
        cli("ui", "invoke", action, "-w", str(mgr["hwnd"]))
        time.sleep(1.2)
        _, text2 = ui_inspect(mgr["hwnd"], 6)
        check("关闭后实例行保留且显示启动",
              action in text2 and "启动" in text2 and "配置保留" in text2)
        cfg = json.loads((self.home / "config" / "config.json").read_text(encoding="utf-8"))
        closed = next((w for w in cfg["widgets"] if w["id"] == m.group(1)), None)
        check("关闭写入 visible=false", closed is not None and not closed["visible"])
        cli("ui", "invoke", action, "-w", str(mgr["hwnd"]))
        time.sleep(1.2)
        cfg = json.loads((self.home / "config" / "config.json").read_text(encoding="utf-8"))
        restarted = next((w for w in cfg["widgets"] if w["id"] == m.group(1)), None)
        check("启动恢复 visible=true 并重建托盘",
              restarted is not None and restarted["visible"]
              and self.assert_log_quiet("widget-instance-start"))
        # 关闭组件管理对话框，避免遮挡后续真实鼠标操作
        u.PostMessageW(mgr["hwnd"], 0x0010, 0, 0)
        time.sleep(0.5)

    def assert_log_quiet(self, needle):
        text = self.log.read_text(encoding="utf-8", errors="ignore") if self.log.exists() else ""
        return needle in text

    def assert_log(self, name, needle):
        text = self.log.read_text(encoding="utf-8", errors="ignore") if self.log.exists() else ""
        check(name, needle in text, needle)

    def assert_logs(self):
        text = self.log.read_text(encoding="utf-8", errors="ignore") if self.log.exists() else ""
        check("组件加载 2 个", "widgets-loaded: 2" in text)
        check("亚克力/Mica 控制器可用", "backdrop-support acrylic=True mica=True" in text)
        check("无未处理异常", "unhandled:" not in text)
        check("无组件加载错误", "widget-load-error:" not in text)

    def cleanup(self):
        for pid in self.pids:
            subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"],
                           capture_output=True, text=True)
        if not self.args.keep:
            shutil.rmtree(self.home, ignore_errors=True)
            print(f"临时 HOME 已清理：{self.home}")
        else:
            print(f"临时 HOME 保留：{self.home}")

    def run(self):
        print(f"repo   : {ROOT}")
        print(f"HOME   : {self.home}")
        try:
            if not self.prepare():
                return 1
            windows = self.start()
            if not windows:
                check("启动后出现托盘窗口", False,
                      "日志：" + (self.log.read_text(encoding="utf-8", errors="ignore")[-500:]
                                  if self.log.exists() else "(无)"))
                return 1
            folder, sysres, fe, se = self.assert_trays(windows)
            self.assert_manager()
            # 实例关闭/启动会重建托盘窗口，hwnd 与 UIA 元素需要重新获取
            refreshed = wait_for(lambda: [w for w in ui_windows()
                                          if w.get("title") == "DesktopPallet Tray"]
                                 if len([w for w in ui_windows()
                                         if w.get("title") == "DesktopPallet Tray"]) == 2 else None,
                                 seconds=10)
            if refreshed:
                folder = max(refreshed, key=lambda w: w["height"])
                sysres = min(refreshed, key=lambda w: w["height"])
                fe, _ = ui_inspect(folder["hwnd"])
                se, _ = ui_inspect(sysres["hwnd"])
            self.assert_commands(folder, sysres, fe, se)
            self.assert_logs()
        finally:
            self.cleanup()
        failed = [n for n, ok in _results if not ok]
        print(f"\n{len(_results) - len(failed)}/{len(_results)} 项通过")
        if failed:
            print("失败项：" + "; ".join(failed))
        return 1 if failed else 0


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--exe", help="直接启动指定 exe（默认用 winapp run 项目模式）")
    ap.add_argument("--widgets", default=str(DEFAULT_WIDGETS), help="组件 zip 所在目录")
    ap.add_argument("--keep", action="store_true", help="保留临时 HOME 便于排查")
    sys.exit(Verifier(ap.parse_args()).run())
