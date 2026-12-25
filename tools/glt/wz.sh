cd /home/user/vs/glt; bash wi.sh; bash wv.sh /tmp/glt/a.png "HAZE=0.001 /tmp/wide/0.bin 0 3" "HAZE=1 /tmp/wide/0.bin 0 3"  "/tmp/wide/0.bin 320 3" 2>&1 | grep -i "error:\|exc"; python3 -c "
from PIL import Image
o=Image.new('RGB',(1280,1500))
for i in (0,1,2): o.paste(Image.open(f'/tmp/glt/v{i}.ppm').crop((0 if i==2 else 400,275,320 if i==2 else 720,400)).resize((1280,500),0),(0,500*i))
o.save('/tmp/glt/b.png')"
