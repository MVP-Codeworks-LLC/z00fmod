#!/bin/bash
# Launches CS2 in wingman mode (game_type 0, game_mode 2) — what MatchZy uses for 1v1.
source /home/cs2/cs2.env
cd /home/cs2/cs2-ds/game/bin/linuxsteamrt64
export LD_LIBRARY_PATH="$PWD:$LD_LIBRARY_PATH"
TOKEN=""; [ -n "$GSLT" ] && TOKEN="+sv_setsteamaccount $GSLT"
exec ./cs2 -dedicated -console -usercon -port "$PORT" +tv_port "$TV_PORT" \
  -maxplayers "$MAXPLAYERS" +game_type 0 +game_mode 2 +map "$START_MAP" $TOKEN
