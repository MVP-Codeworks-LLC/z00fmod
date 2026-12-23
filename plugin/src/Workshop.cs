using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;

namespace Z00fMod;

/// <summary>Workshop maps, one map-loading path for everything, and per-mode map pools.</summary>
public partial class Z00fMod
{
    private string? _pendingWorkshopId;
    private readonly Dictionary<string, string> _seenWorkshop = new(StringComparer.OrdinalIgnoreCase);

    private string? WorkshopId(string map) =>
        Config.WorkshopMaps.TryGetValue(map, out var id) ? id : _seenWorkshop.GetValueOrDefault(map);

    /// <summary>The only place that changes the level: workshop maps need host_workshop_map.</summary>
    internal void LoadMap(string map)
    {
        var id = WorkshopId(map);
        if (id != null) { _pendingWorkshopId = id; Server.ExecuteCommand($"host_workshop_map {id}"); }
        else Server.ExecuteCommand($"changelevel {map}");
    }

    /// <summary>On map start: remember the name a workshop id loaded as, so mode switches can reload it.</summary>
    private void NoteWorkshopMapLoaded()
    {
        if (_pendingWorkshopId == null) return;
        _seenWorkshop[Server.MapName] = _pendingWorkshopId;
        _pendingWorkshopId = null;
    }

    internal List<string> AllMaps() =>
        InstalledMaps().Concat(Config.WorkshopMaps.Keys).Concat(_seenWorkshop.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m).ToList();

    /// <summary>Maps with a cs2-retakes spawn config.</summary>
    internal List<string> RetakeMaps()
    {
        var dir = Path.Combine(CsgoDir, "addons", "counterstrikesharp", "plugins", "disabled", "RetakesPlugin", "map_config");
        if (!Directory.Exists(dir)) return new();
        var have = AllMaps();
        return Directory.GetFiles(dir, "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>()
            .Where(have.Contains).OrderBy(m => m).ToList();
    }

    internal List<string> CurrentMapPool() =>
        _state.Mode == "retake" ? RetakeMaps() : IsSurf ? Config.SurfMapPool : IsDmBase ? Config.DmMapPool : Config.MapPool;

    [ConsoleCommand("css_ws", "!ws <workshop id> — load a Workshop map")]
    [ConsoleCommand("css_workshop", "!workshop <workshop id> — load a Workshop map")]
    [RequiresPermissions("@css/root")]
    public void CmdWorkshop(CCSPlayerController? player, CommandInfo info)
    {
        if (info.ArgCount < 2)
        {
            Say(player, "Usage: !ws <workshop id or saved name>. Saved: " +
                (Config.WorkshopMaps.Count == 0 ? "none (add with !wsadd <name> <id>)" : string.Join(", ", Config.WorkshopMaps.Keys)));
            return;
        }
        var arg = info.GetArg(1).Trim();
        // accept a full steamcommunity URL too
        var m = System.Text.RegularExpressions.Regex.Match(arg, @"(?:id=)?(\d{6,})");
        var id = m.Success ? m.Groups[1].Value : WorkshopId(arg);
        if (id == null) { Say(player, $"'{arg}' isn't a workshop id or a saved workshop map."); return; }
        SayAll($"Loading Workshop map {{gold}}{id}{{default}} in 3s (first load downloads it, may take a moment)...");
        AddTimer(3f, () => { _pendingWorkshopId = id; Server.ExecuteCommand($"host_workshop_map {id}"); });
    }

    [ConsoleCommand("css_wsadd", "!wsadd <name> <workshop id> — save a Workshop map for votes/!changemap")]
    [RequiresPermissions("@css/root")]
    public void CmdWorkshopAdd(CCSPlayerController? player, CommandInfo info)
    {
        if (info.ArgCount < 3 || !System.Text.RegularExpressions.Regex.IsMatch(info.GetArg(2), @"^\d{6,}$"))
        { Say(player, "Usage: !wsadd <map name, e.g. aim_redline> <workshop id>"); return; }
        var name = info.GetArg(1).ToLowerInvariant();
        Config.WorkshopMaps[name] = info.GetArg(2);
        var pool = name.StartsWith("surf_") ? Config.SurfMapPool : name.StartsWith("aim_") || name.StartsWith("dm_") || name.StartsWith("awp_") ? Config.DmMapPool : Config.MapPool;
        if (!pool.Contains(name)) pool.Add(name);
        SaveConfigToDisk();
        Say(player, $"Saved {{gold}}{name}{{default}} → {info.GetArg(2)} and added it to the {(pool == Config.DmMapPool ? "DM" : pool == Config.SurfMapPool ? "surf" : "match")} map pool.");
    }

    [ConsoleCommand("css_wsdel", "!wsdel <name> — forget a saved Workshop map")]
    [RequiresPermissions("@css/root")]
    public void CmdWorkshopDel(CCSPlayerController? player, CommandInfo info)
    {
        var name = info.ArgCount > 1 ? info.GetArg(1).ToLowerInvariant() : "";
        if (!Config.WorkshopMaps.Remove(name)) { Say(player, $"No saved workshop map '{name}'."); return; }
        Config.MapPool.Remove(name); Config.DmMapPool.Remove(name); Config.SurfMapPool.Remove(name);
        SaveConfigToDisk();
        Say(player, $"Removed {name}.");
    }

    /// <summary>Rewrite the plugin config JSON (keeps the CSS comment header).</summary>
    private void SaveConfigToDisk()
    {
        var path = Path.Combine(CsgoDir, "addons", "counterstrikesharp", "configs", "plugins", "Z00fMod", "Z00fMod.json");
        var header = File.Exists(path) ? string.Concat(File.ReadLines(path).TakeWhile(l => l.TrimStart().StartsWith("//")).Select(l => l + "\n")) : "";
        var json = System.Text.Json.JsonSerializer.Serialize(Config, new System.Text.Json.JsonSerializerOptions
        { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        File.WriteAllText(path + ".tmp", header + json + "\n");
        File.Move(path + ".tmp", path, true);
    }
}
