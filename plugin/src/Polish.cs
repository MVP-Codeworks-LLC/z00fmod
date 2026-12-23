using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Utils;

namespace Z00fMod;

/// <summary>Player-facing feel: round HUD, multi-kill callouts, sounds, !stats card, welcome-back.</summary>
public partial class Z00fMod
{
    private readonly Dictionary<ulong, (int Count, DateTime Last)> _multi = new();
    private readonly HashSet<ulong> _hudShownThisMap = new();

    private static readonly Dictionary<string, string> TierHex = new()
    {
        ["Bronze"] = "#cd7f32", ["Silver"] = "#c0c0c0", ["Gold"] = "#f5c542", ["Platinum"] = "#7fe0e8",
        ["Diamond"] = "#5aa0ff", ["Elite"] = "#ff4d4d", ["Unranked"] = "#8b93a1",
    };

    private void MigratePolish()
    {
        var cols = Query("PRAGMA table_info(players)").Select(r => r[1].ToString()).ToHashSet();
        if (!cols.Contains("last_seen")) Exec("ALTER TABLE players ADD COLUMN last_seen TEXT");
        if (!cols.Contains("last_elo")) Exec("ALTER TABLE players ADD COLUMN last_elo INTEGER");
        if (!cols.Contains("queue_ban_until")) Exec("ALTER TABLE players ADD COLUMN queue_ban_until TEXT");
    }

    internal void PlaySound(CCSPlayerController p, string sound)
    {
        if (!string.IsNullOrWhiteSpace(sound) && p is { IsValid: true, IsBot: false })
            p.ExecuteClientCommand($"play {sound}");
    }

    private static string Bar(double frac, int width = 12)
    {
        var n = (int)Math.Round(Math.Clamp(frac, 0, 1) * width);
        return new string('█', n) + new string('░', width - n);
    }

    // ---------------- HUD ----------------

    private string HudHtml(CCSPlayerController p)
    {
        var pr = GetProfile(p.SteamID);
        var lvl = LevelFor(pr.Xp);
        long lo = (long)(50 * Math.Pow(lvl - 1, 2)), hi = (long)(50 * Math.Pow(lvl, 2));
        var tier = pr.Ranked ? TierFor(pr.Elo).Name : "Unranked";
        var badge = BadgeMark(p.SteamID);
        var line2 = IsFfa
            ? $"DM {DmPoints(p.SteamID)} pts"
            : pr.Ranked ? $"{pr.Elo} ELO" : "play a ranked match to get a tier";
        return $"<font color='{TierHex[tier]}'><b>{tier}</b></font> <font color='#9f9'>Lv {lvl}</font>{(badge.Length > 0 ? $" <font color='#f5c542'>{badge}</font>" : "")}<br>" +
               $"<font color='#9f9'>{Bar((double)(pr.Xp - lo) / Math.Max(1, hi - lo))}</font> <font color='#aaa'>{pr.Xp - lo}/{hi - lo} XP</font><br>" +
               $"<font color='#ccc'>{line2}</font>";
    }

    private long DmPoints(ulong id) =>
        Query("SELECT dm_points FROM players WHERE steamid=$id", ("$id", id.ToString())).Select(r => Convert.ToInt64(r[0])).FirstOrDefault();

    [GameEventHandler]
    public HookResult OnRoundStartHud(EventRoundStart ev, GameEventInfo info)
    {
        if (!Config.RoundHud || IsDmBase) return HookResult.Continue;
        AddTimer(0.5f, () => { foreach (var p in Humans().Where(p => WantsHud(p) && !PanelOpen(p))) p.PrintToCenterHtml(HudHtml(p), 6); });
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnSpawnHud(EventPlayerSpawn ev, GameEventInfo info)
    {
        // DM has no rounds: show the HUD on the first spawn of each map
        if (!Config.RoundHud || !IsDmBase || ev.Userid is not { IsValid: true, IsBot: false } p) return HookResult.Continue;
        if (!_hudShownThisMap.Add(p.SteamID)) return HookResult.Continue;
        var slot = p.Slot;
        AddTimer(1f, () => { var pl = Utilities.GetPlayerFromSlot(slot); if (pl is { IsValid: true } && WantsHud(pl) && !PanelOpen(pl)) pl.PrintToCenterHtml(HudHtml(pl), 6); });
        return HookResult.Continue;
    }

    // ---------------- multi-kills ----------------

    [GameEventHandler]
    public HookResult OnPlayerDeathMulti(EventPlayerDeath ev, GameEventInfo info)
    {
        if (InWarmup() || ev.Attacker is not { IsValid: true, IsBot: false } k || ev.Userid is not { IsValid: true } v || k == v) return HookResult.Continue;
        var now = DateTime.UtcNow;
        var (count, last) = _multi.GetValueOrDefault(k.SteamID);
        count = (now - last).TotalSeconds <= Config.MultiKillWindowSeconds ? count + 1 : 1;
        _multi[k.SteamID] = (count, now);

        if (ev.Headshot) PlaySound(k, Config.SoundHeadshot);
        var name = count switch { 2 => "DOUBLE KILL", 3 => "TRIPLE KILL", 4 => "QUAD KILL", >= 5 => "RAMPAGE", _ => null };
        if (name == null) return HookResult.Continue;
        PlaySound(k, Config.SoundMultiKill);
        foreach (var p in Humans().Where(p => !PanelOpen(p)))
            p.PrintToCenterHtml($"<font color='#ff4d4d'><b>{name}!</b></font><br><font color='#fff'>{System.Net.WebUtility.HtmlEncode(k.PlayerName)}</font>", 3);
        if (count >= 4) SayAll($"{{red}}{name}{{default}} by {{gold}}{k.PlayerName}{{default}}!");
        return HookResult.Continue;
    }

    // ---------------- !stats ----------------

    [ConsoleCommand("css_stats", "Your stats card")]
    public void CmdStats(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true, IsBot: false }) return;
        EnsurePlayerRow(player);
        var r = Query("SELECT elo,m_wins,m_losses,m_kills,m_deaths,dm_points,dm_kills,dm_deaths,dm_best_streak,ranked=1 FROM players WHERE steamid=$id",
            ("$id", player.SteamID.ToString()))[0].Select(Convert.ToInt64).ToArray();
        var ach = Convert.ToInt64(Query("SELECT COUNT(*) FROM achievements WHERE steamid=$id", ("$id", player.SteamID.ToString()))[0][0]);
        var tier = r[9] == 1 ? TierFor((int)r[0]).Name : "Unranked";
        var map = _mapStats.GetValueOrDefault(player.SteamID);
        player.PrintToCenterHtml(
            $"<font color='{TierHex[tier]}'><b>{tier}</b></font> · <font color='#9f9'>Lv {LevelFor(GetProfile(player.SteamID).Xp)}</font> · ★ {ach}/{Achievements.Length}<br>" +
            $"<font color='#ccc'>Match</font> {r[0]} ELO · {r[1]}W {r[2]}L · K/D {Kd(r[3], r[4])}<br>" +
            $"<font color='#ccc'>DM</font> {r[5]} pts · K/D {Kd(r[6], r[7])} · best {r[8]}" +
            (map != null ? $"<br><font color='#ccc'>This map</font> {map.Kills}/{map.Deaths} · {map.Damage} dmg" : ""), 8);
        CmdRank(player, info);
    }

    // ---------------- welcome back ----------------

    [GameEventHandler]
    public HookResult OnConnectWelcome(EventPlayerConnectFull ev, GameEventInfo info)
    {
        if (ev.Userid is not { IsValid: true, IsBot: false } p) return HookResult.Continue;
        var slot = p.Slot; var sid = p.SteamID; var id = sid.ToString();
        if (Query("SELECT 1 FROM bans WHERE steamid=$s AND (until IS NULL OR until>$now)", ("$s", id), ("$now", DateTime.UtcNow.ToString("o"))).Count > 0)
            return HookResult.Continue; // being kicked by the ban check
        var row = Query("SELECT last_seen, last_elo, elo FROM players WHERE steamid=$id", ("$id", id)).FirstOrDefault();
        AddTimer(Config.MotdDelaySeconds + 3f, () =>
        {
            var pl = Utilities.GetPlayerFromSlot(slot);
            if (pl is not { IsValid: true } || pl.SteamID != sid) return;
            if (row == null || row[0] is DBNull)
            {
                SayAll($"Welcome {{gold}}{pl.PlayerName}{{default}} to the server for the first time! 👋");
                return;
            }
            var ago = DateTime.UtcNow - DateTime.Parse(row[0].ToString()!).ToUniversalTime();
            var when = ago.TotalDays >= 1 ? $"{(int)ago.TotalDays}d ago" : ago.TotalHours >= 1 ? $"{(int)ago.TotalHours}h ago" : "recently";
            var delta = row[1] is DBNull ? 0 : Convert.ToInt32(row[2]) - Convert.ToInt32(row[1]);
            Say(pl, $"Welcome back! Last seen {when}." + (delta != 0 ? $" ELO since then: {(delta > 0 ? "{green}+" : "{red}")}{delta}{{default}}" : ""));
        });
        return HookResult.Continue;
    }

    private void MarkSeen(CCSPlayerController p)
    {
        if (p.IsBot) return;
        Exec("UPDATE players SET last_seen=$t, last_elo=elo WHERE steamid=$id", ("$t", DateTime.UtcNow.ToString("o")), ("$id", p.SteamID.ToString()));
    }
}
