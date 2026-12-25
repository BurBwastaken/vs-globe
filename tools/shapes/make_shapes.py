"""Makes the shapes of the explorer's tools and the globe stand: python3 make_shapes.py <mod folder>. preview.py draws them."""
import json, math, sys, os
B, I, W, P, R, G = 'brass', 'iron', 'wood', 'paper', 'red', 'glass'
TEX = {B: 'game:block/metal/ingot/brass', I: 'game:block/metal/ingot/iron', W: 'game:block/wood/debarked/oak',
       P: 'game:block/cloth/paper/blank-large', R: 'game:block/cloth/linen/red', G: 'game:block/glass/plain'}

class Shape:
    def __init__(self): self.e = []
    def box(self, t, x1, y1, z1, x2, y2, z2, rot=None, at=None):
        n = len(self.e); f = {}
        for side, w, h, pu, pv in (('north', x2-x1, y2-y1, x1, 16-y2), ('east', z2-z1, y2-y1, z1, 16-y2), ('south', x2-x1, y2-y1, x1, 16-y2), ('west', z2-z1, y2-y1, z1, 16-y2), ('up', x2-x1, z2-z1, x1, z1), ('down', x2-x1, z2-z1, x1, z1)):
            u, v = ((q + (n * 3 if rot else 0)) % max(.01, 16 - k) for q, k in ((pu, w), (pv, h)))
            f[side] = {'texture': '#' + t, 'uv': [round(q, 2) for q in (u, v, u + w, v + h)]}
        el = {'name': f'{t}{n}', 'from': [round(q, 3) for q in (x1, y1, z1)], 'to': [round(q, 3) for q in (x2, y2, z2)]}
        if rot:
            el['rotationOrigin'] = [round(q, 3) for q in at]; el['rotation' + rot[0]] = rot[1]
        el['faces'] = f; self.e.append(el)
    def round(self, t, r, y1, y2, cx=8, cz=8):
        """A flat round thing out of strips that don't overlap."""
        rows = []
        for i in range(int(r * 2)):
            x = i / 2 + .25; z = round(math.sqrt(max(0, r * r - x * x)) * 2) / 2
            if rows and rows[-1][2] == z: rows[-1][1] = i / 2 + .5
            else: rows.append([i / 2, i / 2 + .5, z])
        for n, (x1, x2, z) in enumerate(rows):
            if n == 0: self.box(t, cx - x2, y1, cz - z, cx + x2, y2, cz + z)
            else:
                self.box(t, cx + x1, y1, cz - z, cx + x2, y2, cz + z); self.box(t, cx - x2, y1, cz - z, cx - x1, y2, cz + z)
    def ring(self, t, r, y1, y2, n=16, thick=.5, cx=8, cz=8):
        half = r * math.tan(math.pi / n)
        for i in range(n):
            self.box(t, cx - half, y1, cz - r, cx + half, y2, cz - r + thick, ('Y', i * 360 / n), (cx, y1, cz))
    def arc(self, t, cx, cy, r, a1, a2, n, z1, z2, thick):
        """Standing up, from angle a1 to a2 (0 is to the right, 90 up)."""
        step = (a2 - a1) / n; half = r * math.tan(math.radians(step) / 2)
        for i in range(n):
            self.box(t, cx + r - thick, cy - half, z1, cx + r, cy + half, z2, ('Z', round(a1 + step * (i + .5), 2)), (cx, cy, 8))
    def save(self, path):
        used = {e['faces']['up']['texture'][1:] for e in self.e}
        os.makedirs(os.path.dirname(path), exist_ok=True)
        json.dump({'editor': {'allAngles': True}, 'textureWidth': 16, 'textureHeight': 16, 'textures': {k: TEX[k] for k in TEX if k in used}, 'elements': self.e}, open(path, 'w'), indent=1)
        print(path, len(self.e), 'boxes')

def compass():
    s = Shape(); s.round(B, 4, 0, 1); s.round(P, 3.5, 1, 1.1); s.ring(B, 4, 1, 1.8)
    s.box(R, 7.65, 1.35, 4.9, 8.35, 1.5, 8, ('Y', -28), (8, 1, 8)); s.box(I, 7.65, 1.35, 8, 8.35, 1.5, 11.1, ('Y', -28), (8, 1, 8))
    s.box(B, 7.6, 1.1, 7.6, 8.4, 1.7, 8.4); s.box(B, 7.4, .4, 3, 8.6, 1.2, 4)
    return s
def clock():
    s = Shape(); s.box(W, 3, 0, 3, 13, 3.4, 13)
    for a in ((3, 3, 13, 3.8), (3, 12.2, 13, 13), (3, 3.8, 3.8, 12.2), (12.2, 3.8, 13, 12.2)): s.box(W, a[0], 3.4, a[1], a[2], 4.2, a[3])
    s.round(B, 4, 3.4, 3.7); s.round(P, 3.5, 3.7, 3.8); s.ring(B, 4, 3.7, 4.1)
    s.box(I, 7.75, 3.95, 5.2, 8.25, 4.05, 8, ('Y', 0), (8, 3, 8)); s.box(I, 7.75, 4.06, 5.9, 8.25, 4.16, 8, ('Y', -110), (8, 3, 8)); s.box(B, 7.6, 3.8, 7.6, 8.4, 4.25, 8.4)
    s.box(W, 3, 4.2, -7, 13, 5.2, 3, ('X', 78), (8, 4.2, 3)); s.box(B, 7, 2.4, 13, 9, 3.6, 13.2)
    return s
def sextant():
    s = Shape(); top = (8, 13.5)
    for a in (-28, 28): s.box(B, 7.6, 3, 7.6, 8.4, 13.5, 8.4, ('Z', a), (top[0], top[1], 8))
    s.arc(B, top[0], top[1], 11, -120, -60, 8, 7.4, 8.6, .9)
    s.arc(P, top[0], top[1], 11.05, -118, -62, 8, 7.3, 7.42, .5)
    s.box(B, 7.7, 2.2, 6.9, 8.3, 13.9, 7.3, ('Z', 12), (top[0], top[1], 8)); s.box(W, 7.3, 2, 6.6, 8.7, 3.2, 7.4, ('Z', 12), (top[0], top[1], 8))
    s.box(G, 7.2, 12.6, 6.4, 8.8, 14.4, 6.9, ('Z', 12), (top[0], top[1], 8)); s.box(B, 7.4, 12.9, 6.9, 8.6, 14.1, 8.8)
    s.box(B, 5.2, 7.4, 6.2, 10.6, 8.6, 7.4); s.box(I, 10.6, 7.2, 6, 11.8, 8.8, 7.6); s.box(G, 4.9, 7.6, 6.4, 5.2, 8.4, 7.2)
    s.box(W, 7.3, 5, 8.6, 8.7, 9.4, 10)
    return s
BALL = (8, 9.4)
def stand():
    s = Shape(); s.round(W, 4.5, 0, 1); s.round(W, 3, 1, 1.7); s.box(B, 7.3, 1.7, 7.3, 8.7, 3.2, 8.7)
    # The metal bow goes from pole to pole behind the ball. The poles lean over like those of the Earth
    s.arc(B, BALL[0], BALL[1], 6.1, 90 - 23.5 - 180, 90 - 23.5, 12, 7.5, 8.5, .5)
    for a in (90 - 23.5, -90 - 23.5): s.box(B, BALL[0] + 4.9, BALL[1] - .3, 7.7, BALL[0] + 6.5, BALL[1] + .3, 8.3, ('Z', a), (BALL[0], BALL[1], 8))
    return s
if __name__ == '__main__':
    o = sys.argv[1] + '/assets/vsglobe/shapes/'
    compass().save(o + 'item/compass.json'); clock().save(o + 'item/chronometer.json'); sextant().save(o + 'item/sextant.json'); stand().save(o + 'block/planetglobe.json')
