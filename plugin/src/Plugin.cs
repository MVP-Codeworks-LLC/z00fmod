using System.Text.Json;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API.Modules.Extensions;
using Microsoft.Extensions.Logging;

namespace Z00fMod;

/// <summary>Persistent bits that must survive map changes / restarts.</summary>
public class Z00fState
{
    public string Mode { get; set; } = "1v1";
    public bool BigHead { get; set; }
    /// <summary>Set by !bighead &lt;max&gt;; null = Config.BigHeadMax.</summary>
    public float? BigHeadMax { get; set; }
}

public partial class Z00fMod : BasePlugin, IPluginConfig<Z00fConfig>
{
    public override string ModuleName => "Z00fMod";
    public override string ModuleVersion => "1.0.0";
    public override string ModuleAuthor => "z00f";
    public override string ModuleDescription => "All-in-one server manager: MOTD, ranks, leaderboards, Discord, modes, bots, rounds, maps, votes";

    public Z00fConfig Config { get; set; } = new();
    private Z00fState _state = new();
    private string StatePath => Path.Combine(ModuleDirectory, "state.json");

    /// <summary>.../game/csgo, derived from the plugin folder (plugins/Z00fMod).</summary>
    private string CsgoDir => Path.GetFullPath(Path.Combine(ModuleDirectory, "..", "..", "..", ".."));

    public void OnConfigParsed(Z00fConfig config)
    {
        config.MapVoteOptions = Math.Clamp(config.MapVoteOptions, 2, 8);
        config.RtvRatio = Math.Clamp(config.RtvRatio, 0.1f, 1f);
        config.VoteDurationSeconds = Math.Clamp(config.VoteDurationSeconds, 5f, 120f);
        foreach (var (name, id) in Z00fConfig.DefaultSurfWorkshop) config.WorkshopMaps.TryAdd(name, id);
        Config = config;
    }

    public override void Load(bool hotReload)
    {
        LoadState();
        WriteDefaultModeConfigs();
        InitDatabase();
        MigrateProgression();
        MigrateTournament();
        MigratePolish();
        MigrateFairPlay();
        MigrateSeasons();
        MigrateExperience();
        MigrateRanking();
        StartAutoBots();
        // On a cold start Load() runs before any map exists: game state (players, chat, entities) isn't
        // available yet and touching it throws. Season checks and the first web export then run from OnMapStart.
        if (hotReload) SeasonHousekeeping();
        AddCommandListener("say", (p, i) => OnSay(p, i, false));
        AddCommandListener("say_team", (p, i) => OnSay(p, i, true));
        StartWebExport(exportNow: hotReload);
        if (hotReload) foreach (var p in Humans()) ApplyTags(p);

        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        RegisterListener<Listeners.OnClientDisconnect>(OnClientDisconnect);
        RegisterListener<Listeners.OnServerPostEntityThink>(ApplyHeads);

        StartPanels();
        StartDiscordAdvert();
        Logger.LogInformation("[Z00fMod] loaded, mode={Mode}, maps={Count}", _state.Mode, InstalledMaps().Count);
    }

    public override void Unload(bool hotReload)
    {
        if (_mutatorSet) SetMutator(false);
        CloseDatabase();
    }

    private void OnMapStart(string map)
    {
        _streaks.Clear();
        BigHeadOnMapStart();
        ClearAdminToolState();
        _rtvVotes.Clear();
        _nominations.Clear();
        _activeVote = null;
        _matchRanked = false;
        NoteWorkshopMapLoaded();
        _mapStats.Clear();
        _ggLevels.Clear();
        _ggWon = false;
        _loaded = null;
        _multi.Clear();
        _hudShownThisMap.Clear();
        _afk.Clear();
        _autoBotsPaused = false;
        _lastBotQuota = -1;
        foreach (var t in _pendingQuit.Values) t.Kill();
        _pendingQuit.Clear();
        _weaponPreset = null;
        _badgeCache.Clear();
        AddTimer(5f, SeasonHousekeeping);
        AddTimer(7f, ApplyDecay);
        AddTimer(6f, ExportWeb);
        AddTimer(10f, () => PostDiscord($"🗺️ Now playing **{Server.MapName}** ({_state.Mode}) — `connect {Config.ServerAddress}`"));
        StartDiscordAdvert();
        // Give MatchZy / server.cfg time to exec, then apply our mode on top.
        AddTimer(3.0f, ApplyModeOnMapStart);
    }

    private void OnClientDisconnect(int slot)
    {
        _headScale.Remove(slot);
        var p = Utilities.GetPlayerFromSlot(slot);
        if (p is { IsValid: true })
        {
            _rtvVotes.Remove(p.SteamID);
            _streaks.Remove(p.SteamID);
            _queue.Remove(p.SteamID);
            MarkSeen(p);
            OnDisconnectFairPlay(p);
        }
    }

    // ---------- helpers ----------

    private void LoadState()
    {
        try
        {
            if (File.Exists(StatePath))
                _state = JsonSerializer.Deserialize<Z00fState>(File.ReadAllText(StatePath)) ?? new();
            else
                _state = new Z00fState { Mode = Config.DefaultMode };
        }
        catch (Exception e)
        {
            Logger.LogWarning("[Z00fMod] state.json unreadable ({Err}), using defaults", e.Message);
            _state = new Z00fState { Mode = Config.DefaultMode };
        }
        if (!Modes.ContainsKey(_state.Mode)) _state.Mode = "1v1";
    }

    private void SaveState() =>
        File.WriteAllText(StatePath, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true }));

    internal string Prefix => $" {ChatColors.Green}{Config.ChatPrefix}{ChatColors.Default} ";

    internal static string Colorize(string s) => s
        .Replace("{default}", $"{ChatColors.Default}")
        .Replace("{green}", $"{ChatColors.Green}")
        .Replace("{gold}", $"{ChatColors.Gold}")
        .Replace("{red}", $"{ChatColors.Red}")
        .Replace("{blue}", $"{ChatColors.Blue}")
        .Replace("{lime}", $"{ChatColors.Lime}")
        .Replace("{grey}", $"{ChatColors.Grey}")
        .Replace("{purple}", $"{ChatColors.Purple}");

    internal void Say(CCSPlayerController? p, string msg)
    {
        if (p is { IsValid: true }) p.PrintToChat(Prefix + Colorize(msg));
        else Server.PrintToConsole("[z00f] " + System.Text.RegularExpressions.Regex.Replace(msg, "\\{(default|green|gold|red|blue|lime|grey|purple)\\}", ""));
    }

    internal void SayAll(string msg)
    {
        try { Server.PrintToChatAll(Prefix + Colorize(msg)); }
        catch (NativeException) { /* no map loaded yet */ }
    }

    internal static IEnumerable<CCSPlayerController> Humans()
    {
        try
        {
            return Utilities.GetPlayers().Where(p => p is { IsValid: true, IsBot: false, IsHLTV: false } && p.Connected == PlayerConnectedState.Connected).ToList();
        }
        catch (NativeException) { return Array.Empty<CCSPlayerController>(); } // globals not initialized (no map yet)
    }

    internal static CCSGameRules? GameRules() =>
        Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;

    internal static bool InWarmup() => GameRules()?.WarmupPeriod ?? false;

    internal List<string> InstalledMaps()
    {
        var dir = Path.Combine(CsgoDir, "maps");
        if (!Directory.Exists(dir)) return new();
        return Directory.GetFiles(dir, "*.vpk")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => n != null && System.Text.RegularExpressions.Regex.IsMatch(n, "^(de|cs|ar|dm|aim|fy|awp)_") && !n.EndsWith("_vanity"))
            .Select(n => n!)
            .OrderBy(n => n)
            .ToList();
    }

    // ---------- meta commands ----------

    [ConsoleCommand("css_z00f", "List Z00fMod commands")]
    public void CmdHelp(CCSPlayerController? player, CommandInfo info)
    {
        Say(player, "{gold}Easiest:{default} press {gold}F twice{default} or type {gold}!m{default} — every command below is in that menu (W/S move, E select, A back)");
        Say(player, "{gold}Everyone:{default} !stats !rank [dm|match] !top [dm|dm week|1v1|2v2..] !ladder <1v1..> !history !level !achievements !badges !season !seasons !web !discord !motd");
        Say(player, "{gold}Start here:{default} !menu  ·  {gold}Play:{default} !queue !leave !signup !bracket !rtv !nominate <map> !wvote");
        Say(player, "{gold}Misc:{default} !hud (toggle) !report <name> <reason> !links");
        if (player == null || AdminManager.PlayerHasPermissions(player, "@css/root"))
        {
            Say(player, "{gold}Admin:{default} !mode <1v1..6v6|skirmish|ffa|gungame|hsonly|awp|retake> !bot add|remove|kick|fill !autobots on|off !bighead on|off !rr !warmup !endwarmup !swap !scramble");
            Say(player, "{gold}Admin:{default} !changemap <name> !maps !mapvote !ws <id> !wsadd <name> <id> !wreset !advert !zreload");
            Say(player, "{gold}Tournament:{default} !tcreate <name> !tstart !tnext !twin <name> !tcancel !unloadmatch");
            Say(player, "{gold}Moderation:{default} !kick !ban <name> <min|0> [reason] !unban !bans !mute <name> [min] !unmute !reports !rclose <id> !seasonend confirm !rankreset <name> confirm");
            Say(player, "{gold}Player tools:{default} !slay !slap !freeze !godmode !noclip !respawn !give !bring !gag … (targets @all @t @ct) · @msg = admin chat · {gold}!adminhelp{default} for all");
        }
    }

    [ConsoleCommand("css_zreload", "Reload Z00fMod config")]
    [RequiresPermissions("@css/root")]
    public void CmdReload(CCSPlayerController? player, CommandInfo info)
    {
        Config.Reload();
        RecomputeRanked();
        StartDiscordAdvert();
        StartWebExport();
        Say(player, "Config reloaded.");
    }
}
