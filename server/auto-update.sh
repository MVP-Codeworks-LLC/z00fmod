#!/bin/bash
# Run by cs2-autoupdate.timer (every 15 min, as root). Updates CS2 when Valve has shipped a new
# build: at once if nobody is playing, otherwise after warning players for up to 60 min.
# Writes /var/lib/cs2-autoupdate/status.json, which SRV137's nightly backup checks and alerts on.
set -uo pipefail
STATE=/var/lib/cs2-autoupdate; mkdir -p "$STATE"
exec 9>"$STATE/lock"; flock -n 9 || exit 0
MANIFEST=/home/cs2/cs2-ds/steamapps/appmanifest_730.acf
EXPORT=/home/cs2/web/leaderboard.json
MAX_WAIT_MIN=60
now=$(date -u +%FT%TZ)

status() { # result detail
  python3 - "$STATE/status.json" "$now" "$local_id" "${remote_id:-}" "$1" "$2" <<'PY'
import json, sys
path, checked, local, remote, result, detail = sys.argv[1:]
json.dump({"checked": checked, "local_build": local, "remote_build": remote, "result": result, "detail": detail}, open(path, "w"))
PY
}

local_id=$(grep -oP '"buildid"\s+"\K[0-9]+' "$MANIFEST" || echo "")
info=$(su cs2 -c '/home/cs2/steamcmd/steamcmd.sh +login anonymous +app_info_update 1 +app_info_print 730 +quit' 2>/dev/null)
remote_id=$(printf '%s\n' "$info" | python3 -c '
import re, sys
t = sys.stdin.read()
m = re.search(r"\"branches\".*?\"public\"\s*\{[^}]*?\"buildid\"\s*\"(\d+)\"", t, re.S)
print(m.group(1) if m else "")')

if [ -z "$local_id" ] || [ -z "$remote_id" ]; then status error "could not read build ids (local='$local_id' remote='$remote_id')"; exit 1; fi
if [ "$local_id" = "$remote_id" ]; then rm -f "$STATE/pending-since"; status ok "up to date"; exit 0; fi

# humans online, from the plugin's export (written every 60 s); stale file = assume empty
players=0
if [ -f "$EXPORT" ] && [ $(( $(date +%s) - $(stat -c %Y "$EXPORT") )) -lt 300 ]; then
  players=$(python3 -c 'import json,sys; print(int(json.load(open(sys.argv[1]))["server"]["players"]))' "$EXPORT" 2>/dev/null || echo 0)
fi
[ -f "$STATE/pending-since" ] || date +%s > "$STATE/pending-since"
waited=$(( ($(date +%s) - $(cat "$STATE/pending-since")) / 60 ))

if [ "$players" -gt 0 ] && [ "$waited" -lt "$MAX_WAIT_MIN" ]; then
  /home/cs2/console.sh "say [z00f] A CS2 update is out. The server restarts for it when empty, or in $((MAX_WAIT_MIN - waited)) min." || true
  status waiting "update $local_id -> $remote_id pending ${waited} min, $players player(s) online"; exit 0
fi
if [ "$players" -gt 0 ]; then
  /home/cs2/console.sh "say [z00f] Restarting in 60 seconds for a CS2 update. Back in about 2 minutes." || true
  sleep 60
fi
if /home/cs2/update.sh; then
  sleep 20
  new_id=$(grep -oP '"buildid"\s+"\K[0-9]+' "$MANIFEST" || echo "")
  rm -f "$STATE/pending-since"
  if [ "$new_id" = "$remote_id" ] && systemctl is-active --quiet cs2; then local_id=$new_id; status updated "updated to $new_id"; exit 0; fi
  local_id=$new_id; status error "after update: build $new_id, cs2 $(systemctl is-active cs2)"; exit 1
fi
status error "update.sh failed (cs2 $(systemctl is-active cs2))"; exit 1
