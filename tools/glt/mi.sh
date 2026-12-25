# mi.sh: the mirror of the sea up to the horizon, before and now
cd /home/user/vs/glt; for m in old new; do D=/tmp/smos28; [ $m = old ] && D=/tmp/smoold; timeout 100 xvfb-run -a env LD_LIBRARY_PATH=bin/Release/net10.0 dotnet bin/Release/net10.0/glt.dll $D /tmp/glt mirror $m x 2>&1 | grep -v XDG & done; wait
