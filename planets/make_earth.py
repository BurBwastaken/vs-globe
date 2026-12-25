# Makes earth.png from the Terrain Tiles on AWS (zoom 5, "terrarium" pictures saved as <x>-<y>.png). See THIRD-PARTY.md.
# python3 make_earth.py <folder with tiles> <earth.png>
import sys
import numpy as np
from PIL import Image
n = 8192
m = np.zeros((n, n), np.float32)
for x in range(32):
    for y in range(32):
        a = np.asarray(Image.open(f'{sys.argv[1]}/{x}-{y}.png').convert('RGB')).astype(np.float32)
        m[y*256:y*256+256, x*256:x*256+256] = a[..., 0]*256 + a[..., 1] + a[..., 2]/256 - 32768
W, H = 4096, 2048
e = np.zeros((H, W), np.float32)
for part in range(4):  # Four rows for each one in the picture
    lat = np.pi/2 - (np.arange(H) + (part + .5)/4)/H*np.pi
    row = (1 - np.log(np.tan(np.pi/4 + np.clip(lat, -1.4844, 1.4844)/2))/np.pi)/2*n - .5
    r0 = np.clip(np.floor(row).astype(int), 0, n - 2)
    f = np.clip(row - r0, 0, 1)[:, None].astype(np.float32)
    e += (m[r0]*(1 - f) + m[r0 + 1]*f).reshape(H, W, 2).mean(2)/4
deg = 90 - (np.arange(H) + .5)/H*180
# Past what the tiles cover: deep sea in the north, high ice in the south
for i, d in enumerate(deg):
    if d > 85: t = (d - 85)/5; e[i] = e[i]*(1 - t) - 4200*t
    if d < -85: t = (-85 - d)/5; e[i] = e[i]*(1 - t) + 2835*t

# These heights are of the rock below the ice of Greenland and Antarctica, much of which is under water. Put ice on it: a dome
# that gets higher away from the coast
def ice(e, south):
    from scipy import ndimage
    km, n = 5, 1400 if south else 1500  # a flat map around the pole, with this many kilometres for each dot
    y, x = np.mgrid[0:n, 0:n] - (n - 1)/2
    away = np.hypot(x, y)*km/111.2
    lon = np.degrees(np.arctan2(x, y))
    row = np.clip((away if not south else 180 - away)/180*H, 0, H - 1).astype(int)
    rock = e[row, ((lon + 180)/360*W).astype(int) % W]
    if south:
        # Where the ice ends, roughly. Much of the rock below it is under water, so the heights don't tell
        coast = [(-180, 78.3), (-160, 77.5), (-150, 76.5), (-135, 74.3), (-120, 73.8), (-100, 73.5), (-80, 73), (-68, 73.5), (-62, 75), (-50, 77.5), (-40, 78),
                 (-30, 76.5), (-20, 73.5), (0, 70), (20, 70), (40, 69), (55, 66.7), (70, 69.5), (80, 68), (90, 66.7), (110, 66.4), (130, 66.5), (145, 67.6),
                 (155, 69), (164, 71), (166, 77), (172, 78.3), (180, 78.3)]
        wave = np.radians(lon)
        bays = .35*np.sin(23*wave + 1) + .25*np.sin(41*wave + 2) + .2*np.sin(67*wave + 3*np.sin(19*wave)) + .12*np.sin(131*wave + 4*np.sin(29*wave))
        land = (rock > 0) & (away < 30) | (90 - away > np.interp(lon, *zip(*coast)) + bays)
    else:
        box = (away > 6) & (away < 30.5) & (lon > -74) & (lon < -11)
        # Not Ellesmere Island, Baffin Island and Iceland
        box &= ~((lon < -67) & (away > 8) & (away < 14)) & ~((lon > -26) & (away > 23)) & ~((lon < -57) & (away > 20))
        land = (rock > 0) & box
    land = ndimage.binary_fill_holes(ndimage.binary_closing(land, iterations=4))
    parts, _ = ndimage.label(land)
    sizes = np.bincount(parts.ravel()); sizes[0] = 0
    land = parts == sizes.argmax()
    far = ndimage.distance_transform_edt(land)*km
    dome = np.where(far > 25, (3900 if south else 3200)*(1 - np.exp(-(far - 15)/(420 if south else 260))), -1e5)
    # Back onto the picture
    la, lo = deg[:, None], (np.arange(W) + .5)/W*360 - 180
    r = (90 - la if not south else 90 + la)*111.2/km
    ys, xs = r*np.cos(np.radians(lo)) + (n - 1)/2, r*np.sin(np.radians(lo)) + (n - 1)/2
    inside = np.broadcast_to(r < n/2 - 2, ys.shape)
    back = np.full(e.shape, -1e5, np.float32)
    back[inside] = ndimage.map_coordinates(np.maximum(dome, -500), [ys[inside], xs[inside]], order=1)
    return np.where(back > 5, np.maximum(e, back), e)
e = ice(ice(e, False), True)

# Less exact where nobody sees it, or the file gets four times as big. Exact near the coast
sea = e <= 0
e = np.where(e < -200, np.round(e/16)*16, np.where(e > 60, np.round(e/3)*3, np.round(e*2)/2))
e = np.where(~sea, np.maximum(e, .5), np.minimum(e, 0))
w = np.cos(np.radians(deg))[:, None]
lo, hi = float(e.min()), float(e.max())
print(lo, hi, 'under water:', (w*sea).sum()/w.sum()/W)
Image.fromarray(np.round((e - lo)/(hi - lo)*65535).astype(np.uint16)).save(sys.argv[2], compress_level=9)
