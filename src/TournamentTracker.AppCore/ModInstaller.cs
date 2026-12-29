using System.Diagnostics;
using System.IO.Compression;

namespace TournamentTracker.App;

public sealed class ModState
{
    public bool GameFound { get; set; }
    public bool Installed { get; set; }
    public string? InstalledVersion { get; set; }
    /// <summary>What Among Us.exe is built for: "x86" (32-bit, before the 29 September 2026 update), "x64", or null if unreadable.</summary>
    public string? GameArch { get; set; }
    /// <summary>What BepInEx's loader (winhttp.dll) is built for, or null when it isn't there.</summary>
    public string? LoaderArch { get; set; }
    /// <summary>The loader is the one the newest Among Us needs (64-bit), whatever the game file says.</summary>
    public bool LoaderMatchesGame => LoaderArch == ModInstaller.TargetArch;
}

public sealed class Release
{
    public string Tag { get; set; } = "";
    /// <summary>The full bundle (mod and BepInEx) for each game bitness: "x86" and "x64".</summary>
    public Dictionary<string, ReleaseAsset> Bundles { get; set; } = new();
    public ReleaseAsset? BundleFor(string arch) => Bundles.GetValueOrDefault(arch);
    /// <summary>The Button itself (TheButton.exe) in this release, if it has one.</summary>
    public ReleaseAsset? App { get; set; }
}

/// <summary>Installs and updates the mod (with its BepInEx loader) in the Among Us folder.</summary>
public sealed class ModInstaller
{
    /// <summary>The full bundle for one bitness: TournamentTracker-Full-x86.zip or -x64.zip.</summary>
    public static string BundleName(string arch) => $"TournamentTracker-Full-{arch}.zip";
    /// <summary>The bundle's name before 64-bit Among Us (always x86). Releases keep it for older copies of The Button.</summary>
    public const string LegacyBundleName = "TournamentTracker-Full.zip";
    /// <summary>
    /// The loader The Button installs: 64-bit, for Among Us since its 29 September 2026 patch.
    /// The game file's bitness is only shown, not used to choose (the 32-bit bundle stays in
    /// releases for installing by hand).
    /// </summary>
    public const string TargetArch = "x64";
    public const string AppName = "TheButton.exe";
    private const string Marker = "installed.json";
    private readonly HttpClient _http;
    private readonly ILog _log;

    public ModInstaller(HttpClient http, ILog? log = null)
    {
        _http = http;
        _log = log ?? NullLog.Instance;
    }

    public static string DataDir(string gameDir) => Path.Combine(gameDir, "BepInEx", "config", "TournamentTracker");

    public static ModState State(string? gameDir)
    {
        var state = new ModState { GameFound = GameLocator.IsGameFolder(gameDir) };
        if (!state.GameFound) return state;
        string dll = Path.Combine(gameDir!, "BepInEx", "plugins", "TournamentTracker.dll");
        state.Installed = File.Exists(dll);
        state.GameArch = GameArch(gameDir!);
        string loader = Path.Combine(gameDir!, "winhttp.dll");
        if (File.Exists(loader)) state.LoaderArch = Machine(loader);
        try
        {
            string marker = Path.Combine(DataDir(gameDir!), Marker);
            if (File.Exists(marker)) state.InstalledVersion = JsonDocument.Parse(File.ReadAllText(marker)).RootElement.GetProperty("tag").GetString();
        }
        catch (Exception) { }
        // The mod's own version wins: the marker can be missing or behind (a copy installed by hand).
        try
        {
            if (state.Installed && System.Reflection.AssemblyName.GetAssemblyName(dll).Version is Version v && v.Major + v.Minor + v.Build > 0)
                state.InstalledVersion = "v" + v.ToString(3);
        }
        catch (Exception) { }
        return state;
    }

    /// <summary>What Among Us.exe in this folder is built for ("x86" or "x64"), or null.</summary>
    public static string? GameArch(string gameDir) => Machine(Path.Combine(gameDir, GameLocator.Exe));

    /// <summary>
    /// Reads an exe's or DLL's machine type from its PE header: 0x14C is 32-bit x86, 0x8664
    /// is x64. Null when the file is missing, isn't a PE file, or is something else.
    /// </summary>
    public static string? Machine(string file)
    {
        try
        {
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new BinaryReader(f);
            if (f.Length < 0x40 || r.ReadUInt16() != 0x5A4D) return null;          // "MZ"
            f.Seek(0x3C, SeekOrigin.Begin);
            int pe = r.ReadInt32();
            if (pe <= 0 || pe + 6 > f.Length) return null;
            f.Seek(pe, SeekOrigin.Begin);
            if (r.ReadUInt32() != 0x00004550) return null;                          // "PE\0\0"
            return r.ReadUInt16() switch { 0x14C => "x86", 0x8664 => "x64", _ => null };
        }
        catch (Exception) { return null; }
    }

    public async Task<Release?> LatestAsync()
    {
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{GitHubRepo.Name}/releases/latest");
            request.Headers.UserAgent.ParseAdd("TournamentTracker-App");
            using var response = await _http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement;
            // Each file with the size and SHA-256 the release lists, so a download can be checked.
            var assets = json.GetProperty("assets").EnumerateArray()
                .Select(ReleaseAsset.From).OfType<ReleaseAsset>()
                .ToDictionary(a => a.Name);
            var bundles = new Dictionary<string, ReleaseAsset>();
            foreach (var arch in new[] { "x86", "x64" })
                if (assets.TryGetValue(BundleName(arch), out var bundle)) bundles[arch] = bundle;
            // Releases from before 64-bit Among Us only have the x86 bundle, under its old name.
            if (!bundles.ContainsKey("x86") && assets.TryGetValue(LegacyBundleName, out var legacy)) bundles["x86"] = legacy;
            if (bundles.Count == 0) return null;
            return new Release
            {
                Tag = json.GetProperty("tag_name").GetString() ?? "",
                Bundles = bundles,
                App = assets.GetValueOrDefault(AppName),
            };
        }
        catch (Exception) { return null; }
    }

    public static bool GameRunning()
    {
        var found = Process.GetProcessesByName("Among Us");
        try { return found.Length > 0; }
        finally { foreach (var p in found) p.Dispose(); }
    }

    private static readonly object RunningLock = new();
    private static bool _running;
    private static DateTime _runningAt = DateTime.MinValue;

    /// <summary>
    /// <see cref="GameRunning"/> as seen in the last few seconds. For checks made on every refresh of
    /// The Button (auto-update and auto-repair waiting for Among Us to close): each real look goes
    /// through every process on the PC. Installing itself always looks again.
    /// </summary>
    public static bool GameRunningLately()
    {
        lock (RunningLock)
        {
            var now = DateTime.UtcNow;
            if (now - _runningAt < TimeSpan.FromSeconds(5)) return _running;
            _running = GameRunning();
            _runningAt = now;
            return _running;
        }
    }

    /// <summary>
    /// Downloads the release's bundle and, when it matches the size and SHA-256 the release
    /// lists, copies it over the game folder. Settings, links, stats and the setup code live in
    /// BepInEx/config, which the bundle never contains.
    /// </summary>
    public async Task<string> InstallAsync(string gameDir, Release release, Action<string> progress)
    {
        if (!GameLocator.IsGameFolder(gameDir)) return "That folder doesn't have Among Us in it.";
        if (GameRunning()) return "Close Among Us first: its files are in use while it runs.";
        // BepInEx's loader has to match the game: the newest Among Us is 64-bit, so always the x64 build.
        if (release.BundleFor(TargetArch) is not { } bundle)
            return $"{release.Tag} has no mod download for 64-bit Among Us yet. Update The Button, or wait for the next release.";
        RemoveSetAside(gameDir);
        string temp = Path.Combine(Path.GetTempPath(), "tt-install-" + Guid.NewGuid().ToString("N"));
        try
        {
            progress($"Downloading {release.Tag} (64-bit)…");
            Directory.CreateDirectory(temp);
            string zip = Path.Combine(temp, BundleName(TargetArch));
            string error = await bundle.DownloadAsync(_http, zip, _log,
                status => $"The download failed ({status}). Check your internet connection and try again.").ConfigureAwait(false);
            if (error.Length > 0) return error;
            progress("Installing…");
            string unpacked = Path.Combine(temp, "bundle");
            ZipFile.ExtractToDirectory(zip, unpacked);
            CopyOver(unpacked, gameDir);
            SafeFile.WriteAllText(Path.Combine(DataDir(gameDir), Marker), JsonSerializer.Serialize(new { tag = release.Tag, at = DateTime.UtcNow }));
            var state = State(gameDir);
            if (!state.Installed || state.LoaderArch == null) return "The files didn't all land. Try again, or run the app as administrator if the game is in Program Files.";
            if (!state.LoaderMatchesGame)
                return "The mod loader that was downloaded is 32-bit, not 64-bit. Try again; if it keeps happening, the release was packaged wrong.";
            return "";
        }
        catch (FileLockedException e)
        {
            return e.Message;
        }
        catch (UnauthorizedAccessException)
        {
            return "Windows wouldn't let the app write to the game folder. Close Among Us, or run the app as administrator.";
        }
        catch (Exception e)
        {
            return "Install failed: " + e.Message;
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (Exception) { }
        }
    }

    /// <summary>BepInEx's own settings file, where its console window is switched on or off.</summary>
    public static string BepInExConfig(string gameDir) => Path.Combine(gameDir, "BepInEx", "config", "BepInEx.cfg");

    /// <summary>Where BepInEx.cfg has the console window's section, and its "Enabled = …" line (-1: it doesn't).</summary>
    private static (int Section, int Enabled) FindConsole(IReadOnlyList<string> lines)
    {
        int section = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line.StartsWith('['))
            {
                if (section >= 0) break;
                if (line.Same("[Logging.Console]")) section = i;
            }
            else if (section >= 0 && line.StartsWith("Enabled", StringComparison.OrdinalIgnoreCase) && line.Contains('=')) return (section, i);
        }
        return (section, -1);
    }

    /// <summary>
    /// Whether BepInEx's console window (the black window with the mod's log) shows when Among Us
    /// starts. BepInEx shows it unless its config says otherwise; the log file is written either way.
    /// </summary>
    public static bool ConsoleShown(string gameDir)
    {
        string file = BepInExConfig(gameDir);
        if (!File.Exists(file)) return true;
        var lines = File.ReadAllLines(file);
        int at = FindConsole(lines).Enabled;
        return at < 0 || !lines[at].Substring(lines[at].IndexOf('=') + 1).Trim().Same("false");
    }

    /// <summary>
    /// Shows or hides BepInEx's console window from the next start of Among Us, keeping the rest of
    /// BepInEx.cfg as it is (the file is made, with just this, before BepInEx's first run).
    /// </summary>
    public static void SetConsole(string gameDir, bool show)
    {
        string file = BepInExConfig(gameDir);
        string enabled = "Enabled = " + (show ? "true" : "false");
        var lines = File.Exists(file) ? File.ReadAllLines(file).ToList() : new List<string>();
        var (section, at) = FindConsole(lines);
        if (at >= 0) lines[at] = enabled;
        else if (section >= 0) lines.Insert(section + 1, enabled);
        else
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
            lines.AddRange(new[] { "[Logging.Console]", "", "## Enables showing a console for log output.", "# Setting type: Boolean", "# Default value: true", enabled });
        }
        // As File.WriteAllLines writes it, but never half a file.
        SafeFile.WriteAllText(file, string.Concat(lines.Select(l => l + Environment.NewLine)));
    }

    /// <summary>What a file in use is renamed to so the new one can go in its place.</summary>
    public const string SetAsideSuffix = ".tt-old";

    /// <summary>
    /// Copies the bundle over the game folder. Files that are already the same are left alone
    /// (so a mod update only touches what changed), a file that's briefly busy (antivirus,
    /// the game still closing) is tried again, and one that stays in use is renamed out of
    /// the way (Windows allows that even for a loaded DLL) and removed on the next install.
    /// </summary>
    public static void CopyOver(string from, string to, TimeSpan? wait = null, int tries = 6)
    {
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(from, file);
            string target = Path.Combine(to, relative);
            if (SameFile(file, target)) continue;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Copy(file, target, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < tries)
                {
                    Thread.Sleep(wait ?? TimeSpan.FromMilliseconds(400));
                }
                catch (IOException)
                {
                    if (!SetAside(target)) throw new FileLockedException(relative, FileLocks.Users(target));
                    File.Copy(file, target, overwrite: true);
                    break;
                }
            }
        }
    }

    private static bool SameFile(string a, string b)
    {
        try
        {
            // The length first: most files that changed aren't read at all.
            var there = new FileInfo(b);
            return there.Exists && there.Length == new FileInfo(a).Length && SafeFile.ReadAllBytes(a).AsSpan().SequenceEqual(SafeFile.ReadAllBytes(b));
        }
        catch (Exception) { return false; }
    }

    private static bool SetAside(string target)
    {
        try
        {
            string aside = target + SetAsideSuffix;
            try { File.Delete(aside); }
            catch (Exception) { aside = target + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + SetAsideSuffix; }
            File.Move(target, aside);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Removes files an earlier install had to rename out of the way.</summary>
    public static void RemoveSetAside(string gameDir)
    {
        foreach (var root in new[] { gameDir, Path.Combine(gameDir, "BepInEx") })
        {
            if (!Directory.Exists(root)) continue;
            var option = root == gameDir ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*" + SetAsideSuffix, option).ToList(); }
            catch (Exception) { continue; }
            foreach (var f in files)
                try { File.Delete(f); } catch (Exception) { }
        }
    }
}

/// <summary>A file in the game folder that something else has open, so the mod can't be installed.</summary>
public sealed class FileLockedException : IOException
{
    public FileLockedException(string file, IReadOnlyList<string> users)
        : base(users.Count > 0
            ? $"{file} in the Among Us folder is in use by {string.Join(", ", users)}. Close {(users.Count == 1 ? "it" : "them")} (or restart your PC) and try again."
            : $"{file} in the Among Us folder is in use by another program. Make sure Among Us is fully closed (check Task Manager), or restart your PC, and try again.")
    { }
}
