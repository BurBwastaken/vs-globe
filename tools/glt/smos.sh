# smos.sh: build the mod and put the shaders together with SheyderMod's, for both game versions
cd /home/user/vs && bash pk.sh ${1:-try} </dev/null || exit 1
cd shmix && dotnet build -c Release 2>&1 | grep -E " error "; cd ../glt && dotnet build -c Release 2>&1 | grep -E " error "; cd ../shmix
for v in 28 23; do (dotnet bin/Release/net10.0/shmix.dll /tmp/smos$v /home/user/vs/srv$v/assets/game /tmp/sheyder/assets | tail -3; python3 check.py /tmp/smos$v | grep -v fullscreentri) & done; wait
