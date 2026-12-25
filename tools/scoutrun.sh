# scoutrun.sh <zip> <around> <name> : one scout by itself; prints its log with times
D=/tmp/sr/$3; rm -rf $D; mkdir -p $D/mods; cp $1 $D/mods/
python3 -I - $D $4 <<'P'
import json,sys
d,port=sys.argv[1:]; c=json.load(open('/home/user/vs/data/serverconfig.json')); c['Port']=int(port); c.setdefault('WorldConfig',{})['SaveFileLocation']=d+'/Saves/x.vcdbs'; c['ModPaths']=['Mods',d+'/mods']
json.dump(c,open(d+'/serverconfig.json','w'))
P
echo "$2;5;0.7;1;0;1;1;0.3" > $D/wish.txt
cd ${SRV:-/home/user/vs/srv28}; VSGLOBE_SCOUT=$D timeout -k 3 ${LIMIT:-70} dotnet VintagestoryServer.dll --dataPath $D 2>&1 | python3 -Iuc "
import sys,time
t=time.time()
for l in sys.stdin: print('%.1f'%(time.time()-t),l.rstrip()[:210],flush=True)" > $D/out.log
grep "vsglobe\]" $D/out.log | grep -v patched; tail -1 $D/out.log
