# meas.sh name port width length look seed
export MEASURE=1 LOOK=$5 SEED=$6 LIMIT=${LIM:-150}; bash /home/user/vs/ziptest.sh /tmp/pre/t.zip $1 $2 $3 $4 >/dev/null; grep -h "measured\|FAIL\|starts at" /tmp/zt/$1/run.log | cut -c1-400 
