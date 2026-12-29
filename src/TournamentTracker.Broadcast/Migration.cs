namespace TournamentTracker.App.Broadcast;

/// <summary>
/// The first time Red Alert starts, it takes the caster's setup from The Button's folder, so
/// nothing has to be set up again: OBS (obs.json, with the key bindings and the replay folder),
/// the priority rules, roster, graphics, sponsors, alerts, health, Twitch, the stats database, the
/// tools (ffmpeg) and the administration code. Copied, not moved: The Button's folder is left as it
/// was. Files Red Alert already has are never overwritten.
/// </summary>
public static class Migration
{
    public const string Marker = ".migrated-from-the-button";

    public static readonly string[] Files =
    {
        "obs.json", PriorityConfig.FileName, Roster.FileName, Roster.OverridesName, BroadcastSettings.FileName, SponsorBook.FileName, SponsorBook.LogName,
        "alerts.json", "notes-state.json",
        HealthSettings.FileName, TwitchSettings.FileName, "twitch-token.json", "twitch-detectives.json",
    };

    public static readonly string[] Folders = { "broadcast-games", "tools", "Sponsor reports" };

    /// <summary>
    /// Copies from <paramref name="buttonFolder"/> (The Button's settings folder) to
    /// <paramref name="settingsFile"/>'s folder, once. Returns what it copied.
    /// </summary>
    public static List<string> Run(string buttonFolder, string settingsFile)
    {
        var copied = new List<string>();
        string to = Path.GetDirectoryName(settingsFile)!;
        string marker = Path.Combine(to, Marker);
        if (File.Exists(marker) || !Directory.Exists(buttonFolder)) return copied;
        Directory.CreateDirectory(to);
        foreach (var name in Files)
        {
            if (Copy(Path.Combine(buttonFolder, name), Path.Combine(to, name))) copied.Add(name);
        }
        foreach (var swoosh in Directory.GetFiles(buttonFolder, "tt-swoosh*.webm"))
            if (Copy(swoosh, Path.Combine(to, Path.GetFileName(swoosh)))) copied.Add(Path.GetFileName(swoosh));
        foreach (var folder in Folders)
        {
            string src = Path.Combine(buttonFolder, folder);
            if (Directory.Exists(src) && CopyFolder(src, Path.Combine(to, folder)) > 0) copied.Add(folder + "/");
        }
        // The administration code, so it opens already unlocked.
        var settings = BroadcastAppSettings.Load(settingsFile);
        if (settings.AdminCode == null)
        {
            try
            {
                string app = Path.Combine(buttonFolder, "app.json");
                if (File.Exists(app) && JsonDocument.Parse(File.ReadAllText(app)).RootElement.Str("AdminCode") is { } code)
                {
                    settings.AdminCode = code;
                    settings.Save(settingsFile);
                    copied.Add("administration code");
                }
            }
            catch (Exception) { }
        }
        SafeFile.WriteAllText(marker, DateTime.UtcNow.ToString("o") + "\n" + string.Join("\n", copied));
        return copied;
    }

    /// <summary>
    /// The app's folder from when it was called TT Broadcast (%LOCALAPPDATA%\TTBroadcast), copied
    /// once into <paramref name="newFolder"/> when that doesn't exist yet. True when it copied.
    /// </summary>
    public static bool FromOldName(string oldFolder, string newFolder)
    {
        if (Directory.Exists(newFolder) || !Directory.Exists(oldFolder)) return false;
        // WebView2's cache isn't worth taking; the app makes a new one.
        int n = CopyFolder(oldFolder, newFolder, except: "WebView2");
        Directory.CreateDirectory(newFolder);
        return n > 0;
    }

    /// <summary>Copies a folder's files (not those whose path in it starts with <paramref name="except"/>): how many.</summary>
    private static int CopyFolder(string from, string to, string? except = null) =>
        Directory.GetFiles(from, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(from, file))
            .Count(file => (except == null || !file.StartsWith(except, StringComparison.OrdinalIgnoreCase)) && Copy(Path.Combine(from, file), Path.Combine(to, file)));

    /// <summary>Copies a file unless it's there already; true when it did (one that can't be copied is left out).</summary>
    private static bool Copy(string from, string to)
    {
        if (!File.Exists(from) || File.Exists(to)) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to);
            return true;
        }
        catch (Exception) { return false; }
    }
}
