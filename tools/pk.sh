#
# pk.sh <name>: build mod+test, pack to /tmp/pre/<name>.zip. Stops when something doesn't compile.
for d in vsglobe test; do cd /home/user/vs/mod/$d; out=$(dotnet build -c Release -p:GameDir=/home/user/vs/srv27 2>&1) || { echo "$out" | grep " error " | sort -u; echo BUILD FAILED; exit 1; }; done
cd ../vsglobe; python3 -I ../pack.py /tmp/pre/$1.zip
