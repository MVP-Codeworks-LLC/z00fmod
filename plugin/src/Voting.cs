using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Menu;
using CounterStrikeSharp.API.Modules.Utils;

namespace Z00fMod;

/// <summary>One vote at a time: options shown as a numbered chat menu (!1, !2, ...).</summary>
internal class ActiveVote
{
    public required string Title;
    public required List<string> Options;
    public required Action<string> OnWin;
    public readonly Dictionary<ulong, int> Ballots = new();
}

public partial class Z00fMod
{
    private ActiveVote? _activeVote;
    private readonly HashSet<ulong> _rtvVotes = new();
    private readonly List<string> _nominations = new();
    private WeaponPreset? _weaponPreset;
    private string? _weaponPresetName;
    private DateTime _lastWeaponVote = DateTime.MinValue;

    // ---------------- generic vote ----------------

    private bool StartVote(string title, List<string> options, Action<string> onWin)
    {
        if (_activeVote != null) return false;
        var vote = new ActiveVote { Title = title, Options = options, OnWin = onWin };
        _activeVote = vote;

        var menu = new ChatMenu(title);
        for (var i = 0; i < options.Count; i++)
        {
            var idx = i;
            menu.AddMenuOption(options[i], (p, _) =>
            {
                if (_activeVote != vote) return;
                vote.Ballots[p.SteamID] = idx;
                p.PrintToChat(Prefix + $"You voted {ChatColors.Gold}{options[idx]}");
            });
        }
        foreach (var p in Humans()) MenuManager.OpenChatMenu(p, menu);
        SayAll($"{{gold}}VOTE:{{default}} {title} — type {{gold}}!1{{default}}-{{gold}}!{options.Count}{{default}} or press {{gold}}F twice{{default}} ({(int)Config.VoteDurationSeconds}s)");

        AddTimer(Config.VoteDurationSeconds, () =>
        {
            if (_activeVote != vote) return;
            _activeVote = null;
            if (vote.Ballots.Count == 0) { SayAll($"Vote '{title}' ended with no votes."); return; }
            var tally = vote.Ballots.Values.GroupBy(v => v).Select(g => (idx: g.Key, n: g.Count())).ToList();
            var top = tally.Max(t => t.n);
            var winners = tally.Where(t => t.n == top).Select(t => t.idx).ToList();
            var winner = options[winners[Random.Shared.Next(winners.Count)]];
            SayAll($"Vote result: {{gold}}{winner}{{default}} ({top}/{vote.Ballots.Count} votes)");
            onWin(winner);
        });
        return true;
    }

    // ---------------- map selection (admin) ----------------

    private string? ResolveMap(string query)
    {
        var maps = AllMaps();
        query = query.ToLowerInvariant();
        return maps.FirstOrDefault(m => m == query)
               ?? maps.FirstOrDefault(m => m.EndsWith("_" + query))
               ?? maps.FirstOrDefault(m => m.Contains(query));
    }

    private void ChangeMap(string map, float delay = 3f)
    {
        SayAll($"Changing map to {{gold}}{map}{{default}} in {(int)delay}s...");
        AddTimer(delay, () => LoadMap(map));
    }

    [ConsoleCommand("css_changemap", "Change map (fuzzy name)")]
    [ConsoleCommand("css_cm", "Change map (fuzzy name)")]
    [RequiresPermissions("@css/root")]
    public void CmdChangeMap(CCSPlayerController? player, CommandInfo info)
    {
        if (info.ArgCount < 2) { Say(player, "Usage: !changemap <name>  (e.g. !changemap dust)"); return; }
        var map = ResolveMap(info.GetArg(1));
        if (map == null) { Say(player, $"No installed map matches '{info.GetArg(1)}'. See !maps"); return; }
        ChangeMap(map);
    }

    [ConsoleCommand("css_maps", "Pick a map from a menu")]
    [RequiresPermissions("@css/root")]
    public void CmdMaps(CCSPlayerController? player, CommandInfo info)
    {
        var maps = AllMaps();
        if (player is not { IsValid: true }) { Server.PrintToConsole(string.Join(" ", maps)); return; }
        var menu = new ChatMenu("Change map");
        foreach (var m in maps) menu.AddMenuOption(m, (_, opt) => ChangeMap(opt.Text));
        MenuManager.OpenChatMenu(player, menu);
    }

    // ---------------- map voting ----------------

    private List<string> MapVoteCandidates()
    {
        var installed = AllMaps();
        var pool = CurrentMapPool().Where(m => installed.Contains(m) && m != Server.MapName).ToList();
        var picks = _nominations.Where(pool.Contains).Distinct().Take(Config.MapVoteOptions).ToList();
        foreach (var m in pool.OrderBy(_ => Random.Shared.Next()))
        {
            if (picks.Count >= Config.MapVoteOptions) break;
            if (!picks.Contains(m)) picks.Add(m);
        }
        return picks;
    }

    private void StartMapVote(string reason)
    {
        if (_loaded != null) { SayAll("Map votes are disabled while a match is loaded (!unloadmatch first)."); return; }
        var options = MapVoteCandidates();
        if (options.Count < 2) { SayAll("Not enough maps in the pool for a vote."); return; }
        if (!StartVote($"Next map ({reason})", options, winner => ChangeMap(winner, 5f)))
            SayAll("Another vote is already running.");
    }

    [ConsoleCommand("css_rtv", "Rock the vote (change map)")]
    public void CmdRtv(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true }) return;
        if (_loaded != null) { Say(player, "RTV is disabled during a loaded match."); return; }
        if (player.Team == CsTeam.Spectator) { Say(player, "Spectators can't RTV."); return; }
        if (_activeVote != null) { Say(player, "A vote is already running."); return; }
        _rtvVotes.Add(player.SteamID);
        var humans = Humans().Count(p => p.Team != CsTeam.Spectator);
        var needed = Math.Max(1, (int)Math.Ceiling(humans * Config.RtvRatio));
        SayAll($"{player.PlayerName} wants to rock the vote ({_rtvVotes.Count}/{needed}). Type {{gold}}!rtv{{default}}");
        if (_rtvVotes.Count >= needed)
        {
            _rtvVotes.Clear();
            StartMapVote("RTV");
        }
    }

    [ConsoleCommand("css_nominate", "Nominate a map for the next vote")]
    public void CmdNominate(CCSPlayerController? player, CommandInfo info)
    {
        if (info.ArgCount < 2) { Say(player, $"Usage: !nominate <map>. Pool: {string.Join(", ", CurrentMapPool())}"); return; }
        var map = ResolveMap(info.GetArg(1));
        var pool = CurrentMapPool();
        if (map == null || !pool.Contains(map)) { Say(player, $"'{info.GetArg(1)}' is not in the {(IsSurf ? "surf " : IsDmBase ? "DM " : "")}map pool."); return; }
        if (_nominations.Contains(map)) { Say(player, $"{map} is already nominated."); return; }
        _nominations.Add(map);
        SayAll($"{player?.PlayerName ?? "Console"} nominated {{gold}}{map}{{default}}.");
    }

    [ConsoleCommand("css_mapvote", "Start a map vote now")]
    [RequiresPermissions("@css/root")]
    public void CmdMapVote(CCSPlayerController? player, CommandInfo info) => StartMapVote("admin");

    [GameEventHandler]
    public HookResult OnWinPanelMatchVote(EventCsWinPanelMatch ev, GameEventInfo info)
    {
        if ((IsDmBase || IsSurf) && Config.EndOfMatchVoteInFfa && Humans().Any())
            AddTimer(1f, () => StartMapVote("match over"));
        return HookResult.Continue;
    }

    // ---------------- weapon voting ----------------

    [ConsoleCommand("css_wvote", "Vote for a weapon round")]
    public void CmdWeaponVote(CCSPlayerController? player, CommandInfo info)
    {
        var isAdmin = player == null || AdminManager.PlayerHasPermissions(player, "@css/root");
        if ((!IsDmBase || CurrentMode.Kind == ModeKind.GunGame || CurrentMode.Preset != null) && !isAdmin) { Say(player, "Weapon votes are for deathmatch; ask an admin in match modes."); return; }
        var wait = Config.WeaponVoteCooldownSeconds - (DateTime.UtcNow - _lastWeaponVote).TotalSeconds;
        if (wait > 0 && !isAdmin) { Say(player, $"Weapon vote available in {(int)wait}s."); return; }

        var options = Config.WeaponPresets.Keys.Append("Normal").ToList();
        if (StartVote("Weapon round", options, ApplyWeaponPreset))
            _lastWeaponVote = DateTime.UtcNow;
        else Say(player, "Another vote is already running.");
    }

    [ConsoleCommand("css_wreset", "Clear weapon restriction")]
    [RequiresPermissions("@css/root")]
    public void CmdWeaponReset(CCSPlayerController? player, CommandInfo info) => ApplyWeaponPreset("Normal");

    private void ApplyWeaponPreset(string name)
    {
        if (name == "Normal" || !Config.WeaponPresets.TryGetValue(name, out var preset))
        {
            _weaponPreset = null; _weaponPresetName = null;
            SayAll("Weapons back to {gold}normal{default}.");
            return;
        }
        _weaponPreset = preset; _weaponPresetName = name;
        SayAll($"Weapon round: {{gold}}{name}{{default}} — applies from your next spawn.");
        if (IsDmBase) foreach (var p in Humans().Concat(Utilities.GetPlayers().Where(b => b is { IsValid: true, IsBot: true })))
            if (p.PawnIsAlive) GiveLoadout(p);
    }

    [GameEventHandler]
    public HookResult OnPlayerSpawnWeapons(EventPlayerSpawn ev, GameEventInfo info)
    {
        var p = ev.Userid;
        if (EffectivePreset == null || p is not { IsValid: true } || p.IsHLTV) return HookResult.Continue;
        var slot = p.Slot;
        AddTimer(0.2f, () =>
        {
            var pl = Utilities.GetPlayerFromSlot(slot);
            if (pl is { IsValid: true, PawnIsAlive: true }) GiveLoadout(pl);
        });
        return HookResult.Continue;
    }

    /// <summary>A Fun mode's forced preset wins over a voted one.</summary>
    private WeaponPreset? EffectivePreset =>
        CurrentMode.Preset != null && Config.WeaponPresets.TryGetValue(CurrentMode.Preset, out var forced) ? forced : _weaponPreset;

    private void GiveLoadout(CCSPlayerController p)
    {
        var preset = EffectivePreset;
        if (preset == null || CurrentMode.Kind == ModeKind.GunGame) return;
        p.RemoveWeapons();
        p.GiveNamedItem("weapon_knife");
        var list = p.Team == CsTeam.CounterTerrorist ? preset.CT : preset.T;
        foreach (var w in list) p.GiveNamedItem(w);
    }
}
