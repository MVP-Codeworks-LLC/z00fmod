using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Z00fMod;

public partial class Z00fMod
{
    private SqliteConnection? _db;
    private readonly Dictionary<ulong, int> _streaks = new();
    private bool _matchRanked; // ELO already applied for this match

    private static string Week(DateTime d) => $"{ISOWeek.GetYear(d)}-W{ISOWeek.GetWeekOfYear(d):00}";

    // ---------------- storage ----------------

    private void InitDatabase()
    {
        _db = new SqliteConnection($"Data Source={Path.Combine(ModuleDirectory, "z00f.db")}");
        _db.Open();
        Exec(@"PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;
CREATE TABLE IF NOT EXISTS players(
  steamid TEXT PRIMARY KEY, name TEXT NOT NULL DEFAULT '',
  elo INTEGER NOT NULL, m_kills INTEGER NOT NULL DEFAULT 0, m_deaths INTEGER NOT NULL DEFAULT 0,
  m_hs INTEGER NOT NULL DEFAULT 0, m_wins INTEGER NOT NULL DEFAULT 0, m_losses INTEGER NOT NULL DEFAULT 0,
  dm_points INTEGER NOT NULL DEFAULT 0, dm_kills INTEGER NOT NULL DEFAULT 0, dm_deaths INTEGER NOT NULL DEFAULT 0,
  dm_hs INTEGER NOT NULL DEFAULT 0, dm_best_streak INTEGER NOT NULL DEFAULT 0,
  updated TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
CREATE TABLE IF NOT EXISTS dm_weekly(
  steamid TEXT NOT NULL, week TEXT NOT NULL, points INTEGER NOT NULL DEFAULT 0,
  kills INTEGER NOT NULL DEFAULT 0, deaths INTEGER NOT NULL DEFAULT 0, hs INTEGER NOT NULL DEFAULT 0,
  PRIMARY KEY(steamid, week));");
    }

    private void CloseDatabase()
    {
        _db?.Close();
        _db?.Dispose();
        _db = null;
    }

    private int Exec(string sql, params (string, object)[] args)
    {
        if (_db == null) return 0;
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
        return cmd.ExecuteNonQuery();
    }

    private List<object[]> Query(string sql, params (string, object)[] args)
    {
        var rows = new List<object[]>();
        if (_db == null) return rows;
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var row = new object[r.FieldCount];
            r.GetValues(row);
            rows.Add(row);
        }
        return rows;
    }

    private void EnsurePlayerRow(CCSPlayerController p)
    {
        if (p.IsBot) return;
        try
        {
            Exec("INSERT INTO players(steamid,name,elo) VALUES($id,$n,$e) ON CONFLICT(steamid) DO UPDATE SET name=$n WHERE name<>$n",
                ("$id", p.SteamID.ToString()), ("$n", p.PlayerName), ("$e", Config.StartElo));
        }
        catch (Exception e) { Logger.LogError("[Z00fMod] db: {Err}", e.Message); }
    }

    // ---------------- stat tracking ----------------

    private bool Rankable(CCSPlayerController? p) => p is { IsValid: true, IsHLTV: false } && (!p.IsBot || Config.RankBotKills);

    [GameEventHandler]
    public HookResult OnPlayerDeathRank(EventPlayerDeath ev, GameEventInfo info)
    {
        var victim = ev.Userid;
        var killer = ev.Attacker;
        if (InWarmup() || victim is not { IsValid: true }) return HookResult.Continue;

        var real = killer is { IsValid: true } && killer != victim;
        // Bot involvement makes the kill unranked (prevents farming bots) unless RankBotKills.
        if (real && (!Rankable(killer) || !Rankable(victim))) return HookResult.Continue;
        if (!real && victim.IsBot) return HookResult.Continue;

        try
        {
            if (IsFfa) RecordDmDeath(killer, victim, ev.Headshot, real);
            else if (IsMatchMode && real && killer!.Team != victim.Team) RecordMatchKill(killer, victim, ev.Headshot);
        }
        catch (Exception e) { Logger.LogError("[Z00fMod] rank: {Err}", e.Message); }
        return HookResult.Continue;
    }

    private void RecordMatchKill(CCSPlayerController killer, CCSPlayerController victim, bool hs)
    {
        if (!killer.IsBot)
        {
            EnsurePlayerRow(killer);
            Exec("UPDATE players SET m_kills=m_kills+1, m_hs=m_hs+$hs, updated=CURRENT_TIMESTAMP WHERE steamid=$id",
                ("$hs", hs ? 1 : 0), ("$id", killer.SteamID.ToString()));
        }
        if (!victim.IsBot)
        {
            EnsurePlayerRow(victim);
            Exec("UPDATE players SET m_deaths=m_deaths+1 WHERE steamid=$id", ("$id", victim.SteamID.ToString()));
        }
    }

    private void RecordDmDeath(CCSPlayerController? killer, CCSPlayerController victim, bool hs, bool real)
    {
        var week = Week(DateTime.UtcNow);

        if (!victim.IsBot)
        {
            EnsurePlayerRow(victim);
            _streaks[victim.SteamID] = 0;
            var vid = victim.SteamID.ToString();
            Exec("UPDATE players SET dm_deaths=dm_deaths+1, dm_points=MAX(0,dm_points+$d) WHERE steamid=$id",
                ("$d", Config.DmPointsDeath), ("$id", vid));
            Exec("INSERT INTO dm_weekly(steamid,week,deaths,points) VALUES($id,$w,1,MAX(0,$d)) " +
                 "ON CONFLICT(steamid,week) DO UPDATE SET deaths=deaths+1, points=MAX(0,points+$d)",
                ("$id", vid), ("$w", week), ("$d", Config.DmPointsDeath));
        }

        if (!real || killer == null || killer.IsBot) return;
        EnsurePlayerRow(killer);
        var streak = _streaks.GetValueOrDefault(killer.SteamID) + 1;
        _streaks[killer.SteamID] = streak;
        var pts = Config.DmPointsKill + (hs ? Config.DmPointsHeadshot : 0)
                  + (streak >= Config.DmStreakStart ? Config.DmStreakBonus : 0);
        var kid = killer.SteamID.ToString();
        Exec("UPDATE players SET dm_kills=dm_kills+1, dm_hs=dm_hs+$hs, dm_points=dm_points+$p, " +
             "dm_best_streak=MAX(dm_best_streak,$s), updated=CURRENT_TIMESTAMP WHERE steamid=$id",
            ("$hs", hs ? 1 : 0), ("$p", pts), ("$s", streak), ("$id", kid));
        Exec("INSERT INTO dm_weekly(steamid,week,kills,hs,points) VALUES($id,$w,1,$hs,$p) " +
             "ON CONFLICT(steamid,week) DO UPDATE SET kills=kills+1, hs=hs+$hs, points=points+$p",
            ("$id", kid), ("$w", week), ("$hs", hs ? 1 : 0), ("$p", pts));

        if (streak >= Config.DmStreakStart && streak % 5 == 0)
            SayAll($"{{gold}}{killer.PlayerName}{{default}} is on a {{red}}{streak} kill streak{{default}}!");
    }

    // ---------------- match ELO ----------------

    [GameEventHandler]
    public HookResult OnWinPanelMatchElo(EventCsWinPanelMatch ev, GameEventInfo info)
    {
        if (!IsMatchMode || _matchRanked) return HookResult.Continue;
        _matchRanked = true;
        try { ApplyMatchElo(); }
        catch (Exception e) { Logger.LogError("[Z00fMod] elo: {Err}", e.Message); }
        return HookResult.Continue;
    }

    private void ApplyMatchElo()
    {
        var teams = Utilities.FindAllEntitiesByDesignerName<CCSTeam>("cs_team_manager").ToList();
        var tScore = teams.FirstOrDefault(t => t.TeamNum == (int)CsTeam.Terrorist)?.Score ?? 0;
        var ctScore = teams.FirstOrDefault(t => t.TeamNum == (int)CsTeam.CounterTerrorist)?.Score ?? 0;
        var tSide = Humans().Where(p => p.Team == CsTeam.Terrorist).ToList();
        var ctSide = Humans().Where(p => p.Team == CsTeam.CounterTerrorist).ToList();
        if (tSide.Count == 0 || ctSide.Count == 0)
        {
            SayAll("Match not ranked (need a human on both teams).");
            return;
        }

        ApplyMatchResult(tScore, ctScore, tSide, ctSide);
    }

    // ---------------- commands ----------------

    [ConsoleCommand("css_rank", "Your rank: !rank [dm|match]")]
    public void CmdRank(CCSPlayerController? player, CommandInfo info)
    {
        if (SurfTimerOwnsCommand(player)) return;
        if (player is not { IsValid: true, IsBot: false }) return;
        EnsurePlayerRow(player);
        var which = info.ArgCount > 1 ? info.GetArg(1).ToLowerInvariant() : "both";
        var id = player.SteamID.ToString();
        var row = Query("SELECT elo,m_kills,m_deaths,m_hs,m_wins,m_losses,dm_points,dm_kills,dm_deaths,dm_hs,dm_best_streak FROM players WHERE steamid=$id", ("$id", id));
        if (row.Count == 0) { Say(player, "No stats yet."); return; }
        var r = row[0].Select(Convert.ToInt64).ToArray();

        if (which is "both" or "match" or "m")
        {
            var c = GetRankCard(id)!;
            var place = c.Ranked ? $"#{c.Pos} {TierFor(c.Elo).Name}" : $"placement {c.Games}/{Config.PlacementMatches}";
            var next = NextTier(c.Elo);
            Say(player, $"{{gold}}Match{{default}} {place} | ELO {{green}}{c.Elo}{{default}} (peak {c.Peak}){(next != null && c.Ranked ? $", {next.MinElo - c.Elo} to {next.Name}" : "")} | W-L-D {c.W}-{c.L}-{c.D} | K/D {r[1]}/{r[2]} ({Kd(r[1], r[2])}) | HS {Pct(r[3], r[1])}");
            if (c.Ladders.Count > 0)
                Say(player, "{gold}Ladders:{default} " + string.Join(" · ", c.Ladders.Select(l => $"{l.Ladder} {l.Elo}" + (l.Ranked ? $" #{l.Pos}" : $" ({l.Games}/{Config.PlacementMatches})"))));
        }
        if (which is "both" or "dm" or "deathmatch")
        {
            var pos = Convert.ToInt64(Query("SELECT COUNT(*)+1 FROM players WHERE dm_points>$p", ("$p", r[6]))[0][0]);
            var wk = Query("SELECT points FROM dm_weekly WHERE steamid=$id AND week=$w", ("$id", id), ("$w", Week(DateTime.UtcNow)));
            var wkPts = wk.Count > 0 ? Convert.ToInt64(wk[0][0]) : 0;
            Say(player, $"{{gold}}Deathmatch{{default}} #{pos} | {{green}}{r[6]} pts{{default}} ({wkPts} this week) | K/D {r[7]}/{r[8]} ({Kd(r[7], r[8])}) | HS {Pct(r[9], r[7])} | best streak {r[10]}");
        }
    }

    [ConsoleCommand("css_top", "Leaderboard: !top [match|dm|dm week|1v1|2v2|...]")]
    public void CmdTop(CCSPlayerController? player, CommandInfo info)
    {
        if (SurfTimerOwnsCommand(player)) return;
        var a1 = info.ArgCount > 1 ? info.GetArg(1).ToLowerInvariant() : "match";
        var a2 = info.ArgCount > 2 ? info.GetArg(2).ToLowerInvariant() : "";
        var n = Config.LeaderboardSize;

        if (a1 is "dm" or "deathmatch")
        {
            var weekly = a2 is "week" or "weekly" or "w";
            var rows = weekly
                ? Query("SELECT p.name, w.points, w.kills, w.deaths FROM dm_weekly w JOIN players p USING(steamid) WHERE w.week=$w AND w.kills>0 ORDER BY w.points DESC LIMIT $n",
                    ("$w", Week(DateTime.UtcNow)), ("$n", n))
                : Query("SELECT name, dm_points, dm_kills, dm_deaths FROM players WHERE dm_kills>0 ORDER BY dm_points DESC LIMIT $n", ("$n", n));
            Say(player, $"{{gold}}Deathmatch top {n}{{default}} ({(weekly ? "this week" : "all time")})");
            PrintRows(player, rows, r => $"{{green}}{r[1]} pts{{default}} K/D {r[2]}/{r[3]}");
        }
        else if (Ladders().Contains(a1)) CmdLadder(player, info);
        else
        {
            var rows = Query("SELECT name, elo, m_wins, m_losses FROM players WHERE ranked=1 ORDER BY elo DESC LIMIT $n", ("$n", n));
            Say(player, $"{{gold}}Match top {n}{{default}} (ELO)");
            PrintRows(player, rows, r => $"{{green}}{r[1]}{{default}} W/L {r[2]}/{r[3]}");
        }
    }

    private void PrintRows(CCSPlayerController? player, List<object[]> rows, Func<object[], string> fmt)
    {
        if (rows.Count == 0) { Say(player, "No ranked players yet."); return; }
        for (var i = 0; i < rows.Count; i++) Say(player, $"{i + 1}. {rows[i][0]} — {fmt(rows[i])}");
    }

    private static string Kd(long k, long d) => d == 0 ? k.ToString("0.00", CultureInfo.InvariantCulture) : ((double)k / d).ToString("0.00", CultureInfo.InvariantCulture);
    private static string Pct(long a, long b) => b == 0 ? "0%" : $"{100 * a / b}%";
}
