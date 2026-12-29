using System.Text.RegularExpressions;

namespace TournamentTracker.App;

public sealed record GameInstall(string Path, string Store);

/// <summary>Finds Among Us: every Steam library, Epic's install manifests, then the usual folders.</summary>
public static class GameLocator
{
    public const string Exe = "Among Us.exe";

    public static bool IsGameFolder(string? path)
    {
        try { return !string.IsNullOrWhiteSpace(path) && File.Exists(Path.Combine(path, Exe)); }
        catch (Exception) { return false; }
    }

    public static List<GameInstall> Find(string? steamRoot, string epicManifests, IEnumerable<string> fallbacks)
    {
        return SteamLibraries(steamRoot).Select(library => new GameInstall(Path.Combine(library, "steamapps", "common", "Among Us"), "Steam"))
            .Concat(EpicInstalls(epicManifests).Select(path => new GameInstall(path, "Epic Games")))
            .Concat(fallbacks.Select(path => new GameInstall(path, path.Contains("Epic", StringComparison.OrdinalIgnoreCase) ? "Epic Games" : "Steam")))
            .Where(g => IsGameFolder(g.Path))
            .DistinctBy(g => Path.GetFullPath(g.Path).TrimEnd('\\', '/').ToLowerInvariant())
            .ToList();
    }

    /// <summary>The Steam folder plus every library listed in steamapps/libraryfolders.vdf.</summary>
    public static List<string> SteamLibraries(string? steamRoot)
    {
        var libraries = new List<string>();
        if (string.IsNullOrWhiteSpace(steamRoot)) return libraries;
        libraries.Add(steamRoot);
        string vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        try
        {
            if (File.Exists(vdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    libraries.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
        }
        catch (Exception) { /* unreadable: the Steam folder itself still counts */ }
        return libraries.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Epic writes one JSON manifest (*.item) per installed game.</summary>
    public static List<string> EpicInstalls(string manifestDir)
    {
        var found = new List<string>();
        try
        {
            if (!Directory.Exists(manifestDir)) return found;
            foreach (var file in Directory.EnumerateFiles(manifestDir, "*.item"))
            {
                try
                {
                    var item = JsonDocument.Parse(File.ReadAllText(file)).RootElement;
                    if (item.Str("DisplayName")?.StartsWith("Among Us", StringComparison.OrdinalIgnoreCase) == true && item.Str("InstallLocation") is { } path)
                        found.Add(path);
                }
                catch (Exception) { /* not a manifest we can read */ }
            }
        }
        catch (Exception) { }
        return found;
    }

    public static readonly string[] Fallbacks =
    {
        @"C:\Program Files (x86)\Steam\steamapps\common\Among Us",
        @"C:\Program Files\Epic Games\AmongUs",
    };

    public const string EpicManifests = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
}
