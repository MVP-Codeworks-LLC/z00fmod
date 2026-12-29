using System.Text.Json.Serialization;
using CounterStrikeSharp.API.Core;

namespace Z00fMod;

public class WeaponPreset
{
    [JsonPropertyName("T")] public List<string> T { get; set; } = new();
    [JsonPropertyName("CT")] public List<string> CT { get; set; } = new();
}

public class Z00fConfig : BasePluginConfig
{
    // ---- General ----
    [JsonPropertyName("ChatPrefix")] public string ChatPrefix { get; set; } = "[z00f]";
    [JsonPropertyName("DefaultMode")] public string DefaultMode { get; set; } = "skirmish";

    // ---- MOTD ----
    [JsonPropertyName("MotdEnabled")] public bool MotdEnabled { get; set; } = true;
    [JsonPropertyName("MotdDelaySeconds")] public float MotdDelaySeconds { get; set; } = 4f;
    [JsonPropertyName("MotdLines")] public List<string> MotdLines { get; set; } = new()
    {
        "Welcome to the {green}z00f{default} server, {player}!",
        "Mode: {gold}{mode}{default} | Map: {gold}{map}{default}",
        "Press {gold}F twice{default} or type {gold}!m{default} for the menu (W/S move, E select)",
    };
    [JsonPropertyName("MotdCenterHtml")] public string MotdCenterHtml { get; set; } =
        "<font color='#3cf'>z00f</font> <font color='#fff'>| BeansWorld</font><br><font color='#aaa'>F F or !m opens the menu</font>";

    // ---- Discord ----
    [JsonPropertyName("DiscordUrl")] public string DiscordUrl { get; set; } = "https://discord.gg/beansworld";
    [JsonPropertyName("DiscordAdvertSeconds")] public float DiscordAdvertSeconds { get; set; } = 600f;
    [JsonPropertyName("DiscordAdvertText")] public string DiscordAdvertText { get; set; } =
        "Join the {green}BeansWorld{default} Discord: {gold}{url}{default}";

    // ---- Rotating adverts ----
    [JsonPropertyName("AdvertsEnabled")] public bool AdvertsEnabled { get; set; } = true;
    [JsonPropertyName("AdvertIntervalSeconds")] public float AdvertIntervalSeconds { get; set; } = 300f;
    [JsonPropertyName("Adverts")] public List<string> Adverts { get; set; } = new()
    {
        "Press {gold}F twice{default} (or type {gold}!m{default}) to open the menu: stats, leaderboards, votes, reports",
        "Join the {green}BeansWorld{default} Discord: {gold}{url}{default} — tournaments, results & announcements",
        "Live leaderboards, tiers and tournament history: {gold}{web}{default}",
        "Match ELO leader: {top_match} — think you can take the #1 spot?",
        "ffa:This week's deathmatch leader: {top_dm_week}. Weekly board resets every Monday",
        "match:Need a break? {gold}.pause{default} for a tactical pause, {gold}.tech{default} for a technical one",
        "Tip: {gold}bind m css_menu{default} in your console opens the menu with one key",
    };

    // ---- Maps & voting ----
    [JsonPropertyName("MapPool")] public List<string> MapPool { get; set; } = new()
    {
        "de_ancient", "de_anubis", "de_dust2", "de_inferno", "de_mirage", "de_nuke",
        "de_overpass", "de_train", "de_vertigo", "de_cache", "de_cbble", "cs_italy", "cs_office",
    };
    /// <summary>Workshop maps by name → workshop file id. Names can be used in pools, votes and !changemap.</summary>
    [JsonPropertyName("WorkshopMaps")] public Dictionary<string, string> WorkshopMaps { get; set; } = new();
    [JsonPropertyName("DmMapPool")] public List<string> DmMapPool { get; set; } = new()
    {
        "de_dust2", "de_mirage", "de_inferno", "de_nuke", "de_cache", "de_overpass",
        "ar_baggage", "ar_shoots", "ar_pool_day",
    };
    /// <summary>Surf mode map pool. Surf maps are Workshop-only: each needs an entry in WorkshopMaps (seeded on load).</summary>
    [JsonPropertyName("SurfMapPool")] public List<string> SurfMapPool { get; set; } = new()
    {
        "surf_beginner", "surf_utopia_njv", "surf_kitsune", "surf_ski_2",
    };
    /// <summary>Verified Workshop ids for the default surf pool; added to WorkshopMaps if missing.</summary>
    internal static readonly Dictionary<string, string> DefaultSurfWorkshop = new()
    {
        ["surf_beginner"] = "3070321829", ["surf_utopia_njv"] = "3073875025",
        ["surf_kitsune"] = "3076153623", ["surf_ski_2"] = "3079877518",
    };
    [JsonPropertyName("MapVoteOptions")] public int MapVoteOptions { get; set; } = 5;
    [JsonPropertyName("VoteDurationSeconds")] public float VoteDurationSeconds { get; set; } = 20f;
    [JsonPropertyName("RtvRatio")] public float RtvRatio { get; set; } = 0.6f;
    [JsonPropertyName("EndOfMatchVoteInFfa")] public bool EndOfMatchVoteInFfa { get; set; } = true;

    // ---- Weapon voting ----
    [JsonPropertyName("WeaponVoteCooldownSeconds")] public float WeaponVoteCooldownSeconds { get; set; } = 120f;
    [JsonPropertyName("WeaponPresets")] public Dictionary<string, WeaponPreset> WeaponPresets { get; set; } = new()
    {
        ["AK / M4"] = new() { T = new() { "weapon_ak47", "weapon_deagle" }, CT = new() { "weapon_m4a1_silencer", "weapon_deagle" } },
        ["AWP only"] = new() { T = new() { "weapon_awp" }, CT = new() { "weapon_awp" } },
        ["Deagle only"] = new() { T = new() { "weapon_deagle" }, CT = new() { "weapon_deagle" } },
        ["Pistols"] = new() { T = new() { "weapon_glock" }, CT = new() { "weapon_usp_silencer" } },
        ["Knife only"] = new() { T = new(), CT = new() },
    };

    // ---- Progression ----
    [JsonPropertyName("ChatTags")] public bool ChatTags { get; set; } = true;
    [JsonPropertyName("ScoreboardTags")] public bool ScoreboardTags { get; set; } = true;
    [JsonPropertyName("XpKill")] public int XpKill { get; set; } = 10;
    [JsonPropertyName("XpHeadshot")] public int XpHeadshot { get; set; } = 5;
    [JsonPropertyName("XpMatchWin")] public int XpMatchWin { get; set; } = 150;
    [JsonPropertyName("XpMatchLoss")] public int XpMatchLoss { get; set; } = 40;
    [JsonPropertyName("XpGunGameWin")] public int XpGunGameWin { get; set; } = 200;
    [JsonPropertyName("XpTournamentWin")] public int XpTournamentWin { get; set; } = 1000;
    [JsonPropertyName("XpAchievement")] public int XpAchievement { get; set; } = 100;
    [JsonPropertyName("XpInFunModes")] public bool XpInFunModes { get; set; } = false;

    // ---- Gun game ----
    [JsonPropertyName("GunGameLadder")] public List<string> GunGameLadder { get; set; } = new()
    {
        "weapon_glock", "weapon_usp_silencer", "weapon_p250", "weapon_fiveseven", "weapon_deagle",
        "weapon_mac10", "weapon_mp9", "weapon_ump45", "weapon_p90", "weapon_nova", "weapon_xm1014",
        "weapon_galilar", "weapon_famas", "weapon_ak47", "weapon_m4a1_silencer", "weapon_aug", "weapon_sg556",
        "weapon_ssg08", "weapon_awp", "weapon_negev", "weapon_knife",
    };

    // ---- Big heads (!bighead; 1 = normal size) ----
    [JsonPropertyName("BigHeadMin")] public float BigHeadMin { get; set; } = 0.5f;
    [JsonPropertyName("BigHeadMax")] public float BigHeadMax { get; set; } = 3f;
    [JsonPropertyName("BigHeadPerKill")] public float BigHeadPerKill { get; set; } = 0.25f;
    [JsonPropertyName("BigHeadPerDeath")] public float BigHeadPerDeath { get; set; } = 0.25f;

    // ---- Matchmaking / tournaments ----
    [JsonPropertyName("ServerAddress")] public string ServerAddress { get; set; } = "54.39.105.5:27015";
    [JsonPropertyName("NextMatchDelaySeconds")] public float NextMatchDelaySeconds { get; set; } = 20f;

    // ---- Discord webhook & web leaderboard ----
    [JsonPropertyName("DiscordWebhookUrl")] public string DiscordWebhookUrl { get; set; } = "";
    [JsonPropertyName("DiscordWebhookName")] public string DiscordWebhookName { get; set; } = "z00f CS2";
    [JsonPropertyName("WebUrl")] public string WebUrl { get; set; } = "https://cs2.mpayette.com";
    [JsonPropertyName("WebExportDir")] public string WebExportDir { get; set; } = "/home/cs2/web";
    [JsonPropertyName("WebExportSeconds")] public float WebExportSeconds { get; set; } = 60f;

    // ---- Polish & feel ----
    [JsonPropertyName("DropKnife")] public bool DropKnife { get; set; } = true; // mp_drop_knife_enable 1 in every mode (G drops the knife)
    [JsonPropertyName("RoundHud")] public bool RoundHud { get; set; } = true;
    [JsonPropertyName("MultiKillWindowSeconds")] public float MultiKillWindowSeconds { get; set; } = 4f;
    [JsonPropertyName("SoundLevelUp")] public string SoundLevelUp { get; set; } = "sounds/ui/xp_levelup.vsnd";
    [JsonPropertyName("SoundMultiKill")] public string SoundMultiKill { get; set; } = "";
    [JsonPropertyName("SoundHeadshot")] public string SoundHeadshot { get; set; } = "";

    [JsonPropertyName("DamageReport")] public bool DamageReport { get; set; } = true;
    [JsonPropertyName("JoinLeaveMessages")] public bool JoinLeaveMessages { get; set; } = true;
    // ---- On-screen menu (W/S move, E select, A back, R close) ----
    [JsonPropertyName("MenuFreezePlayer")] public bool MenuFreezePlayer { get; set; } = true;
    [JsonPropertyName("MenuOpenOnDoubleInspect")] public bool MenuOpenOnDoubleInspect { get; set; } = true;
    [JsonPropertyName("MenuIdleCloseSeconds")] public float MenuIdleCloseSeconds { get; set; } = 30f;

    [JsonPropertyName("ReportCooldownSeconds")] public float ReportCooldownSeconds { get; set; } = 60f;

    // ---- Auto bots ----
    [JsonPropertyName("AutoBots")] public bool AutoBots { get; set; } = true;
    [JsonPropertyName("BotDifficulty")] public int BotDifficulty { get; set; } = 2;
    /// <summary>Players (humans + bots) to fill to, per mode. Match modes only fill during warmup. 0 = no bots.</summary>
    [JsonPropertyName("BotFill")] public Dictionary<string, int> BotFill { get; set; } = new()
    {
        ["1v1"] = 2, ["2v2"] = 4, ["3v3"] = 6, ["4v4"] = 8, ["5v5"] = 10, ["6v6"] = 12, ["skirmish"] = 10,
        ["ffa"] = 8, ["gungame"] = 8, ["hsonly"] = 6, ["awp"] = 6, ["retake"] = 4,
    };

    // ---- Fair play ----
    [JsonPropertyName("AfkSeconds")] public float AfkSeconds { get; set; } = 90f;
    [JsonPropertyName("AbandonGraceSeconds")] public float AbandonGraceSeconds { get; set; } = 180f;
    [JsonPropertyName("AbandonEloPenalty")] public int AbandonEloPenalty { get; set; } = 25;
    [JsonPropertyName("AbandonQueueBanMinutes")] public int AbandonQueueBanMinutes { get; set; } = 30;

    // ---- Seasons ----
    [JsonPropertyName("MonthlySeasons")] public bool MonthlySeasons { get; set; } = true;
    [JsonPropertyName("XpWeeklyChampion")] public int XpWeeklyChampion { get; set; } = 500;

    // ---- Ranking ----
    [JsonPropertyName("StartElo")] public int StartElo { get; set; } = 1000;
    [JsonPropertyName("EloK")] public int EloK { get; set; } = 32;
    /// <summary>Games before a player shows on leaderboards; these use K × PlacementKMultiplier.</summary>
    [JsonPropertyName("PlacementMatches")] public int PlacementMatches { get; set; } = 3;
    [JsonPropertyName("PlacementKMultiplier")] public double PlacementKMultiplier { get; set; } = 2.0;
    /// <summary>A ranked player idle this long loses DecayPerWeek each week, never below DecayFloor. 0 = off.</summary>
    [JsonPropertyName("DecayAfterDays")] public int DecayAfterDays { get; set; } = 28;
    [JsonPropertyName("DecayPerWeek")] public int DecayPerWeek { get; set; } = 10;
    [JsonPropertyName("DecayFloor")] public int DecayFloor { get; set; } = 1000;
    /// <summary>Which ladder each match mode rates on. Modes mapped to the same name share a ladder.</summary>
    [JsonPropertyName("LadderOf")] public Dictionary<string, string> LadderOf { get; set; } = new()
    {
        ["1v1"] = "1v1", ["2v2"] = "2v2", ["3v3"] = "3v3", ["4v4"] = "4v4", ["5v5"] = "5v5", ["6v6"] = "6v6", ["skirmish"] = "5v5",
    };
    [JsonPropertyName("RankBotKills")] public bool RankBotKills { get; set; } = false;
    [JsonPropertyName("DmPointsKill")] public int DmPointsKill { get; set; } = 2;
    [JsonPropertyName("DmPointsHeadshot")] public int DmPointsHeadshot { get; set; } = 1;
    [JsonPropertyName("DmPointsDeath")] public int DmPointsDeath { get; set; } = -1;
    [JsonPropertyName("DmStreakStart")] public int DmStreakStart { get; set; } = 3;
    [JsonPropertyName("DmStreakBonus")] public int DmStreakBonus { get; set; } = 1;
    [JsonPropertyName("LeaderboardSize")] public int LeaderboardSize { get; set; } = 10;
}
