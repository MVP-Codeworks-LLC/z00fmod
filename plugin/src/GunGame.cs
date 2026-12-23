using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;

namespace Z00fMod;

/// <summary>Gun game on top of deathmatch: every kill moves you one weapon up the ladder; a kill on the last level wins the map.</summary>
public partial class Z00fMod
{
    private readonly Dictionary<ulong, int> _ggLevels = new();
    private bool _ggWon;

    private bool IsGunGame => CurrentMode.Kind == ModeKind.GunGame;

    private int GgLevel(CCSPlayerController p) => _ggLevels.GetValueOrDefault(p.SteamID == 0 ? (ulong)p.Slot : p.SteamID);
    private void SetGgLevel(CCSPlayerController p, int lvl) => _ggLevels[p.SteamID == 0 ? (ulong)p.Slot : p.SteamID] = lvl;

    private void GiveGunGameWeapon(CCSPlayerController p)
    {
        var ladder = Config.GunGameLadder;
        if (ladder.Count == 0) return;
        var lvl = Math.Min(GgLevel(p), ladder.Count - 1);
        p.RemoveWeapons();
        p.GiveNamedItem("weapon_knife");
        if (ladder[lvl] != "weapon_knife") p.GiveNamedItem(ladder[lvl]);
    }

    [GameEventHandler]
    public HookResult OnPlayerSpawnGunGame(EventPlayerSpawn ev, GameEventInfo info)
    {
        if (!IsGunGame || ev.Userid is not { IsValid: true, IsHLTV: false } p) return HookResult.Continue;
        var slot = p.Slot;
        AddTimer(0.25f, () =>
        {
            var pl = Utilities.GetPlayerFromSlot(slot);
            if (pl is { IsValid: true, PawnIsAlive: true }) GiveGunGameWeapon(pl);
        });
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerDeathGunGame(EventPlayerDeath ev, GameEventInfo info)
    {
        if (!IsGunGame || _ggWon || InWarmup()) return HookResult.Continue;
        var killer = ev.Attacker;
        var victim = ev.Userid;
        if (killer is not { IsValid: true } || victim is not { IsValid: true } || killer == victim) return HookResult.Continue;

        var ladder = Config.GunGameLadder;
        var next = GgLevel(killer) + 1;
        if (next >= ladder.Count)
        {
            _ggWon = true;
            SayAll($"{{gold}}🏆 {killer.PlayerName} wins Gun Game!{{default}}");
            PostDiscord($"🏆 **{killer.PlayerName}** won Gun Game on {Server.MapName}");
            if (!killer.IsBot) { GrantXp(killer, Config.XpGunGameWin, "Gun Game win"); Unlock(killer, "gungame"); }
            AddTimer(3f, () => StartMapVote("gun game over"));
            return HookResult.Continue;
        }
        SetGgLevel(killer, next);
        if (next == ladder.Count - 1) SayAll($"{{red}}{killer.PlayerName}{{default}} is on the {{gold}}knife level{{default}}!");
        else killer.PrintToChat(Prefix + $"Level {next + 1}/{ladder.Count}: {ladder[next].Replace("weapon_", "")}");

        // knife kills on someone demote them one level (classic gun game humiliation)
        if ((ev.Weapon.Contains("knife") || ev.Weapon.Contains("bayonet")) && GgLevel(victim) > 0) SetGgLevel(victim, GgLevel(victim) - 1);

        // swap weapons after the death event finishes, not inside it
        var ks = killer.Slot;
        Server.NextFrame(() =>
        {
            var k = Utilities.GetPlayerFromSlot(ks);
            if (k is { IsValid: true, PawnIsAlive: true }) GiveGunGameWeapon(k);
        });
        return HookResult.Continue;
    }
}
