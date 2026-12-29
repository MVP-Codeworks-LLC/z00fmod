using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Utils;

namespace Z00fMod;

/// <summary>
/// Extra admin commands: player control (slay, slap, freeze, noclip, god, teleport, hp, give, strip,
/// respawn, team), chat-only gag, match control (pause, end round, extend), admin chat ("@msg"),
/// centre announcements, and a player list. Every command is @css/root, logged through LogAdmin,
/// respects CSS immunity, and is mirrored in the F-F menu (Panel.cs). Names avoid MatchZy's
/// (css_god, css_pause, css_unpause, css_team, css_asay, css_restart, css_map).
/// </summary>
public partial class Z00fMod
{
    private readonly Dictionary<ulong, DateTime> _gags = new();
    private readonly HashSet<ulong> _god = new();
    private readonly HashSet<ulong> _godEnded = new(); // died in god mode: restore damage on next spawn
    private readonly Dictionary<ulong, CounterStrikeSharp.API.Modules.Timers.Timer> _unfreeze = new();

    /// <summary>Weapons !give accepts (GiveNamedItem with an arbitrary classname can spawn any entity).</summary>
    internal static readonly string[] GiveableWeapons =
    {
        "ak47", "m4a1", "m4a1_silencer", "awp", "ssg08", "aug", "sg556", "famas", "galilar", "scar20", "g3sg1",
        "mp9", "mac10", "mp7", "mp5sd", "ump45", "p90", "bizon", "nova", "xm1014", "mag7", "sawedoff", "m249", "negev",
        "deagle", "glock", "usp_silencer", "hkp2000", "p250", "fiveseven", "tec9", "cz75a", "elite", "revolver",
        "knife", "taser", "hegrenade", "flashbang", "smokegrenade", "molotov", "incgrenade", "decoy",
        "item_kevlar", "item_assaultsuit", "item_defuser",
    };

    internal static readonly string[] AnnouncePresets =
    {
        "Match starts in 1 minute",
        "Please keep it friendly",
        "Teams are being balanced",
        "Server restarts after this map",
        "Join our Discord: discord.gg/beansworld",
    };

    // ---------------- targeting ----------------

    /// <summary>
    /// One or more players for an admin command: @all @t @ct @alive @dead @bots @humans @me, or one
    /// player by #userid / SteamID64 / partial name. Drops anyone the admin may not target (immunity).
    /// </summary>
    private List<CCSPlayerController> FindTargets(CCSPlayerController? admin, string q)
    {
        var all = Utilities.GetPlayers().Where(p => p is { IsValid: true, IsHLTV: false }
            && p.Connected == PlayerConnectedState.Connected).ToList();
        List<CCSPlayerController> hits = q.ToLowerInvariant() switch
        {
            "@all" => all,
            "@t" => all.Where(p => p.Team == CsTeam.Terrorist).ToList(),
            "@ct" => all.Where(p => p.Team == CsTeam.CounterTerrorist).ToList(),
            "@alive" => all.Where(p => p.PawnIsAlive).ToList(),
            "@dead" => all.Where(p => !p.PawnIsAlive && p.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist).ToList(),
            "@bots" => all.Where(p => p.IsBot).ToList(),
            "@humans" => all.Where(p => !p.IsBot).ToList(),
            "@me" => admin is { IsValid: true } ? new() { admin } : new(),
            _ => FindTarget(admin, q) is { } one ? new() { one } : new(),
        };
        if (q.StartsWith('@') && hits.Count == 0) Say(admin, $"Nobody matches {q}.");
        var allowed = hits.Where(t => admin == null || t == admin || t.IsBot || AdminManager.CanPlayerTarget(admin, t)).ToList();
        if (allowed.Count < hits.Count) Say(admin, $"{hits.Count - allowed.Count} player(s) skipped: higher immunity.");
        return allowed;
    }

    private static string Who(List<CCSPlayerController> ts) =>
        ts.Count == 1 ? ts[0].PlayerName : $"{ts.Count} players";

    /// <summary>Shared shape: usage check, resolve targets, act on each live pawn, log + announce once.</summary>
    private void OnTargets(CCSPlayerController? admin, CommandInfo info, string usage, string verb,
        Action<CCSPlayerController, CCSPlayerPawn> act, bool needsAlive = true, string reason = "",
        Func<CCSPlayerController, bool>? where = null)
    {
        if (info.ArgCount < 2) { Say(admin, "Usage: " + usage); return; }
        var ts = FindTargets(admin, info.GetArg(1));
        var done = new List<CCSPlayerController>();
        foreach (var t in ts)
        {
            var pawn = t.PlayerPawn.Value;
            if (needsAlive && (pawn is not { IsValid: true } || !t.PawnIsAlive)) continue;
            if (where != null && !where(t)) continue;
            act(t, pawn!);
            done.Add(t);
        }
        if (done.Count == 0) { if (ts.Count > 0) Say(admin, needsAlive ? "No living target." : "Nobody to act on."); return; }
        LogAdmin(admin, verb, Who(done), reason);
        SayAll($"{{red}}ADMIN{{default}} {admin?.PlayerName ?? "Console"} {verb} {{gold}}{Who(done)}{{default}}{(reason.Length > 0 ? $": {reason}" : "")}");
    }

    private static void SetHealth(CCSPlayerPawn pawn, int hp)
    {
        if (hp > pawn.MaxHealth) { pawn.MaxHealth = hp; Utilities.SetStateChanged(pawn, "CBaseEntity", "m_iMaxHealth"); }
        pawn.Health = hp;
        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_iHealth");
    }

    // ---------------- player control ----------------

    [ConsoleCommand("css_slay", "!slay <target> — kill")]
    [RequiresPermissions("@css/root")]
    public void CmdSlay(CCSPlayerController? a, CommandInfo i) =>
        OnTargets(a, i, "!slay <name|#id|@all|@t|@ct…>", "slayed", (t, _) => t.CommitSuicide(false, true));

    [ConsoleCommand("css_slap", "!slap <target> [damage] — knock about, optional damage")]
    [RequiresPermissions("@css/root")]
    public void CmdSlap(CCSPlayerController? a, CommandInfo i)
    {
        var dmg = i.ArgCount > 2 && int.TryParse(i.GetArg(2), out var d) ? Math.Clamp(d, 0, 500) : 0;
        OnTargets(a, i, "!slap <target> [damage]", dmg > 0 ? $"slapped ({dmg} dmg)" : "slapped", (t, pawn) =>
        {
            var v = pawn.AbsVelocity;
            pawn.Teleport(null, null, new Vector(v.X + Random.Shared.Next(-300, 301), v.Y + Random.Shared.Next(-300, 301), v.Z + Random.Shared.Next(200, 351)));
            if (dmg <= 0) return;
            if (pawn.Health - dmg <= 0) t.CommitSuicide(false, true); else SetHealth(pawn, pawn.Health - dmg);
        });
    }

    [ConsoleCommand("css_freeze", "!freeze <target> [seconds] — stop movement (0 = until !unfreeze)")]
    [RequiresPermissions("@css/root")]
    public void CmdFreeze(CCSPlayerController? a, CommandInfo i)
    {
        var secs = i.ArgCount > 2 && int.TryParse(i.GetArg(2), out var s) ? Math.Clamp(s, 0, 600) : 10;
        OnTargets(a, i, "!freeze <target> [seconds, 0 = until unfrozen]", secs > 0 ? $"froze ({secs}s)" : "froze", (t, pawn) =>
        {
            SetMove(pawn, MoveType_t.MOVETYPE_OBSOLETE);
            if (_unfreeze.Remove(t.SteamID, out var old)) old.Kill();
            if (secs <= 0) return;
            var sid = t.SteamID;
            _unfreeze[sid] = AddTimer(secs, () =>
            {
                _unfreeze.Remove(sid);
                if (t.IsValid && t.PlayerPawn.Value is { IsValid: true } pw && pw.MoveType == MoveType_t.MOVETYPE_OBSOLETE)
                    SetMove(pw, MoveType_t.MOVETYPE_WALK);
            });
        });
    }

    [ConsoleCommand("css_unfreeze", "!unfreeze <target>")]
    [RequiresPermissions("@css/root")]
    public void CmdUnfreeze(CCSPlayerController? a, CommandInfo i) =>
        OnTargets(a, i, "!unfreeze <target>", "unfroze", (t, pawn) =>
        {
            if (_unfreeze.Remove(t.SteamID, out var old)) old.Kill();
            SetMove(pawn, MoveType_t.MOVETYPE_WALK);
        });

    [ConsoleCommand("css_noclip", "!noclip [target] — toggle fly-through-walls")]
    [RequiresPermissions("@css/root")]
    public void CmdNoclip(CCSPlayerController? a, CommandInfo i)
    {
        if (i.ArgCount < 2 && a is { IsValid: true }) { a.ExecuteClientCommandFromServer("css_noclip @me"); return; }
        OnTargets(a, i, "!noclip <target>", "toggled noclip for", (_, pawn) =>
            SetMove(pawn, pawn.MoveType == MoveType_t.MOVETYPE_NOCLIP ? MoveType_t.MOVETYPE_WALK : MoveType_t.MOVETYPE_NOCLIP));
    }

    [ConsoleCommand("css_godmode", "!godmode <target> — toggle no damage (until death or map change)")]
    [RequiresPermissions("@css/root")]
    public void CmdGodmode(CCSPlayerController? a, CommandInfo i) =>
        OnTargets(a, i, "!godmode <target>", "toggled god mode for", (t, pawn) =>
        {
            var on = _god.Add(t.SteamID);
            if (!on) _god.Remove(t.SteamID);
            pawn.TakesDamage = !on;
            Say(t, on ? "{gold}God mode ON{default} (no damage)" : "God mode off.");
        });

    [ConsoleCommand("css_respawn", "!respawn <target> — bring a dead player back")]
    [RequiresPermissions("@css/root")]
    public void CmdRespawn(CCSPlayerController? a, CommandInfo i) =>
        OnTargets(a, i, "!respawn <target>", "respawned", (t, _) => t.Respawn(), needsAlive: false,
            where: t => !t.PawnIsAlive && t.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist);

    [ConsoleCommand("css_hp", "!hp <target> <health>")]
    [RequiresPermissions("@css/root")]
    public void CmdHp(CCSPlayerController? a, CommandInfo i)
    {
        if (i.ArgCount < 3 || !int.TryParse(i.GetArg(2), out var hp) || hp < 1 || hp > 10000) { Say(a, "Usage: !hp <target> <1-10000>"); return; }
        OnTargets(a, i, "!hp <target> <health>", $"set HP to {hp} for", (_, pawn) => SetHealth(pawn, hp));
    }

    [ConsoleCommand("css_give", "!give <target> <weapon> — e.g. !give @all awp")]
    [RequiresPermissions("@css/root")]
    public void CmdGive(CCSPlayerController? a, CommandInfo i)
    {
        var w = i.ArgCount > 2 ? i.GetArg(2).ToLowerInvariant().Replace("weapon_", "") : "";
        if (!GiveableWeapons.Contains(w)) { Say(a, $"Usage: !give <target> <weapon>. Weapons: {string.Join(" ", GiveableWeapons)}"); return; }
        var cls = w.StartsWith("item_") ? w : "weapon_" + w;
        OnTargets(a, i, "!give <target> <weapon>", $"gave {w} to", (t, _) => t.GiveNamedItem(cls));
    }

    [ConsoleCommand("css_strip", "!strip <target> — remove all weapons but the knife")]
    [RequiresPermissions("@css/root")]
    public void CmdStrip(CCSPlayerController? a, CommandInfo i) =>
        OnTargets(a, i, "!strip <target>", "stripped the weapons of", (t, _) => { t.RemoveWeapons(); t.GiveNamedItem("weapon_knife"); });

    [ConsoleCommand("css_bring", "!bring <target> — teleport them to you")]
    [RequiresPermissions("@css/root")]
    public void CmdBring(CCSPlayerController? a, CommandInfo i)
    {
        if (a?.PlayerPawn.Value is not { IsValid: true } me || !a.PawnIsAlive) { Say(a, "You need to be alive in game to bring someone."); return; }
        var o = me.AbsOrigin!; var n = 0;
        OnTargets(a, i, "!bring <target>", "brought", (t, pawn) =>
        {
            if (t == a) return;
            n++; var ang = n * 0.9; // spread out in a ring so players don't stack
            pawn.Teleport(new Vector(o.X + (float)(48 * Math.Cos(ang)), o.Y + (float)(48 * Math.Sin(ang)), o.Z + 4), me.AbsRotation, new Vector(0, 0, 0));
        });
    }

    [ConsoleCommand("css_goto", "!goto <player> — teleport to them")]
    [RequiresPermissions("@css/root")]
    public void CmdGoto(CCSPlayerController? a, CommandInfo i)
    {
        if (a?.PlayerPawn.Value is not { IsValid: true } me || !a.PawnIsAlive) { Say(a, "You need to be alive in game to teleport."); return; }
        if (i.ArgCount < 2) { Say(a, "Usage: !goto <player>"); return; }
        var t = FindTarget(a, i.GetArg(1));
        if (t?.PlayerPawn.Value is not { IsValid: true } tp || !t.PawnIsAlive) { if (t != null) Say(a, $"{t.PlayerName} is not alive."); return; }
        var o = tp.AbsOrigin!;
        me.Teleport(new Vector(o.X + 48, o.Y, o.Z + 4), tp.AbsRotation, new Vector(0, 0, 0));
        LogAdmin(a, "teleported to", t.PlayerName, "");
    }

    [ConsoleCommand("css_setteam", "!setteam <target> <t|ct|spec>")]
    [RequiresPermissions("@css/root")]
    public void CmdSetTeam(CCSPlayerController? a, CommandInfo i)
    {
        CsTeam? team = (i.ArgCount > 2 ? i.GetArg(2).ToLowerInvariant() : "") switch
        {
            "t" or "terrorist" or "terrorists" => CsTeam.Terrorist,
            "ct" or "cts" or "counter" => CsTeam.CounterTerrorist,
            "spec" or "spectator" or "s" => CsTeam.Spectator,
            _ => null,
        };
        if (team == null) { Say(a, "Usage: !setteam <target> <t|ct|spec>"); return; }
        OnTargets(a, i, "!setteam <target> <t|ct|spec>", $"moved to {team switch { CsTeam.Terrorist => "T", CsTeam.CounterTerrorist => "CT", _ => "spectators" }}:",
            (t, _) => t.ChangeTeam(team.Value), needsAlive: false);
    }

    // ---------------- chat ----------------

    [ConsoleCommand("css_gag", "!gag <target> [minutes] [reason] — block text chat only")]
    [RequiresPermissions("@css/root")]
    public void CmdGag(CCSPlayerController? a, CommandInfo i)
    {
        var mins = i.ArgCount > 2 && int.TryParse(i.GetArg(2), out var m) ? Math.Max(1, m) : 30;
        var reason = Rest(i, i.ArgCount > 2 && int.TryParse(i.GetArg(2), out _) ? 3 : 2);
        OnTargets(a, i, "!gag <target> [minutes, default 30] [reason]", $"gagged ({mins} min)",
            (t, _) => SetPenalty("gag", t, mins, reason, a), needsAlive: false, reason: reason, where: t => !t.IsBot);
    }

    [ConsoleCommand("css_ungag", "!ungag <target>")]
    [RequiresPermissions("@css/root")]
    public void CmdUngag(CCSPlayerController? a, CommandInfo i) =>
        OnTargets(a, i, "!ungag <target>", "ungagged", (t, _) => ClearPenalty("gag", t.SteamID), needsAlive: false, where: t => !t.IsBot);

    internal bool IsGagged(CCSPlayerController p)
    {
        if (!_gags.TryGetValue(p.SteamID, out var until)) return false;
        if (until > DateTime.UtcNow) return true;
        ClearPenalty("gag", p.SteamID);
        return false;
    }

    /// <summary>
    /// "@message" in chat: an admin's goes to every admin; anyone else's goes to the admins online
    /// (and back to the sender). Returns true when the message was handled here.
    /// </summary>
    internal bool AdminChat(CCSPlayerController p, string msg)
    {
        if (msg.Length < 2 || msg[0] != '@') return false;
        var text = msg[1..].Trim();
        if (text.Length == 0) return false;
        var fromAdmin = IsAdmin(p);
        var line = $" {ChatColors.Red}[{(fromAdmin ? "ADMINS" : "TO ADMINS")}]{ChatColors.Default} {p.PlayerName}: {text}";
        var admins = Humans().Where(IsAdmin).ToList();
        foreach (var r in admins) r.PrintToChat(line);
        if (!fromAdmin)
        {
            p.PrintToChat(admins.Count > 0 ? line : Prefix + "No admin is online. Use !report <name> <reason> and it will be seen later.");
        }
        Server.PrintToConsole($"[admin-chat] {p.PlayerName}: {text}");
        return true;
    }

    [ConsoleCommand("css_announce", "!announce <message> — centre-screen + chat message to everyone")]
    [RequiresPermissions("@css/root")]
    public void CmdAnnounce(CCSPlayerController? a, CommandInfo i)
    {
        var text = Rest(i, 1);
        if (text.Length == 0) { Say(a, "Usage: !announce <message>"); return; }
        foreach (var p in Humans()) p.PrintToCenterAlert(text);
        SayAll($"{{red}}ANNOUNCEMENT{{default}} {text}");
        LogAdmin(a, "announced", "everyone", text);
    }

    // ---------------- match control ----------------

    [ConsoleCommand("css_pausegame", "!pausegame — freeze the match at the next freeze time")]
    [RequiresPermissions("@css/root")]
    public void CmdPauseGame(CCSPlayerController? p, CommandInfo i) { AdminRun(p, "mp_pause_match", "match paused"); LogAdmin(p, "paused", "the match", ""); }

    [ConsoleCommand("css_unpausegame", "!unpausegame")]
    [RequiresPermissions("@css/root")]
    public void CmdUnpauseGame(CCSPlayerController? p, CommandInfo i) { AdminRun(p, "mp_unpause_match", "match unpaused"); LogAdmin(p, "unpaused", "the match", ""); }

    [ConsoleCommand("css_endround", "!endround [t|ct|draw] — end the current round now")]
    [RequiresPermissions("@css/root")]
    public void CmdEndRound(CCSPlayerController? a, CommandInfo i)
    {
        var (reason, label) = (i.ArgCount > 1 ? i.GetArg(1).ToLowerInvariant() : "draw") switch
        {
            "t" => (RoundEndReason.TerroristsWin, "Terrorists win"),
            "ct" => (RoundEndReason.CTsWin, "Counter-Terrorists win"),
            _ => (RoundEndReason.RoundDraw, "draw"),
        };
        var rules = GameRules();
        if (rules == null) { Say(a, "No round is running."); return; }
        rules.TerminateRound(3f, reason);
        SayAll($"{{red}}ADMIN{{default}} {a?.PlayerName ?? "Console"}: round ended ({label})");
        LogAdmin(a, "ended the round", label, "");
    }

    [ConsoleCommand("css_extend", "!extend <minutes> — add time to the map (negative to shorten)")]
    [RequiresPermissions("@css/root")]
    public void CmdExtend(CCSPlayerController? a, CommandInfo i)
    {
        if (i.ArgCount < 2 || !int.TryParse(i.GetArg(1), out var mins) || mins == 0 || Math.Abs(mins) > 120) { Say(a, "Usage: !extend <minutes, -120..120>"); return; }
        var now = ConVar.Find("mp_timelimit")?.GetPrimitiveValue<float>() ?? 0f;
        if (now <= 0) { Say(a, "This map has no time limit (mp_timelimit 0)."); return; }
        var next = Math.Max(1f, now + mins);
        Server.ExecuteCommand($"mp_timelimit {next}");
        SayAll($"{{red}}ADMIN{{default}} {a?.PlayerName ?? "Console"}: map time {(mins > 0 ? "extended" : "shortened")} by {Math.Abs(mins)} min ({next:0} total)");
        LogAdmin(a, $"changed map time by {mins} min", "the map", "");
    }

    // ---------------- info ----------------

    [ConsoleCommand("css_who", "!who — players with #userid, SteamID, team and status (admins)")]
    [RequiresPermissions("@css/root")]
    public void CmdWho(CCSPlayerController? a, CommandInfo i)
    {
        foreach (var p in Utilities.GetPlayers().Where(p => p is { IsValid: true, IsHLTV: false }).OrderBy(p => p.Team))
        {
            var flags = string.Join(" ", new[]
            {
                p.IsBot ? "bot" : null, IsAdmin(p) ? "admin" : null, IsMuted(p) ? "muted" : null, IsGagged(p) ? "gagged" : null,
                _god.Contains(p.SteamID) ? "god" : null, p.PawnIsAlive ? null : "dead",
            }.Where(f => f != null));
            var team = p.Team switch { CsTeam.Terrorist => "T", CsTeam.CounterTerrorist => "CT", CsTeam.Spectator => "SPEC", _ => "-" };
            Say(a, $"#{p.UserId} {{gold}}{p.PlayerName}{{default}} {team}{(p.IsBot ? "" : $" {p.SteamID}")}{(flags.Length > 0 ? $" {{grey}}({flags}){{default}}" : "")}");
        }
    }

    [ConsoleCommand("css_adminhelp", "List admin commands")]
    [RequiresPermissions("@css/root")]
    public void CmdAdminHelp(CCSPlayerController? a, CommandInfo i)
    {
        Say(a, "{gold}Targets:{default} name, #userid, SteamID64, @all @t @ct @alive @dead @bots @humans @me");
        Say(a, "{gold}Players:{default} !slay !slap [dmg] !freeze [s] !unfreeze !noclip !godmode !respawn !hp !give !strip !bring !goto !setteam");
        Say(a, "{gold}Moderation:{default} !kick !ban !unban !bans !mute !unmute !gag !ungag !mutes !reports !rankreset");
        Say(a, "{gold}Match:{default} !pausegame !unpausegame !endround [t|ct|draw] !extend <min> !rr !swap !scramble !warmup !endwarmup !mode !cm");
        Say(a, "{gold}Fun:{default} !bighead on|off|reset|status|<max size> (deathmatch modes + retake)");
        Say(a, "{gold}Talk:{default} @message (admin chat) · !announce <text> · {gold}Info:{default} !who · menu: F twice → ADMIN");
    }

    // ---------------- lifecycle ----------------

    /// <summary>God mode lasts until death; a new life starts normal.</summary>
    [GameEventHandler]
    public HookResult OnPlayerDeathAdminTools(EventPlayerDeath ev, GameEventInfo info)
    {
        if (ev.Userid is { IsValid: true } p && _god.Remove(p.SteamID)) _godEnded.Add(p.SteamID);
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerSpawnAdminTools(EventPlayerSpawn ev, GameEventInfo info)
    {
        if (ev.Userid is { IsValid: true } p && _godEnded.Remove(p.SteamID) && p.PlayerPawn.Value is { IsValid: true } pawn)
            Server.NextFrame(() => { if (pawn.IsValid) pawn.TakesDamage = true; });
        return HookResult.Continue;
    }

    private void ClearAdminToolState()
    {
        _god.Clear();
        _godEnded.Clear();
        foreach (var t in _unfreeze.Values) t.Kill();
        _unfreeze.Clear();
    }
}
