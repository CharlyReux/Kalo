using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kalo.Core;

/// <summary>
/// "Play in MCC": local MCC mods that Kalo writes, one per map built (so MCC holds several of your maps at once), to
/// play them with your gametypes in the full game (Custom Games lobby), where the map's Forge setup and Megalo labels
/// work as in a real game. Building a map again rewrites its own mod only.
///
/// How MCC finds local mods (MCC-Win64-Shipping.exe, checked 2026-11): %USERPROFILE%\AppData\LocalLow\MCC\Config\
/// ModManifest.txt lists folders, one per line; each mod is a folder directly inside one of them, with a ModInfo.json.
/// A multiplayer map is a description (multiplayer\&lt;name&gt;.json: MapGuid, ScenarioFile, Title, Description, Images,
/// ValidMultiplayerObjectTypes = indices into the global object type list, without which only Infection is offered)
/// plus maps\&lt;name&gt;.map. Game types are put in a mod's haloreach\game_variants folder and, when MCC has made it,
/// in the player's own game type folder (LocalFiles\&lt;id&gt;\HaloReach\GameType).
/// </summary>
public sealed class MccMod
{
    /// <summary>The single mod Kalo wrote before it kept one per map. Still listed, and replaced when its map is built again.</summary>
    public const string LegacyFolderName = "Kalo Playtest";
    private readonly KaloPaths _paths;

    public MccMod(KaloPaths paths) => _paths = paths;

    /// <summary>MCC's per-player game type folders (a test points this somewhere else).</summary>
    public Func<IEnumerable<string>> PlayerFolders { get; init; } = PlayerGameTypeFolders;

    /// <summary>The folder listed in MCC's ModManifest.txt (holds Kalo's mod folders).</summary>
    public string Root => Path.Combine(_paths.KaloData, "mcc-mods");
    public static string MccLocalLow => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "MCC");
    public static string ManifestFile => Path.Combine(MccLocalLow, "Config", "ModManifest.txt");

    /// <summary>The map file tool.exe builds for a scenario (workspace\maps\&lt;name&gt;.map).</summary>
    public string BuiltMap(string scenario) => Path.Combine(_paths.Workspace, "maps", Path.GetFileName(scenario) + ".map");

    /// <summary>Adds Kalo's mods folder to MCC's ModManifest.txt (keeping the other lines). True if it was added now.</summary>
    public bool RegisterWithMcc()
    {
        Directory.CreateDirectory(Root);
        var lines = File.Exists(ManifestFile) ? File.ReadAllLines(ManifestFile).ToList() : new List<string>();
        if (lines.Any(l => string.Equals(l.Trim().TrimEnd('\\'), Root, StringComparison.OrdinalIgnoreCase))) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(ManifestFile)!);
        lines.RemoveAll(string.IsNullOrWhiteSpace);
        lines.Add(Root);
        File.WriteAllLines(ManifestFile, lines);
        return true;
    }

    /// <summary>The mod folder of a map: "Kalo - &lt;mod or group&gt; - &lt;map&gt;", from the scenario's path.</summary>
    public string FolderFor(string scenario)
    {
        var parts = scenario.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        string group = parts.Length >= 3 ? parts[^3] : "map";
        string name = $"Kalo - {group} - {parts[^1]}";
        return Path.Combine(Root, string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)));
    }

    /// <summary>A map Kalo has put in MCC.</summary>
    public sealed record InstalledMap(string Folder, string Scenario, string Title, bool Campaign, long Bytes, DateTime Updated);

    /// <summary>The maps in Kalo's MCC mods, newest first.</summary>
    public List<InstalledMap> InstalledMaps()
    {
        var list = new List<InstalledMap>();
        if (!Directory.Exists(Root)) return list;
        foreach (string folder in Directory.GetDirectories(Root))
        {
            string maps = Path.Combine(folder, "maps");
            if (!File.Exists(Path.Combine(folder, "ModInfo.json")) || !Directory.Exists(maps)) continue;
            var files = new DirectoryInfo(maps).GetFiles("*.map");
            if (files.Length == 0) continue;
            string scenario = "", title = Path.GetFileNameWithoutExtension(files[0].Name);
            bool campaign = false;
            foreach (string kind in new[] { "multiplayer", "campaign" })
            {
                string dir = Path.Combine(folder, kind);
                string? json = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").FirstOrDefault() : null;
                if (json == null) continue;
                campaign = kind == "campaign";
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText(json));
                    scenario = node?["ScenarioFile"]?.GetValue<string>() ?? "";
                    title = node?["Title"]?["Neutral"]?.GetValue<string>() ?? title;
                }
                catch (JsonException) { }
                break;
            }
            list.Add(new InstalledMap(folder, scenario, title, campaign, files.Sum(f => f.Length), files.Max(f => f.LastWriteTime)));
        }
        return list.OrderByDescending(m => m.Updated).ToList();
    }

    /// <summary>Deletes one of Kalo's MCC mods (the built map and its description). Only mod folders directly in <see cref="Root"/>.</summary>
    public void RemoveMap(string folder)
    {
        string full = Path.GetFullPath(folder).TrimEnd('\\');
        if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(Root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            || !File.Exists(Path.Combine(full, "ModInfo.json")))
            throw new InvalidOperationException("Not one of Kalo's MCC mods: " + folder);
        Directory.Delete(full, true);
    }

    /// <summary>
    /// Puts the built map in its own mod (moved, not copied: these files are hundreds of MB), with its description and
    /// ModInfo.json. Other maps' mods are left as they are.
    /// </summary>
    public void SetMap(string scenario, string title, int objectTypeCount)
    {
        string name = Path.GetFileName(scenario);
        string folder = PlaceBuiltMap(scenario);
        Directory.CreateDirectory(Path.Combine(folder, "multiplayer"));
        var map = new JsonObject
        {
            ["MapGuid"] = GuidFor("map:" + scenario.ToLowerInvariant()).ToString(),
            ["ScenarioFile"] = scenario.Replace('/', '\\'),
            ["Title"] = Neutral(title),
            ["Description"] = Neutral("Built by Kalo for a playtest (" + scenario + ")."),
            ["Images"] = new JsonObject { ["Large"] = "", ["Thumbnail"] = "", ["LoadingScreen"] = "", ["TopDown"] = "" },
            ["Flags"] = new JsonArray(),
            ["InsertionPoints"] = new JsonArray(),
            // Every object type: every game type (Kalo's own included) can be picked on this map.
            ["ValidMultiplayerObjectTypes"] = new JsonArray(Enumerable.Range(0, Math.Max(1, objectTypeCount)).Select(i => (JsonNode)i).ToArray()),
        };
        File.WriteAllText(Path.Combine(folder, "multiplayer", name + ".json"), map.ToJsonString(JsonOptions));
        RemoveCampaign(folder);
        WriteModInfo(folder, title, new[] { "multiplayer/" + name + ".json" });
    }

    /// <summary>Moves the built map into its mod folder; the old single mod goes if it held this same map.</summary>
    private string PlaceBuiltMap(string scenario)
    {
        string name = Path.GetFileName(scenario);
        string built = BuiltMap(scenario);
        if (!File.Exists(built)) throw new FileNotFoundException("The built map is missing: " + built);
        string folder = FolderFor(scenario);
        Directory.CreateDirectory(Path.Combine(folder, "maps"));
        File.Move(built, Path.Combine(folder, "maps", name + ".map"), true);
        string legacy = Path.Combine(Root, LegacyFolderName);
        if (InstalledMaps().Any(m => string.Equals(m.Folder, legacy, StringComparison.OrdinalIgnoreCase)
                && string.Equals(m.Scenario, scenario.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase)))
            Directory.Delete(legacy, true);
        return folder;
    }

    /// <summary>
    /// A campaign mission instead: the built map in its own mod, its description in campaign\&lt;name&gt;.json (keys from
    /// MCC's mod reader: MapGuid, ScenarioFile, Title, Description, Images, Flags, InsertionPoints with Title,
    /// Description and ZoneSetName) and the mod's campaign in CampaignInfo.json (CampaignGuid, Title, Description,
    /// CampaignMaps). Not yet checked in MCC (see claude/campaign.md).
    /// </summary>
    public void SetCampaignMap(string scenario, string title, IReadOnlyList<(string Title, string ZoneSet)> insertionPoints)
    {
        string name = Path.GetFileName(scenario);
        string folder = PlaceBuiltMap(scenario);
        Directory.CreateDirectory(Path.Combine(folder, "campaign"));
        string mp = Path.Combine(folder, "multiplayer");
        if (Directory.Exists(mp)) foreach (var old in Directory.GetFiles(mp, "*.json")) File.Delete(old);

        var points = insertionPoints.Count > 0 ? insertionPoints : new List<(string, string)> { ("Start", "") };
        var map = new JsonObject
        {
            ["MapGuid"] = GuidFor("map:" + scenario.ToLowerInvariant()).ToString(),
            ["ScenarioFile"] = scenario.Replace('/', '\\'),
            ["Title"] = Neutral(title),
            ["Description"] = Neutral("Built by Kalo for a playtest (" + scenario + ")."),
            ["Images"] = new JsonObject { ["Large"] = "", ["Thumbnail"] = "", ["LoadingScreen"] = "", ["TopDown"] = "" },
            ["Flags"] = new JsonArray(),
            ["InsertionPoints"] = new JsonArray(points.Select(p => (JsonNode)new JsonObject
            {
                ["Title"] = Neutral(p.Item1),
                ["Description"] = Neutral(p.Item1),
                ["ZoneSetName"] = p.Item2,
            }).ToArray()),
        };
        File.WriteAllText(Path.Combine(folder, "campaign", name + ".json"), map.ToJsonString(JsonOptions));
        var campaign = new JsonObject
        {
            ["CampaignGuid"] = GuidFor("campaign:" + scenario.ToLowerInvariant()).ToString(),
            ["Title"] = Neutral(title),
            ["Description"] = Neutral("A campaign mission built by Kalo."),
            ["Images"] = new JsonObject { ["Large"] = "", ["Thumbnail"] = "", ["LoadingScreen"] = "" },
            ["CampaignMaps"] = new JsonArray((JsonNode)("campaign/" + name + ".json")),
        };
        File.WriteAllText(Path.Combine(folder, "CampaignInfo.json"), campaign.ToJsonString(JsonOptions));
        WriteModInfo(folder, title, Array.Empty<string>(), campaign: true);
    }

    private static void RemoveCampaign(string folder)
    {
        string info = Path.Combine(folder, "CampaignInfo.json");
        if (File.Exists(info)) File.Delete(info);
        string dir = Path.Combine(folder, "campaign");
        if (Directory.Exists(dir)) foreach (var old in Directory.GetFiles(dir, "*.json")) File.Delete(old);
    }

    /// <summary>
    /// Puts MCC game type files (name "kalo_&lt;script&gt;.bin", bytes) in the map's mod and in the player's own game
    /// types, as kalo-&lt;project&gt;-&lt;script&gt;.bin: this replaces the project's earlier ones and leaves other projects'
    /// alone. Other maps' mods drop their copies, so MCC lists each game type once. Returns the folders they went to.
    /// </summary>
    public List<string> SetGameVariants(string scenario, string project, IReadOnlyList<(string File, byte[] Data)> variants)
    {
        string own = Path.Combine(FolderFor(scenario), "haloreach", "game_variants");
        var folders = new List<string> { own };
        folders.AddRange(PlayerFolders());
        string prefix = $"kalo-{project}-";

        // The project's earlier files, and the same scripts under the names used before there was one mod per map.
        void RemoveEarlier(string folder)
        {
            foreach (var old in Directory.GetFiles(folder, prefix + "*.bin")) File.Delete(old);
            foreach (var (file, _) in variants) File.Delete(Path.Combine(folder, file));
        }

        if (Directory.Exists(Root))
            foreach (string mod in Directory.GetDirectories(Root))
            {
                string other = Path.Combine(mod, "haloreach", "game_variants");
                if (Directory.Exists(other) && !string.Equals(other, own, StringComparison.OrdinalIgnoreCase)) RemoveEarlier(other);
            }
        foreach (string folder in folders)
        {
            Directory.CreateDirectory(folder);
            RemoveEarlier(folder);
            foreach (var (file, data) in variants)
                File.WriteAllBytes(Path.Combine(folder, prefix + (file.StartsWith("kalo_", StringComparison.Ordinal) ? file[5..] : file)), data);
        }
        return folders;
    }

    /// <summary>
    /// Puts a map variant file (.mvar) in the player's own map variants (LocalFiles\&lt;id&gt;\HaloReach\Map, made when
    /// missing), where Custom Games lists it under its map. Returns the folders it went to.
    /// </summary>
    public static List<string> SetMapVariant(string file, byte[] data)
    {
        var folders = new List<string>();
        string local = Path.Combine(MccLocalLow, "LocalFiles");
        if (!Directory.Exists(local)) return folders;
        foreach (string player in Directory.GetDirectories(local))
        {
            string reach = Path.Combine(player, "HaloReach");
            if (!Directory.Exists(reach)) continue;
            string maps = Path.Combine(reach, "Map");
            Directory.CreateDirectory(maps);
            File.WriteAllBytes(Path.Combine(maps, file), data);
            folders.Add(maps);
        }
        return folders;
    }

    /// <summary>MCC's per-player Halo Reach game type folders (LocalLow\MCC\LocalFiles\&lt;id&gt;\HaloReach\GameType), when MCC has made them.</summary>
    public static IEnumerable<string> PlayerGameTypeFolders()
    {
        string local = Path.Combine(MccLocalLow, "LocalFiles");
        if (!Directory.Exists(local)) yield break;
        foreach (string player in Directory.GetDirectories(local))
        {
            string reach = Path.Combine(player, "HaloReach");
            if (!Directory.Exists(reach)) continue;
            string gameTypes = Path.Combine(reach, "GameType");
            Directory.CreateDirectory(gameTypes);
            yield return gameTypes;
        }
    }

    private static void WriteModInfo(string folder, string title, IEnumerable<string> multiplayerMaps, bool campaign = false)
    {
        string file = Path.Combine(folder, "ModInfo.json");
        // Keep the mod's id across updates: MCC tells mods apart by it.
        string guid = Guid.NewGuid().ToString();
        if (File.Exists(file))
        {
            try
            {
                var old = JsonNode.Parse(File.ReadAllText(file));
                string? g = old?["ModIdentifier"]?["ModGuid"]?.GetValue<string>();
                if (Guid.TryParse(g, out _)) guid = g!;
            }
            catch (JsonException) { }
        }
        var info = new JsonObject
        {
            ["ModIdentifier"] = new JsonObject { ["ModGuid"] = guid },
            ["ModVersion"] = Version(1, 0, 0),
            ["MinAppVersion"] = Version(0, 0, 0),
            ["MaxAppVersion"] = Version(0, 0, 0),
            ["Engine"] = "HaloReach",
            ["Title"] = Neutral(title),
            ["Description"] = Neutral("A map made with Kalo. Play in MCC on this map rewrites it."),
            ["InheritSharedFiles"] = "FromMCC",
            ["ModContents"] = new JsonObject { ["HasBackgroundVideos"] = false, ["HasNameplates"] = false },
            ["GameModContents"] = new JsonObject
            {
                ["HasSharedFiles"] = false,
                ["HasCampaign"] = campaign,
                ["HasSpartanOps"] = false,
                ["HasController"] = false,
                ["MultiplayerMaps"] = new JsonArray(multiplayerMaps.Select(m => (JsonNode)m).ToArray()),
            },
        };
        File.WriteAllText(file, info.ToJsonString(JsonOptions));
    }

    /// <summary>
    /// Builds the map with HREK's tool.exe (build-cache-file &lt;scenario&gt; pc english), in the workspace, into
    /// workspace\maps\&lt;name&gt;.map. Takes minutes. Lines of output go to <paramref name="line"/>. True when the map was built.
    /// </summary>
    public async Task<bool> BuildMapAsync(string scenario, Action<string> line, CancellationToken cancel)
    {
        string tool = Path.Combine(_paths.Workspace, "tool.exe");
        if (!File.Exists(tool)) { line("tool.exe is missing from the workspace."); return false; }
        string built = BuiltMap(scenario);
        if (File.Exists(built)) File.Delete(built);
        var psi = new ProcessStartInfo(tool)
        {
            WorkingDirectory = _paths.Workspace,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string a in new[] { "build-cache-file", scenario.Replace('/', '\\'), "pc", "english" }) psi.ArgumentList.Add(a);
        using var p = new Process { StartInfo = psi };
        bool success = false;
        void Out(string? l)
        {
            if (string.IsNullOrWhiteSpace(l)) return;
            if (l.Contains("successfully built cache file", StringComparison.OrdinalIgnoreCase)) success = true;
            line(l);
        }
        p.OutputDataReceived += (_, e) => Out(e.Data);
        // tool.exe writes its whole log to stderr; only errors and crashes are worth showing.
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null && (e.Data.Contains("error", StringComparison.OrdinalIgnoreCase) || e.Data.Contains("crash", StringComparison.OrdinalIgnoreCase))
                && !e.Data.Contains("WARNING", StringComparison.Ordinal))
                line(e.Data);
        };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try { await p.WaitForExitAsync(cancel); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            line("Stopped.");
            return false;
        }
        return success && File.Exists(built);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static JsonObject Neutral(string text) => new() { ["Neutral"] = text };
    private static JsonObject Version(int major, int minor, int patch) => new() { ["Major"] = major, ["Minor"] = minor, ["Patch"] = patch };

    /// <summary>A stable GUID for a name (so a map keeps its id from one build to the next).</summary>
    public static Guid GuidFor(string name)
    {
        byte[] h = MD5.HashData(Encoding.UTF8.GetBytes("kalo:" + name));
        h[6] = (byte)((h[6] & 0x0F) | 0x30);
        h[8] = (byte)((h[8] & 0x3F) | 0x80);
        return new Guid(h);
    }
}
