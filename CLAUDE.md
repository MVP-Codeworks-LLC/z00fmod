# CLAUDE.md — z00fmod (Bean's Beef-Arena, CS2)

The CS2 server **Bean's Beef-Arena** runs on **SRV54** (`sudo ssh srv-54`), not on SRV137.
This repo (owner `debian`, on SRV137 at `/var/www/z00fmod`, origin `git@localhost:z00fmod.git`,
GitHub mirror `MVP-Codeworks-LLC/z00fmod`) is its source of truth. Nothing here runs on SRV137
except the backup timer.

| Path | What | Lives on SRV54 at |
|---|---|---|
| `plugin/` | Z00fMod, the CounterStrikeSharp plugin (C#, net10) | built into `…/counterstrikesharp/plugins/Z00fMod/` |
| `server/` | start/update/auto-update/console scripts, `cs2.service`, `cs2-autoupdate.*` | `/home/cs2/*.sh`, `/etc/systemd/system/` |
| `web/index.html` | cs2.mpayette.com (reads the plugin's `leaderboard.json`) | `/home/cs2/web/` |
| `caddy/` | the cs2.mpayette.com site block (reference copy) | `/etc/caddy/Caddyfile` |
| `config/Z00fMod.json` | plugin config **snapshot**; the live file on SRV54 is authoritative | `…/configs/plugins/Z00fMod/Z00fMod.json` |
| `scripts/` | `deploy.sh`, `backup.sh` (run on SRV137) | — |
| `ops/srv137/` | `cs2-arena-backup.{service,timer}` (installed on SRV137, keep byte-identical) | — |

**Admin manual** (for the server's admins, not for agents): private Claude Doc
https://claude.ai/artifact/2pNAuvpVQ2S1EVZFEnjumw — menu, targets, every command, conduct. Update it
when commands, menu pages, ranking rules or the server name change.

## Deploy (commit first: it deploys `git archive HEAD`)

    sudo scripts/deploy.sh plugin   # build on SRV54, back up dll + DB to /home/cs2/backups/deploy-*, swap dll
    sudo scripts/deploy.sh web
    sudo scripts/deploy.sh server   # scripts + units + daemon-reload; cs2 picks unit changes up on next restart

The plugin hot-reloads when the dll *changes* (`PluginHotReloadEnabled`): deploy.sh copies it in
place (a rename is not seen) and falls back to `css_plugins reload` only if no load line appears in
20 s. Do not reload by hand as well: two reloads race and log an error.
`/home/cs2/z00fmod` on SRV54 is a read-only copy written by deploy.sh; don't edit it.

## Runtime facts

- `cs2.service`: tmux session `cs2` running `start.sh`; `Restart=always` (a crash ends tmux with exit 0).
  Console: `sudo ssh srv-54 sudo /home/cs2/console.sh status`, or attach with no args.
- `cs2-autoupdate.timer` (15 min): updates when Valve ships a build; waits up to 60 min while
  players are on (reads `server.players` from `leaderboard.json`). State: `/var/lib/cs2-autoupdate/status.json`.
- `update.sh` always starts cs2 again, even if steamcmd fails.
- Secrets: `/home/cs2/cs2.env` (GSLT), `rcon_password` in `cfg/server.cfg`. Never commit them.
- Data: `plugins/Z00fMod/z00f.db` (SQLite, WAL). Read it with `sqlite3 -readonly`; snapshot with `.backup`.
- Admin commands are all `@css/root`; `AdminTools.cs` holds player control / gag / match control /
  `@msg` admin chat, with group targets (`@all @t @ct @alive @dead @bots @humans @me`) and CSS
  immunity. Never reuse a MatchZy command name (`css_god`, `css_pause`, `css_team`, `css_asay`,
  `css_restart`, `css_map` …): check `strings MatchZy.dll | grep ^css_` first. `!give` takes only
  `GiveableWeapons`. Every action goes through `LogAdmin` (table `admin_log`). Mutes and gags persist in
  table `penalties` (cache dicts `_mutes`/`_gags` loaded on plugin load; a 30 s sweep expires them);
  bans in `bans`. Bots are never muted/gagged (they share SteamID 0).
- **Big heads** (`BigHead.cs`, `!bighead`): kills grow your head, deaths shrink it. Writes the networked
  `m_flBigHeadScale` after entity think **every tick**, because the game resets it to 1 each tick. Deathmatch modes + retake only. Tuning: `BigHead*` in `Z00fMod.json`; switch in `state.json`.
  Sizes alone show nothing: players only see them while bit 0 of `CCSGameRules.m_nActiveMutators` is on,
  so the plugin sets that flag too and clears it when off (`!bighead status` prints it).
- **Server name** = `hostname` in `cfg/server.cfg` (not in this repo: the file holds the RCON
  password), currently `EZGG.net | Bean's Beef-Arena | 1v1-6v6, FFA, GunGame [RANKS]`. CS2 cuts it at
  **63 characters**: check with console `hostname` after a change. During a MatchZy match the name
  comes from `matchzy_hostname_format` in `cfg/MatchZy/config_override.cfg`. Back up both as
  `.bak-<UTC stamp>` before editing; apply live with console `hostname "..."`.
- **Testing admin commands on an empty server:** bots only join once a human is on
  (`bot_join_after_player 1`, the engine default). Set it to 0, `bot_add_t` / `bot_add_ct`,
  `css_respawn @dead` (they join dead), test, then `bot_kick` (it skips spectator bots: `kickid`
  those), `bot_quota 0`, `bot_join_after_player 1`, and `css_autobots on` if `!bot` paused it.
  The GOTV relay counts as a bot in server-browser queries but is not a player.
- Admins: `configs/admins.json` (CSS) **and** `cfg/MatchZy/admins.json` — keep both in step;
  reload with console `css_admins_reload`.

## Backups

`cs2-arena-backup.timer` on SRV137, 11:05 UTC: `scripts/backup.sh` pulls a verified tarball to
`/var/backups/cs2-arena/<date>.tar.gz` (0600, 30 kept; holds the secrets above), then checks
health (cs2 active, auto-update ran in the last 2 h and isn't erroring or stuck, export fresh).
Failure alerts via `mvpcapping-alert@`. Restore: untar, put `z00f.db` back into the plugin folder
with cs2 stopped, `sudo scripts/deploy.sh all`.
