# er.sh <zip> <name> <port>: ERUPTTEST with Living Volcanoes
ERUPTTEST=1 ZIPS=/tmp/volc PLANET="Realistic land" SEED=${SEED:-4242} SRV=/home/user/vs/srv28 LIMIT=${LIMIT:-112} timeout 118 bash /home/user/vs/ziptest.sh /tmp/pre/$1.zip $2 $3 ${W:-8192} ${L:-5120} </dev/null >/dev/null; grep "\[T\]" /tmp/zt/$2/run.log | cut -c44-900 | head -40
