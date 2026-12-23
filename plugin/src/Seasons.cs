using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using Microsoft.Extensions.Logging;

namespace Z00fMod;

/// <summary>Monthly seasons (archive + soft ELO reset + badges) and weekly DM champion awards.</summary>
public partial class Z00fMod
{
    private void MigrateSeasons()
    {
        Exec(@"CREATE TABLE IF NOT EXISTS seasons(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, month TEXT NOT NULL,
  started TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, ended TEXT);
CREATE TABLE IF NOT EXISTS season_results(season_id INTEGER NOT NULL, rank INTEGER NOT NULL, steamid TEXT NOT NULL, name TEXT, elo INTEGER, wins INTEGER, losses INTEGER);
CREATE TABLE IF NOT EXISTS badges(steamid TEXT NOT NULL, badge TEXT NOT NULL, earned TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, PRIMARY KEY(steamid,badge));
CREATE TABLE IF NOT EXISTS weekly_awards(week TEXT PRIMARY KEY, steamid TEXT NOT NULL, name TEXT, points INTEGER);");
    }

    private static string MonthKey(DateTime d) => d.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private (long Id, string Name, string Month)? ActiveSeason()
    {
        var r = Query("SELECT id, name, month FROM seasons WHERE ended IS NULL ORDER BY id DESC LIMIT 1").FirstOrDefault();
        return r == null ? null : (Convert.ToInt64(r[0]), r[1].ToString()!, r[2].ToString()!);
    }

    /// <summary>Called a few seconds after each map start.</summary>
    private void SeasonHousekeeping()
    {
        try
        {
            var now = DateTime.UtcNow;
            var s = ActiveSeason();
            if (s == null) StartSeason(now);
            else if (Config.MonthlySeasons && s.Value.Month != MonthKey(now)) { EndSeason(s.Value.Id, s.Value.Name); StartSeason(now); }
            AwardWeeklyDmChampion();
        }
        catch (Exception e) { Logger.LogWarning("[Z00fMod] seasons: {Err}", e.Message); }
    }

    private void StartSeason(DateTime now)
    {
        var n = Convert.ToInt64(Query("SELECT COUNT(*) FROM seasons")[0][0]) + 1;
        var name = $"Season {n} ({now.ToString("MMM yyyy", CultureInfo.InvariantCulture)})";
        Exec("INSERT INTO seasons(name, month) VALUES($n,$m)", ("$n", name), ("$m", MonthKey(now)));
        if (n > 1)
        {
            SayAll($"{{gold}}🎉 {name} has begun!{{default}} ELO was soft-reset — climb back up!");
            PostDiscord($"🎉 **{name}** has begun! Ratings were soft-reset toward {Config.StartElo}. `connect {Config.ServerAddress}`");
        }
    }

    private void EndSeason(long id, string name)
    {
        var top = Query("SELECT steamid, name, elo, m_wins, m_losses FROM players WHERE ranked=1 ORDER BY elo DESC LIMIT 10");
        var num = name.Split(' ').ElementAtOrDefault(1) ?? id.ToString();
        for (var i = 0; i < top.Count; i++)
        {
            Exec("INSERT INTO season_results(season_id,rank,steamid,name,elo,wins,losses) VALUES($s,$r,$id,$n,$e,$w,$l)",
                ("$s", id), ("$r", i + 1), ("$id", top[i][0]), ("$n", top[i][1]), ("$e", top[i][2]), ("$w", top[i][3]), ("$l", top[i][4]));
            if (i < 3) Exec("INSERT OR IGNORE INTO badges(steamid,badge) VALUES($id,$b)", ("$id", top[i][0]), ("$b", $"S{num} #{i + 1}"));
        }
        Exec("UPDATE seasons SET ended=CURRENT_TIMESTAMP WHERE id=$s", ("$s", id));
        _badgeCache.Clear();
        // soft reset: halfway back to the starting rating
        Exec("UPDATE players SET elo = $b + (elo - $b) / 2 WHERE (m_wins+m_losses+m_draws)>0", ("$b", Config.StartElo));
        Exec("UPDATE ladder SET elo = $b + (elo - $b) / 2", ("$b", Config.StartElo));
        var podium = string.Join("\n", top.Take(3).Select((r, i) => $"{new[] { "🥇", "🥈", "🥉" }[i]} **{r[1]}** — {r[2]} ELO"));
        SayAll($"{{gold}}{name} is over!{{default}} Champion: {{gold}}{(top.Count > 0 ? top[0][1] : "nobody")}{{default}}. !seasons for results");
        PostDiscord($"🏁 **{name}** is over!\n{(podium.Length > 0 ? podium : "No ranked players this season.")}");
    }

    private void AwardWeeklyDmChampion()
    {
        _badgeCache.Clear();
        var prev = Week(DateTime.UtcNow.AddDays(-7));
        if (Query("SELECT 1 FROM weekly_awards WHERE week=$w", ("$w", prev)).Count > 0) return;
        var w = Query("SELECT w.steamid, p.name, w.points FROM dm_weekly w JOIN players p USING(steamid) WHERE w.week=$w AND w.kills>0 ORDER BY w.points DESC LIMIT 1", ("$w", prev)).FirstOrDefault();
        if (w == null) return;
        Exec("INSERT INTO weekly_awards(week,steamid,name,points) VALUES($w,$s,$n,$p)", ("$w", prev), ("$s", w[0]), ("$n", w[1]), ("$p", w[2]));
        Exec("INSERT OR IGNORE INTO badges(steamid,badge) VALUES($s,$b)", ("$s", w[0]), ("$b", $"DM Champ {prev}"));
        Exec("UPDATE players SET xp=xp+$x WHERE steamid=$s", ("$x", Config.XpWeeklyChampion), ("$s", w[0]));
        SayAll($"{{purple}}♛ {w[1]}{{default}} is the deathmatch champion of week {prev} with {w[2]} pts! (+{Config.XpWeeklyChampion} XP)");
        PostDiscord($"♛ **{w[1]}** is the deathmatch champion of week {prev} with **{w[2]} pts**!");
    }

    /// <summary>Short marker for tags: ★ for a season podium badge, ♛ for last week's DM champion.</summary>
    private readonly Dictionary<ulong, string> _badgeCache = new();

    internal string BadgeMark(ulong steamId)
    {
        if (_badgeCache.TryGetValue(steamId, out var cached)) return cached;
        return _badgeCache[steamId] = BadgeMarkUncached(steamId);
    }

    private string BadgeMarkUncached(ulong steamId)
    {
        var id = steamId.ToString();
        var mark = "";
        var lastSeason = Query("SELECT MAX(id) FROM seasons WHERE ended IS NOT NULL")[0][0];
        if (lastSeason is not DBNull && Query("SELECT 1 FROM season_results WHERE season_id=$s AND steamid=$id AND rank<=3", ("$s", lastSeason), ("$id", id)).Count > 0)
            mark += "★";
        if (Query("SELECT 1 FROM weekly_awards WHERE week=$w AND steamid=$id", ("$w", Week(DateTime.UtcNow.AddDays(-7))), ("$id", id)).Count > 0)
            mark += "♛";
        return mark;
    }

    [ConsoleCommand("css_season", "Current season info")]
    public void CmdSeason(CCSPlayerController? player, CommandInfo info)
    {
        var s = ActiveSeason();
        if (s == null) { Say(player, "No season running."); return; }
        var now = DateTime.UtcNow;
        var end = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        Say(player, $"{{gold}}{s.Value.Name}{{default}} — ends in {(int)(end - now).TotalDays}d {(end - now).Hours}h. Top 3 earn a ★ badge.");
        if (player is { IsValid: true, IsBot: false })
        {
            var pr = GetProfile(player.SteamID);
            if (!pr.Ranked) { Say(player, $"Finish {Config.PlacementMatches} ranked matches (placements) to join the season ladder."); return; }
            var pos = Convert.ToInt64(Query("SELECT COUNT(*)+1 FROM players WHERE elo>$e AND ranked=1", ("$e", pr.Elo))[0][0]);
            Say(player, $"You're #{pos} with {pr.Elo} ELO ({TierFor(pr.Elo).Name}).");
        }
    }

    [ConsoleCommand("css_seasons", "Past season champions")]
    public void CmdSeasons(CCSPlayerController? player, CommandInfo info)
    {
        var rows = Query("SELECT s.name, r.name, r.elo FROM seasons s JOIN season_results r ON r.season_id=s.id AND r.rank=1 ORDER BY s.id DESC LIMIT 6");
        if (rows.Count == 0) { Say(player, "No finished seasons yet."); return; }
        foreach (var r in rows) Say(player, $"{r[0]}: 🥇 {{gold}}{r[1]}{{default}} ({r[2]} ELO)");
    }

    [ConsoleCommand("css_badges", "Your badges")]
    public void CmdBadges(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true, IsBot: false }) return;
        var b = Query("SELECT badge FROM badges WHERE steamid=$id ORDER BY earned", ("$id", player.SteamID.ToString())).Select(r => r[0].ToString()).ToList();
        Say(player, b.Count == 0 ? "No badges yet — finish top 3 in a season or win a DM week." : $"Badges: {{gold}}{string.Join(", ", b)}");
    }

    [ConsoleCommand("css_seasonend", "Admin: end the season now and start the next")]
    [RequiresPermissions("@css/root")]
    public void CmdSeasonEnd(CCSPlayerController? player, CommandInfo info)
    {
        if (info.ArgCount < 2 || info.GetArg(1) != "confirm") { Say(player, "This archives the ladder and soft-resets everyone's ELO. Type !seasonend confirm"); return; }
        var s = ActiveSeason();
        if (s != null) EndSeason(s.Value.Id, s.Value.Name);
        StartSeason(DateTime.UtcNow);
        LogAdmin(player, "ended", s?.Name ?? "season", "manual season end");
    }
}
