python3 - <<'P'
import numpy as np
from PIL import Image
i=Image.open('/home/user/vs/mod/vsglobe/planets/earth.png').convert('RGB').resize((1024,512)); h=np.asarray(i)[...,0].astype(int)
v=np.asarray(i).astype(int); base=np.bincount(h.ravel()).argmax(); 
land=h>base; lat=np.abs(np.linspace(1,-1,512))[:,None]*np.ones((1,1024))
o=np.zeros((512,1024,4),np.uint8); o[...]=(30,62,100,120); o[land]=(92,120,60,255); o[land&(lat<.33)&(lat>.17)]=(190,165,110,255); o[land&(lat>.72)]=(235,240,245,255)
open('/tmp/planet.raw','wb').write(o.tobytes())
P
cd /home/user/vs/shmix; dotnet bin/Release/net10.0/shmix.dll /tmp/smo28 /home/user/vs/srv28/assets/game >/dev/null 2>&1; python3 check.py /tmp/smo28|tail -4
cd ../glt; dotnet build -c Release 2>&1 | grep -E " error "|sort -u
timeout 80 xvfb-run -a env LD_LIBRARY_PATH=bin/Release/net10.0 dotnet bin/Release/net10.0/glt.dll /tmp/smo28 /tmp/glt space /tmp/planet.raw 2>&1 | grep -v XDG
python3 -c "
from PIL import Image
o=Image.new('RGB',(1920,1200))
for i in range(4): o.paste(Image.open(f'/tmp/glt/space{i}.ppm'),((i%2)*960,i//2*600))
o.resize((1536,960)).save('/tmp/glt/space.png')"
