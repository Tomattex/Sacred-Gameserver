#!/bin/sh
# Builds publish/sacred-gameserver-<rid>.tar.gz: the self-contained server and its install files.
#   deploy/package.sh [linux-arm64|linux-x64]
set -eu
rid=${1:-linux-arm64}
root=$(cd "$(dirname "$0")/.." && pwd)
stage="$root/publish/$rid/sacred-gameserver"

rm -rf "$root/publish/$rid"
dotnet publish "$root/src/SacredGameserver" -c Release -r "$rid" -o "$stage"
rm -f "$stage"/*.pdb
cp "$root/deploy/install.sh" "$root/deploy/sacred-gameserver.service" "$root/deploy/Gameserver.cfg" "$root/LICENSE" "$stage/"
tar --owner=0 --group=0 --mode=755 -C "$root/publish/$rid" -czf "$root/publish/sacred-gameserver-$rid.tar.gz" sacred-gameserver
echo "$root/publish/sacred-gameserver-$rid.tar.gz"
