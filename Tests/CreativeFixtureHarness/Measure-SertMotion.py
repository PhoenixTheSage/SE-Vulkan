"""Lag of SE-RT's bounce from a Run-Isolated -SeRt -SeRtMotion Reports folder.

Light changes: remaining = share of the change still to go (1 = nothing followed, 0 = settled).
Strafe: mean absolute difference from the settled capture at the same final position.
The HUD (bottom 90 rows, top-right notice) is excluded.
"""
import csv, os, sys
import numpy as np
from PIL import Image

folder = sys.argv[1]
def load(name):
    image = Image.open(os.path.join(folder, name + ".png")).convert("RGB")
    pixels = (np.asarray(image, dtype=np.float64) / 255) ** 2.2
    return (pixels @ [.2126, .7152, .0722])[40:-90]
rows = list(csv.reader(open(os.path.join(folder, "sert-motion.csv"))))
frames = {r[0]: int(r[2].split("composed ")[1].split(";")[0]) for r in rows}
delays = {r[0]: float(r[1]) for r in rows}
for change in ("dim", "raise"):
    before, settled = load(f"motion-{change}-before"), load(f"motion-{change}-settled")
    span = np.median(before) - np.median(settled)
    print(f"{change}: before median {np.median(before):.4f} mean {before.mean():.4f}, settled median {np.median(settled):.4f} mean {settled.mean():.4f}")
    for i in range(8):
        name = f"motion-{change}-{i}"; now = load(name)
        print(f"  {delays[name]:5.2f} s  frame +{frames[name]-frames[f'motion-{change}-before']:4d}  remaining {(np.median(now)-np.median(settled))/span:6.2f} (mean {(now.mean()-settled.mean())/(before.mean()-settled.mean()):.2f})")
for change in ("strafe", "strafe-final"):
    settled = load(f"motion-{change}-settled")
    print(f"{change}: settled mean {settled.mean():.4f}")
    for i in range(8):
        name = f"motion-{change}-{i}"; now = load(name)
        print(f"  {delays[name]:5.2f} s  |diff| {np.abs(now-settled).mean():.4f}  mean {now.mean():.4f}")
