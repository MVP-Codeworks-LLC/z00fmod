using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Timers;

namespace Z00fMod;

public partial class Z00fMod
{
    private CounterStrikeSharp.API.Modules.Timers.Timer? _discordTimer;

    // ---------------- MOTD ----------------

    [GameEventHandler]
    public HookResult OnPlayerConnectFull(EventPlayerConnectFull ev, GameEventInfo info)
    {
        var p = ev.Userid;
        if (p is not { IsValid: true, IsBot: false } || !Config.MotdEnabled) return HookResult.Continue;
        var slot = p.Slot; var sid = p.SteamID;
        AddTimer(Config.MotdDelaySeconds, () =>
        {
            var pl = Utilities.GetPlayerFromSlot(slot);
            if (pl is { IsValid: true } && pl.SteamID == sid) ShowMotd(pl);
        });
        EnsurePlayerRow(p);
        return HookResult.Continue;
    }

    private void ShowMotd(CCSPlayerController p)
    {
        foreach (var line in Config.MotdLines)
            Say(p, line
                .Replace("{player}", p.PlayerName)
                .Replace("{mode}", _state.Mode)
                .Replace("{map}", Server.MapName)
                .Replace("{url}", Config.DiscordUrl));
        if (!string.IsNullOrWhiteSpace(Config.MotdCenterHtml) && !PanelOpen(p))
            p.PrintToCenterHtml(Config.MotdCenterHtml.Replace("{player}", p.PlayerName), 8);
    }

    [ConsoleCommand("css_motd", "Show the message of the day")]
    public void CmdMotd(CCSPlayerController? player, CommandInfo info)
    {
        if (player is { IsValid: true }) ShowMotd(player);
        else foreach (var l in Config.MotdLines) Server.PrintToConsole(l);
    }

    // ---------------- Discord ----------------

    [ConsoleCommand("css_web", "Link to the web leaderboard")]
    [ConsoleCommand("css_leaderboard", "Link to the web leaderboard")]
    public void CmdWeb(CCSPlayerController? player, CommandInfo info) =>
        Say(player, $"Leaderboards, tiers & tournaments: {{gold}}{Config.WebUrl}{{default}}");

    [ConsoleCommand("css_discord", "Show the BeansWorld Discord link")]
    public void CmdDiscord(CCSPlayerController? player, CommandInfo info) =>
        Say(player, Config.DiscordAdvertText.Replace("{url}", Config.DiscordUrl));

    private void StartDiscordAdvert()
    {
        _discordTimer?.Kill();
        _discordTimer = null;
        StartAdverts();
        // The Discord link is part of the advert rotation; only run the standalone advert when rotation is off.
        if (Config.AdvertsEnabled || Config.DiscordAdvertSeconds < 30) return;
        _discordTimer = AddTimer(Config.DiscordAdvertSeconds,
            () => { if (Humans().Any()) SayAll(Config.DiscordAdvertText.Replace("{url}", Config.DiscordUrl)); },
            TimerFlags.REPEAT | TimerFlags.STOP_ON_MAPCHANGE);
    }
}
