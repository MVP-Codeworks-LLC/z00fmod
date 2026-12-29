using System.Net;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.UserMessages;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace Z00fMod;

/// <summary>One line of the on-screen menu: runs an action, or opens a sub-page built when it is opened.</summary>
internal record PanelItem(string Label, Action<CCSPlayerController>? Run = null, Func<PanelPage>? Open = null, bool KeepOpen = false);

internal class PanelPage
{
    public required string Title;
    public required List<PanelItem> Items;
    public int Cursor;
}

internal class PanelSession
{
    public readonly Stack<PanelPage> Pages = new();
    public ulong LastButtons;
    public DateTime LastInput = DateTime.UtcNow;
    public MoveType_t? PrevMove;
    public string? Html; // rebuilt only when the page or cursor changes
}

/// <summary>
/// Keyboard-driven centre-screen menu, so nobody has to type commands:
/// W/S move, E (or D) select, A back, R close. Opens with !m / !menu, a key bound to css_menu,
/// or a double tap of the inspect key (F). The player stands still while it is open.
/// Every entry runs the existing chat command, so permissions and logging stay in one place.
/// </summary>
public partial class Z00fMod
{
    private readonly Dictionary<int, PanelSession> _panels = new();
    private readonly Dictionary<int, (ulong Last, DateTime LastInspect)> _openKeys = new();
    private const int PanelRows = 5;

    private void StartPanels()
    {
        RegisterListener<Listeners.OnTick>(OnPanelTick);
        HookCenterTextForPanels();
        RegisterListener<Listeners.OnMapStart>(_ => { _panels.Clear(); _openKeys.Clear(); });
        RegisterListener<Listeners.OnClientDisconnect>(slot => { _panels.Remove(slot); _openKeys.Remove(slot); });
    }

    // ---------------- engine ----------------

    private void OpenPanel(CCSPlayerController p, PanelPage root)
    {
        var s = new PanelSession { LastButtons = (ulong)p.Buttons };
        s.Pages.Push(root);
        ClosePanel(p);
        _panels[p.Slot] = s;
        s.Html = PanelHtml(s);
        p.PrintToCenterHtml(s.Html, 1);
    }

    private void ClosePanel(CCSPlayerController p)
    {
        if (!_panels.Remove(p.Slot, out var s)) return;
        Unfreeze(p, s);
        p.PrintToCenterHtml(" ", 1);
    }

    private void OnPanelTick()
    {
        foreach (var p in Humans())
        {
            var buttons = (ulong)p.Buttons;
            if (!_panels.TryGetValue(p.Slot, out var s))
            {
                WatchOpenKey(p, buttons);
                continue;
            }
            var pressed = buttons & ~s.LastButtons;
            s.LastButtons = buttons;
            Freeze(p, s);

            var page = s.Pages.Peek();
            var n = page.Items.Count;
            var dirty = false;
            if (Has(pressed, PlayerButtons.Forward) && n > 0) { page.Cursor = (page.Cursor - 1 + n) % n; dirty = true; }
            else if (Has(pressed, PlayerButtons.Back) && n > 0) { page.Cursor = (page.Cursor + 1) % n; dirty = true; }
            else if (Has(pressed, PlayerButtons.Moveleft))
            {
                if (s.Pages.Count > 1) { s.Pages.Pop(); dirty = true; } else { ClosePanel(p); continue; }
            }
            else if (Has(pressed, PlayerButtons.Reload)) { ClosePanel(p); continue; }
            else if ((Has(pressed, PlayerButtons.Use) || Has(pressed, PlayerButtons.Moveright)) && n > 0)
            {
                if (!Choose(p, s, page.Items[page.Cursor])) continue; // closed
                dirty = true;
            }

            if (dirty) s.LastInput = DateTime.UtcNow;
            else if ((DateTime.UtcNow - s.LastInput).TotalSeconds > Config.MenuIdleCloseSeconds) { ClosePanel(p); continue; }

            // Repaint every tick, like CounterStrikeSharp's own centre menus. A gap between prints lets the
            // panel fade and pop back in (the white flash), and lets warmup/respawn text take its place.
            if (dirty || s.Html == null) s.Html = PanelHtml(s);
            p.PrintToCenterHtml(s.Html, 1);
        }
    }

    private static bool Has(ulong pressed, PlayerButtons b) => (pressed & (ulong)b) != 0;

    /// <summary>Double-tap of the inspect key (F) opens the menu.</summary>
    private void WatchOpenKey(CCSPlayerController p, ulong buttons)
    {
        if (!Config.MenuOpenOnDoubleInspect) return;
        var (last, lastInspect) = _openKeys.GetValueOrDefault(p.Slot);
        var pressed = buttons & ~last;
        var now = DateTime.UtcNow;
        if (Has(pressed, PlayerButtons.Inspect))
        {
            if ((now - lastInspect).TotalSeconds < 0.4) { _openKeys[p.Slot] = (buttons, DateTime.MinValue); OpenPanel(p, RootPage(p)); return; }
            lastInspect = now;
        }
        _openKeys[p.Slot] = (buttons, lastInspect);
    }

    /// <summary>Returns false when the menu was closed.</summary>
    private bool Choose(CCSPlayerController p, PanelSession s, PanelItem item)
    {
        if (item.Open != null)
        {
            var next = item.Open();
            if (next.Items.Count == 0) next.Items.Add(new PanelItem("(nothing here)", KeepOpen: true));
            s.Pages.Push(next);
            return true;
        }
        if (!item.KeepOpen) ClosePanel(p);
        item.Run?.Invoke(p);
        return item.KeepOpen;
    }

    /// <summary>True while the player has the menu open: other centre-screen prints must leave it alone.</summary>
    internal bool PanelOpen(CCSPlayerController p) => _panels.ContainsKey(p.Slot);

    /// <summary>
    /// Centre text (TextMsg, HUD_PRINTCENTER) from the game or another plugin, such as MatchZy's warmup
    /// messages, replaces the centre HTML panel. Drop it for players who have the menu open.
    /// </summary>
    private void HookCenterTextForPanels()
    {
        var id = 0;
        try { using var probe = UserMessage.FromPartialName("TextMsg"); id = probe?.Id ?? 0; }
        catch (Exception e) { Logger.LogWarning("[Z00fMod] TextMsg lookup failed: {Err}", e.Message); }
        if (id <= 0) { Logger.LogWarning("[Z00fMod] TextMsg user message not found; menu may be covered by centre text"); return; }
        HookUserMessage(id, um =>
        {
            if (_panels.Count == 0 || um.ReadUInt("dest") != 4) return HookResult.Continue; // 4 = HUD_PRINTCENTER
            foreach (var p in um.Recipients.ToList())
                if (p is { IsValid: true } && _panels.ContainsKey(p.Slot)) um.Recipients.Remove(p);
            return HookResult.Continue;
        }, HookMode.Pre);
    }

    private string PanelHtml(PanelSession s)
    {
        var page = s.Pages.Peek();
        var first = Math.Clamp(page.Cursor - PanelRows / 2, 0, Math.Max(0, page.Items.Count - PanelRows));
        var html = $"<font color='#3cf'><b>{Esc(page.Title)}</b></font>";
        if (first > 0) html += " <font color='#888'>▲</font>";
        for (var i = first; i < Math.Min(page.Items.Count, first + PanelRows); i++)
        {
            var it = page.Items[i];
            var arrow = it.Open != null ? " ›" : "";
            html += i == page.Cursor
                ? $"<br><font color='#ffd54a'>▶ {Esc(it.Label)}{arrow}</font>"
                : $"<br><font color='#ddd'>&nbsp;&nbsp;{Esc(it.Label)}{arrow}</font>";
        }
        if (first + PanelRows < page.Items.Count) html += "<br><font color='#888'>▼</font>";
        html += $"<br><font class='fontSize-s' color='#888'>W/S move · E select · A {(s.Pages.Count > 1 ? "back" : "close")} · R close</font>";
        return html;
    }

    private static string Esc(string s) => WebUtility.HtmlEncode(s);

    private void Freeze(CCSPlayerController p, PanelSession s)
    {
        if (!Config.MenuFreezePlayer || !p.PawnIsAlive || p.PlayerPawn.Value is not { IsValid: true } pawn) return;
        if (pawn.MoveType == MoveType_t.MOVETYPE_OBSOLETE) return;
        s.PrevMove ??= pawn.MoveType;
        SetMove(pawn, MoveType_t.MOVETYPE_OBSOLETE);
    }

    private static void Unfreeze(CCSPlayerController p, PanelSession s)
    {
        if (p.PlayerPawn.Value is not { IsValid: true } pawn || pawn.MoveType != MoveType_t.MOVETYPE_OBSOLETE) return;
        SetMove(pawn, s.PrevMove ?? MoveType_t.MOVETYPE_WALK);
    }

    private static void SetMove(CCSPlayerPawn pawn, MoveType_t t)
    {
        pawn.MoveType = t;
        pawn.ActualMoveType = t;
        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_MoveType");
    }

    // ---------------- helpers for building pages ----------------

    private static Action<CCSPlayerController> Cmd(string cmd) => p => p.ExecuteClientCommandFromServer(cmd);
    private static PanelItem Do(string label, string cmd) => new(label, Cmd(cmd));
    private static PanelItem Sub(string label, Func<PanelPage> open) => new(label, Open: open);
    private static PanelPage Page(string title, IEnumerable<PanelItem> items) => new() { Title = title, Items = items.ToList() };

    private static bool IsAdmin(CCSPlayerController p) => AdminManager.PlayerHasPermissions(p, "@css/root");

    private static List<CCSPlayerController> OtherHumans(CCSPlayerController me) =>
        Humans().Where(o => o.SteamID != me.SteamID).OrderBy(o => o.PlayerName).ToList();

    private static string Short(string s, int max = 28) => s.Length <= max ? s : s[..(max - 1)] + "…";

    // ---------------- pages: everyone ----------------

    private PanelPage RootPage(CCSPlayerController p)
    {
        var items = new List<PanelItem>();
        if (_activeVote is { } vote) items.Add(Sub($"VOTE: {vote.Title}", () => VotePage(vote)));
        if (IsMatchMode)
            items.Add(_queue.Contains(p.SteamID) ? Do("Leave the queue", "css_leave") : Do("Find a match (queue)", "css_queue"));
        items.Add(Sub("My rank & stats", () => RankCardPage(p.SteamID.ToString(), self: true)));
        items.Add(Sub("Leaderboards", () => LeaderboardsPage(p)));
        items.Add(Sub("Maps & votes", () => MapsVotePage(p)));
        if (TournamentActive() || Query("SELECT 1 FROM tournaments WHERE status='signup'").Count > 0)
            items.Add(Sub("Tournament", () => Page("Tournament", new[]
            {
                Do("Sign up", "css_signup"),
                Do("Withdraw", "css_unsignup"),
                Do("Show the bracket", "css_bracket"),
            })));
        items.Add(Sub("Report a player", () => ReportPickPage(p)));
        items.Add(new PanelItem($"Round HUD: {(WantsHud(p) ? "ON" : "OFF")}", Cmd("css_hud")));
        items.Add(Do("Discord & web links", "css_links"));
        if (IsAdmin(p)) items.Add(Sub("ADMIN", () => AdminPage(p)));
        return Page("z00f menu", items);
    }

    private PanelPage VotePage(ActiveVote vote) =>
        Page(vote.Title, vote.Options.Select((o, idx) => new PanelItem(o, pl =>
        {
            if (_activeVote != vote) { Say(pl, "That vote has ended."); return; }
            vote.Ballots[pl.SteamID] = idx;
            Say(pl, $"You voted {{gold}}{o}{{default}}.");
        })));

    private PanelPage MapsVotePage(CCSPlayerController p)
    {
        var items = new List<PanelItem>
        {
            Do("Rock the vote (change map)", "css_rtv"),
            Sub("Nominate a map", () => Page("Nominate", CurrentMapPool().Select(m => Do(m, $"css_nominate {m}")))),
        };
        if (IsDmBase && CurrentMode.Kind != ModeKind.GunGame && CurrentMode.Preset == null || IsAdmin(p))
            items.Add(Do("Vote for a weapon round", "css_wvote"));
        return Page("Maps & votes", items);
    }

    private static readonly string[] ReportReasons = { "Cheating", "Griefing / team damage", "Toxic / abusive", "AFK", "Smurfing", "Mic spam" };

    private PanelPage ReportPickPage(CCSPlayerController me) =>
        Page("Report who?", OtherHumans(me).Select(t => Sub(Short(t.PlayerName), () =>
            Page($"Report {Short(t.PlayerName, 18)}: why?", ReportReasons.Select(r => Do(r, $"css_report #{t.UserId} {r}"))))));

    // ---------------- pages: ranking & leaderboards ----------------

    private static PanelItem Info(string label) => new(label, KeepOpen: true);

    private PanelPage LeaderboardsPage(CCSPlayerController me)
    {
        var items = new List<PanelItem> { Sub(BoardTitle("match"), () => BoardPage("match", me)) };
        var current = IsMatchMode ? LadderOf(_state.Mode) : null;
        foreach (var l in Ladders().OrderBy(l => l == current ? 0 : 1))
            items.Add(Sub(BoardTitle(l) + (l == current ? " (this mode)" : ""), () => BoardPage(l, me)));
        items.Add(Sub(BoardTitle("dm_week"), () => BoardPage("dm_week", me)));
        items.Add(Sub(BoardTitle("dm"), () => BoardPage("dm", me)));
        items.Add(Sub(BoardTitle("level"), () => BoardPage("level", me)));
        items.Add(Sub("Tiers", () => TiersPage(me)));
        items.Add(Do("This season (chat)", "css_season"));
        items.Add(Do("Past season champions (chat)", "css_seasons"));
        items.Add(Do("Web leaderboards link", "css_web"));
        return Page("Leaderboards", items);
    }

    private PanelPage BoardPage(string board, CCSPlayerController me)
    {
        var rows = Board(board, 25);
        var unit = board is "dm" or "dm_week" ? " pts" : board == "level" ? " XP" : "";
        var items = rows.Select(r => Sub(
            $"{r.Pos}. {Short(r.Name, 16)}  {r.Value}{unit}  {r.Detail}" + (r.SteamId == me.SteamID.ToString() ? "  ◀ you" : ""),
            () => RankCardPage(r.SteamId, self: r.SteamId == me.SteamID.ToString()))).ToList();
        if (rows.Count == 0)
            items.Add(Info(board is "dm" or "dm_week" or "level" ? "Nobody yet — go play!" : $"Nobody has finished {Config.PlacementMatches} placement matches yet"));
        else if (rows.All(r => r.SteamId != me.SteamID.ToString()))
            items.Add(Info("(you're not on this board yet)"));
        return Page(BoardTitle(board), items);
    }

    private PanelPage RankCardPage(string steamid, bool self)
    {
        var c = GetRankCard(steamid);
        if (c == null) return Page("Rank", new[] { Info("No stats yet — play a match!") });
        var items = new List<PanelItem>();
        var tier = TierFor(c.Elo);
        items.Add(Info(c.Ranked ? $"#{c.Pos} overall · {tier.Name} · {c.Elo} ELO" : $"In placements: {c.Games}/{Config.PlacementMatches} matches · {c.Elo} ELO"));
        var next = NextTier(c.Elo);
        if (c.Ranked) items.Add(Info(next != null ? $"Next tier: {next.Name} in {next.MinElo - c.Elo} ELO · peak {c.Peak}" : $"Top tier! Peak {c.Peak}"));
        items.Add(Info($"Matches W-L-D {c.W}-{c.L}-{c.D} · K/D {c.K}/{c.De} · HS {Pct(c.Hs, c.K)}"));
        foreach (var l in c.Ladders)
            items.Add(Info(l.Ranked ? $"{l.Ladder}: {l.Elo} ELO · #{l.Pos}" : $"{l.Ladder}: {l.Elo} ELO · placement {l.Games}/{Config.PlacementMatches}"));
        items.Add(Info($"Level {LevelFor(c.Xp)} · {c.Xp} XP"));
        items.Add(Sub("Recent matches", () => MatchesPage(steamid, c.Name)));
        if (self)
        {
            items.Add(Do("Stats card (this map)", "css_stats"));
            items.Add(Do("Deathmatch rank (chat)", "css_rank dm"));
            items.Add(Do("Achievements (chat)", "css_achievements"));
            items.Add(Do("Badges (chat)", "css_badges"));
        }
        return Page(self ? "My rank" : Short(c.Name, 24), items);
    }

    private PanelPage MatchesPage(string steamid, string name) =>
        Page($"Matches: {Short(name, 18)}", RecentMatches(steamid, 15).Select(m =>
            Info($"{m.Result} {m.Us}-{m.Them} {m.Mode} {m.Map.Replace("de_", "")} · {m.K}/{m.D} · {(m.Delta >= 0 ? "+" : "")}{m.Delta}{(m.Placement ? " P" : "")}")));

    private PanelPage TiersPage(CCSPlayerController me)
    {
        var c = GetRankCard(me.SteamID.ToString());
        var mine = c is { Ranked: true } ? TierFor(c.Elo) : null;
        return Page("Tiers (overall ELO)", Tiers.Reverse().Select(t =>
            Info($"{t.Name}  {t.MinElo}+" + (t == mine ? "  ◀ you" : ""))).Append(Info($"Placements: first {Config.PlacementMatches} matches")));
    }

    // ---------------- pages: admin ----------------

    private PanelPage AdminPage(CCSPlayerController p) => Page("Admin", new[]
    {
        Sub("Players", () => Page("Pick a player", AllTargets(p).Select(t => Sub(Short((t == p ? "(you) " : t.IsBot ? "(bot) " : "") + t.PlayerName), () => PlayerActionsPage(t))))),
        Sub("Everyone…", EveryonePage),
        Sub("Announce", () => Page("Announce (centre + chat)", AnnouncePresets.Select(m => Do(m, $"css_announce {m}")))),
        Sub("Who's online", WhoPage),
        Sub($"Reports ({Query("SELECT COUNT(*) FROM reports WHERE handled=0")[0][0]} open)", ReportsPage),
        Sub("Server mode", () => Page($"Mode (now {_state.Mode})", Modes.Values.Select(m => Do($"{m.Name} — {Short(m.Desc, 22)}", $"css_mode {m.Name}")))),
        Sub("Change map", () => Page("Change map", AllMaps().Select(m => Do(m, $"css_changemap {m}")).Prepend(Do("Start a map vote now", "css_mapvote")))),
        Sub("Round", () => Page("Round", new[]
        {
            Do("Restart the game", "css_rr"),
            Do("Start warmup", "css_warmup"),
            Do("End warmup", "css_endwarmup"),
            Do("Swap teams", "css_swap"),
            Do("Scramble teams", "css_scramble"),
            Do("Pause the match", "css_pausegame"),
            Do("Unpause the match", "css_unpausegame"),
            Sub("End this round…", () => Page("End the round as", new[] { Do("Terrorists win", "css_endround t"), Do("CTs win", "css_endround ct"), Do("Draw", "css_endround draw") })),
            Sub("Map time…", () => Page("Map time", new[] { 5, 10, 20, -5 }.Select(m => Do(m > 0 ? $"+{m} minutes" : $"{m} minutes", $"css_extend {m}")))),
        })),
        Sub("Bots", () => Page("Bots", new[]
        {
            Do("Add a bot (T)", "css_bot add t"),
            Do("Add a bot (CT)", "css_bot add ct"),
            Do("Remove one bot", "css_bot remove"),
            Do("Kick all bots", "css_bot kick"),
            Sub("Fill the server to…", () => Page("Fill to (players)", new[] { 2, 4, 6, 8, 10, 12 }.Select(n => Do($"{n} players", $"css_bot fill {n}")))),
            Do("Auto bots ON", "css_autobots on"),
            Do("Auto bots OFF", "css_autobots off"),
        })),
        Sub("Big heads", BigHeadPage),
        Sub("Weapon round", () => Page("Weapon round", Config.WeaponPresets.Keys.Select(k => new PanelItem(k, _ => ApplyWeaponPreset(k)))
            .Append(Do("Back to normal", "css_wreset")))),
        Sub("Tournament", TournamentAdminPage),
        Sub("Bans", () => Page("Bans (pick to unban)", Query("SELECT name, steamid FROM bans ORDER BY created DESC LIMIT 20")
            .Select(r => Sub(Short(r[0].ToString()!), () => Page($"Unban {Short(r[0].ToString()!, 18)}?", new[] { Do("Yes, unban", $"css_unban {r[1]}") }))))),
        Sub("Server", () => Page("Server", new[]
        {
            Do("Show the next advert now", "css_advert"),
            Do("Reload Z00fMod config", "css_zreload"),
            Do("List admin commands in chat", "css_adminhelp"),
            Sub("End the season now…", () => Page("End season? (soft-resets ELO)", new[] { Do("Yes, end it", "css_seasonend confirm") })),
        })),
    });

    private static readonly (string Label, int Minutes)[] BanLengths = { ("30 minutes", 30), ("1 day", 1440), ("1 week", 10080), ("Permanent", 0) };
    private static readonly string[] AdminReasons = { "Cheating", "Griefing", "Toxic / abusive", "AFK", "No reason given" };

    private PanelPage PlayerActionsPage(CCSPlayerController t)
    {
        var id = $"#{t.UserId}";
        string R(string r) => r == "No reason given" ? "" : " " + r;
        var items = new List<PanelItem>
        {
            Sub("Punish", () => Page($"Punish {Short(t.PlayerName, 16)}", new[]
            {
                Do("Slay", $"css_slay {id}"),
                Sub("Slap", () => Page("Slap", new[] { 0, 10, 25, 50 }.Select(d => Do(d == 0 ? "No damage" : $"{d} damage", $"css_slap {id} {d}")))),
                Sub("Freeze", () => Page("Freeze for", new[] { 5, 10, 30, 0 }.Select(x => Do(x == 0 ? "Until unfrozen" : $"{x} seconds", $"css_freeze {id} {x}")))),
                Do("Unfreeze", $"css_unfreeze {id}"),
                Do("Strip weapons (keep knife)", $"css_strip {id}"),
            })),
            Sub("Chat", () => Page($"Chat: {Short(t.PlayerName, 18)}", new[]
            {
                Sub("Mute (chat + voice)", () => Page("Mute for", new[] { 10, 30, 60, 1440 }.Select(m => Do(m < 1440 ? $"{m} minutes" : "1 day", $"css_mute {id} {m}")))),
                Do("Unmute", $"css_unmute {id}"),
                Sub("Gag (text chat only)", () => Page("Gag for", new[] { 10, 30, 60, 1440 }.Select(m => Do(m < 1440 ? $"{m} minutes" : "1 day", $"css_gag {id} {m}")))),
                Do("Ungag", $"css_ungag {id}"),
            })),
            Sub("Help & fun", () => Page($"{Short(t.PlayerName, 18)}", new[]
            {
                Do("Respawn (if dead)", $"css_respawn {id}"),
                Do("Bring to me", $"css_bring {id}"),
                Do("Go to them", $"css_goto {id}"),
                Do("Noclip on/off", $"css_noclip {id}"),
                Do("God mode on/off", $"css_godmode {id}"),
                Sub("Set health", () => Page("Health", new[] { 1, 50, 100, 200, 500 }.Select(h => Do($"{h} HP", $"css_hp {id} {h}")))),
                Sub("Give weapon", () => GivePage(id)),
            })),
            Sub("Move to team", () => Page("Move to", new[]
            {
                Do("Terrorists", $"css_setteam {id} t"),
                Do("Counter-Terrorists", $"css_setteam {id} ct"),
                Do("Spectators", $"css_setteam {id} spec"),
            })),
        };
        if (!t.IsBot)
        {
            items.Add(Sub("Kick", () => Page("Kick: reason", AdminReasons.Select(r => Do(r, $"css_kick {id}{R(r)}")))));
            items.Add(Sub("Ban", () => Page("Ban for", BanLengths.Select(b => Sub(b.Label, () =>
                Page($"Ban {b.Label}: reason", AdminReasons.Select(r => Do(r, $"css_ban {id} {b.Minutes}{R(r)}"))))))));
            items.Add(Sub("Reset ratings…", () => Page("Reset ratings? (history kept)", new[] { Do("Yes, reset", $"css_rankreset {id} confirm") })));
        }
        return Page(Short(t.PlayerName), items);
    }

    private static readonly (string Group, string[] Weapons)[] GiveGroups =
    {
        ("Rifles", new[] { "ak47", "m4a1", "m4a1_silencer", "awp", "ssg08", "aug", "sg556", "famas", "galilar", "scar20", "g3sg1" }),
        ("SMGs", new[] { "mp9", "mac10", "mp7", "mp5sd", "ump45", "p90", "bizon" }),
        ("Heavy", new[] { "nova", "xm1014", "mag7", "sawedoff", "m249", "negev" }),
        ("Pistols", new[] { "deagle", "glock", "usp_silencer", "hkp2000", "p250", "fiveseven", "tec9", "cz75a", "elite", "revolver" }),
        ("Grenades", new[] { "hegrenade", "flashbang", "smokegrenade", "molotov", "incgrenade", "decoy" }),
        ("Gear", new[] { "knife", "taser", "item_assaultsuit", "item_kevlar", "item_defuser" }),
    };

    private PanelPage GivePage(string target) =>
        Page("Give", GiveGroups.Select(g => Sub(g.Group, () => Page(g.Group, g.Weapons.Select(w => Do(w.Replace("item_", ""), $"css_give {target} {w}"))))));

    private PanelPage EveryonePage() => Page("Everyone", new[]
    {
        Sub("Respawn everyone dead", () => Page("Respawn", new[] { Do("Everyone dead", "css_respawn @dead") })),
        Sub("Freeze", () => Page("Freeze everyone", new[] { Do("Everyone, 10 s", "css_freeze @alive 10"), Do("Everyone, until unfrozen", "css_freeze @alive 0"), Do("Unfreeze everyone", "css_unfreeze @alive") })),
        Sub("Slay", () => Page("Slay", new[] { Do("All Terrorists", "css_slay @t"), Do("All CTs", "css_slay @ct"), Do("All bots", "css_slay @bots") })),
        Sub("Give everyone a weapon", () => GivePage("@alive")),
        Do("Strip everyone's weapons", "css_strip @alive"),
        Do("Bring everyone to me", "css_bring @alive"),
        Sub("Move everyone", () => Page("Move everyone to", new[] { Do("Spectators", "css_setteam @humans spec") })),
    });

    private PanelPage WhoPage() =>
        Page("Who's online", Utilities.GetPlayers().Where(x => x is { IsValid: true, IsHLTV: false }).OrderBy(x => x.Team).Select(x =>
            Info($"#{x.UserId} {Short(x.PlayerName, 16)} {x.Team switch { CsTeam.Terrorist => "T", CsTeam.CounterTerrorist => "CT", CsTeam.Spectator => "SPEC", _ => "-" }}"
                 + (x.IsBot ? " bot" : "") + (IsAdmin(x) ? " admin" : "") + (IsMuted(x) ? " muted" : "") + (IsGagged(x) ? " gagged" : "") + (x.PawnIsAlive ? "" : " dead"))));

    private static IEnumerable<CCSPlayerController> AllTargets(CCSPlayerController me) =>
        Utilities.GetPlayers().Where(x => x is { IsValid: true, IsHLTV: false } && x.Connected == PlayerConnectedState.Connected)
            .OrderBy(x => x.IsBot).ThenBy(x => x != me).ThenBy(x => x.PlayerName);

    private PanelPage ReportsPage() =>
        Page("Open reports", Query("SELECT id, reporter, target, target_id, reason FROM reports WHERE handled=0 ORDER BY id DESC LIMIT 15").Select(r =>
        {
            var rid = r[0]; var target = r[2].ToString()!; var targetId = r[3].ToString();
            return Sub(Short($"#{rid} {target}: {r[4]}", 30), () =>
            {
                var items = new List<PanelItem> { Do("Mark handled", $"css_rclose {rid}") };
                var online = Humans().FirstOrDefault(h => h.SteamID.ToString() == targetId);
                if (online != null) items.Add(Sub($"Act on {Short(target, 16)}", () => PlayerActionsPage(online)));
                return Page($"Report #{rid} by {Short(r[1].ToString()!, 14)}", items);
            });
        }));

    private PanelPage TournamentAdminPage()
    {
        var tid = ActiveTid();
        if (tid == null)
            return Page("Tournament", new[] { Do($"Open sign-ups (z00f Cup {DateTime.UtcNow:yyyy-MM-dd})", "css_tcreate") });
        return Page("Tournament", new[]
        {
            Do("Seed & start the bracket", "css_tstart"),
            Do("Load the next match", "css_tnext"),
            Do("Show the bracket", "css_bracket"),
            Sub("Advance a player (forfeit)", () => Page("Who advances?", Query("SELECT name FROM t_players WHERE tid=$t ORDER BY name", ("$t", tid))
                .Select(r => Do(Short(r[0].ToString()!), $"css_twin {r[0]}")))),
            Do("Forget the loaded match", "css_unloadmatch"),
            Sub("Cancel the tournament…", () => Page("Cancel it?", new[] { Do("Yes, cancel", "css_tcancel") })),
        });
    }
}
