"""Draws items as in a slot: python3 -I guiview.py. The same steps as the game takes."""
import sys, json; sys.path.insert(0, '/home/user/vs/shapes')
import numpy as np, preview as P
from PIL import Image
D = '/home/user/vs/mod/vsglobe/assets/vsglobe/shapes/'
def look(f, r, o, s, block=False):
    sh = json.load(open(D + f)); sh['_n'] = 'stand' if block else ''
    K = 5; px = 25.6 * s * K / 16; R = P.rot('X', r[0] + (180 if block else 0)) @ P.rot('Y', r[1]) @ P.rot('Z', r[2]); F = np.diag([1., -1, 1])
    old = P.rot; first = [R, np.eye(3)]
    def rot(a, d): return first.pop(0) if len(first) == 2 else (first.pop() if first else old(a, d))
    # The slot's middle is where the origin of the model goes
    for e in sh['elements']:
        for k in ('from', 'to', 'rotationOrigin'):
            if k in e: e[k] = [q + 8 - 16 * w for q, w in zip(e[k], o)]
    P.rot = lambda a, d, n=[0]: (n.__setitem__(0, n[0] + 1), F @ R if n[0] == 1 else np.eye(3) if n[0] == 2 else old(a, d))[1]
    im = P.draw(sh, 0, 0, 48 * K, px); P.rot = old; return im
if __name__ == '__main__':
    import os; os.environ['BALL'] = '1'
    L = [('item/compass.json', (130, 168, 0), (.5, .06, .5), 2.8), ('item/chronometer.json', (150, 155, 0), (.5, .28, .45), 2), ('item/sextant.json', (170, 205, 0), (.5, .5, .5), 2), ('block/planetglobe.json', (-10, 180, 0), (.5, .5, .5), 1.5, True)]
    Image.fromarray(np.hstack([look(*q) for q in L])).save('/tmp/pic/slots.png')
