"""真实鼠标输入补测（UIA 覆盖不到的双击/拖拽/右键/滚轮）。

用法：
  python mouse.py move <x> <y>
  python mouse.py click <x> <y> [left|right] [次数]
  python mouse.py drag <x1> <y1> <x2> <y2> [步数]
  python mouse.py wheel <x> <y> <格数>        # 正数向上，负数向下

坐标是物理屏幕像素；调用前设置 Per-Monitor V2 感知，避免 DPI 缩放导致的坐标偏移。
"""
import ctypes
import sys
import time

u = ctypes.windll.user32
u.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))

LEFT_DOWN, LEFT_UP = 0x0002, 0x0004
RIGHT_DOWN, RIGHT_UP = 0x0008, 0x0010
WHEEL = 0x0800


def move(x, y):
    u.SetCursorPos(int(x), int(y))
    time.sleep(0.05)


def down(btn="left"):
    u.mouse_event(RIGHT_DOWN if btn == "right" else LEFT_DOWN, 0, 0, 0, 0)


def up(btn="left"):
    u.mouse_event(RIGHT_UP if btn == "right" else LEFT_UP, 0, 0, 0, 0)


def click(x, y, btn="left", count=1):
    move(x, y)
    for _ in range(count):
        down(btn)
        time.sleep(0.03)
        up(btn)
        time.sleep(0.08)


def drag(x1, y1, x2, y2, steps=20):
    move(x1, y1)
    down()
    time.sleep(0.1)
    for i in range(1, steps + 1):
        move(x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps)
        time.sleep(0.015)
    time.sleep(0.1)
    up()


def wheel(x, y, notches):
    move(x, y)
    for _ in range(abs(int(notches))):
        delta = 120 if int(notches) > 0 else -120
        u.mouse_event(WHEEL, 0, 0, ctypes.c_uint(delta).value, 0)
        time.sleep(0.2)


if __name__ == "__main__":
    cmd = sys.argv[1]
    if cmd == "move":
        move(int(sys.argv[2]), int(sys.argv[3]))
    elif cmd == "click":
        click(int(sys.argv[2]), int(sys.argv[3]),
              sys.argv[4] if len(sys.argv) > 4 else "left",
              int(sys.argv[5]) if len(sys.argv) > 5 else 1)
    elif cmd == "drag":
        drag(*[int(a) for a in sys.argv[2:6]],
             int(sys.argv[6]) if len(sys.argv) > 6 else 20)
    elif cmd == "wheel":
        wheel(int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4]))
    else:
        raise SystemExit(__doc__)
    print("ok")
