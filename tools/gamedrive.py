# Drives Flipping is Hard for FlippyOS tests: focus the game, press keys (scan codes), screenshot, run FlippyOS test commands.
# python tools/gamedrive.py focus | key <scan> [hold] | shot <file> | cmd "<line>" ... | log [n]
import ctypes, os, subprocess, sys, time
from ctypes import wintypes
GAME = r"C:\Program Files (x86)\Steam\steamapps\common\Flipping is Hard\BepInEx"
u = ctypes.windll.user32

class KI(ctypes.Structure):
    _fields_ = [("wVk", wintypes.WORD), ("wScan", wintypes.WORD), ("dwFlags", wintypes.DWORD), ("time", wintypes.DWORD), ("dwExtraInfo", ctypes.c_size_t)]
class INP(ctypes.Structure):
    class _U(ctypes.Union):
        _fields_ = [("ki", KI), ("pad", ctypes.c_byte * 32)]
    _anonymous_ = ("u",)
    _fields_ = [("type", wintypes.DWORD), ("u", _U)]

def key(scan, hold=0.08):
    ext = scan > 0xFF
    def send(up):
        i = INP(type=1); i.ki = KI(0, scan & 0xFF, 0x0008 | (0x0002 if up else 0) | (0x0001 if ext else 0), 0, 0)
        u.SendInput(1, ctypes.byref(i), ctypes.sizeof(i))
    send(False); time.sleep(hold); send(True)

def focus():
    h = u.FindWindowW('UnityWndClass', None)
    if not h: print("no game window"); return
    u.keybd_event(0x12, 0, 0, 0); u.SetForegroundWindow(h); u.keybd_event(0x12, 0, 2, 0)
    time.sleep(0.4)

def shot(path):
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", "ddagrab=output_idx=0:framerate=10:draw_mouse=0",
                    "-frames:v", "1", "-vf", "hwdownload,format=bgra,scale=1440:-2", path], check=True)

def cmd(*lines):
    with open(os.path.join(GAME, "FlippyOS_cmd.txt"), "a", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")

def log(n=15):
    with open(os.path.join(GAME, "LogOutput.log"), encoding="utf-8", errors="replace") as f:
        lines = [l.rstrip() for l in f if "FlippyOS" in l or "[cmd]" in l or "chrome]" in l]
    print("\n".join(lines[-n:]))

def click(x, y):
    u.SetCursorPos(int(x), int(y)); time.sleep(0.1)
    u.mouse_event(2, 0, 0, 0, 0); time.sleep(0.06); u.mouse_event(4, 0, 0, 0, 0)

if __name__ == "__main__":
    a = sys.argv[1:]
    while a:
        c = a.pop(0)
        if c == "focus": focus()
        elif c == "key": key(int(a.pop(0), 0), float(a.pop(0)) if a and a[0].replace('.', '').isdigit() and '.' in a[0] else 0.08)
        elif c == "shot": shot(a.pop(0))
        elif c == "cmd": cmd(a.pop(0))
        elif c == "click": click(float(a.pop(0)), float(a.pop(0)))
        elif c == "wait": time.sleep(float(a.pop(0)))
        elif c == "log": log(int(a.pop(0)) if a and a[0].isdigit() else 15)
