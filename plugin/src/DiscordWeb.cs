using System.Net.Http.Json;
using System.Text.Json;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.Extensions.Logging;

namespace Z00fMod;

/// <summary>Discord webhook notifications + JSON export for the web leaderboard.</summary>
public partial class Z00fMod
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private CounterStrikeSharp.API.Modules.Timers.Timer? _webTimer;

    /// <summary>Fire-and-forget webhook post. No-op until DiscordWebhookUrl is set.</summary>
    internal void PostDiscord(string content)
    {
        var url = Config.DiscordWebhookUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        var body = new { username = Config.DiscordWebhookName, content = content.Length > 1900 ? content[..1900] + "…" : content };
        _ = Task.Run(async () =>
        {
            try
            {
                var res = await Http.PostAsJsonAsync(url, body);
                if (!res.IsSuccessStatusCode)
                    Logger.LogWarning("[Z00fMod] Discord webhook HTTP {Code}", (int)res.StatusCode);
            }
            catch (Exception e) { Logger.LogWarning("[Z00fMod] Discord webhook failed: {Err}", e.Message); }
        });
    }

    private void StartWebExport(bool exportNow = true)
    {
        _webTimer?.Kill();
        _webTimer = null;
        if (string.IsNullOrWhiteSpace(Config.WebExportDir)) return;
        if (exportNow) ExportWeb();
        _webTimer = AddTimer(Math.Max(15f, Config.WebExportSeconds), ExportWeb, TimerFlags.REPEAT);
    }

    /// <summary>Writes leaderboard.json (read by the static page in the same folder).</summary>
    private int _exportRunning;

    private void ExportWeb()
    {
        // game-thread bits first, then DB + JSON + file I/O on the thread pool (own read-only connection)
        if (Interlocked.Exchange(ref _exportRunning, 1) == 1) return;
        var server = new { name = Config.ChatPrefix, address = Config.ServerAddress, map = Server.MapName, mode = _state.Mode, players = Humans().Count(), discord = Config.DiscordUrl, web = Config.WebUrl };
        var dbPath = Path.Combine(ModuleDirectory, "z00f.db");
        var dir = Config.WebExportDir;
        var week = Week(DateTime.UtcNow);
        var ladders = Ladders();
        var placement = Config.PlacementMatches;
        var startElo = Config.StartElo;
        Task.Run(() =>
        {
            try
            {
                using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
                db.Open();
                List<object?[]> Rows(string sql, params (string, object)[] a)
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = sql;
                    foreach (var (k, v) in a) cmd.Parameters.AddWithValue(k, v);
                    using var r = cmd.ExecuteReader();
                    var list = new List<object?[]>();
                    while (r.Read())
                    {
                        var row = new object?[r.FieldCount];
                        for (var i = 0; i < r.FieldCount; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
                        list.Add(row);
                    }
                    return list;
                }
                long L(object? o) => o == null ? 0 : Convert.ToInt64(o);
                string S(object? o) => o?.ToString() ?? "";
                var ladderRows = Rows("SELECT steamid, ladder, elo, peak, ranked, wins, losses, draws FROM ladder");
                var badgeRows = Rows("SELECT steamid, badge FROM badges ORDER BY earned");
                var players = Rows(@"SELECT steamid, name, elo, peak_elo, ranked, m_wins, m_losses, m_draws, m_kills, m_deaths, m_hs, xp,
  dm_points, dm_kills, dm_deaths, dm_hs, dm_best_streak, last_match FROM players
  WHERE (m_wins+m_losses+m_draws)>0 OR dm_kills>0 OR xp>0 ORDER BY elo DESC LIMIT 500")
                    .Select(r => new
                    {
                        steamid = S(r[0]), name = S(r[1]), elo = L(r[2]), peak = Math.Max(L(r[3]), L(r[2])), ranked = L(r[4]) == 1,
                        games = L(r[5]) + L(r[6]) + L(r[7]), w = L(r[5]), l = L(r[6]), d = L(r[7]),
                        kills = L(r[8]), deaths = L(r[9]), hs = L(r[10]), xp = L(r[11]), level = LevelFor(L(r[11])),
                        tier = L(r[4]) == 1 ? TierFor((int)L(r[2])).Name : null,
                        dm = new { points = L(r[12]), kills = L(r[13]), deaths = L(r[14]), hs = L(r[15]), best_streak = L(r[16]) },
                        last_match = r[17],
                        ladders = ladderRows.Where(x => S(x[0]) == S(r[0])).ToDictionary(x => S(x[1]),
                            x => new { elo = L(x[2]), peak = Math.Max(L(x[3]), L(x[2])), ranked = L(x[4]) == 1, w = L(x[5]), l = L(x[6]), d = L(x[7]) }),
                        badges = badgeRows.Where(x => S(x[0]) == S(r[0])).Select(x => S(x[1])).ToList(),
                    }).ToList();
                var mp = Rows(@"SELECT mp.match_id, mp.steamid, mp.name, mp.team, mp.result, mp.kills, mp.deaths, mp.hs, mp.damage,
  mp.elo_before, mp.elo_after, mp.placement FROM match_players mp WHERE mp.match_id IN (SELECT id FROM matches ORDER BY id DESC LIMIT 100)");
                var matches = Rows("SELECT id, at, map, mode, ladder, t_score, ct_score, winner, tournament FROM matches ORDER BY id DESC LIMIT 100")
                    .Select(m => new
                    {
                        id = L(m[0]), at = S(m[1]), map = S(m[2]), mode = S(m[3]), ladder = S(m[4]), t_score = L(m[5]), ct_score = L(m[6]),
                        winner = S(m[7]), tournament = L(m[8]) == 1,
                        players = mp.Where(x => L(x[0]) == L(m[0])).Select(x => new
                        {
                            steamid = S(x[1]), name = S(x[2]), team = S(x[3]), result = S(x[4]), kills = L(x[5]), deaths = L(x[6]), hs = L(x[7]),
                            damage = L(x[8]), elo_before = L(x[9]), elo_after = L(x[10]), placement = L(x[11]) == 1,
                        }).ToList(),
                    }).ToList();
                object Board(string sql, params (string, object)[] a) =>
                    Rows(sql, a).Select((r, i) => new { pos = i + 1, steamid = S(r[0]), name = S(r[1]), value = L(r[2]), w = L(r[3]), l = L(r[4]), d = L(r[5]) }).ToList();
                var boards = new Dictionary<string, object>
                {
                    ["match"] = Board("SELECT steamid, name, elo, m_wins, m_losses, m_draws FROM players WHERE ranked=1 ORDER BY elo DESC LIMIT 100"),
                    ["dm"] = Board("SELECT steamid, name, dm_points, dm_kills, dm_deaths, 0 FROM players WHERE dm_kills>0 ORDER BY dm_points DESC LIMIT 100"),
                    ["dm_week"] = Board("SELECT p.steamid, p.name, w.points, w.kills, w.deaths, 0 FROM dm_weekly w JOIN players p USING(steamid) WHERE w.week=$w AND w.kills>0 ORDER BY w.points DESC LIMIT 100", ("$w", week)),
                    ["level"] = Board("SELECT steamid, name, xp, 0, 0, 0 FROM players WHERE xp>0 ORDER BY xp DESC LIMIT 100"),
                };
                foreach (var lad in ladders)
                    boards[lad] = Board("SELECT l.steamid, p.name, l.elo, l.wins, l.losses, l.draws FROM ladder l JOIN players p USING(steamid) WHERE l.ladder=$l AND l.ranked=1 ORDER BY l.elo DESC LIMIT 100", ("$l", lad));
                var seasonsFull = Rows("SELECT id, name, month, started, ended FROM seasons ORDER BY id DESC LIMIT 24").Select(x => new
                {
                    name = S(x[1]), month = S(x[2]), ended = x[4],
                    top = Rows("SELECT rank, steamid, name, elo, wins, losses FROM season_results WHERE season_id=$s ORDER BY rank", ("$s", L(x[0])))
                        .Select(t => new { rank = L(t[0]), steamid = S(t[1]), name = S(t[2]), elo = L(t[3]), w = L(t[4]), l = L(t[5]) }).ToList(),
                }).ToList();

                var data = new
                {
                    version = 2,
                    updated = DateTime.UtcNow.ToString("o"),
                    server,
                    rules = new { placement_matches = placement, start_elo = startElo, week, ladders, tiers = Tiers.Select(t => new { name = t.Name, min = t.MinElo }) },
                    boards,
                    players,
                    matches,
                    seasons_full = seasonsFull,
                    // v1 keys, kept for older readers
                    match = Rows("SELECT name, elo, m_wins, m_losses, m_kills, m_deaths, xp FROM players WHERE ranked=1 ORDER BY elo DESC LIMIT 50"),
                    dm = Rows("SELECT name, dm_points, dm_kills, dm_deaths, dm_best_streak FROM players WHERE dm_kills>0 ORDER BY dm_points DESC LIMIT 50"),
                    dm_week = Rows("SELECT p.name, w.points, w.kills, w.deaths FROM dm_weekly w JOIN players p USING(steamid) WHERE w.week=$w AND w.kills>0 ORDER BY w.points DESC LIMIT 50", ("$w", week)),
                    levels = Rows("SELECT name, xp FROM players WHERE xp>0 ORDER BY xp DESC LIMIT 50"),
                    tournaments = Rows("SELECT name, status, champion, created FROM tournaments ORDER BY id DESC LIMIT 10"),
                    seasons = Rows("SELECT s.name, r.name, r.elo FROM seasons s JOIN season_results r ON r.season_id=s.id AND r.rank=1 ORDER BY s.id DESC LIMIT 12"),
                    season = Rows("SELECT name FROM seasons WHERE ended IS NULL ORDER BY id DESC LIMIT 1"),
                };
                Directory.CreateDirectory(dir);
                var tmp = Path.Combine(dir, "leaderboard.json.tmp");
                File.WriteAllText(tmp, JsonSerializer.Serialize(data));
                File.Move(tmp, Path.Combine(dir, "leaderboard.json"), true);
            }
            catch (Exception e) { Server.NextFrame(() => Logger.LogWarning("[Z00fMod] web export: {Err}", e.Message)); }
            finally { Interlocked.Exchange(ref _exportRunning, 0); }
        });
    }
}
