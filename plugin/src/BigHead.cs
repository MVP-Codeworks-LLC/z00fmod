using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Utils;

namespace Z00fMod;

/// <summary>
/// Big heads: every kill grows your head, every death shrinks it. Uses the game's own networked head size
/// (CCSPlayerPawn.m_flBigHeadScale, from Valve's Big Head mutator), so players download nothing.
/// An admin switch on top of the deathmatch modes and retakes; match modes and surf never have it.
/// Sizes are per player per map. The switch survives map changes and restarts (state.json).
/// </summary>
public partial class Z00fMod
{
    private const float NormalHead = 1f;
    private const float BigHeadCeiling = 4f; // hard limit for !bighead <max>, whatever the config says
    private readonly Dictionary<int, float> _headScale = new(); // by slot, so bots (SteamID 0) each have their own

    private static bool BigHeadAllowed(ModeDef m) =>
        m.Kind is ModeKind.Ffa or ModeKind.GunGame or ModeKind.Fun or ModeKind.External;
    private bool BigHeadOn => _state.BigHead && BigHeadAllowed(CurrentMode);
    private float BigHeadMax => Math.Clamp(_state.BigHeadMax ?? Config.BigHeadMax, NormalHead, BigHeadCeiling);
    private float BigHeadMin => Math.Clamp(Config.BigHeadMin, 0.3f, NormalHead);

    private static string X(float scale) => scale.ToString("0.0#", CultureInfo.InvariantCulture) + "x";

    private float HeadScaleOf(CCSPlayerController p) =>
        BigHeadOn ? Math.Clamp(_headScale.GetValueOrDefault(p.Slot, NormalHead), BigHeadMin, BigHeadMax) : NormalHead;

    private void ApplyHead(CCSPlayerController p)
    {
        if (p is not { IsValid: true, IsHLTV: false } || p.PlayerPawn.Value is not { IsValid: true } pawn) return;
        pawn.BigHeadScale = HeadScaleOf(p);
        Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_flBigHeadScale");
    }

    private void ApplyAllHeads()
    {
        foreach (var p in Utilities.GetPlayers()) ApplyHead(p);
    }

    private void ChangeHead(CCSPlayerController p, float delta)
    {
        _headScale[p.Slot] = Math.Clamp(HeadScaleOf(p) + delta, BigHeadMin, BigHeadMax);
        ApplyHead(p);
    }

    private void SetBigHead(bool on)
    {
        _state.BigHead = on;
        SaveState();
        _headScale.Clear();
        ApplyAllHeads();
    }

    /// <summary>Called when the mode changes: a mode that doesn't allow big heads turns the switch off.</summary>
    private void BigHeadOnModeChange()
    {
        if (!_state.BigHead || BigHeadAllowed(CurrentMode)) return;
        SetBigHead(false);
        SayAll($"Big heads are off: not available in {{gold}}{CurrentMode.Name}{{default}}.");
    }

    private void AnnounceBigHead() =>
        SayAll($"{{gold}}BIG HEADS are ON!{{default}} Every kill grows your head (up to {X(BigHeadMax)}), every death shrinks it.");

    [GameEventHandler]
    public HookResult OnPlayerDeathBigHead(EventPlayerDeath ev, GameEventInfo info)
    {
        if (!BigHeadOn || InWarmup() || ev.Userid is not { IsValid: true } victim) return HookResult.Continue;
        ChangeHead(victim, -Config.BigHeadPerDeath);
        // deathmatch modes are everyone-for-themselves; in retakes a team kill earns nothing
        if (ev.Attacker is { IsValid: true, IsHLTV: false } killer && killer != victim && (IsDmBase || killer.Team != victim.Team))
            ChangeHead(killer, Config.BigHeadPerKill);
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerSpawnBigHead(EventPlayerSpawn ev, GameEventInfo info)
    {
        if (!BigHeadOn || ev.Userid is not { IsValid: true } p) return HookResult.Continue;
        var slot = p.Slot;
        Server.NextFrame(() => { if (BigHeadOn && Utilities.GetPlayerFromSlot(slot) is { } pl) ApplyHead(pl); });
        return HookResult.Continue;
    }

    [ConsoleCommand("css_bighead", "!bighead on | off | reset | status | <max size, 1.5-4>")]
    [RequiresPermissions("@css/root")]
    public void CmdBigHead(CCSPlayerController? a, CommandInfo i)
    {
        var arg = i.ArgCount > 1 ? i.GetArg(1).Trim().ToLowerInvariant() : "status";
        var sized = float.TryParse(arg.TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out var max);
        if (sized && !(max >= 1.5f && max <= BigHeadCeiling)) { Say(a, "The biggest head can be 1.5 to 4 (times normal)."); return; }

        if ((sized || arg == "on") && !BigHeadAllowed(CurrentMode))
        {
            Say(a, $"{{red}}Big heads don't run in {CurrentMode.Name}.{{default}} Use ffa, gungame, hsonly, awp or retake.");
            return;
        }
        if (sized)
        {
            _state.BigHeadMax = max;
            if (_state.BigHead) { SaveState(); ApplyAllHeads(); } else SetBigHead(true);
            AnnounceBigHead();
            LogAdmin(a, "set big heads to", X(max), "");
            return;
        }
        switch (arg)
        {
            case "on":
                if (BigHeadOn) { Say(a, "Big heads are already on."); return; }
                SetBigHead(true);
                AnnounceBigHead();
                LogAdmin(a, "turned on", "big heads", "");
                break;
            case "off":
                if (!_state.BigHead) { Say(a, "Big heads are already off."); return; }
                SetBigHead(false);
                SayAll("Big heads are off.");
                LogAdmin(a, "turned off", "big heads", "");
                break;
            case "reset":
                _headScale.Clear();
                ApplyAllHeads();
                SayAll("All heads are back to normal size.");
                LogAdmin(a, "reset", "head sizes", "");
                break;
            case "status":
                Say(a, $"Big heads: {{gold}}{(BigHeadOn ? "ON" : "OFF")}{{default}} · {X(BigHeadMin)} to {X(BigHeadMax)} · +{Config.BigHeadPerKill.ToString(CultureInfo.InvariantCulture)} per kill, -{Config.BigHeadPerDeath.ToString(CultureInfo.InvariantCulture)} per death");
                foreach (var p in Utilities.GetPlayers().Where(p => p is { IsValid: true, IsHLTV: false } && p.PlayerPawn.Value is { IsValid: true })
                             .OrderByDescending(HeadScaleOf))
                    Say(a, $"  {p.PlayerName}: {X(HeadScaleOf(p))} (in game {X(p.PlayerPawn.Value!.BigHeadScale)})");
                break;
            default:
                Say(a, "Usage: !bighead on | off | reset | status | <max size, 1.5-4>");
                break;
        }
    }

    private PanelPage BigHeadPage() => Page($"Big heads (now {(BigHeadOn ? "ON" : "OFF")})", new[]
    {
        Do("Turn on", "css_bighead on"),
        Do("Turn off", "css_bighead off"),
        Do("Reset everyone's head", "css_bighead reset"),
        Sub("Biggest head…", () => Page($"Biggest head (now {X(BigHeadMax)})", new[] { "2", "2.5", "3", "4" }.Select(s => Do($"{s}x", $"css_bighead {s}")))),
    });
}
