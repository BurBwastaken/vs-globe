#!/bin/bash
# release.sh <version>: build, zip, test the zip on the real server at 1024, sync sources
set -e
V=$1; R=/home/user/vs/mod; O=/mnt/project-files/vsglobe
cd $R/vsglobe; sed -i "s/\"version\": *\"[^\"]*\"/\"version\": \"$V\"/" modinfo.json; sed -i "1s/VS Globe [0-9.]*/VS Globe $V/" README.md
bash /home/user/vs/pk.sh release-$V
cp /tmp/pre/release-$V.zip /tmp/vsglobe_$V.zip
cp /tmp/vsglobe_$V.zip $O/; mkdir -p $O/source/src $O/source/test
cp src/*.cs $O/source/src/; cp *.csproj modinfo.json README.md THIRD-PARTY.md ../pack.py $O/source/; cp -r assets $O/source/; for t in Islands Ext Looks Dark Bench Seeds Sketch StandIn Tele; do cp ../test/src/$t.cs $O/source/test/$t.cs.txt; done; cp ../test/src/T.cs $O/source/test/ServerTest.cs.txt; cp ../test/src/Poles.cs $O/source/test/PoleTest.cs.txt; cp ../test/src/Zones.cs $O/source/test/ZoneTest.cs.txt; cp /home/user/vs/ziptest.sh $O/source/test/run.sh
sha256sum $O/vsglobe_$V.zip
