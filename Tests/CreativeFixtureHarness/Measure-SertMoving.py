"""Measure-SertMoving.py <Reports> [view x y [file]]: how far each denoiser's picture is from the resting reference (Run-Isolated -SeRtMoving).

patch: brightness error between 4 and 32 pixels wide, the size of splotches; speck: error finer than that; tone: overall brightness.
moved: patch against the same denoiser's own resting picture, what movement alone adds; a save changes with time, and these are seconds apart.
All in 8-bit steps, on the picture shifted to fit the reference, since a moving shot is taken a frame or so beside the pose.
With a view and a corner, writes crops of every picture there side by side to crops.png or the file named."""
import glob, os, sys
import numpy as np
from PIL import Image, ImageDraw

R = sys.argv[1]
def load(path): return np.asarray(Image.open(path).convert('RGB')).astype(np.float32)
def luma(a): return a @ np.array([.2126, .7152, .0722], np.float32)
def blur(a, s):
    k = np.exp(-.5 * (np.arange(-int(3 * s), int(3 * s) + 1) / s) ** 2); n, m = a.shape; h, w = n + len(k), m + len(k)
    f = np.fft.rfft2(a, (h, w)) * np.fft.fft(k / k.sum(), h)[:, None] * np.fft.rfft(k / k.sum(), w)[None, :]; r = int(3 * s)
    return np.fft.irfft2(f, (h, w))[r:r + n, r:r + m]
# The part of the picture without the game's own displays.
def area(a): h, w = a.shape[:2]; return a[int(h * .1):int(h * .72), int(w * .04):int(w * .84)]
def fit(a, b, reach=48):
    x, y = blur(a, 1.5), blur(b, 1.5); x = x - blur(x, 12); y = y - blur(y, 12); x /= np.abs(x).mean() + 1; y /= np.abs(y).mean() + 1
    c = np.fft.irfft2(np.fft.rfft2(np.clip(x, -4, 4)) * np.conj(np.fft.rfft2(np.clip(y, -4, 4))), x.shape)
    c = np.roll(c, (reach, reach), (0, 1))[:2 * reach + 1, :2 * reach + 1]; at = np.unravel_index(c.argmax(), c.shape); return at[0] - reach, at[1] - reach
def against(a, ref):
    dy, dx = fit(a, ref); m = 50; h, w = ref.shape
    d = a[m + dy:h - m + dy, m + dx:w - m + dx] - ref[m:h - m, m:w - m]; e = blur(d, 4); f = e - blur(d, 32)
    return np.sqrt(np.mean(f ** 2)), np.sqrt(np.mean((d - e) ** 2)), d.mean(), dx, dy
def main():
    views = sorted({os.path.basename(p).split('-')[0] for p in glob.glob(R + '/view*-*.png')})
    print('%-34s %7s %7s %7s %7s  shift' % ('', 'patch', 'speck', 'tone', 'moved'))
    sums = {}
    for v in views:
        path = f'{R}/{v}-Reference-still.png'
        if not os.path.exists(path): continue
        ref = area(luma(load(path)))
        for way in ('still', 'strafe', 'walk', 'turn'):
            for p in sorted(glob.glob(f'{R}/{v}-*-{way}.png')):
                name = os.path.basename(p)[len(v) + 1:-len(way) - 5]
                if name == 'Reference': continue
                a = area(luma(load(p))); *row, dx, dy = against(a, ref); own = f'{R}/{v}-{name}-still.png'
                row.append(against(a, area(luma(load(own))))[0] if way != 'still' and os.path.exists(own) else 0); sums.setdefault((way, name), []).append(row)
                print('%-34s %7.2f %7.2f %7.2f %7.2f  %d,%d' % (f'{v} {way} {name}', *row, dx, dy))
    print('\nmean over the views')
    for (way, name), rows in sorted(sums.items()): print('%-34s %7.2f %7.2f %7.2f %7.2f' % (way + ' ' + name, *np.mean(rows, 0)))
def crops(view, x, y, s=420):
    names = sorted({os.path.basename(p).split('-', 1)[1].rsplit('-', 1)[0] for p in glob.glob(f'{R}/{view}-*.png')}, key=lambda n: (n != 'Reference', n))
    sheet = Image.new('RGB', (s * 4, (s + 16) * len(names))); draw = ImageDraw.Draw(sheet)
    for j, n in enumerate(names):
        for i, way in enumerate(('still', 'strafe', 'walk', 'turn')):
            p = f'{R}/{view}-{n}-{way}.png'
            if os.path.exists(p): sheet.paste(Image.open(p).convert('RGB').crop((x, y, x + s, y + s)), (i * s, j * (s + 16) + 16)); draw.text((i * s + 4, j * (s + 16) + 2), n + ' ' + way, fill='white')
    sheet.save('crops.png' if len(sys.argv) < 6 else sys.argv[5])
if len(sys.argv) > 4: crops(sys.argv[2], int(sys.argv[3]), int(sys.argv[4]))
else: main()
