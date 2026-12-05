# Builds FlippyOS.dll with Unity's bundled Roslyn (no .NET SDK on this PC) and embeds the rendered art.
# python tools/build.py [--install]
import glob, os, shutil, subprocess, sys

GAME = r"C:\Program Files (x86)\Steam\steamapps\common\Flipping is Hard"
UNITY = r"C:\Program Files\Unity\Hub\Editor\6000.0.66f1\Editor\Data"
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "bin", "FlippyOS.dll")
os.makedirs(os.path.dirname(OUT), exist_ok=True)

lines = ["-nologo", "-nostdlib", "-target:library", "-langversion:10", "-unsafe", "-optimize", "-deterministic",
         "-nowarn:CS1701,CS1702,CS0618", f'-out:"{OUT}"']
dotnet = os.path.join(GAME, "dotnet")
for f in sorted(os.listdir(dotnet)):
    if f.endswith(".dll") and "Native" not in f and (f in ("mscorlib.dll", "netstandard.dll") or f.startswith("System.")):
        lines.append(f'-r:"{os.path.join(dotnet, f)}"')
for f in ["BepInEx.Core", "BepInEx.Unity.IL2CPP", "BepInEx.Unity.Common", "0Harmony", "Il2CppInterop.Runtime", "Il2CppInterop.Common"]:
    lines.append(f'-r:"{os.path.join(GAME, "BepInEx", "core", f + ".dll")}"')
interop = os.path.join(GAME, "BepInEx", "interop")
for f in sorted(os.listdir(interop)):
    if f.endswith(".dll") and f != "UnityEngine.dll":
        lines.append(f'-r:"{os.path.join(interop, f)}"')

res = []
import shutil as _sh
for p in sorted(glob.glob(os.path.join(ROOT, "art", "out", "pages", "*.jpg"))):
    if not os.path.basename(p).startswith("_"): res.append((p, "pages/" + os.path.basename(p)))
for p in sorted(glob.glob(os.path.join(ROOT, "art", "out", "glyphs", "*.png"))): res.append((p, "glyphs/" + os.path.basename(p)))
for p in sorted(glob.glob(os.path.join(ROOT, "art", "out", "sprites", "*.png"))): res.append((p, "sprites/" + os.path.basename(p)))
res.append((os.path.join(ROOT, "art", "out", "layout.json"), "layout.json"))
for p in sorted(glob.glob(os.path.join(ROOT, "web", "*.html"))): res.append((p, "web/" + os.path.basename(p)))
for p, n in res: lines.append(f'-resource:"{p}",{n}')
for f in sorted(glob.glob(os.path.join(ROOT, "src", "*.cs"))): lines.append(f'"{f}"')

rsp = os.path.join(ROOT, "_private", "flippyos.rsp")
os.makedirs(os.path.dirname(rsp), exist_ok=True)
open(rsp, "w", encoding="utf-8").write("\n".join(lines) + "\n")
r = subprocess.run([os.path.join(UNITY, "NetCoreRuntime", "dotnet.exe"), os.path.join(UNITY, "DotNetSdkRoslyn", "csc.dll"), "-noconfig", "@" + rsp])
if r.returncode: sys.exit(r.returncode)
print("built", OUT, os.path.getsize(OUT) // 1024, "KB,", len(res), "resources")
if "--install" in sys.argv:
    dst = os.path.join(GAME, "BepInEx", "plugins", "FlippyOS", "FlippyOS.dll")
    shutil.copy2(OUT, dst)
    print("installed", dst)
