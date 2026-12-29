using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace Z00fMod;

public enum ModeKind { Match, Ffa, GunGame, Fun, External, Surf }

/// <param name="Preset">Fun modes: weapon preset forced on every spawn (key in Config.WeaponPresets).</param>
/// <param name="Plugin">CSS plugin(s) (paths under counterstrikesharp/, ';'-separated, loaded in order) that run only in this mode.</param>
public record ModeDef(string Name, int GameType, int GameMode, int TeamSize, ModeKind Kind,
    string Desc, string? Preset = null, string? Plugin = null);

public partial class Z00fMod
{
    internal static readonly Dictionary<string, ModeDef> Modes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1v1"] = new("1v1", 0, 2, 1, ModeKind.Match, "1v1 tournament (wingman rules)"),
        ["2v2"] = new("2v2", 0, 2, 2, ModeKind.Match, "2v2 (wingman rules)"),
        ["3v3"] = new("3v3", 0, 1, 3, ModeKind.Match, "3v3 (competitive rules)"),
        ["4v4"] = new("4v4", 0, 1, 4, ModeKind.Match, "4v4 (competitive rules)"),
        ["5v5"] = new("5v5", 0, 1, 5, ModeKind.Match, "5v5 (competitive rules)"),
        ["6v6"] = new("6v6", 0, 1, 6, ModeKind.Match, "6v6 (competitive rules)"),
        ["skirmish"] = new("skirmish", 0, 1, 5, ModeKind.Match, "ranked 5v5 skirmish (scrim, competitive rules, counts for ELO)"),
        ["ffa"] = new("ffa", 1, 2, 0, ModeKind.Ffa, "ranked free-for-all deathmatch"),
        ["gungame"] = new("gungame", 1, 2, 0, ModeKind.GunGame, "gun game: each kill upgrades your weapon, knife kill wins"),
        ["hsonly"] = new("hsonly", 1, 2, 0, ModeKind.Fun, "headshot-only deathmatch (aim training)"),
        ["awp"] = new("awp", 1, 2, 0, ModeKind.Fun, "AWP-only deathmatch", Preset: "AWP only"),
        ["surf"] = new("surf", 0, 0, 0, ModeKind.Surf, "surf: ramps, air-strafing and SharpTimer times, no bots",
            Plugin: "plugins/disabled/cs2-tags/cs2-tags.dll;plugins/disabled/SharpTimer/SharpTimer.dll"),
        ["retake"] = new("retake", 0, 0, 0, ModeKind.External, "retakes: CTs retake a planted site, auto-balanced", Plugin: "plugins/disabled/RetakesPlugin/RetakesPlugin.dll"),
    };

    /// <summary>Stock CS2 values for every movement cvar surf changes (from `help <cvar>` on this build).</summary>
    private static readonly Dictionary<string, string> MovementDefaults = new()
    {
        ["sv_airaccelerate"] = "12", ["sv_accelerate"] = "5.5", ["sv_friction"] = "5.2", ["sv_maxvelocity"] = "3500",
        ["sv_staminamax"] = "80", ["sv_staminajumpcost"] = "0.08", ["sv_staminalandcost"] = "0.05", ["sv_staminarecoveryrate"] = "60",
        ["sv_enablebunnyhopping"] = "0", ["sv_autobunnyhopping"] = "0", ["sv_falldamage_scale"] = "1",
        ["sv_timebetweenducks"] = "0.4", ["sv_ladder_scale_speed"] = "0.78", ["sv_jump_impulse"] = "301.993378",
        ["sv_accelerate_use_weapon_speed"] = "1", ["sv_air_max_wishspeed"] = "30", ["sv_gravity"] = "800", ["sv_wateraccelerate"] = "10",
        ["sv_jump_precision_enable"] = "1", ["sv_legacy_jump"] = "0", ["sv_subtick_movement_view_angles"] = "1",
    };

    /// <summary>Surf movement: SharpTimer's recommended surf values (its MapExecs/surf_.cfg, movement part only).</summary>
    private static readonly Dictionary<string, string> SurfMovement = new()
    {
        ["sv_airaccelerate"] = "150", ["sv_accelerate"] = "6.5", ["sv_friction"] = "5.2", ["sv_maxvelocity"] = "9876",
        ["sv_staminamax"] = "80", ["sv_staminajumpcost"] = "0", ["sv_staminalandcost"] = "0", ["sv_staminarecoveryrate"] = "60",
        ["sv_enablebunnyhopping"] = "1", ["sv_autobunnyhopping"] = "1", ["sv_falldamage_scale"] = "0",
        ["sv_timebetweenducks"] = "0.4", ["sv_ladder_scale_speed"] = "0.78", ["sv_jump_impulse"] = "301.993378",
        ["sv_accelerate_use_weapon_speed"] = "0", ["sv_air_max_wishspeed"] = "30", ["sv_gravity"] = "800", ["sv_wateraccelerate"] = "10",
        ["sv_jump_precision_enable"] = "0", ["sv_legacy_jump"] = "1", ["sv_subtick_movement_view_angles"] = "0",
    };

    internal ModeDef CurrentMode => Modes[_state.Mode];
    /// <summary>Ranked deathmatch only (DM points ladder).</summary>
    internal bool IsFfa => CurrentMode.Kind == ModeKind.Ffa;
    /// <summary>Any respawning deathmatch-based mode (DM map pool, weapon votes, end-of-match map vote).</summary>
    internal bool IsDmBase => CurrentMode.Kind is ModeKind.Ffa or ModeKind.GunGame or ModeKind.Fun;
    internal bool IsMatchMode => CurrentMode.Kind == ModeKind.Match;
    internal bool IsSurf => CurrentMode.Kind == ModeKind.Surf;

    private string ModeCfgDir => Path.Combine(CsgoDir, "cfg", "z00f");

    /// <summary>Create cfg/z00f/mode_*.cfg once so admins can tweak them without rebuilding.</summary>
    private void WriteDefaultModeConfigs()
    {
        Directory.CreateDirectory(ModeCfgDir);
        // exec'd before every mode cfg so surf's movement settings don't leak into other modes
        var movePath = Path.Combine(ModeCfgDir, "movement_default.cfg");
        if (!File.Exists(movePath))
            File.WriteAllLines(movePath, new[] { "// Z00fMod: stock CS2 movement, exec'd before every mode cfg (surf overrides it)" }
                .Concat(MovementDefaults.Select(kv => $"{kv.Key} {kv.Value}")));
        foreach (var m in Modes.Values)
        {
            var path = Path.Combine(ModeCfgDir, $"mode_{m.Name}.cfg");
            if (File.Exists(path)) continue;
            var lines = m.Kind == ModeKind.External
                ? new[] { $"// Z00fMod: {m.Name} — settings come from {m.Plugin}" }
                : m.Kind == ModeKind.Surf
                ? new[] { $"// Z00fMod: {m.Name} — {m.Desc}. Damage, timer and zones: SharpTimer (cfg/SharpTimer/config.cfg)" }
                    .Concat(SurfMovement.Select(kv => $"{kv.Key} {kv.Value}")).Concat(new[]
                {
                    "mp_teammates_are_enemies 0",
                    "mp_friendlyfire 0",
                    "mp_respawn_on_death_ct 1",
                    "mp_respawn_on_death_t 1",
                    "mp_randomspawn 0",
                    "mp_respawn_immunitytime 0",
                    "mp_freezetime 0",
                    "mp_warmuptime 0",
                    "mp_do_warmup_period 0",
                    "mp_roundtime 30",                    // one 30-minute round per map...
                    "mp_maxrounds 1",                     // ...then the match ends and the plugin runs a map vote
                    "mp_timelimit 30",
                    "mp_match_restart_delay 40",
                    "mp_endmatch_votenextmap 0",
                    "mp_buy_anywhere 0",                  // SharpTimer removes damage: guns are pointless
                    "mp_buytime 0",
                    "mp_startmoney 0",
                    "mp_maxmoney 0",
                    "mp_weapons_allow_map_placed 0",
                    "mp_autoteambalance 0",
                    "mp_limitteams 0",
                    "mp_damage_headshot_only 0",
                    "bot_quota 0",
                }).ToArray()
                : m.Kind != ModeKind.Match
                ? new[]
                {
                    $"// Z00fMod: {m.Name} — {m.Desc}",
                    "mp_teammates_are_enemies 1",
                    "mp_respawn_on_death_ct 1",
                    "mp_respawn_on_death_t 1",
                    "mp_randomspawn 1",
                    "mp_respawn_immunitytime 2",
                    "mp_timelimit 10",
                    "mp_warmuptime 15",
                    "mp_match_restart_delay 40",          // room for the plugin's end-of-map vote
                    "mp_endmatch_votenextmap 0",          // the plugin runs the map vote
                    // weapon-restricted modes: no buying, no map weapons (the plugin hands out guns)
                    $"mp_buytime {(m.Kind == ModeKind.GunGame || m.Preset != null ? 0 : 15)}",
                    $"mp_maxmoney {(m.Kind == ModeKind.GunGame || m.Preset != null ? 0 : 16000)}",
                    $"mp_weapons_allow_map_placed {(m.Kind == ModeKind.GunGame || m.Preset != null ? 0 : 1)}",
                    "mp_autoteambalance 0",
                    "mp_limitteams 0",
                    $"mp_damage_headshot_only {(m.Name == "hsonly" ? 1 : 0)}",
                }
                : new[]
                {
                    $"// Z00fMod: {m.Name} ({(m.GameMode == 2 ? "wingman" : "competitive")} rules, match flow by MatchZy)",
                    "mp_teammates_are_enemies 0",
                    "mp_respawn_on_death_ct 0",
                    "mp_respawn_on_death_t 0",
                    "mp_randomspawn 0",
                    "mp_autoteambalance 0",
                    "mp_limitteams 0",
                    $"matchzy_minimum_ready_required {m.TeamSize * 2}",
                    "mp_damage_headshot_only 0",
                    "mp_buytime 20",
                    "mp_maxmoney 16000",
                    "mp_weapons_allow_map_placed 1",
                };
            File.WriteAllLines(path, lines);
        }
    }

    /// <summary>
    /// Settings that hold in every mode. server.cfg alone is not enough: the game-mode defaults, MatchZy's
    /// configs and our mode cfgs run after it, and they left mp_drop_knife_enable back at 0.
    /// </summary>
    private void ApplyServerDefaults()
    {
        if (Config.DropKnife) Server.ExecuteCommand("mp_drop_knife_enable 1");
    }

    [GameEventHandler]
    public HookResult OnRoundStartDefaults(EventRoundStart ev, GameEventInfo info)
    {
        ApplyServerDefaults(); // MatchZy runs live.cfg/knife.cfg when a match goes live
        return HookResult.Continue;
    }

    /// <summary>Runs a few seconds after every map start.</summary>
    private void ApplyModeOnMapStart()
    {
        var m = CurrentMode;
        var gt = ConVar.Find("game_type")?.GetPrimitiveValue<int>() ?? -1;
        var gm = ConVar.Find("game_mode")?.GetPrimitiveValue<int>() ?? -1;

        SyncPluginsForMode(m);

        if (gt != m.GameType || gm != m.GameMode)
        {
            // Game mode only applies on map load: switch once, we'll land back here.
            var map = PickMapForMode(m, Server.MapName);
            Logger.LogInformation("[Z00fMod] game_type/mode {Gt}/{Gm} != {Mode}; changing to {Map}", gt, gm, m.Name, map);
            Server.ExecuteCommand($"game_type {m.GameType}; game_mode {m.GameMode}");
            LoadMap(map);
            return;
        }
        Server.ExecuteCommand($"exec z00f/movement_default.cfg; exec z00f/mode_{m.Name}.cfg");
        ApplyServerDefaults();
        if (BigHeadOn) AnnounceBigHead();
        // MatchZy execs MatchZy/config.cfg + config_override.cfg after our 3s timer and resets
        // per-mode values (e.g. matchzy_minimum_ready_required back to 2). Re-apply once it's done.
        if (m.Kind == ModeKind.Match)
            AddTimer(12.0f, () => { if (_state.Mode == m.Name) { Server.ExecuteCommand($"exec z00f/mode_{m.Name}.cfg"); ApplyServerDefaults(); } });
    }

    /// <summary>MatchZy only in match modes; each external mode's plugin only while that mode is active.</summary>
    private static string[] PluginPaths(ModeDef m) =>
        m.Plugin?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? Array.Empty<string>();

    /// <summary>Plugins of this mode that are loaded right now (tracked here: CSS has no cheap "is loaded" query).</summary>
    private readonly HashSet<string> _modePluginsLoaded = new(StringComparer.OrdinalIgnoreCase);

    private void SyncPluginsForMode(ModeDef m)
    {
        SetMatchZyLoaded(m.Kind == ModeKind.Match);
        var mine = PluginPaths(m);
        // unload in reverse load order (dependents before the plugins they use)
        foreach (var path in Modes.Values.Where(x => x != m).SelectMany(PluginPaths).Except(mine).Distinct().Reverse())
        {
            Server.ExecuteCommand($"css_plugins unload {Path.GetFileNameWithoutExtension(path)}");
            _modePluginsLoaded.Remove(path);
        }
        foreach (var path in mine)
        {
            if (_modePluginsLoaded.Contains(path)) continue; // reloading SharpTimer mid-map drops its zones
            Server.ExecuteCommand($"css_plugins load {path}");
            _modePluginsLoaded.Add(path);
        }
    }

    private bool ExternalPluginInstalled(ModeDef m) =>
        PluginPaths(m).All(p => File.Exists(Path.Combine(CsgoDir, "addons", "counterstrikesharp", p)));

    /// <summary>In surf, SharpTimer owns !top !rank !hud !mode (timer leaderboards, timer HUD, movement styles).</summary>
    internal bool SurfTimerOwnsCommand(CCSPlayerController? player) => IsSurf && player != null;

    private void SetMatchZyLoaded(bool loaded)
    {
        // Harmless if it is already in the requested state (CSS just logs it).
        Server.ExecuteCommand(loaded ? "css_plugins load plugins/MatchZy/MatchZy.dll" : "css_plugins unload MatchZy");
    }

    private string PickMapForMode(ModeDef m, string current)
    {
        // arms-race maps have no bomb sites: only keep them for FFA
        if (m.Name == "retake")
        {
            var rm = RetakeMaps();
            return rm.Contains(current) ? current : rm.FirstOrDefault(Config.MapPool.Contains) ?? rm.FirstOrDefault() ?? "de_inferno";
        }
        var onSurfMap = current.StartsWith("surf_", StringComparison.OrdinalIgnoreCase);
        if (m.Kind == ModeKind.Surf)
            return onSurfMap ? current : Config.SurfMapPool.FirstOrDefault() ?? current;
        if (onSurfMap) // surf maps have no sites or spawns worth fighting on
            return (m.Kind is ModeKind.Ffa or ModeKind.GunGame or ModeKind.Fun ? Config.DmMapPool : Config.MapPool)
                .FirstOrDefault(InstalledMaps().Contains) ?? "de_inferno";
        if (m.Kind is ModeKind.Match or ModeKind.External && current.StartsWith("ar_"))
            return Config.MapPool.FirstOrDefault(InstalledMaps().Contains) ?? "de_inferno";
        return current;
    }

    [ConsoleCommand("css_mode", "Switch server mode: 1v1 2v2 3v3 4v4 5v5 6v6 skirmish ffa gungame hsonly awp surf retake")]
    // permission checked by hand: in surf, players' !mode belongs to SharpTimer and must not get a "no permission" reply
    public void CmdMode(CCSPlayerController? player, CommandInfo info)
    {
        if (player != null && !AdminManager.PlayerHasPermissions(player, "@css/root"))
        {
            if (!IsSurf) Say(player, "{red}You need admin to change the server mode.{default}");
            return;
        }
        var arg = info.ArgCount > 1 ? info.GetArg(1).Trim().ToLowerInvariant() : "";
        if (arg is "dm" or "deathmatch") arg = "ffa";
        // SharpTimer's !mode (standard/85t/...) shares the name: only answer to our own mode names in surf
        if (IsSurf && player != null && !Modes.ContainsKey(arg)) return;
        if (!Modes.TryGetValue(arg, out var m))
        {
            Say(player, $"Current mode: {{gold}}{_state.Mode}{{default}} — {CurrentMode.Desc}");
            foreach (var d in Modes.Values) Say(player, $"  {{gold}}!mode {d.Name}{{default}} — {d.Desc}");
            return;
        }
        if (!ExternalPluginInstalled(m))
        {
            Say(player, $"{{red}}{m.Name} needs {m.Plugin}{{default}}, which isn't installed yet.");
            return;
        }
        _state.Mode = m.Name;
        SaveState();
        BigHeadOnModeChange();
        _weaponPreset = null;
        SayAll($"Switching to {{gold}}{m.Name}{{default}} mode...");
        _ggLevels.Clear();
        SyncPluginsForMode(m);
        PostDiscord($"🔁 Server switched to **{m.Name}** — {m.Desc}");
        var map = PickMapForMode(m, Server.MapName);
        AddTimer(2.0f, () => { Server.ExecuteCommand($"game_type {m.GameType}; game_mode {m.GameMode}"); LoadMap(map); });
    }

    // ---------------- Bots ----------------

    [ConsoleCommand("css_bot", "Bots: add [t|ct], remove, kick, fill <n>")]
    [RequiresPermissions("@css/root")]
    public void CmdBot(CCSPlayerController? player, CommandInfo info)
    {
        var sub = info.ArgCount > 1 ? info.GetArg(1).ToLowerInvariant() : "";
        var arg = info.ArgCount > 2 ? info.GetArg(2).ToLowerInvariant() : "";
        switch (sub)
        {
            case "add":
                PauseAutoBots(player);
                Server.ExecuteCommand("bot_quota_mode normal");
                Server.ExecuteCommand(arg switch { "t" => "bot_add_t", "ct" => "bot_add_ct", _ => "bot_add" });
                Say(player, $"Bot added{(arg is "t" or "ct" ? " to " + arg.ToUpper() : "")}.");
                break;
            case "remove":
                PauseAutoBots(player);
                var bot = Utilities.GetPlayers().LastOrDefault(p => p is { IsValid: true, IsBot: true, IsHLTV: false });
                if (bot == null) { Say(player, "No bots to remove."); return; }
                var left = Utilities.GetPlayers().Count(p => p is { IsValid: true, IsBot: true, IsHLTV: false }) - 1;
                Server.ExecuteCommand($"bot_quota_mode normal; bot_quota {Math.Max(0, left)}"); // fill mode would re-add it
                Server.ExecuteCommand($"kickid {bot.UserId}");
                Say(player, $"Removed bot {bot.PlayerName}.");
                break;
            case "kick":
                PauseAutoBots(player);
                Server.ExecuteCommand("bot_quota 0");
                KickBotsKeepGotv();
                Say(player, "All bots kicked.");
                break;
            case "fill":
                PauseAutoBots(player);
                if (!int.TryParse(arg, out var n) || n < 1 || n > 20) { Say(player, "Usage: !bot fill <1-20> (total players, bots fill the gaps)"); return; }
                Server.ExecuteCommand($"bot_quota_mode fill; bot_quota {n}");
                Say(player, $"Bots will fill the server up to {n} players.");
                break;
            default:
                Say(player, "Usage: !bot add [t|ct] | !bot remove | !bot kick | !bot fill <n>");
                break;
        }
    }

    // ---------------- Round commands ----------------

    private void AdminRun(CCSPlayerController? player, string cmd, string announce)
    {
        Server.ExecuteCommand(cmd);
        SayAll($"{{red}}ADMIN{{default}} {(player?.PlayerName ?? "Console")}: {announce}");
    }

    [ConsoleCommand("css_rr", "Restart the round/game")]
    [RequiresPermissions("@css/root")]
    public void CmdRr(CCSPlayerController? p, CommandInfo i) => AdminRun(p, "mp_restartgame 1", "restarting game");

    [ConsoleCommand("css_warmup", "Start warmup")]
    [RequiresPermissions("@css/root")]
    public void CmdWarmup(CCSPlayerController? p, CommandInfo i) => AdminRun(p, "mp_warmup_start", "warmup started");

    [ConsoleCommand("css_endwarmup", "End warmup")]
    [RequiresPermissions("@css/root")]
    public void CmdEndWarmup(CCSPlayerController? p, CommandInfo i) => AdminRun(p, "mp_warmup_end", "warmup ended");

    [ConsoleCommand("css_swap", "Swap teams")]
    [RequiresPermissions("@css/root")]
    public void CmdSwap(CCSPlayerController? p, CommandInfo i) => AdminRun(p, "mp_swapteams", "teams swapped");

    [ConsoleCommand("css_scramble", "Scramble teams")]
    [RequiresPermissions("@css/root")]
    public void CmdScramble(CCSPlayerController? p, CommandInfo i) => AdminRun(p, "mp_scrambleteams", "teams scrambled");
}
