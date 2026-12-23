using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Timers;

namespace Z00fMod;

/// <summary>
/// Rotating in-game adverts. Each entry in Config.Adverts is one chat line (use "|" for a second line).
/// Optional prefix limits where it shows: "match:" (1v1..6v6) or "ffa:" (deathmatch).
/// Tokens: {url} {mode} {map} {players} {top_match} {top_dm} {top_dm_week} {rtv_ratio}
/// A line whose leaderboard token has no data yet is skipped.
/// </summary>
public partial class Z00fMod
{
    private CounterStrikeSharp.API.Modules.Timers.Timer? _advertTimer;
    private int _advertIndex;

    private void StartAdverts()
    {
        _advertTimer?.Kill();
        _advertTimer = null;
        if (!Config.AdvertsEnabled || Config.Adverts.Count == 0 || Config.AdvertIntervalSeconds < 10) return;
        _advertTimer = AddTimer(Config.AdvertIntervalSeconds, ShowNextAdvert,
            TimerFlags.REPEAT | TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void ShowNextAdvert()
    {
        if (!Humans().Any()) return;
        // Try each entry at most once per tick, so skipped lines don't stall the rotation.
        for (var tries = 0; tries < Config.Adverts.Count; tries++)
        {
            var raw = Config.Adverts[_advertIndex % Config.Adverts.Count];
            _advertIndex = (_advertIndex + 1) % Config.Adverts.Count;
            var text = RenderAdvert(raw);
            if (text == null) continue;
            foreach (var line in text.Split('|')) SayAll(line.Trim());
            return;
        }
    }

    /// <summary>Returns null when the advert doesn't apply right now.</summary>
    private string? RenderAdvert(string raw)
    {
        var s = raw;
        if (s.StartsWith("match:")) { if (!IsMatchMode) return null; s = s[6..]; }
        else if (s.StartsWith("ffa:")) { if (!IsDmBase) return null; s = s[4..]; }

        s = s.Replace("{url}", Config.DiscordUrl)
             .Replace("{web}", Config.WebUrl)
             .Replace("{mode}", _state.Mode)
             .Replace("{map}", Server.MapName)
             .Replace("{players}", Humans().Count().ToString())
             .Replace("{rtv_ratio}", $"{(int)(Config.RtvRatio * 100)}%");

        if (s.Contains("{top_match}"))
        {
            var r = Query("SELECT name, elo FROM players WHERE ranked=1 ORDER BY elo DESC LIMIT 1");
            if (r.Count == 0) return null;
            s = s.Replace("{top_match}", $"{{gold}}{r[0][0]}{{default}} ({r[0][1]} ELO)");
        }
        if (s.Contains("{top_dm_week}"))
        {
            var r = Query("SELECT p.name, w.points FROM dm_weekly w JOIN players p USING(steamid) WHERE w.week=$w AND w.kills>0 ORDER BY w.points DESC LIMIT 1",
                ("$w", Week(DateTime.UtcNow)));
            if (r.Count == 0) return null;
            s = s.Replace("{top_dm_week}", $"{{gold}}{r[0][0]}{{default}} ({r[0][1]} pts)");
        }
        if (s.Contains("{top_dm}"))
        {
            var r = Query("SELECT name, dm_points FROM players WHERE dm_kills>0 ORDER BY dm_points DESC LIMIT 1");
            if (r.Count == 0) return null;
            s = s.Replace("{top_dm}", $"{{gold}}{r[0][0]}{{default}} ({r[0][1]} pts)");
        }
        return s;
    }

    [ConsoleCommand("css_advert", "Show the next advert now")]
    [CounterStrikeSharp.API.Modules.Admin.RequiresPermissions("@css/root")]
    public void CmdAdvert(CCSPlayerController? player, CommandInfo info) => ShowNextAdvert();
}
