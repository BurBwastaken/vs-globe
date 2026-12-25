cd /home/user/vs/glt; bash wi.sh; bash wv.sh /tmp/glt/a.png "/tmp/wide/0.bin 160 25" "BALL=1200 /tmp/wide/0.bin 160 25" "BALL=2000 /tmp/wide/0.bin 160 30" "BALL=2800 /tmp/wide/0.bin 160 50" "BALL=3300 /tmp/wide/0.bin 160 80" "BALL=4000 /tmp/wide/0.bin 160 85" 2>&1 | grep -i "error:\|exc"; python3 -c "
from PIL import Image
o=Image.new('RGB',(1600,1270))
for i in range(6): o.paste(Image.open(f'/tmp/glt/v{i}.ppm').resize((800,422)),((i%2)*800,i//2*423))
o.save('/tmp/glt/b.png')"
