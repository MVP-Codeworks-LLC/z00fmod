#!/bin/bash
# Create and load a 1v1 match.
# Usage: ./new-match.sh "Name1" STEAMID64_1 "Name2" STEAMID64_2 [bo1|bo3] [map ...]
# Example: ./new-match.sh "alice" 76561198000000001 "bob" 76561198000000002 bo3 de_inferno de_nuke de_vertigo de_overpass de_ancient
set -e
[ $# -lt 4 ] && { sed -n '2,4p' "$0"; exit 1; }
P1="$1"; S1="$2"; P2="$3"; S2="$4"; FMT="${5:-bo1}"; shift 4; [ $# -gt 0 ] && shift
MAPS=("$@"); [ ${#MAPS[@]} -eq 0 ] && MAPS=(de_inferno de_nuke de_vertigo de_overpass de_ancient de_mirage de_dust2)
case "$FMT" in bo1) N=1;; bo3) N=3;; bo5) N=5;; *) echo "format must be bo1/bo3/bo5"; exit 1;; esac
ID=$(date +%s); FILE="matches/match_$ID.json"
python3 - "$ID" "$P1" "$S1" "$P2" "$S2" "$N" "${MAPS[@]}" > "/home/cs2/cs2-ds/game/csgo/$FILE" <<'PY'
import json, sys
mid, p1, s1, p2, s2, n, *maps = sys.argv[1:]
n = int(n)
print(json.dumps({
  "matchid": int(mid),
  "team1": {"name": p1, "players": {s1: p1}},
  "team2": {"name": p2, "players": {s2: p2}},
  "num_maps": n, "maplist": maps,
  "map_sides": ["knife"] * n,
  "skip_veto": len(maps) == n,
  "veto_first": "team1",
  "side_type": "standard",
  "clinch_series": True,
  "players_per_team": 1,
  "min_players_to_ready": 1,
  "wingman": True,
  "spectators": {"players": {}},
  "cvars": {}
}, indent=2))
PY
chown cs2:cs2 "/home/cs2/cs2-ds/game/csgo/$FILE"
/home/cs2/console.sh "matchzy_loadmatch $FILE"
echo "Loaded $FILE: $P1 vs $P2 ($FMT, pool: ${MAPS[*]})"
