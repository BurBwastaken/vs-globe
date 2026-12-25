#!/bin/bash
# ziptest.sh <zip> <name> <port> <width>: test a packed version; several can run at once (own folder and port). Env POLES, SEED.
D=/tmp/zt/$2; (echo > /dev/tcp/127.0.0.1/$3) 2>/dev/null && { echo "port $3 is still used"; exit 1; }; rm -rf $D; mkdir -p $D/mods/test $D/data
[ -n "$EXTRA" ] && cp -r $EXTRA $D/mods/
[ -n "$ZIPS" ] && cp $ZIPS/*.zip $D/mods/
cp "$1" $D/mods/; [ -z "$NOTEST" ] && cp /home/user/vs/mod/test/bin/*.dll /home/user/vs/mod/test/modinfo.json $D/mods/test/
python3 -I - "$D" "$3" "$4" "${5:-$4}" <<'P'
import json,sys,os
d,port,w,l=sys.argv[1:]
c=json.load(open('/home/user/vs/data/serverconfig.json')); c['Port']=int(port)
c.setdefault('WorldConfig',{}); c['WorldConfig']['WorldConfiguration']=dict({'worldWidth':w,'worldLength':l},**({'landcover':os.environ['LANDCOVER']} if os.environ.get('LANDCOVER') else {}),**({'vsglobeRealHeights':'true'} if os.environ.get('REAL') else {}),**({'vsglobeDiscovered':'true'} if os.environ.get('DISCOVERED') else {}),**({} if os.environ.get('PLANET')=='unset' else {'vsglobePlanet':os.environ.get('PLANET') or 'Game'}))
c['WorldConfig']['SaveFileLocation']=d+'/data/Saves/t.vcdbs'; c['WorldConfig']['Seed']=os.environ.get('SEED') or None
if os.environ.get('HEIGHT'): c['MapSizeY']=int(os.environ['HEIGHT']); c['WorldConfig']['MapSizeY']=int(os.environ['HEIGHT'])
c['ModPaths']=['Mods',d+'/mods']; json.dump(c,open(d+'/data/serverconfig.json','w'))
P
cd ${SRV:-/home/user/vs/srv27}; timeout -k 5 ${LIMIT:-280} dotnet VintagestoryServer.dll --dataPath $D/data > $D/run.log 2>&1
echo "== $2: $(grep -c '\] PASS' $D/run.log) pass, $(grep -c '\] FAIL' $D/run.log) fail, $(grep -c '\[T\] done' $D/run.log) finished"; grep '\] FAIL' $D/run.log | cut -c1-400 | head -12
W=$D/data/Logs/server-worldgen.log; [ -s $W ] && echo "$(grep -c thrown $W) worldgen errors: $(grep thrown $W | head -2 | cut -c30-130)"
