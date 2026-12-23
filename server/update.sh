#!/bin/bash
# Update CS2, then re-enable Metamod (Valve updates overwrite gameinfo.gi). Restarts the server.
# The server is started again even when steamcmd fails, so a bad update never leaves it down.
set -euo pipefail
systemctl stop cs2
trap 'systemctl start cs2' EXIT
su cs2 -c '/home/cs2/steamcmd/steamcmd.sh +force_install_dir /home/cs2/cs2-ds +login anonymous +app_update 730 +quit'
GI=/home/cs2/cs2-ds/game/csgo/gameinfo.gi
grep -q 'csgo/addons/metamod' "$GI" || sed -i $'/Game_LowViolence/a\\\t\t\tGame\tcsgo/addons/metamod\r' "$GI"
