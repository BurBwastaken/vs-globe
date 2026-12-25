# fly.sh <zip> <name> <port> <w> <l>: FLYTEST
SEED=4242 SRV=/home/user/vs/srv28 LIMIT=${LIMIT:-112} timeout 118 bash /home/user/vs/ziptest.sh /tmp/pre/$1.zip $2 $3 $4 $5 </dev/null >/dev/null; echo "== $2"; grep "\[T\]" /tmp/zt/$2/run.log | cut -c44-1100
