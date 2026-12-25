import sys, json, math; sys.path.insert(0, '/home/user/vs/shapes')
import numpy as np, preview as P
from PIL import Image
def draw(f, turn, yaw, pitch, S=520, zoom=30):
    a = np.fromfile(f, np.float32).reshape(-1, 16); v = a[:, :12].reshape(-1, 4, 3) * 16; c = a[:, 12:15]
    sh = json.load(open('/home/user/vs/mod/vsglobe/assets/vsglobe/shapes/block/planetglobe.json')); V = P.rot('X', pitch) @ P.rot('Y', yaw)
    im = P.draw(sh, yaw, pitch, S, zoom); R = V @ P.rot('Z', -23.5) @ P.rot('Y', turn); L = np.array([.35, .8, .5]); L /= np.linalg.norm(L)
    n = np.cross(v[:, 1] - v[:, 0], v[:, 3] - v[:, 0]); n /= np.linalg.norm(n, axis=1)[:, None]; m = (v.mean(1)); print('outward', (np.sum(n * m, 1) > -1).mean())
    q = v @ R.T + np.array(V @ np.array([0, 1.4, 0])); nz = n @ R.T; front = nz[:, 2] > 0; lit = .55 + .5 * np.maximum(0, (n @ (P.rot('Z', -23.5) @ P.rot('Y', turn)).T) @ L)
    from PIL import ImageDraw; I = Image.fromarray(im); d = ImageDraw.Draw(I); o = np.argsort(q[:, :, 2].mean(1))
    for i in o:
        if front[i]: d.polygon([(S/2 + x*zoom, S/2 - y*zoom) for x, y, _ in q[i]], fill=tuple(int(min(255, k * lit[i])) for k in c[i]))
    return np.array(I)
Image.fromarray(np.hstack([draw('/tmp/ball0.bin', 180, 0, 8), draw('/tmp/ball0.bin', 60, 25, 25), draw('/tmp/ball1.bin', 0, 0, 8)])).save('/tmp/pic/balls.png')
