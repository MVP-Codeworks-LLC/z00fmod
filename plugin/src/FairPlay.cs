using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;

namespace Z00fMod;

/// <summary>AFK handling, rage-quit penalties, and admin kick/ban/mute with a logged audit trail.</summary>
public partial class Z00fMod
{
    private readonly Dictionary<ulong, (float X, float Y, float Z, DateTime Since)> _afk = new();
    private readonly Dictionary<ulong, CounterStrikeSharp.API.Modules.Timers.Timer> _pendingQuit = new();
    private readonly Dictionary<ulong, DateTime> _mutes = new();

    private void MigrateFairPlay()
    {
        Exec(@"CREATE TABLE IF NOT EXISTS bans(steamid TEXT PRIMARY KEY, name TEXT, reason TEXT, admin TEXT,
  until TEXT, created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
CREATE TABLE IF NOT EXISTS admin_log(id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
  admin TEXT, action TEXT, target TEXT, reason TEXT);
CREATE TABLE IF NOT EXISTS penalties(steamid TEXT NOT NULL, kind TEXT NOT NULL CHECK(kind IN ('mute','gag')),
  name TEXT, until TEXT NOT NULL, reason TEXT, admin TEXT, created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY(steamid, kind));");
        LoadPenalties();
        AddTimer(10f, AfkTick, TimerFlags.REPEAT);
        // expire mutes/gags on time (IsMuted restores voice), not only when the player next types
        AddTimer(30f, () => { foreach (var p in Humans()) { IsMuted(p); IsGagged(p); } }, TimerFlags.REPEAT);
    }

    // ---------------- persisted mutes / gags ----------------
    // The dictionaries are a cache of the penalties table, so mutes and gags survive restarts and reloads.

    private Dictionary<ulong, DateTime> PenaltyCache(string kind) => kind == "mute" ? _mutes : _gags;

    private void LoadPenalties()
    {
        var now = DateTime.UtcNow.ToString("o");
        Exec("DELETE FROM penalties WHERE until <= $n", ("$n", now));
        _mutes.Clear(); _gags.Clear();
        foreach (var r in Query("SELECT steamid, kind, until FROM penalties"))
            if (ulong.TryParse(r[0].ToString(), out var sid) && DateTime.TryParse(r[2].ToString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var until))
                PenaltyCache(r[1].ToString()!)[sid] = until.ToUniversalTime();
    }

    private void SetPenalty(string kind, CCSPlayerController target, int minutes, string reason, CCSPlayerController? admin)
    {
        var until = DateTime.UtcNow.AddMinutes(minutes);
        PenaltyCache(kind)[target.SteamID] = until;
        Exec(@"INSERT INTO penalties(steamid,kind,name,until,reason,admin) VALUES($s,$k,$n,$u,$r,$a)
  ON CONFLICT(steamid,kind) DO UPDATE SET name=$n, until=$u, reason=$r, admin=$a, created=CURRENT_TIMESTAMP",
            ("$s", target.SteamID.ToString()), ("$k", kind), ("$n", target.PlayerName), ("$u", until.ToString("o")),
            ("$r", reason), ("$a", admin?.PlayerName ?? "Console"));
    }

    private void ClearPenalty(string kind, ulong steamid)
    {
        PenaltyCache(kind).Remove(steamid);
        Exec("DELETE FROM penalties WHERE steamid=$s AND kind=$k", ("$s", steamid.ToString()), ("$k", kind));
    }

    [ConsoleCommand("css_mutes", "List active mutes and gags, online or not")]
    [RequiresPermissions("@css/root")]
    public void CmdMutes(CCSPlayerController? admin, CommandInfo info)
    {
        var rows = Query("SELECT kind, name, steamid, until, reason, admin FROM penalties WHERE until > $n ORDER BY until",
            ("$n", DateTime.UtcNow.ToString("o")));
        if (rows.Count == 0) { Say(admin, "No active mutes or gags."); return; }
        foreach (var r in rows)
        {
            var left = DateTime.Parse(r[3].ToString()!, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime() - DateTime.UtcNow;
            var len = left.TotalHours >= 1 ? $"{left.TotalHours:0}h" : $"{Math.Max(1, left.TotalMinutes):0}m";
            Say(admin, $"{{red}}{r[0]}{{default}} {r[1]} ({r[2]}) {len} left, by {r[5]}{(r[4].ToString()!.Length > 0 ? $": {r[4]}" : "")}");
        }
    }

    private void LogAdmin(CCSPlayerController? admin, string action, string target, string reason)
    {
        var who = admin?.PlayerName ?? "Console";
        Exec("INSERT INTO admin_log(admin,action,target,reason) VALUES($a,$x,$t,$r)", ("$a", who), ("$x", action), ("$t", target), ("$r", reason));
        PostDiscord($"🛡️ **{who}** {action} **{target}**{(reason.Length > 0 ? $" — {reason}" : "")}");
    }

    /// <summary>Find exactly one player by #userid, SteamID64, or partial name.</summary>
    private CCSPlayerController? FindTarget(CCSPlayerController? admin, string q)
    {
        var all = Utilities.GetPlayers().Where(p => p is { IsValid: true, IsHLTV: false }).ToList();
        if (q.StartsWith('#') && int.TryParse(q[1..], out var uid)) return all.FirstOrDefault(p => p.UserId == uid);
        if (ulong.TryParse(q, out var sid) && sid > 76561197960265728) return all.FirstOrDefault(p => p.SteamID == sid);
        var hits = all.Where(p => p.PlayerName.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count == 1) return hits[0];
        Say(admin, hits.Count == 0 ? $"No player matches '{q}'." : $"'{q}' matches {hits.Count} players: {string.Join(", ", hits.Select(h => $"#{h.UserId} {h.PlayerName}"))}");
        return null;
    }

    private static string Rest(CommandInfo info, int from) =>
        string.Join(' ', Enumerable.Range(from, Math.Max(0, info.ArgCount - from)).Select(info.GetArg)).Trim();

    // ---------------- admin commands ----------------

    [ConsoleCommand("css_kick", "!kick <player> [reason]")]
    [RequiresPermissions("@css/root")]
    public void CmdKick(CCSPlayerController? admin, CommandInfo info)
    {
        if (info.ArgCount < 2) { Say(admin, "Usage: !kick <name|#userid> [reason]"); return; }
        var t = FindTarget(admin, info.GetArg(1)); if (t == null) return;
        var reason = Rest(info, 2);
        LogAdmin(admin, "kicked", t.PlayerName, reason);
        SayAll($"{{red}}{t.PlayerName} was kicked{{default}}{(reason.Length > 0 ? $": {reason}" : "")}");
        Server.ExecuteCommand($"kickid {t.UserId} \"{(reason.Length > 0 ? reason : "Kicked by admin").Replace("\"", "'")}\"");
    }

    [ConsoleCommand("css_ban", "!ban <player> <minutes, 0=permanent> [reason]")]
    [RequiresPermissions("@css/root")]
    public void CmdBan(CCSPlayerController? admin, CommandInfo info)
    {
        if (info.ArgCount < 3 || !int.TryParse(info.GetArg(2), out var mins)) { Say(admin, "Usage: !ban <name|#userid|steamid64> <minutes, 0=perm> [reason]"); return; }
        var reason = Rest(info, 3);
        var t = FindTarget(admin, info.GetArg(1));
        // allow banning an offline SteamID64
        var sid = t?.SteamID.ToString() ?? (ulong.TryParse(info.GetArg(1), out var s) ? s.ToString() : null);
        if (sid == null) return;
        var name = t?.PlayerName ?? sid;
        var until = mins <= 0 ? null : DateTime.UtcNow.AddMinutes(mins).ToString("o");
        Exec("INSERT INTO bans(steamid,name,reason,admin,until) VALUES($s,$n,$r,$a,$u) ON CONFLICT(steamid) DO UPDATE SET name=$n,reason=$r,admin=$a,until=$u,created=CURRENT_TIMESTAMP",
            ("$s", sid), ("$n", name), ("$r", reason), ("$a", admin?.PlayerName ?? "Console"), ("$u", (object?)until ?? DBNull.Value));
        var len = mins <= 0 ? "permanently" : $"for {mins} min";
        LogAdmin(admin, $"banned ({len})", name, reason);
        SayAll($"{{red}}{name} was banned {len}{{default}}{(reason.Length > 0 ? $": {reason}" : "")}");
        if (t != null) Server.ExecuteCommand($"kickid {t.UserId} \"Banned {len}: {reason.Replace("\"", "'")}\"");
    }

    [ConsoleCommand("css_unban", "!unban <steamid64|name>")]
    [RequiresPermissions("@css/root")]
    public void CmdUnban(CCSPlayerController? admin, CommandInfo info)
    {
        if (info.ArgCount < 2) { Say(admin, "Usage: !unban <steamid64|name>"); return; }
        var q = info.GetArg(1);
        var row = Query("SELECT steamid, name FROM bans WHERE steamid=$q OR name LIKE $l LIMIT 2", ("$q", q), ("$l", $"%{q}%"));
        if (row.Count != 1) { Say(admin, row.Count == 0 ? "No matching ban." : "More than one ban matches; use the SteamID64."); return; }
        Exec("DELETE FROM bans WHERE steamid=$s", ("$s", row[0][0]));
        LogAdmin(admin, "unbanned", row[0][1].ToString()!, "");
        Say(admin, $"Unbanned {row[0][1]}.");
    }

    [ConsoleCommand("css_bans", "List recent bans")]
    [RequiresPermissions("@css/root")]
    public void CmdBans(CCSPlayerController? admin, CommandInfo info)
    {
        var rows = Query("SELECT name, steamid, until, reason FROM bans ORDER BY created DESC LIMIT 10");
        if (rows.Count == 0) { Say(admin, "No bans."); return; }
        foreach (var r in rows) Say(admin, $"{r[0]} ({r[1]}) — {(r[2] is DBNull ? "permanent" : "until " + r[2].ToString()![..16].Replace('T', ' '))} — {r[3]}");
    }

    [ConsoleCommand("css_mute", "!mute <player> [minutes] [reason] — blocks chat and voice")]
    [RequiresPermissions("@css/root")]
    public void CmdMute(CCSPlayerController? admin, CommandInfo info)
    {
        if (info.ArgCount < 2) { Say(admin, "Usage: !mute <name|#userid> [minutes, default 30] [reason]"); return; }
        var t = FindTarget(admin, info.GetArg(1)); if (t == null) return;
        if (t.IsBot) { Say(admin, "Bots can't be muted."); return; }
        var mins = info.ArgCount > 2 && int.TryParse(info.GetArg(2), out var m) ? m : 30;
        var reason = Rest(info, info.ArgCount > 2 && int.TryParse(info.GetArg(2), out _) ? 3 : 2);
        SetPenalty("mute", t, mins, reason, admin);
        t.VoiceFlags = VoiceFlags.Muted;
        LogAdmin(admin, $"muted ({mins} min)", t.PlayerName, reason);
        SayAll($"{{red}}{t.PlayerName} was muted for {mins} min{{default}}{(reason.Length > 0 ? $": {reason}" : "")}");
    }

    [ConsoleCommand("css_unmute", "!unmute <player>")]
    [RequiresPermissions("@css/root")]
    public void CmdUnmute(CCSPlayerController? admin, CommandInfo info)
    {
        if (info.ArgCount < 2) { Say(admin, "Usage: !unmute <name|#userid>"); return; }
        var t = FindTarget(admin, info.GetArg(1)); if (t == null) return;
        ClearPenalty("mute", t.SteamID);
        t.VoiceFlags = VoiceFlags.Normal;
        LogAdmin(admin, "unmuted", t.PlayerName, "");
        Say(admin, $"{t.PlayerName} unmuted.");
    }

    internal bool IsMuted(CCSPlayerController p)
    {
        if (!_mutes.TryGetValue(p.SteamID, out var until)) return false;
        if (until > DateTime.UtcNow) return true;
        ClearPenalty("mute", p.SteamID);
        p.VoiceFlags = VoiceFlags.Normal;
        return false;
    }

    // ---------------- connect: bans, mutes, rage-quit return ----------------

    [GameEventHandler]
    public HookResult OnConnectFairPlay(EventPlayerConnectFull ev, GameEventInfo info)
    {
        if (ev.Userid is not { IsValid: true, IsBot: false } p) return HookResult.Continue;
        var ban = Query("SELECT until, reason FROM bans WHERE steamid=$s", ("$s", p.SteamID.ToString())).FirstOrDefault();
        if (ban != null)
        {
            var active = ban[0] is DBNull || DateTime.Parse(ban[0].ToString()!).ToUniversalTime() > DateTime.UtcNow;
            if (active)
            {
                var uid = p.UserId;
                var msg = ban[0] is DBNull ? "Permanently banned" : $"Banned until {ban[0].ToString()![..16].Replace('T', ' ')} UTC";
                Server.NextFrame(() => Server.ExecuteCommand($"kickid {uid} \"{msg}: {ban[1].ToString()!.Replace("\"", "'")}\""));
                return HookResult.Continue;
            }
            Exec("DELETE FROM bans WHERE steamid=$s", ("$s", p.SteamID.ToString()));
        }
        if (IsMuted(p)) p.VoiceFlags = VoiceFlags.Muted;
        if (_pendingQuit.Remove(p.SteamID, out var t))
        {
            t.Kill();
            SayAll($"{p.PlayerName} reconnected — no abandon penalty.");
        }
        return HookResult.Continue;
    }

    // ---------------- rage-quit ----------------

    private void OnDisconnectFairPlay(CCSPlayerController p)
    {
        var m = _loaded;
        if (p.IsBot || m == null || InWarmup() || Config.AbandonGraceSeconds <= 0) return;
        if (!m.Team1.Concat(m.Team2).Any(x => x.Id == p.SteamID)) return;
        var id = p.SteamID; var name = p.PlayerName;
        SayAll($"{{red}}{name} left a live match{{default}} — {(int)Config.AbandonGraceSeconds}s to reconnect before an abandon penalty.");
        _pendingQuit[id] = AddTimer(Config.AbandonGraceSeconds, () =>
        {
            _pendingQuit.Remove(id);
            var until = DateTime.UtcNow.AddMinutes(Config.AbandonQueueBanMinutes).ToString("o");
            Exec("UPDATE players SET elo=MAX(0,elo-$e), queue_ban_until=$u WHERE steamid=$id",
                ("$e", Config.AbandonEloPenalty), ("$u", until), ("$id", id.ToString()));
            SayAll($"{{red}}{name} abandoned the match{{default}}: -{Config.AbandonEloPenalty} ELO, {Config.AbandonQueueBanMinutes} min queue ban.");
            LogAdmin(null, "applied abandon penalty to", name, $"-{Config.AbandonEloPenalty} ELO, {Config.AbandonQueueBanMinutes} min queue ban");
        }, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private bool QueueBanned(CCSPlayerController p, out string until)
    {
        until = "";
        var r = Query("SELECT queue_ban_until FROM players WHERE steamid=$id", ("$id", p.SteamID.ToString())).FirstOrDefault();
        if (r == null || r[0] is DBNull) return false;
        var t = DateTime.Parse(r[0].ToString()!).ToUniversalTime();
        until = $"{Math.Ceiling((t - DateTime.UtcNow).TotalMinutes)} min";
        return t > DateTime.UtcNow;
    }

    // ---------------- AFK ----------------

    private void AfkTick()
    {
        if (Config.AfkSeconds <= 0 || !IsDmBase || InWarmup()) { _afk.Clear(); return; }
        var now = DateTime.UtcNow;
        foreach (var p in Humans())
        {
            var o = p.PlayerPawn.Value?.AbsOrigin;
            if (!p.PawnIsAlive || o == null || p.Team == CsTeam.Spectator) { _afk.Remove(p.SteamID); continue; }
            if (_afk.TryGetValue(p.SteamID, out var a) && Math.Abs(a.X - o.X) + Math.Abs(a.Y - o.Y) + Math.Abs(a.Z - o.Z) < 2f)
            {
                var idle = (now - a.Since).TotalSeconds;
                if (idle >= Config.AfkSeconds)
                {
                    p.ChangeTeam(CsTeam.Spectator);
                    SayAll($"{p.PlayerName} was moved to spectators (AFK).");
                    _afk.Remove(p.SteamID);
                }
                else if (idle >= Config.AfkSeconds - 20 && idle < Config.AfkSeconds - 10)
                    p.PrintToCenter("You're AFK — move or you'll be moved to spectators!");
            }
            else _afk[p.SteamID] = (o.X, o.Y, o.Z, now);
        }
    }
}
