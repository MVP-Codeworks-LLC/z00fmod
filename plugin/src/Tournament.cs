using System.Text.Json;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using Microsoft.Extensions.Logging;

namespace Z00fMod;

/// <summary>A match Z00fMod loaded into MatchZy, and what to do with its result.</summary>
internal class LoadedMatch
{
    public required string Label;
    public required List<(ulong Id, string Name)> Team1, Team2;
    public Action<bool>? OnResult; // true = team1 won
}

/// <summary>Matchmaking queue + single-elimination tournaments, both driving MatchZy.</summary>
public partial class Z00fMod
{
    private LoadedMatch? _loaded;
    private readonly List<ulong> _queue = new();

    private void MigrateTournament()
    {
        Exec(@"CREATE TABLE IF NOT EXISTS tournaments(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL,
  status TEXT NOT NULL DEFAULT 'signup', champion TEXT, created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
CREATE TABLE IF NOT EXISTS t_players(tid INTEGER NOT NULL, steamid TEXT NOT NULL, name TEXT NOT NULL, seed INTEGER, PRIMARY KEY(tid,steamid));
CREATE TABLE IF NOT EXISTS t_matches(tid INTEGER NOT NULL, round INTEGER NOT NULL, slot INTEGER NOT NULL,
  p1 TEXT, p2 TEXT, winner TEXT, PRIMARY KEY(tid,round,slot));");
    }

    // ---------------- shared MatchZy loader ----------------

    private bool LoadMatchZyMatch(LoadedMatch m, out string error)
    {
        error = "";
        if (!IsMatchMode) { error = "switch to a match mode first (!mode 1v1 ...)"; return false; }
        if (_loaded != null) { error = $"a match is already loaded ({_loaded.Label})"; return false; }

        var roster = m.Team1.Concat(m.Team2).Select(x => x.Id).ToHashSet();
        var specs = Humans().Where(p => !roster.Contains(p.SteamID))
            .ToDictionary(p => p.SteamID.ToString(), p => p.PlayerName);
        var id = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var size = Math.Max(m.Team1.Count, m.Team2.Count);
        var json = new Dictionary<string, object>
        {
            ["matchid"] = id,
            ["team1"] = new { name = m.Team1.Count == 1 ? m.Team1[0].Name : $"Team {m.Team1[0].Name}", players = m.Team1.ToDictionary(x => x.Id.ToString(), x => x.Name) },
            ["team2"] = new { name = m.Team2.Count == 1 ? m.Team2[0].Name : $"Team {m.Team2[0].Name}", players = m.Team2.ToDictionary(x => x.Id.ToString(), x => x.Name) },
            ["num_maps"] = 1,
            ["maplist"] = new[] { Server.MapName.StartsWith("ar_") ? "de_inferno" : Server.MapName },
            ["map_sides"] = new[] { "knife" },
            ["skip_veto"] = true,
            ["clinch_series"] = true,
            ["players_per_team"] = size,
            ["min_players_to_ready"] = size,
            ["wingman"] = CurrentMode.GameMode == 2,
            ["spectators"] = new { players = specs },
            ["cvars"] = new Dictionary<string, string>(),
        };
        var rel = $"matches/z00f_{id}.json";
        var path = Path.Combine(CsgoDir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }));
        _loaded = m;
        // wingman restarts on the same map after a match (no OnMapStart): reset per-match state here
        _matchRanked = false;
        _mapStats.Clear();
        Server.ExecuteCommand($"matchzy_loadmatch {rel}");
        Logger.LogInformation("[Z00fMod] loaded match {Label} from {Path}", m.Label, rel);
        SayAll($"{{gold}}{m.Label}{{default}}: {string.Join(" + ", m.Team1.Select(x => x.Name))} {{red}}vs{{default}} {string.Join(" + ", m.Team2.Select(x => x.Name))} — type {{gold}}.ready{{default}}!");
        PostDiscord($"⚔️ **{m.Label}**: {string.Join(" + ", m.Team1.Select(x => x.Name))} vs {string.Join(" + ", m.Team2.Select(x => x.Name))} on {Server.MapName} — `connect {Config.ServerAddress}`");
        return true;
    }

    [GameEventHandler]
    public HookResult OnWinPanelLoadedMatch(EventCsWinPanelMatch ev, GameEventInfo info)
    {
        var m = _loaded;
        if (m == null) return HookResult.Continue;
        _loaded = null;
        var winners = WinningSide();
        bool? team1Won = winners.Overlaps(m.Team1.Select(x => x.Id)) ? true : winners.Overlaps(m.Team2.Select(x => x.Id)) ? false : null;
        if (team1Won == null) { SayAll($"{m.Label} ended without a winner — an admin can replay it."); return HookResult.Continue; }
        var w = team1Won.Value ? m.Team1 : m.Team2;
        PostDiscord($"✅ **{m.Label}** won by **{string.Join(" + ", w.Select(x => x.Name))}** on {Server.MapName}");
        // let MatchZy finish its series-end flow before chaining the next match
        AddTimer(Config.NextMatchDelaySeconds, () => { m.OnResult?.Invoke(team1Won.Value); TryStartQueueMatch(); });
        return HookResult.Continue;
    }

    [ConsoleCommand("css_unloadmatch", "Forget the match Z00fMod loaded (after a manual .endmatch)")]
    [RequiresPermissions("@css/root")]
    public void CmdUnloadMatch(CCSPlayerController? player, CommandInfo info)
    {
        _loaded = null;
        Server.ExecuteCommand("css_endmatch");
        Say(player, "Match cleared.");
        AddTimer(3f, TryStartQueueMatch);
    }

    // ---------------- queue ----------------

    private int QueueSize => Math.Max(1, CurrentMode.TeamSize) * 2;

    [ConsoleCommand("css_queue", "Join the matchmaking queue")]
    [ConsoleCommand("css_q", "Join the matchmaking queue")]
    public void CmdQueue(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true, IsBot: false }) return;
        if (!IsMatchMode) { Say(player, "The queue only runs in match modes (1v1-6v6, skirmish)."); return; }
        if (TournamentActive()) { Say(player, "A tournament is running — the queue is paused."); return; }
        if (QueueBanned(player, out var left)) { Say(player, $"{{red}}You abandoned a match{{default}} — queue unlocks in {left}."); return; }
        if (!_queue.Contains(player.SteamID)) _queue.Add(player.SteamID);
        SayAll($"{player.PlayerName} joined the {_state.Mode} queue ({_queue.Count}/{QueueSize}). {{gold}}!queue{{default}} to join, {{gold}}!leave{{default}} to leave");
        TryStartQueueMatch();
    }

    [ConsoleCommand("css_leave", "Leave the matchmaking queue")]
    public void CmdLeave(CCSPlayerController? player, CommandInfo info)
    {
        if (player is { IsValid: true } && _queue.Remove(player.SteamID))
            Say(player, $"You left the queue ({_queue.Count}/{QueueSize}).");
    }

    private void TryStartQueueMatch()
    {
        _queue.RemoveAll(id => Humans().All(p => p.SteamID != id)); // drop disconnected
        if (_loaded != null || !IsMatchMode || TournamentActive() || _queue.Count < QueueSize) return;

        var picked = _queue.Take(QueueSize).ToList();
        _queue.RemoveRange(0, QueueSize);
        // snake draft by ELO for balanced teams: 1,4,5,8... vs 2,3,6,7...
        var players = picked.Select(id => Humans().First(p => p.SteamID == id))
            .OrderByDescending(p => GetProfile(p.SteamID).Elo).ToList();
        var t1 = new List<(ulong, string)>(); var t2 = new List<(ulong, string)>();
        for (var i = 0; i < players.Count; i++)
            ((i % 4 is 0 or 3) ? t1 : t2).Add((players[i].SteamID, players[i].PlayerName));

        if (!LoadMatchZyMatch(new LoadedMatch { Label = $"Queue {_state.Mode}", Team1 = t1, Team2 = t2 }, out var err))
        {
            _queue.InsertRange(0, picked);
            Logger.LogWarning("[Z00fMod] queue match not started: {Err}", err);
        }
    }

    // ---------------- tournament ----------------

    private long? ActiveTid()
    {
        var r = Query("SELECT id FROM tournaments WHERE status IN ('signup','running') ORDER BY id DESC LIMIT 1");
        return r.Count == 0 ? null : Convert.ToInt64(r[0][0]);
    }

    private bool TournamentActive() =>
        Query("SELECT 1 FROM tournaments WHERE status='running' LIMIT 1").Count > 0;

    private string NameOf(long tid, string? steamid) =>
        steamid == null ? "BYE" : Query("SELECT name FROM t_players WHERE tid=$t AND steamid=$s", ("$t", tid), ("$s", steamid))
            .Select(r => r[0].ToString()!).FirstOrDefault() ?? steamid;

    [ConsoleCommand("css_tcreate", "Create a 1v1 tournament: !tcreate <name>")]
    [RequiresPermissions("@css/root")]
    public void CmdTCreate(CCSPlayerController? player, CommandInfo info)
    {
        if (ActiveTid() != null) { Say(player, "A tournament is already open. !tcancel it first."); return; }
        var name = info.ArgCount > 1 ? info.ArgString.Trim() : $"z00f Cup {DateTime.UtcNow:yyyy-MM-dd}";
        Exec("INSERT INTO tournaments(name) VALUES($n)", ("$n", name));
        SayAll($"{{gold}}🏆 {name}{{default}} is open for sign-ups! Type {{gold}}!signup{{default}}");
        PostDiscord($"🏆 **{name}** sign-ups are open! Join the server and type `!signup` — `connect {Config.ServerAddress}`");
    }

    [ConsoleCommand("css_signup", "Sign up for the open tournament")]
    public void CmdSignup(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true, IsBot: false }) return;
        var tid = ActiveTid();
        if (tid == null || Query("SELECT 1 FROM tournaments WHERE id=$t AND status='signup'", ("$t", tid)).Count == 0)
        { Say(player, "No tournament is taking sign-ups right now."); return; }
        if (Exec("INSERT OR IGNORE INTO t_players(tid,steamid,name) VALUES($t,$s,$n)", ("$t", tid), ("$s", player.SteamID.ToString()), ("$n", player.PlayerName)) == 0)
        { Say(player, "You're already signed up."); return; }
        var count = Convert.ToInt64(Query("SELECT COUNT(*) FROM t_players WHERE tid=$t", ("$t", tid))[0][0]);
        SayAll($"{player.PlayerName} signed up for the tournament ({count} players).");
    }

    [ConsoleCommand("css_unsignup", "Withdraw from the open tournament")]
    public void CmdUnsignup(CCSPlayerController? player, CommandInfo info)
    {
        var tid = ActiveTid();
        if (player is not { IsValid: true } || tid == null) return;
        if (Exec("DELETE FROM t_players WHERE tid=$t AND steamid=$s AND (SELECT status FROM tournaments WHERE id=$t)='signup'",
                ("$t", tid), ("$s", player.SteamID.ToString())) > 0)
            Say(player, "You withdrew from the tournament.");
    }

    [ConsoleCommand("css_tstart", "Seed by ELO and start the bracket")]
    [RequiresPermissions("@css/root")]
    public void CmdTStart(CCSPlayerController? player, CommandInfo info)
    {
        var tid = ActiveTid();
        if (tid == null) { Say(player, "No open tournament. !tcreate <name>"); return; }
        if (Query("SELECT 1 FROM tournaments WHERE id=$t AND status='signup'", ("$t", tid)).Count == 0) { Say(player, "The tournament has already started. !bracket"); return; }
        var entrants = Query("SELECT t.steamid, COALESCE(p.elo,$e) FROM t_players t LEFT JOIN players p USING(steamid) WHERE t.tid=$t ORDER BY 2 DESC",
            ("$t", tid), ("$e", Config.StartElo)).Select(r => r[0].ToString()!).ToList();
        if (entrants.Count < 2) { Say(player, "Need at least 2 sign-ups."); return; }

        var size = 1; while (size < entrants.Count) size *= 2;
        for (var i = 0; i < entrants.Count; i++)
            Exec("UPDATE t_players SET seed=$s WHERE tid=$t AND steamid=$id", ("$s", i + 1), ("$t", tid), ("$id", entrants[i]));
        // standard seeding: 1 v N, 2 v N-1 ...; missing seeds are byes
        var order = SeedOrder(size);
        for (var slot = 0; slot < size / 2; slot++)
        {
            string? a = order[slot * 2] <= entrants.Count ? entrants[order[slot * 2] - 1] : null;
            string? b = order[slot * 2 + 1] <= entrants.Count ? entrants[order[slot * 2 + 1] - 1] : null;
            Exec("INSERT INTO t_matches(tid,round,slot,p1,p2,winner) VALUES($t,1,$sl,$a,$b,$w)",
                ("$t", tid), ("$sl", slot), ("$a", (object?)a ?? DBNull.Value), ("$b", (object?)b ?? DBNull.Value),
                ("$w", (object?)(a == null ? b : b == null ? a : null) ?? DBNull.Value));
        }
        Exec("UPDATE tournaments SET status='running' WHERE id=$t", ("$t", tid));
        _queue.Clear();
        SayAll($"{{gold}}🏆 Tournament started{{default}} with {entrants.Count} players. Type {{gold}}!bracket{{default}}");
        PostDiscord($"🏆 Tournament started with **{entrants.Count}** players!\n{BracketText(tid.Value)}");
        AdvanceRounds(tid.Value);
        StartNextTournamentMatch();
    }

    private static List<int> SeedOrder(int size)
    {
        var order = new List<int> { 1, 2 };
        while (order.Count < size)
        {
            var n = order.Count * 2 + 1;
            order = order.SelectMany(s => new[] { s, n - s }).ToList();
        }
        return order;
    }

    /// <summary>Builds the next round when the current one is complete; crowns the champion after the final.</summary>
    private void AdvanceRounds(long tid)
    {
        while (true)
        {
            var round = Convert.ToInt32(Query("SELECT MAX(round) FROM t_matches WHERE tid=$t", ("$t", tid))[0][0]);
            var ms = Query("SELECT slot, winner FROM t_matches WHERE tid=$t AND round=$r ORDER BY slot", ("$t", tid), ("$r", round));
            if (ms.Any(r => r[1] is DBNull)) return; // round still in progress
            var winners = ms.Select(r => r[1].ToString()!).ToList();
            if (winners.Count == 1)
            {
                var champ = NameOf(tid, winners[0]);
                Exec("UPDATE tournaments SET status='done', champion=$c WHERE id=$t", ("$c", champ), ("$t", tid));
                SayAll($"{{gold}}🏆🏆 {champ} is the tournament CHAMPION! 🏆🏆{{default}}");
                PostDiscord($"🏆 **{champ}** won the tournament!\n{BracketText(tid)}");
                var p = Humans().FirstOrDefault(h => h.SteamID.ToString() == winners[0]);
                if (p != null) GrantXp(p, Config.XpTournamentWin, "tournament champion");
                return;
            }
            for (var i = 0; i < winners.Count / 2; i++)
                Exec("INSERT INTO t_matches(tid,round,slot,p1,p2) VALUES($t,$r,$s,$a,$b)",
                    ("$t", tid), ("$r", round + 1), ("$s", i), ("$a", winners[i * 2]), ("$b", winners[i * 2 + 1]));
            SayAll($"Tournament round {round + 1} is set. {{gold}}!bracket{{default}}");
        }
    }

    [ConsoleCommand("css_tnext", "Load the next tournament match whose players are online")]
    [RequiresPermissions("@css/root")]
    public void CmdTNext(CCSPlayerController? player, CommandInfo info)
    {
        if (!StartNextTournamentMatch()) Say(player, "No playable match: both players must be on the server and no match loaded.");
    }

    private bool StartNextTournamentMatch()
    {
        var tid = ActiveTid();
        if (tid == null || !TournamentActive() || _loaded != null) return false;
        var online = Humans().ToDictionary(p => p.SteamID.ToString());
        foreach (var r in Query("SELECT round, slot, p1, p2 FROM t_matches WHERE tid=$t AND winner IS NULL ORDER BY round, slot", ("$t", tid)))
        {
            var (round, slot, a, b) = (Convert.ToInt32(r[0]), Convert.ToInt32(r[1]), r[2].ToString()!, r[3].ToString()!);
            if (!online.TryGetValue(a, out var pa) || !online.TryGetValue(b, out var pb)) continue;
            var t = tid.Value;
            return LoadMatchZyMatch(new LoadedMatch
            {
                Label = $"Tournament R{round} M{slot + 1}",
                Team1 = new() { (pa.SteamID, pa.PlayerName) },
                Team2 = new() { (pb.SteamID, pb.PlayerName) },
                OnResult = team1Won =>
                {
                    // cancelled meanwhile, or already decided with !twin: don't touch the bracket
                    if (Query("SELECT 1 FROM tournaments WHERE id=$t AND status='running'", ("$t", t)).Count == 0) return;
                    if (Exec("UPDATE t_matches SET winner=$w WHERE tid=$t AND round=$r AND slot=$s AND winner IS NULL",
                            ("$w", team1Won ? a : b), ("$t", t), ("$r", round), ("$s", slot)) > 0)
                        AdvanceRounds(t);
                    StartNextTournamentMatch();
                },
            }, out _);
        }
        return false;
    }

    [ConsoleCommand("css_twin", "Admin: set a tournament match winner: !twin <player name>")]
    [RequiresPermissions("@css/root")]
    public void CmdTWin(CCSPlayerController? player, CommandInfo info)
    {
        var tid = ActiveTid();
        if (tid == null || info.ArgCount < 2) { Say(player, "Usage: !twin <player name> (for forfeits / no-shows)"); return; }
        var q = info.ArgString.Trim().ToLowerInvariant();
        var who = Query("SELECT steamid, name FROM t_players WHERE tid=$t", ("$t", tid)).FirstOrDefault(r => r[1].ToString()!.ToLowerInvariant().Contains(q));
        if (who == null) { Say(player, $"No entrant matches '{q}'."); return; }
        var id = who[0].ToString()!;
        if (Exec("UPDATE t_matches SET winner=$w WHERE tid=$t AND winner IS NULL AND (p1=$w OR p2=$w) AND round=(SELECT MIN(round) FROM t_matches WHERE tid=$t AND winner IS NULL AND (p1=$w OR p2=$w))",
                ("$w", id), ("$t", tid)) == 0) { Say(player, $"{who[1]} has no pending match."); return; }
        SayAll($"{{red}}ADMIN{{default}}: {who[1]} advances.");
        AdvanceRounds(tid.Value);
        StartNextTournamentMatch();
    }

    [ConsoleCommand("css_tcancel", "Cancel the open tournament")]
    [RequiresPermissions("@css/root")]
    public void CmdTCancel(CCSPlayerController? player, CommandInfo info)
    {
        var tid = ActiveTid();
        if (tid == null) { Say(player, "No open tournament."); return; }
        Exec("UPDATE tournaments SET status='cancelled' WHERE id=$t", ("$t", tid));
        if (_loaded?.Label.StartsWith("Tournament") == true)
        {
            _loaded = null;
            Server.ExecuteCommand("css_endmatch");
        }
        SayAll("The tournament was cancelled.");
    }

    [ConsoleCommand("css_bracket", "Show the tournament bracket")]
    public void CmdBracket(CCSPlayerController? player, CommandInfo info)
    {
        var tid = ActiveTid() ?? Query("SELECT MAX(id) FROM tournaments").Select(r => r[0] is DBNull ? (long?)null : Convert.ToInt64(r[0])).FirstOrDefault();
        if (tid == null) { Say(player, "No tournaments yet."); return; }
        foreach (var line in BracketText(tid.Value).Split('\n')) Say(player, line);
    }

    private string BracketText(long tid)
    {
        var t = Query("SELECT name, status, champion FROM tournaments WHERE id=$t", ("$t", tid))[0];
        var lines = new List<string> { $"{t[0]} — {t[1]}{(t[2] is DBNull ? "" : $" — champion {t[2]}")}" };
        if (t[1].ToString() == "signup")
            lines.Add("Signed up: " + string.Join(", ", Query("SELECT name FROM t_players WHERE tid=$t", ("$t", tid)).Select(r => r[0])));
        foreach (var r in Query("SELECT round, slot, p1, p2, winner FROM t_matches WHERE tid=$t ORDER BY round, slot", ("$t", tid)))
        {
            string N(object o) => o is DBNull ? "BYE" : NameOf(tid, o.ToString());
            var w = r[4] is DBNull ? "" : $" → {N(r[4])}";
            lines.Add($"R{r[0]} M{Convert.ToInt32(r[1]) + 1}: {N(r[2])} vs {N(r[3])}{w}");
        }
        return string.Join("\n", lines);
    }

    /// <summary>Backstop: any new match on the same map starts unranked-so-far with fresh stats.</summary>
    [GameEventHandler]
    public HookResult OnBeginNewMatchReset(EventBeginNewMatch ev, GameEventInfo info)
    {
        _matchRanked = false;
        _mapStats.Clear();
        return HookResult.Continue;
    }
}
