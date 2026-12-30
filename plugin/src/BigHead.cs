using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory;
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
    private const float BigHeadCeiling = 10f; // hard limit for !bighead <max>, whatever the config says
    private readonly Dictionary<int, float> _headScale = new(); // by slot, so bots (SteamID 0) each have their own

    private static bool BigHeadAllowed(ModeDef m) =>
        m.Kind is ModeKind.Ffa or ModeKind.GunGame or ModeKind.Fun or ModeKind.External;
    private bool BigHeadOn => _state.BigHead && BigHeadAllowed(CurrentMode);
    private float BigHeadMax => Math.Clamp(_state.BigHeadMax ?? Config.BigHeadMax, NormalHead, BigHeadCeiling);
    private float BigHeadMin => Math.Clamp(Config.BigHeadMin, 0.3f, NormalHead);

    private static string X(float scale) => scale.ToString("0.0#", CultureInfo.InvariantCulture) + "x";

    private float HeadScaleOf(CCSPlayerController p) =>
        BigHeadOn ? Math.Clamp(_headScale.GetValueOrDefault(p.Slot, NormalHead), BigHeadMin, BigHeadMax) : NormalHead;

    private const int BigHeadMutator = 1; // bit 0 of CCSGameRules.m_nActiveMutators
    private CCSGameRulesProxy? _rulesProxy; // found once per map: ApplyHeads runs every tick

    /// <summary>
    /// Two things are needed. Players' games only draw head sizes while the game's Big Head mode flag is on,
    /// so keep it on. And the server puts every head back to 1 while it runs the entities' think, each tick,
    /// so write our sizes right after that, before the tick is sent. Everyone's size is written, not only
    /// changed ones, so the game's own sizing never shows. Off: clear the flag, the game resets the sizes.
    /// </summary>
    private void ApplyHeads()
    {
        if (!BigHeadOn) { if (_mutatorSet) SetMutator(false); return; }
        SetMutator(true);
        foreach (var p in Utilities.GetPlayers())
        {
            if (p is not { IsValid: true, IsHLTV: false } || p.PlayerPawn.Value is not { IsValid: true } pawn) continue;
            var scale = HeadScaleOf(p);
            if (pawn.BigHeadScale == scale) continue;
            pawn.BigHeadScale = scale;
            Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_flBigHeadScale");
        }
    }

    private bool _mutatorSet; // we turned the flag on, so we turn it off

    private void SetMutator(bool on)
    {
        if (_rulesProxy is not { IsValid: true })
            _rulesProxy = Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault();
        if (_rulesProxy?.GameRules is not { } rules) return;
        _mutatorSet = on;
        var flags = on ? rules.ActiveMutators | BigHeadMutator : rules.ActiveMutators & ~BigHeadMutator;
        if (flags == rules.ActiveMutators) return;
        rules.ActiveMutators = flags;
        // game rules are not an entity: the change is reported through their owner (same as CounterStrikeSharp PR #1478)
        NativeAPI.SchemaNetworkStateChanged(rules.__m_pChainEntity.Handle,
            (uint)Schema.GetSchemaOffset("CCSGameRules", "m_nActiveMutators"), uint.MaxValue, uint.MaxValue);
    }

    private void BigHeadOnMapStart()
    {
        _headScale.Clear();
        _rulesProxy = null;
        _mutatorSet = false;
    }

    private void ChangeHead(CCSPlayerController p, float delta) =>
        _headScale[p.Slot] = Math.Clamp(HeadScaleOf(p) + delta, BigHeadMin, BigHeadMax);

    private void SetBigHead(bool on)
    {
        _state.BigHead = on;
        SaveState();
        _headScale.Clear();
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

    [ConsoleCommand("css_bighead", "!bighead on | off | reset | status | <max size, 1.5-10>")]
    [RequiresPermissions("@css/root")]
    public void CmdBigHead(CCSPlayerController? a, CommandInfo i)
    {
        var arg = i.ArgCount > 1 ? i.GetArg(1).Trim().ToLowerInvariant() : "status";
        var sized = float.TryParse(arg.TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out var max);
        if (sized && !(max >= 1.5f && max <= BigHeadCeiling)) { Say(a, "The biggest head can be 1.5 to 10 (times normal)."); return; }

        if ((sized || arg == "on") && !BigHeadAllowed(CurrentMode))
        {
            Say(a, $"{{red}}Big heads don't run in {CurrentMode.Name}.{{default}} Use ffa, gungame, hsonly, awp or retake.");
            return;
        }
        if (sized)
        {
            _state.BigHeadMax = max;
            if (_state.BigHead) SaveState(); else SetBigHead(true);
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
                SayAll("All heads are back to normal size.");
                LogAdmin(a, "reset", "head sizes", "");
                break;
            case "status":
                Say(a, $"Big heads: {{gold}}{(BigHeadOn ? "ON" : "OFF")}{{default}} · {X(BigHeadMin)} to {X(BigHeadMax)} · +{Config.BigHeadPerKill.ToString(CultureInfo.InvariantCulture)} per kill, -{Config.BigHeadPerDeath.ToString(CultureInfo.InvariantCulture)} per death · game mode flag {((GameRules()?.ActiveMutators ?? 0) & BigHeadMutator)}");
                foreach (var p in Utilities.GetPlayers().Where(p => p is { IsValid: true, IsHLTV: false } && p.PlayerPawn.Value is { IsValid: true })
                             .OrderByDescending(HeadScaleOf))
                    Say(a, $"  {p.PlayerName}: {X(HeadScaleOf(p))} (in game {X(p.PlayerPawn.Value!.BigHeadScale)})");
                break;
            default:
                Say(a, "Usage: !bighead on | off | reset | status | <max size, 1.5-10>");
                break;
        }
    }

    private PanelPage BigHeadPage() => Page($"Big heads (now {(BigHeadOn ? "ON" : "OFF")})", new[]
    {
        Do("Turn on", "css_bighead on"),
        Do("Turn off", "css_bighead off"),
        Do("Reset everyone's head", "css_bighead reset"),
        Sub("Biggest head…", () => Page($"Biggest head (now {X(BigHeadMax)})", new[] { "2", "3", "4", "6", "10" }.Select(s => Do($"{s}x", $"css_bighead {s}")))),
    });
}
