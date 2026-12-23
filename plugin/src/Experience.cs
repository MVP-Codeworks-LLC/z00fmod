using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Utils;

namespace Z00fMod;

/// <summary>Moment-to-moment feel: damage reports, killer HP, join/leave lines, !menu, !hud toggle, !report.</summary>
public partial class Z00fMod
{
    // (attacker, victim) -> damage, hits this round (or since last death in DM)
    private readonly Dictionary<(ulong A, ulong V), (int Dmg, int Hits)> _roundDmg = new();
    private readonly HashSet<ulong> _hudOff = new();
    private readonly Dictionary<ulong, DateTime> _lastReport = new();

    private void MigrateExperience()
    {
        var cols = Query("PRAGMA table_info(players)").Select(r => r[1].ToString()).ToHashSet();
        if (!cols.Contains("hud_off")) Exec("ALTER TABLE players ADD COLUMN hud_off INTEGER NOT NULL DEFAULT 0");
        Exec(@"CREATE TABLE IF NOT EXISTS reports(id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
  reporter TEXT, reporter_id TEXT, target TEXT, target_id TEXT, reason TEXT, map TEXT, mode TEXT, handled INTEGER NOT NULL DEFAULT 0);");
        _hudOff.Clear();
        foreach (var r in Query("SELECT steamid FROM players WHERE hud_off=1"))
            if (ulong.TryParse(r[0].ToString(), out var id)) _hudOff.Add(id);
    }

    internal bool WantsHud(CCSPlayerController p) => !_hudOff.Contains(p.SteamID);

    // ---------------- damage tracking ----------------

    [GameEventHandler]
    public HookResult OnHurtDamageReport(EventPlayerHurt ev, GameEventInfo info)
    {
        if (ev.Attacker is not { IsValid: true } a || ev.Userid is not { IsValid: true } v || a == v) return HookResult.Continue;
        var key = (a.SteamID, v.SteamID);
        var (d, h) = _roundDmg.GetValueOrDefault(key);
        _roundDmg[key] = (d + Math.Min(ev.DmgHealth, 100), h + 1);
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnRoundStartDamageReset(EventRoundStart ev, GameEventInfo info)
    {
        _roundDmg.Clear();
        return HookResult.Continue;
    }

    private string Exchange(CCSPlayerController me, CCSPlayerController other)
    {
        var (gd, gh) = _roundDmg.GetValueOrDefault((me.SteamID, other.SteamID));
        var (td, th) = _roundDmg.GetValueOrDefault((other.SteamID, me.SteamID));
        return $"{{green}}{gd} dmg / {gh} hit{(gh == 1 ? "" : "s")}{{default}} to {{gold}}{other.PlayerName}{{default}} · " +
               $"{{red}}{td} / {th}{{default}} taken";
    }

    [GameEventHandler]
    public HookResult OnRoundEndDamageReport(EventRoundEnd ev, GameEventInfo info)
    {
        if (!Config.DamageReport || IsDmBase || IsSurf || InWarmup()) return HookResult.Continue;
        var players = Utilities.GetPlayers().Where(p => p is { IsValid: true, IsHLTV: false } && p.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist).ToList();
        foreach (var me in players.Where(p => !p.IsBot))
            foreach (var other in players.Where(o => o.Team != me.Team))
            {
                var hp = other.PawnIsAlive ? other.PlayerPawn.Value?.Health ?? 0 : 0;
                Say(me, Exchange(me, other) + (hp > 0 ? $" · {{gold}}{hp} HP{{default}} left" : ""));
            }
        return HookResult.Continue;
    }

    // ---------------- killer HP on death ----------------

    [GameEventHandler]
    public HookResult OnDeathKillerHp(EventPlayerDeath ev, GameEventInfo info)
    {
        if (ev.Userid is not { IsValid: true, IsBot: false } v || ev.Attacker is not { IsValid: true } k || k == v) return HookResult.Continue;
        var hp = k.PawnIsAlive ? k.PlayerPawn.Value?.Health ?? 0 : 0;
        var weapon = ev.Weapon.Replace("weapon_", "");
        var line = $"Killed by {{gold}}{k.PlayerName}{{default}} ({weapon}{(ev.Headshot ? ", {red}headshot{default}" : "")}) — they had {{green}}{hp} HP{{default}} left";
        if (IsDmBase)
        {
            // no round end in DM: show the duel right away, then forget it
            if (Config.DamageReport) line += " · " + Exchange(v, k);
            _roundDmg.Remove((v.SteamID, k.SteamID));
            _roundDmg.Remove((k.SteamID, v.SteamID));
        }
        Say(v, line);
        return HookResult.Continue;
    }

    // ---------------- join / leave ----------------

    [GameEventHandler]
    public HookResult OnConnectAnnounce(EventPlayerConnectFull ev, GameEventInfo info)
    {
        if (!Config.JoinLeaveMessages || ev.Userid is not { IsValid: true, IsBot: false } p) return HookResult.Continue;
        var slot = p.Slot; var sid = p.SteamID;
        AddTimer(1f, () =>
        {
            var pl = Utilities.GetPlayerFromSlot(slot);
            if (pl is not { IsValid: true } || pl.SteamID != sid) return;
            var pr = GetProfile(sid);
            var tier = pr.Ranked ? TierFor(pr.Elo) : new Tier("Unranked", 0, ChatColors.Grey);
            foreach (var o in Humans().Where(o => o.SteamID != sid))
                o.PrintToChat($" {ChatColors.Green}▶ {ChatColors.Default}{pl.PlayerName} {tier.Color}[{tier.Name}]{ChatColors.Lime}[{LevelFor(pr.Xp)}]{ChatColors.Default} joined");
        });
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnDisconnectAnnounce(EventPlayerDisconnect ev, GameEventInfo info)
    {
        if (!Config.JoinLeaveMessages || ev.Userid is not { IsValid: true, IsBot: false } p) return HookResult.Continue;
        var name = p.PlayerName; var sid = p.SteamID;
        foreach (var o in Humans().Where(o => o.SteamID != sid))
            o.PrintToChat($" {ChatColors.Red}◀ {ChatColors.Default}{name} left");
        return HookResult.Continue;
    }

    // ---------------- !menu ----------------

    [ConsoleCommand("css_menu", "Open the z00f menu")]
    [ConsoleCommand("css_m", "Open the z00f menu")]
    public void CmdMenu(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true, IsBot: false }) { Say(player, "In-game only."); return; }
        if (_panels.ContainsKey(player.Slot)) { ClosePanel(player); return; } // a bound key toggles it
        OpenPanel(player, RootPage(player));
    }

    [ConsoleCommand("css_links", "Discord + web leaderboard links")]
    public void CmdLinks(CCSPlayerController? player, CommandInfo info)
    {
        Say(player, $"Discord: {{gold}}{Config.DiscordUrl}{{default}} · Leaderboards: {{gold}}{Config.WebUrl}{{default}}");
    }

    [ConsoleCommand("css_hud", "Toggle the round-start HUD")]
    public void CmdHud(CCSPlayerController? player, CommandInfo info)
    {
        if (SurfTimerOwnsCommand(player)) return;
        if (player is not { IsValid: true, IsBot: false }) return;
        EnsurePlayerRow(player);
        var off = _hudOff.Add(player.SteamID);
        if (!off) _hudOff.Remove(player.SteamID);
        Exec("UPDATE players SET hud_off=$o WHERE steamid=$id", ("$o", off ? 1 : 0), ("$id", player.SteamID.ToString()));
        Say(player, $"Round HUD {(off ? "{red}off" : "{green}on")}{{default}}.");
    }

    // ---------------- !report ----------------

    [ConsoleCommand("css_report", "!report <player> <reason>")]
    [ConsoleCommand("css_calladmin", "!calladmin <player> <reason>")]
    public void CmdReport(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true, IsBot: false }) return;
        if (info.ArgCount < 3) { Say(player, "Usage: !report <name> <reason>  (e.g. !report bob spinbotting)"); return; }
        if (_lastReport.TryGetValue(player.SteamID, out var last) && (DateTime.UtcNow - last).TotalSeconds < Config.ReportCooldownSeconds)
        { Say(player, $"Please wait {(int)(Config.ReportCooldownSeconds - (DateTime.UtcNow - last).TotalSeconds)}s before reporting again."); return; }
        var t = FindTarget(player, info.GetArg(1)); if (t == null) return;
        if (t == player) { Say(player, "You can't report yourself."); return; }
        var reason = Rest(info, 2);
        _lastReport[player.SteamID] = DateTime.UtcNow;
        Exec("INSERT INTO reports(reporter,reporter_id,target,target_id,reason,map,mode) VALUES($a,$ai,$t,$ti,$r,$m,$mo)",
            ("$a", player.PlayerName), ("$ai", player.SteamID.ToString()), ("$t", t.PlayerName), ("$ti", t.SteamID.ToString()),
            ("$r", reason), ("$m", Server.MapName), ("$mo", _state.Mode));
        var admins = Humans().Where(p => AdminManager.PlayerHasPermissions(p, "@css/root")).ToList();
        foreach (var a in admins) Say(a, $"{{red}}REPORT{{default}} {player.PlayerName} → {{gold}}{t.PlayerName}{{default}} (#{t.UserId}): {reason}");
        PostDiscord($"🚩 **Report** — {player.PlayerName} reported **{t.PlayerName}** (`{t.SteamID}`) on {Server.MapName}: {reason}");
        Say(player, $"Thanks — your report on {t.PlayerName} was sent{(admins.Count > 0 ? $" to {admins.Count} online admin(s)" : " to the admins on Discord")}.");
    }

    [ConsoleCommand("css_reports", "Admin: recent reports")]
    [RequiresPermissions("@css/root")]
    public void CmdReports(CCSPlayerController? admin, CommandInfo info)
    {
        var rows = Query("SELECT id, at, reporter, target, target_id, reason FROM reports WHERE handled=0 ORDER BY id DESC LIMIT 8");
        if (rows.Count == 0) { Say(admin, "No open reports."); return; }
        foreach (var r in rows) Say(admin, $"#{r[0]} {r[1].ToString()![5..16]} {r[2]} → {{gold}}{r[3]}{{default}} ({r[4]}): {r[5]}");
        Say(admin, "Close one with !rclose <id>");
    }

    [ConsoleCommand("css_rclose", "Admin: close a report")]
    [RequiresPermissions("@css/root")]
    public void CmdReportClose(CCSPlayerController? admin, CommandInfo info)
    {
        if (info.ArgCount < 2 || !long.TryParse(info.GetArg(1).TrimStart('#'), out var id)) { Say(admin, "Usage: !rclose <id>"); return; }
        Say(admin, Exec("UPDATE reports SET handled=1 WHERE id=$i", ("$i", id)) > 0 ? $"Report #{id} closed." : $"No report #{id}.");
    }
}
