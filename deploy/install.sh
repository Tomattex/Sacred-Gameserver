#!/bin/sh
# Installs or updates the gameserver as a systemd service. Run as root from the unpacked package:
#   sudo sh install.sh
set -eu
cd "$(dirname "$0")"

install -D -m 755 sacred-gameserver /opt/sacred-gameserver/sacred-gameserver
ln -sf /opt/sacred-gameserver/sacred-gameserver /usr/local/bin/sacred-gameserver
install -m 644 sacred-gameserver.service /etc/systemd/system/sacred-gameserver.service
systemctl daemon-reload
systemctl enable sacred-gameserver >/dev/null 2>&1

if [ ! -e /etc/sacred-gameserver/Gameserver.cfg ]; then
    install -D -m 644 Gameserver.cfg /etc/sacred-gameserver/Gameserver.cfg
    echo "Installed. Edit /etc/sacred-gameserver/Gameserver.cfg, then: systemctl start sacred-gameserver"
elif systemctl is-active --quiet sacred-gameserver; then
    systemctl restart sacred-gameserver
    echo "Updated and restarted."
else
    echo "Updated. Start it with: systemctl start sacred-gameserver"
fi
