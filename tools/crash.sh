# crash.sh <zip> <name> <port> <seconds before kill>: new world, killed hard, opened again
cd /home/user/vs; D=/tmp/zt/$2; SKETCH=1 LIMIT=1 bash ziptest.sh $1 $2 $3 1536 1024 >/dev/null 2>&1; rm -rf $D/data/Saves; 
cd srv27; SKETCH=1 PLANET=$P dotnet VintagestoryServer.dll --dataPath $D/data > $D/a.log 2>&1 & p=$!; sleep $4; kill -9 $p; ls -la $D/data/Saves
cd /home/user/vs/srv27; SKETCH=1 timeout -k 3 40 dotnet VintagestoryServer.dll --dataPath $D/data > $D/b.log 2>&1
for l in a b; do echo "-- $2 $l"; grep -h "Globe is on\|\[vsglobe\].*[Pp]lanet\|No globe\|Seed:\|rror\]\|seed " $D/$l.log | cut -c12-200 | head -8; done
