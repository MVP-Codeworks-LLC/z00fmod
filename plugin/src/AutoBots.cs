using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace Z00fMod;

/// <summary>
/// Keeps the bot count right for the current mode using the engine's fill mode
/// (bot_quota_mode fill: bots + humans = quota, bots leave as humans join).
/// Match modes: bots only as warmup sparring partners until enough humans are on, never in a live/loaded match.
/// DM modes: fill to the mode's target. Empty server: no bots.
/// </summary>
public partial class Z00fMod
{
    private bool _autoBotsPaused; // set by manual !bot use, cleared on map change
    private int _lastBotQuota = -1;

    private void StartAutoBots()
    {
        AddTimer(5f, ApplyAutoBots, TimerFlags.REPEAT);
    }

    internal int DesiredBotQuota()
    {
        var humans = Humans().Count(p => p.Team != CsTeam.Spectator); // spectators don't need opponents
        if (humans == 0 || _loaded != null) return 0;
        var m = CurrentMode;
        var fill = Config.BotFill.GetValueOrDefault(m.Name, m.Kind == ModeKind.Match ? m.TeamSize * 2 : 0);
        if (fill <= 0) return 0;
        if (m.Kind == ModeKind.Match)
        {
            // only warmup sparring; once enough humans are here (or MatchZy goes live) the bots leave
            if (!InWarmup() || humans >= m.TeamSize * 2) return 0;
            return fill;
        }
        return fill;
    }

    private void ApplyAutoBots()
    {
        if (!Config.AutoBots || _autoBotsPaused) return;
        try
        {
            var want = DesiredBotQuota();
            var cur = ConVar.Find("bot_quota")?.GetPrimitiveValue<int>() ?? -1;
            var mode = ConVar.Find("bot_quota_mode")?.StringValue ?? "";
            if (cur == want && (want == 0 || mode == "fill") && _lastBotQuota == want) return;
            if (want == 0)
            {
                Server.ExecuteCommand("bot_quota 0");
                KickBotsKeepGotv();
            }
            else
            {
                Server.ExecuteCommand($"bot_difficulty {Config.BotDifficulty}; bot_join_team any; bot_quota_mode fill; bot_quota {want}");
            }
            if (_lastBotQuota != want && want > 0 && _lastBotQuota >= 0)
                Logger.LogInformation("[Z00fMod] auto bots: quota {Q} for {Mode}", want, _state.Mode);
            _lastBotQuota = want;
        }
        catch (Exception e) { Logger.LogWarning("[Z00fMod] auto bots: {Err}", e.Message); }
    }

    // react quickly instead of waiting for the 5s tick
    [GameEventHandler]
    public HookResult OnConnectAutoBots(EventPlayerConnectFull ev, GameEventInfo info)
    {
        if (ev.Userid is { IsBot: false }) AddTimer(1f, ApplyAutoBots);
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnDisconnectAutoBots(EventPlayerDisconnect ev, GameEventInfo info)
    {
        if (ev.Userid is { IsBot: false }) AddTimer(1f, ApplyAutoBots);
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnTeamAutoBots(EventPlayerTeam ev, GameEventInfo info)
    {
        if (ev.Userid is { IsBot: false }) AddTimer(0.5f, ApplyAutoBots);
        return HookResult.Continue;
    }

    /// <summary>
    /// Never use bot_kick: in CS2 it also kicks the GOTV client, which kills MatchZy demo recording
    /// until the next map load. Kick real bots one by one instead.
    /// </summary>
    internal static void KickBotsKeepGotv()
    {
        foreach (var b in Utilities.GetPlayers().Where(p => p is { IsValid: true, IsBot: true, IsHLTV: false }))
            Server.ExecuteCommand($"kickid {b.UserId}");
    }

    /// <summary>Called by the manual !bot command.</summary>
    private void PauseAutoBots(CCSPlayerController? player)
    {
        if (!Config.AutoBots || _autoBotsPaused) return;
        _autoBotsPaused = true;
        Say(player, "Auto bots paused until the next map ({gold}!autobots on{default} to resume).");
    }

    [ConsoleCommand("css_autobots", "Auto bots: on | off | status")]
    [RequiresPermissions("@css/root")]
    public void CmdAutoBots(CCSPlayerController? player, CommandInfo info)
    {
        var arg = info.ArgCount > 1 ? info.GetArg(1).ToLowerInvariant() : "status";
        switch (arg)
        {
            case "on":
                Config.AutoBots = true; _autoBotsPaused = false; _lastBotQuota = -1;
                SaveConfigToDisk(); ApplyAutoBots();
                Say(player, $"Auto bots {{green}}on{{default}} — target for {_state.Mode}: {DesiredBotQuota()} players.");
                break;
            case "off":
                Config.AutoBots = false; SaveConfigToDisk();
                Say(player, "Auto bots {red}off{default}. Bots stay as they are; use !bot to manage them.");
                break;
            default:
                var bots = Utilities.GetPlayers().Count(p => p is { IsValid: true, IsBot: true, IsHLTV: false });
                Say(player, $"Auto bots: {(Config.AutoBots ? _autoBotsPaused ? "{gold}paused" : "{green}on" : "{red}off")}{{default}} · mode {_state.Mode} · " +
                            $"target {DesiredBotQuota()} players · {Humans().Count(p => p.Team != CsTeam.Spectator)} humans playing, " +
                            $"{Humans().Count(p => p.Team == CsTeam.Spectator)} spectating, {bots} bots · warmup {InWarmup()} · match loaded {_loaded != null}");
                Say(player, "Per-mode targets: " + string.Join(", ", Modes.Keys.Select(k => $"{k} {Config.BotFill.GetValueOrDefault(k)}")));
                break;
        }
    }
}
