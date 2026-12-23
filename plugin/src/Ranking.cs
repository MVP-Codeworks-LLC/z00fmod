using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace Z00fMod;

/// <summary>
/// Ranking v2. The overall match ELO (players.elo) is unchanged in meaning: seasons, tiers and tags use it.
/// On top of it:
///  - per-mode ladders (table ladder, key from Config.LadderOf: 1v1, 2v2, 5v5...), each with its own ELO;
///  - placements: the first Config.PlacementMatches games use K × PlacementKMultiplier and the player is
///    "in placement" (players.ranked = 0) until they are done; leaderboards list ranked players only;
///  - decay: a ranked player idle for DecayAfterDays loses DecayPerWeek a week, never below DecayFloor;
///  - match history: every ranked match is stored in matches + match_players (score, K/D/HS, rating change).
/// </summary>
public partial class Z00fMod
{
    private void MigrateRanking()
    {
        var cols = Query("PRAGMA table_info(players)").Select(r => r[1].ToString()).ToHashSet();
        if (!cols.Contains("m_draws")) Exec("ALTER TABLE players ADD COLUMN m_draws INTEGER NOT NULL DEFAULT 0");
        if (!cols.Contains("peak_elo")) Exec("ALTER TABLE players ADD COLUMN peak_elo INTEGER NOT NULL DEFAULT 0");
        if (!cols.Contains("last_match")) Exec("ALTER TABLE players ADD COLUMN last_match TEXT");
        if (!cols.Contains("decayed_at")) Exec("ALTER TABLE players ADD COLUMN decayed_at TEXT");
        if (!cols.Contains("ranked")) Exec("ALTER TABLE players ADD COLUMN ranked INTEGER NOT NULL DEFAULT 0");
        Exec(@"CREATE TABLE IF NOT EXISTS ladder(
  steamid TEXT NOT NULL, ladder TEXT NOT NULL, elo INTEGER NOT NULL, wins INTEGER NOT NULL DEFAULT 0,
  losses INTEGER NOT NULL DEFAULT 0, draws INTEGER NOT NULL DEFAULT 0, peak INTEGER NOT NULL DEFAULT 0,
  ranked INTEGER NOT NULL DEFAULT 0, last_match TEXT, decayed_at TEXT, PRIMARY KEY(steamid, ladder));
CREATE TABLE IF NOT EXISTS matches(
  id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, map TEXT, mode TEXT, ladder TEXT,
  t_score INTEGER, ct_score INTEGER, winner TEXT, tournament INTEGER NOT NULL DEFAULT 0);
CREATE TABLE IF NOT EXISTS match_players(
  match_id INTEGER NOT NULL, steamid TEXT NOT NULL, name TEXT, team TEXT, result TEXT,
  kills INTEGER, deaths INTEGER, hs INTEGER, damage INTEGER,
  elo_before INTEGER, elo_after INTEGER, ladder_before INTEGER, ladder_after INTEGER, placement INTEGER NOT NULL DEFAULT 0,
  PRIMARY KEY(match_id, steamid));
CREATE INDEX IF NOT EXISTS match_players_sid ON match_players(steamid, match_id);");
        // backfill for rows from before v2
        Exec("UPDATE players SET peak_elo=elo WHERE peak_elo < elo AND (m_wins+m_losses+m_draws)>0");
        Exec("UPDATE players SET last_match=updated WHERE last_match IS NULL AND (m_wins+m_losses+m_draws)>0");
        RecomputeRanked();
    }

    /// <summary>players.ranked / ladder.ranked follow PlacementMatches, so changing the config re-sorts everyone.</summary>
    private void RecomputeRanked()
    {
        Exec("UPDATE players SET ranked = CASE WHEN (m_wins+m_losses+m_draws) >= $n THEN 1 ELSE 0 END", ("$n", Config.PlacementMatches));
        Exec("UPDATE ladder SET ranked = CASE WHEN (wins+losses+draws) >= $n THEN 1 ELSE 0 END", ("$n", Config.PlacementMatches));
    }

    internal string LadderOf(string mode) => Config.LadderOf.GetValueOrDefault(mode, mode);

    /// <summary>Ladder names in display order (distinct values of Config.LadderOf).</summary>
    internal List<string> Ladders() => Config.LadderOf.Values.Distinct()
        .OrderBy(l => int.TryParse(l.Split('v')[0], out var n) ? n : 99).ThenBy(l => l).ToList();

    private int Games(string steamid) =>
        Convert.ToInt32(Query("SELECT m_wins+m_losses+m_draws FROM players WHERE steamid=$id", ("$id", steamid)).FirstOrDefault()?[0] ?? 0);

    // ---------------- applying a finished match ----------------

    private sealed record Side(List<CCSPlayerController> Players, string Team, double Score);

    /// <summary>Called once per match from the win panel. Returns false when the match was not ranked.</summary>
    private bool ApplyMatchResult(int tScore, int ctScore, List<CCSPlayerController> tSide, List<CCSPlayerController> ctSide)
    {
        var ladder = LadderOf(_state.Mode);
        var sT = tScore > ctScore ? 1.0 : tScore < ctScore ? 0.0 : 0.5;
        var sides = new[] { new Side(tSide, "T", sT), new Side(ctSide, "CT", 1.0 - sT) };
        foreach (var p in tSide.Concat(ctSide)) { EnsurePlayerRow(p); EnsureLadderRow(p, ladder); }

        int Overall(CCSPlayerController p) => Convert.ToInt32(Query("SELECT elo FROM players WHERE steamid=$id", ("$id", p.SteamID.ToString()))[0][0]);
        int Lad(CCSPlayerController p) => Convert.ToInt32(Query("SELECT elo FROM ladder WHERE steamid=$id AND ladder=$l", ("$id", p.SteamID.ToString()), ("$l", ladder))[0][0]);

        var before = tSide.Concat(ctSide).ToDictionary(p => p.SteamID, p => (O: Overall(p), L: Lad(p), G: Games(p.SteamID.ToString())));
        double Avg(Side s, Func<(int O, int L, int G), int> f) => s.Players.Average(p => f(before[p.SteamID]));
        // expected score of side T, from the average rating of each side
        var eTo = 1.0 / (1.0 + Math.Pow(10, (Avg(sides[1], b => b.O) - Avg(sides[0], b => b.O)) / 400.0));
        var eTl = 1.0 / (1.0 + Math.Pow(10, (Avg(sides[1], b => b.L) - Avg(sides[0], b => b.L)) / 400.0));

        var winner = sT == 1.0 ? "T" : sT == 0.0 ? "CT" : "draw";
        Exec("INSERT INTO matches(map,mode,ladder,t_score,ct_score,winner,tournament) VALUES($m,$mo,$l,$t,$c,$w,$tr)",
            ("$m", Server.MapName), ("$mo", _state.Mode), ("$l", ladder), ("$t", tScore), ("$c", ctScore), ("$w", winner), ("$tr", _loaded != null ? 1 : 0));
        var matchId = Convert.ToInt64(Query("SELECT last_insert_rowid()")[0][0]);

        foreach (var side in sides)
        {
            var eo = side.Team == "T" ? eTo : 1.0 - eTo;
            var el = side.Team == "T" ? eTl : 1.0 - eTl;
            var (w, l, d) = side.Score switch { 1.0 => (1, 0, 0), 0.0 => (0, 1, 0), _ => (0, 0, 1) };
            var result = w == 1 ? "W" : l == 1 ? "L" : "D";
            foreach (var p in side.Players)
            {
                var b = before[p.SteamID];
                var placement = b.G < Config.PlacementMatches;
                var k = Config.EloK * (placement ? Config.PlacementKMultiplier : 1.0);
                var dO = (int)Math.Round(k * (side.Score - eo));
                var dL = (int)Math.Round(k * (side.Score - el));
                var id = p.SteamID.ToString();
                Exec(@"UPDATE players SET elo=MAX(0,elo+$d), peak_elo=MAX(peak_elo, MAX(0,elo+$d)), m_wins=m_wins+$w, m_losses=m_losses+$l, m_draws=m_draws+$dr,
  last_match=CURRENT_TIMESTAMP, decayed_at=NULL, updated=CURRENT_TIMESTAMP,
  ranked = CASE WHEN (m_wins+m_losses+m_draws+1) >= $pl THEN 1 ELSE 0 END WHERE steamid=$id",
                    ("$d", dO), ("$w", w), ("$l", l), ("$dr", d), ("$pl", Config.PlacementMatches), ("$id", id));
                Exec(@"UPDATE ladder SET elo=MAX(0,elo+$d), peak=MAX(peak, MAX(0,elo+$d)), wins=wins+$w, losses=losses+$l, draws=draws+$dr,
  last_match=CURRENT_TIMESTAMP, decayed_at=NULL, ranked = CASE WHEN (wins+losses+draws+1) >= $pl THEN 1 ELSE 0 END
  WHERE steamid=$id AND ladder=$lad",
                    ("$d", dL), ("$w", w), ("$l", l), ("$dr", d), ("$pl", Config.PlacementMatches), ("$id", id), ("$lad", ladder));
                var ms = _mapStats.GetValueOrDefault(p.SteamID);
                Exec(@"INSERT OR REPLACE INTO match_players(match_id,steamid,name,team,result,kills,deaths,hs,damage,elo_before,elo_after,ladder_before,ladder_after,placement)
  VALUES($m,$id,$n,$t,$r,$k,$de,$hs,$dm,$eb,$ea,$lb,$la,$pl)",
                    ("$m", matchId), ("$id", id), ("$n", p.PlayerName), ("$t", side.Team), ("$r", result),
                    ("$k", ms?.Kills ?? 0), ("$de", ms?.Deaths ?? 0), ("$hs", ms?.Hs ?? 0), ("$dm", ms?.Damage ?? 0),
                    ("$eb", b.O), ("$ea", Math.Max(0, b.O + dO)), ("$lb", b.L), ("$la", Math.Max(0, b.L + dL)), ("$pl", placement ? 1 : 0));

                var games = b.G + 1;
                var sign = dO >= 0 ? $"{ChatColors.Green}+{dO}" : $"{ChatColors.Red}{dO}";
                var tail = placement
                    ? (games >= Config.PlacementMatches
                        ? $" — placements done: {ChatColors.Gold}{TierFor(Math.Max(0, b.O + dO)).Name}{ChatColors.Default}!"
                        : $" (placement {games}/{Config.PlacementMatches})")
                    : "";
                p.PrintToChat(Prefix + $"{result switch { "W" => "Win", "L" => "Loss", _ => "Draw" }} · ELO {sign}{ChatColors.Default} → {Math.Max(0, b.O + dO)} · {ladder} ladder {(dL >= 0 ? "+" : "")}{dL}{tail}");
            }
        }
        _badgeCache.Clear();
        return true;
    }

    private void EnsureLadderRow(CCSPlayerController p, string ladder)
    {
        if (p.IsBot) return;
        Exec("INSERT OR IGNORE INTO ladder(steamid,ladder,elo,peak) VALUES($id,$l,$e,$e)",
            ("$id", p.SteamID.ToString()), ("$l", ladder), ("$e", Config.StartElo));
    }

    // ---------------- decay ----------------

    /// <summary>Run from map-start housekeeping. At most one step per player per 7 days.</summary>
    private void ApplyDecay()
    {
        if (Config.DecayAfterDays <= 0 || Config.DecayPerWeek <= 0) return;
        try
        {
            var idle = DateTime.UtcNow.AddDays(-Config.DecayAfterDays).ToString("yyyy-MM-dd HH:mm:ss");
            var step = DateTime.UtcNow.AddDays(-7).ToString("yyyy-MM-dd HH:mm:ss");
            var a = (string sql) => Exec(sql, ("$f", Config.DecayFloor), ("$s", Config.DecayPerWeek), ("$idle", idle), ("$step", step));
            var n = a(@"UPDATE players SET elo=MAX($f, elo-$s), decayed_at=CURRENT_TIMESTAMP
  WHERE ranked=1 AND elo>$f AND last_match < $idle AND (decayed_at IS NULL OR decayed_at < $step)");
            n += a(@"UPDATE ladder SET elo=MAX($f, elo-$s), decayed_at=CURRENT_TIMESTAMP
  WHERE ranked=1 AND elo>$f AND last_match < $idle AND (decayed_at IS NULL OR decayed_at < $step)");
            if (n > 0) Logger.LogInformation("[Z00fMod] rating decay applied to {N} rating(s)", n);
        }
        catch (Exception e) { Logger.LogWarning("[Z00fMod] decay: {Err}", e.Message); }
    }

    // ---------------- queries shared by chat, menu and web ----------------

    internal record BoardRow(int Pos, string SteamId, string Name, long Value, string Detail);

    /// <summary>Leaderboard rows. board: "match" | ladder name | "dm" | "dm_week" | "level".</summary>
    internal List<BoardRow> Board(string board, int n)
    {
        List<object[]> rows = board switch
        {
            "match" => Query("SELECT steamid, name, elo, m_wins||'-'||m_losses||(CASE WHEN m_draws>0 THEN '-'||m_draws ELSE '' END) FROM players WHERE ranked=1 ORDER BY elo DESC LIMIT $n", ("$n", n)),
            "dm" => Query("SELECT steamid, name, dm_points, 'K/D '||dm_kills||'/'||dm_deaths FROM players WHERE dm_kills>0 ORDER BY dm_points DESC LIMIT $n", ("$n", n)),
            "dm_week" => Query("SELECT p.steamid, p.name, w.points, 'K/D '||w.kills||'/'||w.deaths FROM dm_weekly w JOIN players p USING(steamid) WHERE w.week=$w AND w.kills>0 ORDER BY w.points DESC LIMIT $n",
                ("$w", Week(DateTime.UtcNow)), ("$n", n)),
            "level" => Query("SELECT steamid, name, xp, '' FROM players WHERE xp>0 ORDER BY xp DESC LIMIT $n", ("$n", n)),
            _ => Query("SELECT l.steamid, p.name, l.elo, l.wins||'-'||l.losses||(CASE WHEN l.draws>0 THEN '-'||l.draws ELSE '' END) FROM ladder l JOIN players p USING(steamid) WHERE l.ladder=$l AND l.ranked=1 ORDER BY l.elo DESC LIMIT $n",
                ("$l", board), ("$n", n)),
        };
        return rows.Select((r, i) => new BoardRow(i + 1, r[0].ToString()!, r[1].ToString()!, Convert.ToInt64(r[2]),
            board == "level" ? $"lvl {LevelFor(Convert.ToInt64(r[2]))}" : r[3].ToString()!)).ToList();
    }

    internal static string BoardTitle(string board) => board switch
    {
        "match" => "Overall ELO", "dm" => "Deathmatch (all time)", "dm_week" => "Deathmatch (this week)", "level" => "Levels (XP)",
        _ => $"{board} ladder",
    };

    internal record RankCard(string Name, int Elo, int Peak, bool Ranked, int Games, int Pos, int W, int L, int D,
        long K, long De, long Hs, long Xp, List<(string Ladder, int Elo, int Pos, bool Ranked, int Games)> Ladders);

    internal RankCard? GetRankCard(string steamid)
    {
        var r = Query("SELECT name, elo, peak_elo, ranked, m_wins, m_losses, m_draws, m_kills, m_deaths, m_hs, xp FROM players WHERE steamid=$id", ("$id", steamid)).FirstOrDefault();
        if (r == null) return null;
        int I(int i) => Convert.ToInt32(r[i]);
        var elo = I(1);
        var pos = Convert.ToInt32(Query("SELECT COUNT(*)+1 FROM players WHERE ranked=1 AND elo>$e", ("$e", elo))[0][0]);
        var ladders = Query("SELECT ladder, elo, ranked, wins+losses+draws FROM ladder WHERE steamid=$id", ("$id", steamid))
            .Select(l => (l[0].ToString()!, Convert.ToInt32(l[1]),
                Convert.ToInt32(Query("SELECT COUNT(*)+1 FROM ladder WHERE ladder=$l AND ranked=1 AND elo>$e", ("$l", l[0]), ("$e", l[1]))[0][0]),
                Convert.ToInt32(l[2]) == 1, Convert.ToInt32(l[3])))
            .OrderBy(l => Ladders().IndexOf(l.Item1)).ToList();
        return new RankCard(r[0].ToString()!, elo, Math.Max(I(2), elo), I(3) == 1, I(4) + I(5) + I(6), pos, I(4), I(5), I(6),
            Convert.ToInt64(r[7]), Convert.ToInt64(r[8]), Convert.ToInt64(r[9]), Convert.ToInt64(r[10]), ladders);
    }

    internal record MatchLine(long Id, string At, string Map, string Mode, string Result, int Us, int Them, int K, int D, int Delta, bool Placement);

    internal List<MatchLine> RecentMatches(string steamid, int n) =>
        Query(@"SELECT m.id, m.at, m.map, m.mode, mp.result, CASE mp.team WHEN 'T' THEN m.t_score ELSE m.ct_score END,
  CASE mp.team WHEN 'T' THEN m.ct_score ELSE m.t_score END, mp.kills, mp.deaths, mp.elo_after-mp.elo_before, mp.placement
  FROM match_players mp JOIN matches m ON m.id=mp.match_id WHERE mp.steamid=$id ORDER BY m.id DESC LIMIT $n", ("$id", steamid), ("$n", n))
        .Select(r => new MatchLine(Convert.ToInt64(r[0]), r[1].ToString()!, r[2].ToString()!, r[3].ToString()!, r[4].ToString()!,
            Convert.ToInt32(r[5]), Convert.ToInt32(r[6]), Convert.ToInt32(r[7]), Convert.ToInt32(r[8]), Convert.ToInt32(r[9]), Convert.ToInt32(r[10]) == 1))
        .ToList();

    /// <summary>Next tier above an ELO, or null at the top.</summary>
    private static Tier? NextTier(int elo) => Tiers.FirstOrDefault(t => t.MinElo > elo);

    // ---------------- commands ----------------

    [ConsoleCommand("css_history", "Your last ranked matches")]
    [ConsoleCommand("css_matches", "Your last ranked matches")]
    public void CmdHistory(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true, IsBot: false }) return;
        var rows = RecentMatches(player.SteamID.ToString(), 5);
        if (rows.Count == 0) { Say(player, "No ranked matches yet. Finish a match in a 1v1-6v6 mode."); return; }
        foreach (var m in rows)
            Say(player, $"{(m.Result == "W" ? "{green}W" : m.Result == "L" ? "{red}L" : "{gold}D")}{{default}} {m.Us}-{m.Them} {m.Mode} {m.Map} · K/D {m.K}/{m.D} · {(m.Delta >= 0 ? "+" : "")}{m.Delta}{(m.Placement ? " (placement)" : "")}");
    }

    [ConsoleCommand("css_ladder", "Ladder leaderboard: !ladder <1v1|2v2|...>")]
    public void CmdLadder(CCSPlayerController? player, CommandInfo info)
    {
        var lad = info.ArgCount > 1 ? info.GetArg(1).ToLowerInvariant() : LadderOf(_state.Mode);
        if (!Ladders().Contains(lad)) { Say(player, $"Ladders: {string.Join(", ", Ladders())}"); return; }
        var rows = Board(lad, Config.LeaderboardSize);
        Say(player, $"{{gold}}{BoardTitle(lad)}{{default}} (top {Config.LeaderboardSize})");
        if (rows.Count == 0) { Say(player, $"Nobody has finished {Config.PlacementMatches} {lad} matches yet."); return; }
        foreach (var r in rows) Say(player, $"{r.Pos}. {r.Name} — {{green}}{r.Value}{{default}} {r.Detail}");
    }

    [ConsoleCommand("css_rankreset", "Admin: !rankreset <player|steamid64> confirm — reset someone's ratings and match record")]
    [RequiresPermissions("@css/root")]
    public void CmdRankReset(CCSPlayerController? admin, CommandInfo info)
    {
        if (info.ArgCount < 3 || info.GetArg(2) != "confirm") { Say(admin, "Usage: !rankreset <name|#userid|steamid64> confirm"); return; }
        var t = FindTarget(admin, info.GetArg(1));
        var sid = t?.SteamID.ToString() ?? (ulong.TryParse(info.GetArg(1), out var s) ? s.ToString() : null);
        if (sid == null) return;
        Exec("UPDATE players SET elo=$e, peak_elo=0, m_wins=0, m_losses=0, m_draws=0, ranked=0, last_match=NULL, decayed_at=NULL WHERE steamid=$id",
            ("$e", Config.StartElo), ("$id", sid));
        Exec("DELETE FROM ladder WHERE steamid=$id", ("$id", sid));
        LogAdmin(admin, "reset the ratings of", t?.PlayerName ?? sid, "");
        Say(admin, $"Ratings reset for {t?.PlayerName ?? sid}. Match history is kept.");
    }
}
