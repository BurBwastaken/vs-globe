import sys
from PIL import Image
o=Image.new('RGB',(1280,1440)); r=[(0,310,400),(5,150,240),(4,240,330)]
def hor(n):
    a=Image.open(f'/tmp/glt/mirror_new{n}.ppm'); return a
for i,(n,m) in enumerate((n,m) for n in [int(x) for x in sys.argv[1].split(',')] for m in ('old','new')):
    y=int(sys.argv[2].split(',')[i//2]); a=Image.open(f'/tmp/glt/mirror_{m}{n}.ppm'); o.paste(a.crop((300,y,940,y+120)).resize((1280,240),0),(0,i*240))
o.save('/tmp/glt/mi.png')
