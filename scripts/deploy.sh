#!/bin/bash
# Deploy the committed HEAD of this repo to SRV54 (the arena). Run on SRV137 with sudo:
#   sudo scripts/deploy.sh plugin    build plugin/ on SRV54, back up dll + DB, swap the dll (hot reload)
#   sudo scripts/deploy.sh web       install web/index.html (cs2.mpayette.com)
#   sudo scripts/deploy.sh server    install server/ scripts + units, daemon-reload (no restart)
#   sudo scripts/deploy.sh all
# Uncommitted edits are NOT deployed: commit is the gate (git archive HEAD).
set -euo pipefail
cd "$(dirname "$0")/.."
REPO=$PWD
SSH=(ssh srv-54)
what=${1:-}
[[ "$what" =~ ^(plugin|web|server|all)$ ]] || { sed -n '2,7p' "$0"; exit 2; }
[ "$(id -u)" = 0 ] || { echo "run with sudo (uses root's srv-54 ssh alias)"; exit 2; }
git() { sudo -u debian git -C "$REPO" "$@"; }
SHA=$(git rev-parse --short HEAD)
[ -z "$(git status --porcelain)" ] || echo "note: uncommitted changes are not deployed (deploying $SHA)"
TS=$(date -u +%Y%m%d%H%M%S)
PL=/home/cs2/cs2-ds/game/csgo/addons/counterstrikesharp/plugins/Z00fMod

deploy_plugin() {
  echo "== plugin @ $SHA"
  git archive --format=tar HEAD plugin | "${SSH[@]}" "set -e
    B=/home/cs2/build-$SHA; sudo -u cs2 rm -rf \$B; sudo -u cs2 mkdir -p \$B
    sudo -u cs2 tar -x -C \$B --strip-components=1
    cd \$B && sudo -u cs2 -H nice dotnet publish -c Release -o out 2>&1 | grep -E ' error |Z00fMod -> .*out' | sort -u
    test -f out/Z00fMod.dll
    BK=/home/cs2/backups/deploy-$TS-$SHA; sudo mkdir -p \$BK
    sudo cp -p $PL/Z00fMod.dll $PL/Z00fMod.pdb \$BK/ && sudo sqlite3 $PL/z00f.db \".backup \$BK/z00f.db\"
    # source copy on the box, for reading only (git on SRV137 is the source of truth)
    sudo rm -rf /home/cs2/z00fmod && sudo mkdir -p /home/cs2/z00fmod && sudo cp -r \$B/src \$B/Z00fMod.csproj /home/cs2/z00fmod/
    echo 'Read-only copy. Source of truth: git@SRV137:z00fmod.git (plugin/). Deploy with scripts/deploy.sh there.' | sudo tee /home/cs2/z00fmod/README > /dev/null
    # Copy in place: CounterStrikeSharp hot-reloads on a *change* to the dll (a rename is not seen).
    # Never also send css_plugins reload while the watcher fires: two reloads race. Fall back to it
    # only if no new load line shows up in 20 s.
    LOG=/home/cs2/cs2-ds/game/csgo/addons/counterstrikesharp/logs/log-Z00fMod\$(date -u +%Y%m%d).txt
    before=\$(sudo cat \$LOG 2>/dev/null | grep -c 'Z00fMod\] loaded' || true) # grep -c exits 1 on a zero count, which set -e would treat as a failure
    sudo -u cs2 cp out/Z00fMod.pdb $PL/Z00fMod.pdb
    sudo -u cs2 cp out/Z00fMod.dll $PL/Z00fMod.dll
    sudo -u cs2 rm -rf \$B
    ok=0; for i in \$(seq 1 20); do sleep 1; [ \$(sudo cat \$LOG 2>/dev/null | grep -c 'Z00fMod\] loaded') -gt \$before ] && { ok=1; break; }; done
    if [ \$ok = 0 ]; then echo 'no hot reload seen; sending css_plugins reload Z00fMod'; sudo /home/cs2/console.sh 'css_plugins reload Z00fMod'
      for i in \$(seq 1 20); do sleep 1; [ \$(sudo cat \$LOG 2>/dev/null | grep -c 'Z00fMod\] loaded') -gt \$before ] && { ok=1; break; }; done; fi
    [ \$ok = 1 ] && sudo tail -1 \$LOG || echo 'WARNING: Z00fMod did not report loaded; check the console'
    echo backup: \$BK"
}

deploy_web() {
  echo "== web @ $SHA"
  git show HEAD:web/index.html | "${SSH[@]}" "sudo install -o cs2 -g cs2 -m 664 /dev/stdin /home/cs2/web/index.html && echo installed /home/cs2/web/index.html"
}

deploy_server() {
  echo "== server @ $SHA"
  git archive --format=tar HEAD server | "${SSH[@]}" "set -e
    T=\$(mktemp -d); tar -x -C \$T --strip-components=1
    BK=/home/cs2/backups/deploy-$TS-$SHA-server; sudo mkdir -p \$BK
    for f in start.sh update.sh auto-update.sh console.sh new-match.sh; do
      [ -f /home/cs2/\$f ] && sudo cp -p /home/cs2/\$f \$BK/
      sudo install -o cs2 -g cs2 -m 775 \$T/\$f /home/cs2/\$f
    done
    for u in cs2.service cs2-autoupdate.service cs2-autoupdate.timer; do
      [ -f /etc/systemd/system/\$u ] && sudo cp -p /etc/systemd/system/\$u \$BK/
      sudo install -o root -g root -m 644 \$T/\$u /etc/systemd/system/\$u
    done
    rm -rf \$T; sudo systemctl daemon-reload
    echo 'installed; cs2.service changes apply on its next (re)start'; echo backup: \$BK"
}

case "$what" in
  plugin) deploy_plugin ;; web) deploy_web ;; server) deploy_server ;;
  all) deploy_server; deploy_web; deploy_plugin ;;
esac
