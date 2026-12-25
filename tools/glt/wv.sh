# wv.sh <out png> <"ENV=.. file yaw pitch"> ... : pictures of the wide view under each other
out=$1; shift; i=0; names=""; for q in "$@"; do set -- $q; envs=""; while [[ $1 == *=* ]]; do envs="$envs $1"; shift; done; timeout 110 xvfb-run -a env LD_LIBRARY_PATH=bin/Release/net10.0 $envs dotnet bin/Release/net10.0/glt.dll ${SMO:-/tmp/smo17} /tmp/glt wide $1 $2 $3 v$i 2>&1 | grep -v "XDG\|looks for" & i=$((i+1)); [ $((i%3)) = 0 ] && wait; done; wait
python3 -c "
from PIL import Image
n=$i; o=Image.new('RGB',(1280,676*n))
for i in range(n): o.paste(Image.open(f'/tmp/glt/v{i}.ppm'),(0,676*i))
o.save('$out')"
