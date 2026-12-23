using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace Z00fMod;

public record Tier(string Name, int MinElo, char Color);
public record AchievementDef(string Key, string Name, string Desc);

/// <summary>Rank tiers, XP/levels, scoreboard + chat tags, achievements, end-of-map MVP.</summary>
public partial class Z00fMod
{
    // ---------------- tiers ----------------

    private static readonly Tier[] Tiers =
    {
        new("Bronze", 0, ChatColors.Orange), new("Silver", 900, ChatColors.Silver), new("Gold", 1000, ChatColors.Gold),
        new("Platinum", 1100, ChatColors.LightBlue), new("Diamond", 1200, ChatColors.Blue), new("Elite", 1350, ChatColors.Red),
    };

    private static Tier TierFor(int elo) => Tiers.Last(t => elo >= t.MinElo);
    private static int LevelFor(long xp) => (int)Math.Floor(Math.Sqrt(xp / 50.0)) + 1;

    private record Profile(int Elo, long Xp, bool Ranked);

    private Profile GetProfile(ulong steamId)
    {
        var r = Query("SELECT elo, xp, ranked=1 FROM players WHERE steamid=$id", ("$id", steamId.ToString()));
        return r.Count == 0 ? new(Config.StartElo, 0, false)
            : new(Convert.ToInt32(r[0][0]), Convert.ToInt64(r[0][1]), Convert.ToInt64(r[0][2]) == 1);
    }

    private void MigrateProgression()
    {
        var cols = Query("PRAGMA table_info(players)").Select(r => r[1].ToString()).ToHashSet();
        if (!cols.Contains("xp")) Exec("ALTER TABLE players ADD COLUMN xp INTEGER NOT NULL DEFAULT 0");
        Exec("CREATE TABLE IF NOT EXISTS achievements(steamid TEXT NOT NULL, key TEXT NOT NULL, earned TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, PRIMARY KEY(steamid,key))");
    }

    // ---------------- XP ----------------

    internal void GrantXp(CCSPlayerController p, int amount, string? why = null)
    {
        if (p.IsBot || amount == 0) return;
        EnsurePlayerRow(p);
        var before = GetProfile(p.SteamID).Xp;
        Exec("UPDATE players SET xp=MAX(0,xp+$x) WHERE steamid=$id", ("$x", amount), ("$id", p.SteamID.ToString()));
        var after = before + amount;
        if (why != null) p.PrintToChat(Prefix + $"{ChatColors.Lime}+{amount} XP{ChatColors.Default} ({why})");
        if (LevelFor(after) > LevelFor(before))
        {
            SayAll($"{{gold}}{p.PlayerName}{{default}} reached {{green}}level {LevelFor(after)}{{default}}!");
            PlaySound(p, Config.SoundLevelUp);
            ApplyTags(p);
        }
    }

    // ---------------- tags ----------------

    private string TagFor(CCSPlayerController p)
    {
        var pr = GetProfile(p.SteamID);
        var tier = pr.Ranked ? TierFor(pr.Elo).Name : "Unranked";
        var mark = BadgeMark(p.SteamID);
        return $"[{tier} · {LevelFor(pr.Xp)}{(mark.Length > 0 ? " " + mark : "")}]";
    }

    private void ApplyTags(CCSPlayerController p)
    {
        if (!Config.ScoreboardTags || p is not { IsValid: true, IsBot: false }) return;
        if (IsMatchMode && InWarmup()) return; // MatchZy shows [Ready]/[Not Ready] there
        try
        {
            p.Clan = TagFor(p);
            Utilities.SetStateChanged(p, "CCSPlayerController", "m_szClan");
        }
        catch (Exception e) { Logger.LogWarning("[Z00fMod] clan tag: {Err}", e.Message); }
    }

    [GameEventHandler]
    public HookResult OnPlayerSpawnTags(EventPlayerSpawn ev, GameEventInfo info)
    {
        if (ev.Userid is { IsValid: true, IsBot: false } p) ApplyTags(p);
        return HookResult.Continue;
    }

    private HookResult OnSay(CCSPlayerController? p, CommandInfo info, bool team)
    {
        if (p is not { IsValid: true, IsBot: false }) return HookResult.Continue;
        var msg = info.GetArg(1).Trim();
        if (msg.Length > 0 && msg[0] is not ('!' or '/' or '.') && (IsMuted(p) || IsGagged(p)))
        {
            p.PrintToChat(Prefix + $"{ChatColors.Red}You are {(IsMuted(p) ? "muted" : "gagged")}.");
            return HookResult.Handled;
        }
        if (AdminChat(p, msg)) return HookResult.Handled;
        if (!Config.ChatTags) return HookResult.Continue;
        // leave commands to CSS / MatchZy
        if (msg.Length == 0 || msg[0] is '!' or '/' or '.') return HookResult.Continue;

        var pr = GetProfile(p.SteamID);
        var tier = pr.Ranked ? TierFor(pr.Elo) : new Tier("Unranked", 0, ChatColors.Grey);
        var nameColor = p.Team == CsTeam.CounterTerrorist ? ChatColors.LightBlue : p.Team == CsTeam.Terrorist ? ChatColors.Yellow : ChatColors.Grey;
        var dead = p.PawnIsAlive || p.Team == CsTeam.Spectator ? "" : $"{ChatColors.Red}*DEAD* ";
        var mark = BadgeMark(p.SteamID);
        var line = $" {dead}{tier.Color}[{tier.Name}]{ChatColors.Lime}[{LevelFor(pr.Xp)}]{(mark.Length > 0 ? $"{ChatColors.Gold}{mark}" : "")} {nameColor}{p.PlayerName}{ChatColors.Default}: {msg}";

        foreach (var r in Utilities.GetPlayers().Where(x => x is { IsValid: true, IsBot: false }))
        {
            if (team && r.Team != p.Team) continue;
            r.PrintToChat(team ? $" {ChatColors.Grey}(Team){ChatColors.Default}" + line : line);
        }
        Server.PrintToConsole($"{(team ? "(Team) " : "")}{p.PlayerName}: {msg}");
        return HookResult.Handled;
    }

    // ---------------- achievements ----------------

    private static readonly AchievementDef[] Achievements =
    {
        new("first_blood", "First Blood", "Get your first ranked kill"),
        new("first_win", "Winner", "Win your first ranked match"),
        new("wins_10", "Veteran", "Win 10 ranked matches"),
        new("streak_10", "Unstoppable", "Get a 10 kill streak in deathmatch"),
        new("hs_100", "Headhunter", "Land 100 headshot kills"),
        new("elite", "Elite", "Reach the Elite tier"),
        new("level_10", "Regular", "Reach level 10"),
        new("gungame", "Gun Master", "Win a gun game"),
    };

    internal void Unlock(CCSPlayerController p, string key)
    {
        if (p.IsBot) return;
        var def = Achievements.FirstOrDefault(a => a.Key == key);
        if (def == null) return;
        if (Exec("INSERT OR IGNORE INTO achievements(steamid,key) VALUES($id,$k)", ("$id", p.SteamID.ToString()), ("$k", key)) == 0) return;
        SayAll($"{{purple}}★ {p.PlayerName}{{default}} unlocked {{gold}}{def.Name}{{default}} — {def.Desc}");
        PostDiscord($"★ **{p.PlayerName}** unlocked **{def.Name}** — {def.Desc}");
        GrantXp(p, Config.XpAchievement, def.Name);
    }

    /// <summary>Checks counters after stats change. Cheap: one row read.</summary>
    private void CheckAchievements(CCSPlayerController p, int dmStreak = 0)
    {
        if (p.IsBot) return;
        var r = Query("SELECT m_kills+dm_kills, m_wins, m_hs+dm_hs, elo, xp, ranked=1 FROM players WHERE steamid=$id", ("$id", p.SteamID.ToString()));
        if (r.Count == 0) return;
        var v = r[0].Select(Convert.ToInt64).ToArray();
        if (v[0] >= 1) Unlock(p, "first_blood");
        if (v[1] >= 1) Unlock(p, "first_win");
        if (v[1] >= 10) Unlock(p, "wins_10");
        if (v[2] >= 100) Unlock(p, "hs_100");
        if (v[5] == 1 && v[3] >= Tiers.Last().MinElo) Unlock(p, "elite");
        if (LevelFor(v[4]) >= 10) Unlock(p, "level_10");
        if (dmStreak >= 10) Unlock(p, "streak_10");
    }

    [ConsoleCommand("css_achievements", "Your achievements")]
    [ConsoleCommand("css_ach", "Your achievements")]
    public void CmdAchievements(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true, IsBot: false }) return;
        var got = Query("SELECT key FROM achievements WHERE steamid=$id", ("$id", player.SteamID.ToString()))
            .Select(r => r[0].ToString()).ToHashSet();
        Say(player, $"{{gold}}Achievements{{default}} {got.Count}/{Achievements.Length}");
        foreach (var a in Achievements)
            Say(player, got.Contains(a.Key) ? $"{{green}}✔ {a.Name}{{default}} — {a.Desc}" : $"{{grey}}✘ {a.Name} — {a.Desc}");
    }

    [ConsoleCommand("css_level", "Your level and tier")]
    public void CmdLevel(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true, IsBot: false }) return;
        EnsurePlayerRow(player);
        var pr = GetProfile(player.SteamID);
        var lvl = LevelFor(pr.Xp);
        var nextXp = (long)(50 * Math.Pow(lvl, 2));
        var tier = pr.Ranked ? TierFor(pr.Elo) : null;
        var nextTier = tier == null ? null : Tiers.FirstOrDefault(t => t.MinElo > pr.Elo);
        Say(player, $"Level {{green}}{lvl}{{default}} ({pr.Xp}/{nextXp} XP) | Tier {(tier == null ? "{grey}Unranked{default} — play a ranked match" : $"{{gold}}{tier.Name}{{default}} ({pr.Elo} ELO{(nextTier != null ? $", {nextTier.MinElo - pr.Elo} to {nextTier.Name}" : "")})")}");
    }

    // ---------------- per-map stats + MVP ----------------

    private class MapStats { public string Name = ""; public int Kills, Deaths, Hs, Damage; }
    private readonly Dictionary<ulong, MapStats> _mapStats = new();

    private MapStats Ms(CCSPlayerController p)
    {
        if (!_mapStats.TryGetValue(p.SteamID, out var s)) _mapStats[p.SteamID] = s = new MapStats();
        s.Name = p.PlayerName;
        return s;
    }

    [GameEventHandler]
    public HookResult OnPlayerHurtStats(EventPlayerHurt ev, GameEventInfo info)
    {
        if (InWarmup() || ev.Attacker is not { IsValid: true, IsBot: false } a || ev.Userid is not { IsValid: true } v || a == v) return HookResult.Continue;
        if (a.Team == v.Team && IsMatchMode) return HookResult.Continue;
        Ms(a).Damage += Math.Min(ev.DmgHealth, 100);
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerDeathProgress(EventPlayerDeath ev, GameEventInfo info)
    {
        if (InWarmup()) return HookResult.Continue;
        var v = ev.Userid; var k = ev.Attacker;
        if (v is { IsValid: true, IsBot: false }) Ms(v).Deaths++;
        if (k is not { IsValid: true, IsBot: false } || k == v || v is not { IsValid: true }) return HookResult.Continue;
        if (v.IsBot && !Config.RankBotKills) return HookResult.Continue;
        if (IsMatchMode && k.Team == v.Team) return HookResult.Continue; // teamkill
        var s = Ms(k); s.Kills++; if (ev.Headshot) s.Hs++;
        if (CurrentMode.Kind is not (ModeKind.Fun or ModeKind.Surf) || Config.XpInFunModes)
            GrantXp(k, Config.XpKill + (ev.Headshot ? Config.XpHeadshot : 0));
        CheckAchievements(k, IsFfa ? _streaks.GetValueOrDefault(k.SteamID) : 0);
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnWinPanelMvp(EventCsWinPanelMatch ev, GameEventInfo info)
    {
        // Run after OnWinPanelMatchElo so match results are in the DB.
        AddTimer(0.5f, () =>
        {
            if (IsMatchMode)
            {
                var winners = WinningSide();
                foreach (var p in Humans().Where(p => p.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist))
                {
                    var won = winners.Contains(p.SteamID);
                    GrantXp(p, won ? Config.XpMatchWin : Config.XpMatchLoss, won ? "match win" : "match played");
                    CheckAchievements(p);
                }
            }
            AnnounceMvp();
        });
        return HookResult.Continue;
    }

    private void AnnounceMvp()
    {
        var rows = _mapStats.Values.Where(s => s.Kills + s.Deaths > 0)
            .OrderByDescending(s => s.Kills * 100 + s.Damage).ToList();
        if (rows.Count == 0) return;
        var mvp = rows[0];
        SayAll($"{{gold}}★ MVP: {mvp.Name}{{default}} — {mvp.Kills} kills, {mvp.Deaths} deaths, {Pct(mvp.Hs, mvp.Kills)} HS, {mvp.Damage} dmg");
        foreach (var (s, i) in rows.Skip(1).Take(2).Select((s, i) => (s, i)))
            SayAll($"#{i + 2} {s.Name} — {s.Kills}/{s.Deaths}, {s.Damage} dmg");
        PostDiscord($"🗺️ **{Server.MapName}** ({_state.Mode}) finished. ⭐ MVP **{mvp.Name}** — {mvp.Kills} K / {mvp.Deaths} D, {mvp.Damage} dmg\n" +
                    string.Join("\n", rows.Take(5).Select((s, i) => $"{i + 1}. {s.Name} — {s.Kills}/{s.Deaths}, {s.Damage} dmg")));
    }

    /// <summary>SteamIDs of humans on the side with the higher score (empty on a draw).</summary>
    private HashSet<ulong> WinningSide()
    {
        var teams = Utilities.FindAllEntitiesByDesignerName<CCSTeam>("cs_team_manager").ToList();
        var t = teams.FirstOrDefault(x => x.TeamNum == (int)CsTeam.Terrorist)?.Score ?? 0;
        var ct = teams.FirstOrDefault(x => x.TeamNum == (int)CsTeam.CounterTerrorist)?.Score ?? 0;
        if (t == ct) return new();
        var side = t > ct ? CsTeam.Terrorist : CsTeam.CounterTerrorist;
        return Humans().Where(p => p.Team == side).Select(p => p.SteamID).ToHashSet();
    }
}
