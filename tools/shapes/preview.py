"""Draws shapes: python3 preview.py out.png shape.json ... Each from two sides. BALL=1 adds a ball to the globe stand."""
import json, sys, math, os
import numpy as np
from PIL import Image
T = '/tmp/btx/survival/textures/'
def rot(axis, d):
    c, s = math.cos(math.radians(d)), math.sin(math.radians(d))
    return np.array({'X': [[1,0,0],[0,c,-s],[0,s,c]], 'Y': [[c,0,s],[0,1,0],[-s,0,c]], 'Z': [[c,-s,0],[s,c,0],[0,0,1]]}[axis])
def draw(shape, yaw, pitch, S=420, zoom=22):
    im = np.zeros((S, S, 3), np.uint8) + np.array([52, 62, 58], np.uint8); zb = np.full((S, S), -1e9); V = rot('X', pitch) @ rot('Y', yaw); L = np.array([.35, .8, .5]); L = L / np.linalg.norm(L)
    def put(p, col, n):
        q = (p - 8) @ V.T; x = np.round(S/2 + q[:, 0]*zoom).astype(int); y = np.round(S/2 - q[:, 1]*zoom).astype(int); ok = (x >= 0) & (y >= 0) & (x < S) & (y < S)
        x, y, z, col = x[ok], y[ok], q[ok, 2], col[ok]; o = np.argsort(z); x, y, z, col = x[o], y[o], z[o], col[o]; t = z > zb[y, x]; zb[y[t], x[t]] = z[t]; im[y[t], x[t]] = np.clip(col[t] * (.55 + .5 * max(0, n @ L)), 0, 255)
    for e in shape['elements']:
        a, b = np.array(e['from'], float), np.array(e['to'], float); R = np.eye(3); o = np.array(e.get('rotationOrigin', [0,0,0]), float)
        for k in 'XYZ': R = R @ rot(k, e.get('rotation' + k, 0))
        for side, ax, hi, ua, va in (('north',2,0,0,1),('south',2,1,0,1),('west',0,0,2,1),('east',0,1,2,1),('up',1,1,0,2),('down',1,0,0,2)):
            f = e['faces'][side]; path = shape['textures'][f['texture'][1:]].replace('game:', ''); t = np.array(Image.open(T + path + '.png').convert('RGB')).astype(float)
            n1, n2 = max(2, int((b[ua]-a[ua])*zoom*1.6)), max(2, int((b[va]-a[va])*zoom*1.6)); u, v = np.meshgrid(np.linspace(0,1,n1), np.linspace(0,1,n2)); u, v = u.ravel(), v.ravel()
            p = np.zeros((len(u), 3)); p[:, ax] = b[ax] if hi else a[ax]; p[:, ua] = a[ua] + u*(b[ua]-a[ua]); p[:, va] = a[va] + v*(b[va]-a[va]); nrm = np.zeros(3); nrm[ax] = 1 if hi else -1
            uv = f['uv']; tx = ((uv[0] + u*(uv[2]-uv[0]))/16*t.shape[1]).astype(int) % t.shape[1]; ty = ((uv[1] + v*(uv[3]-uv[1]))/16*t.shape[0]).astype(int) % t.shape[0]
            put((p - o) @ R.T + o, t[ty, tx], R @ nrm if (V @ R @ nrm) is not None else nrm)
    if os.environ.get('BALL') and 'stand' in shape.get('_n', ''):
        k = np.arange(200000); ph = np.arccos(1 - 2*(k+.5)/len(k)); th = k*2.399963; n = np.stack([np.sin(ph)*np.cos(th), np.cos(ph), np.sin(ph)*np.sin(th)], 1); put(n*5 + np.array([8, 9.4, 8]), np.full((len(k), 3), (90, 130, 170.)) , np.array([0,1.,0]))
    return im
if __name__ == '__main__':
    rows = []
    for f in sys.argv[2:]:
        s = json.load(open(f)); s['_n'] = 'stand' if 'globe' in f.split('/')[-1] else ''
        rows.append(np.vstack([draw(s, -30, 40), draw(s, 20, 80 if 'compass' in f or 'chron' in f else 8)]))
    Image.fromarray(np.hstack(rows)).save(sys.argv[1])
