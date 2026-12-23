#!/bin/bash
# Nightly off-box backup of the arena (SRV54) into SRV137, plus a health check.
# Run by cs2-arena-backup.timer as root on SRV137; a non-zero exit alerts via mvpcapping-alert@.
#   /var/backups/cs2-arena/<UTC date>.tar.gz  (0600, holds secrets: cs2.env, server.cfg) — 30 kept
# Contents: a consistent z00f.db snapshot, plugin + MatchZy + CSS configs, cfg/, the scripts in
# /home/cs2, the web page, cs2 unit files, Caddyfile, and the read-only plugin source copy.
set -euo pipefail
DEST=/var/backups/cs2-arena
KEEP=30
mkdir -p "$DEST"; chmod 700 "$DEST"
day=$(date -u +%F)
tmp="$DEST/.$day.tar.gz.part"
trap 'rm -f "$tmp" "$tmp.list"' EXIT

ssh srv-54 'set -e
  C=/home/cs2/cs2-ds/game/csgo; PL=$C/addons/counterstrikesharp/plugins/Z00fMod
  S=$(sudo mktemp -d); sudo sqlite3 "$PL/z00f.db" ".backup $S/z00f.db"; sudo sqlite3 "$S/z00f.db" "PRAGMA quick_check" | grep -qx ok
  sudo cp -p "$PL/state.json" "$S/" 2>/dev/null || true
  sudo tar -cz --ignore-failed-read \
    -C "$S" z00f.db $(sudo test -f "$S/state.json" && echo state.json) \
    -C / home/cs2/cs2-ds/game/csgo/addons/counterstrikesharp/configs home/cs2/cs2-ds/game/csgo/cfg home/cs2/cs2-ds/game/csgo/matches \
         home/cs2/cs2.env home/cs2/start.sh home/cs2/update.sh home/cs2/auto-update.sh home/cs2/console.sh home/cs2/new-match.sh \
         home/cs2/web/index.html home/cs2/z00fmod etc/systemd/system/cs2.service etc/systemd/system/cs2-autoupdate.service \
         etc/systemd/system/cs2-autoupdate.timer etc/caddy/Caddyfile var/lib/cs2-autoupdate/status.json 2>/dev/null
  sudo rm -rf "$S"' > "$tmp"

# verify before keeping it
gzip -t "$tmp"
tar -tzf "$tmp" > "$tmp.list"; grep -qx 'z00f.db' "$tmp.list" || { echo "backup has no z00f.db"; exit 1; }
rm -f "$tmp.list"; chmod 600 "$tmp"; mv -f "$tmp" "$DEST/$day.tar.gz"
ls -1t "$DEST"/*.tar.gz | tail -n +$((KEEP + 1)) | xargs -r rm -f
echo "backup ok: $DEST/$day.tar.gz ($(du -h "$DEST/$day.tar.gz" | cut -f1))"

# ---- health check (after the backup, so a sick server still gets backed up) ----
problems=()
state=$(ssh srv-54 'systemctl is-active cs2; systemctl is-active cs2-autoupdate.timer; sudo cat /var/lib/cs2-autoupdate/status.json 2>/dev/null || echo "{}"')
svc=$(sed -n 1p <<<"$state"); tmr=$(sed -n 2p <<<"$state"); st=$(sed -n '3,$p' <<<"$state")
[ "$svc" = active ] || problems+=("cs2.service is $svc")
[ "$tmr" = active ] || problems+=("cs2-autoupdate.timer is $tmr")
read -r result checked detail < <(python3 -c '
import json, sys, datetime as dt
s = json.loads(sys.argv[1] or "{}")
age = (dt.datetime.now(dt.timezone.utc) - dt.datetime.fromisoformat(s["checked"].replace("Z", "+00:00"))).total_seconds() / 3600 if s.get("checked") else 999
print(s.get("result", "none"), round(age, 1), s.get("detail", "").replace("\n", " "))' "$st")
[ "$result" = error ] && problems+=("auto-update error: $detail")
awk -v a="$checked" 'BEGIN{exit !(a > 2)}' && problems+=("auto-update has not run for ${checked} h")
[ "$result" = waiting ] && grep -qE 'pending ([0-9]{3,}|[2-9][0-9]) min' <<<"$detail" && problems+=("update stuck: $detail")
web_age=$(ssh srv-54 'echo $(( $(date +%s) - $(stat -c %Y /home/cs2/web/leaderboard.json) ))')
[ "$web_age" -lt 600 ] || problems+=("leaderboard.json is ${web_age}s old (plugin export stalled)")
if [ ${#problems[@]} -gt 0 ]; then printf 'ARENA HEALTH: %s\n' "${problems[@]}"; exit 1; fi
echo "health ok: cs2 active, auto-update $result ($detail)"
