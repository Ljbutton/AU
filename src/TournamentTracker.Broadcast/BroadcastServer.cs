// A web answer; and what an action did, as the Stream Deck hears it: an HTTP status (200s: done) and what to say.
global using Reply = (int Status, string Type, byte[] Body);
global using Said = (int Status, string Message);
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using TournamentTracker.Control;
using TournamentTracker.Setup;

namespace TournamentTracker.App.Broadcast;

/// <summary>Red Alert's own settings (settings.json in its folder).</summary>
public sealed class BroadcastAppSettings
{
    /// <summary>The administration code that unlocks everything (null: locked).</summary>
    public string? AdminCode { get; set; }
    /// <summary>Mute every lobby voice from any window (Red Alert doesn't need to be in front).</summary>
    public string MuteHotkey { get; set; } = Hotkey.DefaultMuteAll;
    /// <summary>The Stream Deck links' key (Settings → Stream Deck), kept so the buttons keep working.</summary>
    public string? DeckKey { get; set; }
    /// <summary>Player cameras off for every lobby (on unless turned off).</summary>
    public bool CamOff { get; set; }
    /// <summary>Hold and the desk's automation (auto grid, the countdown…), as left (null: never saved: the defaults).</summary>
    public DeskAutomation? Desk { get; set; }
    /// <summary>Team watch: the Watch page listens on the network (off unless turned on in Settings).</summary>
    public bool TeamWatch { get; set; }
    /// <summary>The Watch page's code (a secret: taken out of support bundles, never logged). A new one each time Team watch is turned on.</summary>
    public string? WatchCode { get; set; }
    /// <summary>Without OBS, the Watch page shows each host's own video: everyone watching then gets each host's view link, which signing out doesn't take back.</summary>
    public bool WatchHostVideo { get; set; }

    public static BroadcastAppSettings Load(string file) => Files.ReadJson<BroadcastAppSettings>(file) ?? new BroadcastAppSettings();

    public void Save(string file) => Files.WriteJson(file, this);
}

/// <summary>What the Windows window gives the broadcast app: where things are, and how to open files and links.</summary>
public sealed class BroadcastEnvironment
{
    /// <summary>settings.json in the app's folder; every other file (obs.json, caster-priority.json…) goes next to it.</summary>
    public string SettingsFile { get; set; } = "";
    public Action<string> Open { get; set; } = _ => { };
    public string Version { get; set; } = "";
    /// <summary>The running RedAlert.exe, so Settings can update it. Null: no updating (tests, other platforms).</summary>
    public string? ExePath { get; set; }
    public Action Restart { get; set; } = () => { };
    /// <summary>The caster pages' port (OBS points at it); 0 picks any free one (tests).</summary>
    public int CasterPort { get; set; } = CasterServer.DefaultPort;
    /// <summary>This app's own screen; 0 picks any free one. Fixed, so a producer's browser can find it later.</summary>
    public int Port { get; set; } = BroadcastServer.DefaultPort;
    /// <summary>Where the support bundle goes; null: the Desktop (else next to the settings).</summary>
    public string? SupportFolder { get; set; }
    /// <summary>OBS's own folder, for the support bundle; null: %APPDATA%\obs-studio.</summary>
    public string? ObsFolder { get; set; }
    /// <summary>The Watch page's port while Team watch is on (8780, else the next free one); 0 picks any free one (tests).</summary>
    public int WatchPort { get; set; } = WatchServer.DefaultPort;
    /// <summary>The Watch page's pictures are taken by their own loop (false: tests step it themselves).</summary>
    public bool WatchCapture { get; set; } = true;
    /// <summary>The address the Watch page listens on: null for every network (Red Alert), loopback for tests.</summary>
    public IPAddress? WatchBind { get; set; }
}

/// <summary>
/// Red Alert's screen and everything behind it (the caster desk, OBS, replays, the caster pages, Twitch),
/// served on this computer only. Every /app/ call needs the per-launch token the page was given, so no
/// website can drive it. Unlocked with the tournament's administration code.
/// </summary>
public sealed partial class BroadcastServer : IDisposable
{
    public const int DefaultPort = 8768;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly BroadcastEnvironment _env;
    private readonly BroadcastAppSettings _settings;
    private readonly HttpClient _http;
    private Organizer? _organizer;
    private CasterServer? _caster;
    private CasterDesk? _desk;
    private ObsDirector? _obs;
    private ReplayManager? _replays;
    private BroadcastApp? _broadcast;
    private TwitchDirector? _twitch;
    private Timer? _twitchTimer;
    private MontageManager? _montages;

    public int Port { get; }
    public string Token { get; }

    /// <summary>The Mute all key, as the window should register it; raised when it changes.</summary>
    public string MuteHotkey => Hotkey.TryParse(_settings.MuteHotkey, out _, out _, out var n) ? n : Hotkey.DefaultMuteAll;
    public event Action<string>? MuteHotkeyChanged;
    /// <summary>Set by the window when Windows wouldn't give it the key (another app has it).</summary>
    public string? HotkeyProblem { get; set; }

    /// <summary>The Mute all key was pressed (anywhere in Windows): every lobby voice off, or back on.</summary>
    public void MuteHotkeyPressed()
    {
        var obs = _obs;
        if (obs == null) return;
        obs.Settings.Voice.MuteAll = !obs.Settings.Voice.MuteAll;
        _ = obs.VoiceChangedAsync();
        DeckPoke();
    }
    public string Url => $"http://127.0.0.1:{Port}/";
    public CasterDesk? Desk => _desk;
    public string? CasterUrl => _caster?.Url;
    // For tests.
    internal ObsDirector? Obs => _obs;
    internal ReplayManager? Replays => _replays;

    public BroadcastServer(BroadcastEnvironment env, HttpClient http)
    {
        _env = env;
        _http = http;
        // A file of Red Alert's that couldn't be read (and was kept as name.corrupt-…) is said in its log.
        if (!string.IsNullOrEmpty(env.SettingsFile)) Files.Warn = m => Log.Warn(m);
        _settings = BroadcastAppSettings.Load(env.SettingsFile);
        Token = LocalServer.NewToken();
        _listener = Listen(env.Port);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Task.Run(() => LocalServer.Serve(_listener, _cts.Token, Route));
        StartDesk();
        StartWatch();
    }

    /// <summary>
    /// Listens on the usual port, else the next three (where the Stream Deck plugin looks for it, by
    /// asking /deck/hello), else any free one (see <see cref="PortWarning"/>).
    /// </summary>
    private static TcpListener Listen(int port) =>
        LocalServer.Listen(port == DefaultPort ? Enumerable.Range(DefaultPort, 4).ToArray() : new[] { port });

    private void TrySave()
    {
        try { _settings.Save(_env.SettingsFile); } catch (Exception) { }
    }

    /// <summary>Opens a file or folder with Windows (nothing when there's none, or Windows can't).</summary>
    private void Open(string? path)
    {
        if (path != null) try { _env.Open(path); } catch (Exception) { }
    }

    private FileLog? _logFile;
    /// <summary>Red Alert's own log (red-alert.log next to its settings; the one before is kept as red-alert.log.1).</summary>
    public FileLog Log => _logFile ??= new FileLog(SideFolder(), RedAlertSupport.LogName, keepPrevious: true);

    private string? SideFolder() => string.IsNullOrEmpty(_env.SettingsFile) ? null : Path.GetDirectoryName(_env.SettingsFile);

    private string? SideFile(string name) => SideFolder() is { } folder ? Path.Combine(folder, name) : null;

    /// <summary>Stops everything <see cref="StartDesk"/> started (locked from here on); done once OBS has been let go.</summary>
    private Task StopDesk()
    {
        var parts = new IDisposable?[] { _twitchTimer, _twitch, _caster, _organizer, _desk, _replays };
        var obs = _obs;
        _desk = null;
        _twitchTimer = null;
        _twitch = null;
        _caster = null;
        _organizer = null;
        _replays = null;
        _obs = null;
        _panic = null;
        foreach (var part in parts) part?.Dispose();
        return obs == null ? Task.CompletedTask : obs.DisposeAsync().AsTask();
    }

    /// <summary>Starts (or stops) the desk, OBS, replays, the caster pages and Twitch for the saved administration code.</summary>
    private void StartDesk()
    {
        _ = StopDesk();
        if (_settings.AdminCode == null || !SetupCode.TryParse(_settings.AdminCode, out var code, out _) || !code.IsAdmin) return;
        // The lobbies last known are kept on disk: back at once after a restart (marked cached until the channel confirms them).
        var organizer = _organizer = new Organizer(code, _http, log: Log, cacheFile: SideFile(Organizer.CacheFileName));
        var caster = _caster = new CasterServer(organizer, _env.CasterPort);
        var desk = new CasterDesk(SideFile(PriorityConfig.FileName), rosterPath: SideFile(Roster.FileName), dataFolder: SideFolder())
        {
            ExternalGames = () => organizer.Games,
            Advance = () => organizer.Advance,
            GamesPerRound = () => organizer.GamesPerRound,
        };
        RestoreDesk(desk);
        // The overlay, video and multiview pages follow what's on stream (unless pinned).
        caster.Follow = () => FirstLobby(desk.OnAir);
        desk.AirChangedInObs += _ => caster.Refresh();
        desk.HostCommand += SpecOut;
        desk.CamsOn = () => !_settings.CamOff;
        desk.PanicOn = () => _panic is { } inPanic && PanicInEffect(desk, inPanic);
        // A panic put right by hand is forgotten as soon as it is (before the Stream Deck hears of it).
        desk.Changed += PanicCheck;
        desk.Changed += DeckPoke;
        desk.Suggestions.Changed += DeckPoke;
        var obs = _obs = new ObsDirector(SideFile(ObsSettings.FileName), desk, () => ObsFeeds(caster, desk))
        {
            VoiceFeeds = () => WithSim(caster.VoiceLinks(), caster, desk, "simvoice"),
            CamFeeds = () => caster.CamLinks(),
            MuteHotkey = MuteHotkey,
        };
        obs.ImpostorTagsOn = () => Showing("impostorTags");
        obs.OutputChanged += DeckPoke;
        // OBS first: the caster pages' refresh can't hold up (or, throwing, stop) the switch.
        desk.Switch = air =>
        {
            if (obs.Connected) _ = obs.ApplyAsync(air, air.Transition);
            try { caster.Refresh(); } catch (Exception) { }
        };
        var broadcast = _broadcast = new BroadcastApp(desk, () => _obs, SideFile(BroadcastSettings.FileName));
        if (caster.Url != null)
        {
            obs.TagUrl = caster.Url + "replaytag";
            obs.BroadcastUrl = caster.Url + "broadcast";
        }
        caster.MorePages = path => BroadcastPage(broadcast, desk, path);
        var builder = new MontageBuilder(() => obs.Settings.Replay, () => obs.ClipFolder, SideFile("tools"));
        // The swoosh in the tournament's colours, with its logo; made again when they change.
        builder.SwooshTheme = () =>
        {
            var t = broadcast.Settings.Current.Theme;
            return (t.Primary, t.Accent, string.IsNullOrEmpty(t.Logo) || t.Logo.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? null : t.Logo);
        };
        obs.SwooshKey = () =>
        {
            var t = broadcast.Settings.Current.Theme;
            string look = $"v2|{t.Primary}|{t.Accent}|{t.Logo}|{(File.Exists(t.Logo) ? File.GetLastWriteTimeUtc(t.Logo).Ticks : 0)}";
            return Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(look)))[..8].ToLowerInvariant();
        };
        obs.MakeSwoosh = builder.SwooshAsync;
        var replays = _replays = new ReplayManager(desk, obs) { TagChanged = json => caster.ReplayNow = json, Builder = builder, Sponsors = desk.Sponsors };
        var montages = _montages = new MontageManager(desk, replays, builder, desk.Sponsors, () => obs.Settings.Replay, archivePath: SideFile(MontageManager.ArchiveFile));
        replays.Protected = montages.ClipFiles;
        replays.Saved += _ => DeckPoke();
        replays.OnChanged += _ => DeckPoke();
        var twitch = _twitch = new TwitchDirector(desk, SideFolder(), _http) { Clips = replays.ReadyClips, PlayReplay = replays.PlayAsync };
        broadcast.Extras["twitch"] = twitch.Overlay;
        int ticking = 0;
        _twitchTimer = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref ticking, 1) == 1) return;
            twitch.TickAsync().ContinueWith(_ => Interlocked.Exchange(ref ticking, 0));
        }, null, 1000, 1000);
        if (!twitch.Settings.Off && (twitch.Settings.TestMode || twitch.Auth.Token != null)) _ = twitch.ConnectAsync();
        // Simulation stopped: the desk has cleared its own things; the rest of the fake lobbies' go too.
        desk.SimStopped += which => _ = Task.Run(async () =>
        {
            try
            {
                await twitch.ForgetAsync(which).ConfigureAwait(false);
                var clips = await replays.ForgetAsync(which).ConfigureAwait(false);
                await replays.StopIfAsync(montages.Forget(which, clips)).ConfigureAwait(false);
                await obs.ForgetSimAsync(which).ConfigureAwait(false);
            }
            catch (Exception) { }
        });
        // Last: with a desk, everything above is there.
        _desk = desk;
        obs.Start();
    }

    /// <summary>What OBS loads from the caster port besides the caster pages: the graphics app, and what it and the replay tag read.</summary>
    private static (string Type, byte[] Body)? BroadcastPage(BroadcastApp app, CasterDesk desk, string path)
    {
        var (route, query) = SplitPath(path);
        return route switch
        {
            "/broadcast" => (Html, UiFiles.Bytes(Ui, "ui/broadcast.html")),
            // With the broadcast delay, its game data as it was that long ago (in step with the lobbies' pictures).
            "/broadcast/state" => ("application/json", JsonSerializer.SerializeToUtf8Bytes(app.OnStream(JsonAs.Camel), JsonAs.Camel)),
            "/broadcast/logo" => app.Logo(),
            "/sponsorfile" => desk.Sponsors.MediaFile(HttpRequest.Query(query, "name"), HttpRequest.Query(query, "what")),
            _ => UiFiles.Asset(Ui, route),
        };
    }

    private static string? FirstLobby(OnAir air) => air.Slots.FirstOrDefault(x => x != null);

    private static string Names(IEnumerable<string?> slots) => string.Join(", ", slots.Where(x => x != null));

    private bool Showing(string element) => _broadcast?.Settings.Current.Elements.GetValueOrDefault(element) == true;

    private string? _ffmpegNote;

    /// <summary>Games finished so far (for sponsor reads "every N games").</summary>
    private int PlayedGames() => _desk?.Archive.Games.Count ?? 0;

    private object SponsorState(CasterDesk desk)
    {
        var tallies = desk.Sponsors.Tallies();
        return new
        {
            desk.Sponsors.Problem,
            FfmpegNote = _ffmpegNote,
            Reads = desk.Sponsors.ReadsDue(PlayedGames(), desk.Tables.CurrentRound),
            List = desk.Sponsors.Sponsors.Select(x =>
            {
                var tally = tallies.GetValueOrDefault(x.Name);
                return new
                {
                    x.Name, x.Tagline, x.Placements,
                    Read = !x.HasRead ? null : x.ReadEveryMinutes > 0 ? $"read every {x.ReadEveryMinutes} min" : x.ReadEveryGames > 0 ? $"read every {x.ReadEveryGames} games" : $"read every {x.ReadEveryRounds} rounds",
                    tally.Reads,
                    tally.Shown,
                    Seconds = Math.Round(tally.Seconds),
                };
            }).ToList(),
        };
    }

    private static List<(string Lobby, string Url)> ObsFeeds(CasterServer caster, CasterDesk desk) => WithSim(caster.ObsLinks(), caster, desk, "sim");

    /// <summary><see cref="ObsFeeds"/> as a small live picture of each lobby (VDO.Ninja asked for a low resolution, no sound).</summary>
    private static List<(string Lobby, string Url)> SmallFeeds(CasterServer caster, CasterDesk desk) =>
        ObsFeeds(caster, desk).Select(f => (f.Lobby, f.Url.Contains("vdo.ninja", StringComparison.OrdinalIgnoreCase) ? f.Url + "&scale=25&noaudio" : f.Url)).ToList();

    /// <summary>The lobbies' links, and for each simulated lobby the caster page that stands in for one.</summary>
    private static List<(string Lobby, string Url)> WithSim(List<(string Lobby, string Url)> list, CasterServer caster, CasterDesk desk, string page)
    {
        if (desk.Simulating && caster.Url != null)
            foreach (var r in desk.Board.Ranking())
                if (!list.Any(l => l.Lobby.Same(r.Lobby)))
                    list.Add((r.Lobby, caster.Url + page + "?lobby=" + Uri.EscapeDataString(r.Lobby)));
        return list;
    }

    /// <summary>
    /// A host's setup code against the administration code: does the host's live data go to the
    /// channel Red Alert reads, and can Red Alert's bot read what the host's bot posts?
    /// </summary>
    private Reply CheckHostCode(string text)
    {
        if (_organizer is not { } mine) return Say(false, "Unlock Red Alert with the administration code first.");
        if (!SetupCode.TryParse(text, out var host, out var error)) return Say(false, error);
        if (host.IsAdmin) return Say(false, "That's an administration code. Paste a host's setup code.");
        bool prelim = host.Mode == "prelim", reports = !string.IsNullOrEmpty(host.ResultsChannelId);
        var warnings = new List<string>();
        if (!reports)
            warnings.Add(prelim
                ? "This preliminary code has no Red Alert channel: its lobby won't show in Red Alert. Make the code with the Red Alert channel ID filled in."
                : "This code has no results channel: its lobby won't show in Red Alert.");
        else if (host.ResultsChannelId != mine.ResultsChannelId)
            warnings.Add($"This host's live data goes to channel {host.ResultsChannelId}, but Red Alert reads channel {mine.ResultsChannelId}. Make the host's code (or the administration code) with the same channel.");
        if (!string.IsNullOrEmpty(host.GuildId) && !string.IsNullOrEmpty(mine.GuildId) && host.GuildId != mine.GuildId)
            warnings.Add($"This code is for server {host.GuildId}, the administration code for server {mine.GuildId}.");
        var hostBots = (host.BotTokens ?? new List<string>()).Select(SetupCode.BotIdOf).Where(id => id.Length > 0).ToList();
        if (hostBots.Count > 0 && !hostBots.Contains(mine.BotId))
            warnings.Add("The host's bot isn't the administration bot. That works only if the administration bot has Message Content Intent on (Discord Developer Portal → Bot) and can read the channel.");
        else if (hostBots.Count == 0 && reports)
            warnings.Add("This code has no bot: the host adds their own in The Button. Their live data reaches Red Alert only if the administration bot has Message Content Intent on.");
        return Ok(new { ok = true, warnings, message = warnings.Count > 0 ? null : $"Matches: this {(prelim ? "preliminary" : "host")} code's live data goes to the channel Red Alert reads, with the same bot." });
    }

    private Reply SetAdminCode(string text)
    {
        string? code = null;
        string said = "Locked.";
        if (text.Trim().Length > 0)
        {
            if (!SetupCode.TryParse(text, out var admin, out var error)) return Say(false, error);
            if (!admin.IsAdmin) return Say(false, "That's a host setup code. Red Alert needs the administration code from the organiser.");
            code = admin.Encode();
            said = $"Unlocked for {admin.TournamentName}.";
        }
        _settings.AdminCode = code;
        TrySave();
        StartDesk();
        // The remembered lobbies' links carry the hosts' VDO.Ninja passwords: not kept once locked.
        if (code == null) Files.Delete(SideFile(Organizer.CacheFileName));
        return Say(true, said);
    }

    // ---- Serving --------------------------------------------------------------------------------

    private const string Html = "text/html; charset=utf-8", Locked = "Administration is locked.";
    private static Assembly Ui => typeof(BroadcastServer).Assembly;

    private static Reply Text(int status, string type, string text) => (status, type, Encoding.UTF8.GetBytes(text));
    private static Reply Json(int status, object value) => (status, "application/json", JsonSerializer.SerializeToUtf8Bytes(value, JsonAs.Camel));
    private static Reply Ok(object value) => Json(200, value);
    private static Reply Say(bool ok, string? message) => Ok(new { ok, message });
    private static Reply Say(Said r) => Say(Done(r.Status), r.Message);
    private static bool Done(int status) => status is >= 200 and < 300;
    private static Reply NotFound => Text(404, "text/plain", "Not found");

    /// <summary>"/a/b?c=1" as its route and its query ("" when there's none).</summary>
    internal static (string Route, string Query) SplitPath(string path)
    {
        int at = path.IndexOf('?');
        return at < 0 ? (path, "") : (path.Substring(0, at), path.Substring(at + 1));
    }

    /// <summary>Rebuild TT scenes (and the Live desk's Fix): every scene and source again, failed lobbies tried now.</summary>
    private static async Task<Reply> RebuildAsync(ObsDirector obs, CasterDesk desk)
    {
        await obs.BuildAsync().ConfigureAwait(false);
        await obs.EnsureReplaySceneAsync().ConfigureAwait(false);
        await obs.EnsureBroadcastAsync().ConfigureAwait(false);
        await obs.EnsureSwooshAsync().ConfigureAwait(false);
        await obs.EnsureVoiceAsync().ConfigureAwait(false);
        if (desk.OnAir.Layout != "none") await obs.ApplyAsync(desk.OnAir).ConfigureAwait(false);
        if (obs.SourceProblems is { Count: > 0 } problems)
            return Say(false, "Not in OBS: " + string.Join("; ", problems.Select(p => $"{p.Key} ({p.Value})")));
        var other = new[] { obs.Problem, obs.ReplayProblem, obs.SwooshProblem, obs.VoiceProblem }.FirstOrDefault(p => p != null && !p.StartsWith("Install", StringComparison.Ordinal) && !p.StartsWith("No swoosh", StringComparison.Ordinal));
        return other != null ? Say(false, "The TT scenes are rebuilt, but: " + other) : Say(true, "The TT scenes are up to date.");
    }

    /// <summary>Every request, answered: an action that throws says what went wrong instead of leaving its button silent.</summary>
    internal async Task<Reply> Route(string method, string path, Dictionary<string, string> headers, string body)
    {
        try { return await RouteCore(method, path, headers, body).ConfigureAwait(false); }
        catch (Exception e) when (path.StartsWith("/app/", StringComparison.Ordinal))
        {
            return Say(false, "That didn't work: " + e.Message);
        }
        // A Stream Deck key shows the error instead of finding nothing there (OFFLINE).
        catch (Exception e) when (path.StartsWith("/deck/", StringComparison.Ordinal))
        {
            return DeckReply((500, "That didn't work: " + e.Message));
        }
        // Hold and the desk's automation, kept for the next start when an action changed them (DeskMemory).
        finally { if (method == "POST" || path.StartsWith("/deck/", StringComparison.Ordinal)) KeepDesk(); }
    }

    private async Task<Reply> RouteCore(string method, string path, Dictionary<string, string> headers, string body)
    {
        // Only this computer, by name: stops a web page reaching us through DNS tricks.
        if (headers.TryGetValue("host", out var host) && !Regex.IsMatch(host, @"^(127\.0\.0\.1|localhost)(:\d+)?$")) return Text(403, "text/plain", "Forbidden");

        var (route, query) = SplitPath(path);
        if (method == "GET")
        {
            if (route is "/" or "/index.html")
            {
                PageOpened();
                return Text(200, Html, UiFiles.Text(Ui, "ui/caster.html").Replace("__APP_TOKEN__", Token));
            }
            // The replay viewer (the same as The Button's): it loads a kept game with ?src=.
            if (route == "/viewer")
                return Text(200, Html,
                    "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>Replay</title></head><body style=\"margin:0\">"
                    + UiFiles.Text(Ui, "ui/viewer-body.html") + "</body></html>");
            if ((UiFiles.Asset(Ui, route) ?? UiFiles.Base(Ui, route)) is { } file) return (200, file.Type, file.Body);
        }
        // Stream Deck links: their own key (they can't send the app's header, and must survive restarts).
        if (route.StartsWith("/deck/", StringComparison.Ordinal) && method is "GET" or "POST") return await Deck(route, query).ConfigureAwait(false);
        if (!route.StartsWith("/app/", StringComparison.Ordinal)) return NotFound;

        string Q(string name) => HttpRequest.Query(query, name);
        headers.TryGetValue("x-app-token", out var token);
        if (token != Token && Q("token") != Token) return Json(401, new { error = "bad token" });
        PageAsked();
        // An action: the desk's next answer is new (it shows what the click did).
        if (method == "POST") Interlocked.Increment(ref _postVersion);

        var a = Args.Parse(body);
        switch ((method, route))
        {
            case ("GET", "/app/state"):
                return Ok(new
                {
                    App = _env.Version,
                    Admin = _organizer == null ? null : new { _organizer.Tournament },
                    HotkeyProblem,
                    Update = UpdateState(),
                    Cam = _desk == null ? null : new { On = !_settings.CamOff },
                });
            case ("POST", "/app/update"): return StartUpdate(a["check"] == "true");
            case ("POST", "/app/restart"):
                if (_updateReady == null) return Say(false, "No update is waiting.");
                _ = Task.Run(async () => { await Task.Delay(300).ConfigureAwait(false); _env.Restart(); });
                return Say(true, "Restarting Red Alert…");
            // Settings → Save support bundle (also on the lock screen: it works before the code is in).
            case ("POST", "/app/support"): return await SaveSupportBundleAsync(a.Strings("warnings").Take(50).ToList(), a["window"]).ConfigureAwait(false);
            case ("POST", "/app/admin/code"): return SetAdminCode(a["code"]);
            case ("POST", "/app/admin/checkhost"): return CheckHostCode(a["code"]);
            case ("GET", "/app/admin" or "/app/admin/desk" or "/app/admin/live") when _desk == null || _organizer == null: return Json(404, new { error = "locked" });
            case ("GET", "/app/admin"):
            {
                // The tournament's lobbies, with what the caster pages show.
                var view = JsonSerializer.SerializeToNode(_organizer.State(), JsonAs.Camel)!.AsObject();
                view["casterUrl"] = _caster?.Url;
                view["casterProblem"] = _caster?.Problem;
                view["cast"] = _caster?.Casting;
                view["pinned"] = _caster?.Pinned;
                view["following"] = FirstLobby(_desk.OnAir);
                return Ok(view);
            }
            case ("GET", "/app/admin/desk"): return await ShareAsync(_deskAnswer, DeskPayload).ConfigureAwait(false);
            case ("GET", "/app/admin/live"): return await ShareAsync(_liveAnswer, LivePayload).ConfigureAwait(false);
            case ("GET", "/app/admin/program.jpg"):
            {
                var jpg = _obs == null ? null : await _obs.ProgramShotAsync(int.TryParse(Q("w"), out var w) ? w : 448).ConfigureAwait(false);
                return jpg == null ? (204, "image/jpeg", Array.Empty<byte>()) : (200, "image/jpeg", jpg);
            }
            case ("GET", "/app/admin/media"):
            {
                string id = Q("id"), kind = Q("kind");
                string? file = kind == "montage" ? _montages?.Find(id)?.File ?? _montages?.FindArchived(id)?.File : kind == "thumb" ? _replays?.Find(id)?.Thumbnail : _replays?.Find(id)?.File;
                return File.Exists(file) ? (200, SponsorBook.MediaType(file), File.ReadAllBytes(file)) : NotFound;
            }
            case ("GET", "/app/admin/gamereplay"):
                return _desk?.Replays.File(Q("id")) is { } game ? (200, "application/octet-stream", game) : NotFound;
            case ("GET", "/app/admin/specout"): return Ok(TakeSpecOut());
            case ("GET", "/app/admin/deck"): return Ok(DeckLinks());
            case ("POST", "/app/admin/deck"):
                _settings.DeckKey = null;
                DeckKey();
                return Say(true, "New Stream Deck key: copy the links again (the old ones stop working).");
            case ("GET", "/app/admin/teamwatch"): return Ok(TeamWatchState());
            case ("POST", "/app/admin/teamwatch"): return TeamWatchAction(a);
            case ("POST", "/app/admin/do"):
            {
                // Any Stream Deck action, from the desk page.
                var (status, message) = await DeckActionAsync(a["path"].Split('/', StringSplitOptions.RemoveEmptyEntries), new Args(a.Prop("query")).Text, requireObs: false).ConfigureAwait(false);
                DeckPoke();
                return Ok(new { ok = Done(status), status, message });
            }
            case ("POST", "/app/admin/feedin"):
            {
                if (_desk == null) return Ok(new { ok = false });
                var from = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in a.Items("items"))
                {
                    _desk.Apply(item);
                    if (item.Str("lobby") is { } sender && item.TryGetProperty("src", out _)) from.Add(sender);
                }
                // Each referee's page is told what arrived, so it stops sending those again.
                return Ok(new { ok = true, acks = from.ToDictionary(l => l, l => _desk.Acks(l)) });
            }
            // Real lobbies get the command from the tab, over their VDO.Ninja link; simulated ones here.
            case ("POST", "/app/admin/spec"):
                return Ok(new { ok = a["command"].StartsWith("spec ", StringComparison.Ordinal) && _desk?.SimSpec(a["lobby"], a["command"]) == true });
            case ("POST", "/app/admin/dismiss"):
                _desk?.Dismiss(a["id"]);
                return Ok(new { ok = true });
        }
        const string Buttons = "/app/admin/";
        if (method == "POST" && route.StartsWith(Buttons, StringComparison.Ordinal) && await DeskPostAsync(route.Substring(Buttons.Length), a).ConfigureAwait(false) is { } answer) return answer;
        return Json(404, new { error = "not found" });
    }

    /// <summary>The desk page's buttons (POST /app/admin/<paramref name="route"/>), refused while locked; null: no such route.</summary>
    private async Task<Reply?> DeskPostAsync(string route, Args a)
    {
        if (_desk is not { } desk || _caster is not { } caster || _organizer is not { } organizer || _obs is not { } obs || _broadcast is not { } broadcast
            || _replays is not { } replays || _montages is not { } montages || _twitch is not { } twitch) return Say(false, Locked);
        string action = a["action"], id = a["id"], lobby = a["lobby"];
        bool on = a["on"] == "true";
        // On, off, or (nothing sent) the other way round, as a Stream Deck link says it.
        string how = a.Opt("on") == null ? "toggle" : on ? "on" : "off";
        async Task<Reply> AsDeck(params string[] parts) => Say(await DeckActionAsync(parts, _ => null, requireObs: false).ConfigureAwait(false));
        // Something that plays over the whole screen: not over a sponsor break.
        async Task<Reply> Play(Func<Task<string>> play) => desk.BreakRefusal() is { } inBreak ? Say(false, inBreak) : Say(true, await play().ConfigureAwait(false));

        switch (route)
        {
            case "cast":
                caster.Pin(a["pin"] == "false" ? null : lobby);
                return Say(true, caster.Pinned is { } pinned ? $"Overlay pinned to {pinned}." : "Overlay follows what's on stream.");
            case "health":
            {
                string what = a["what"];
                switch (what)
                {
                    case "forget": desk.ForgetHealth(lobby); return Say(true, $"{lobby} taken off the health list.");
                    case "autoSwitch": return Say(true, desk.SetAutoSwitch(on));
                    case "slate":
                        desk.HealthConfig.Slate = on;
                        desk.HealthConfig.Save(desk.HealthPath);
                        return Say(true, on ? "Be-right-back screen when every lobby is down: on." : "Every lobby down: intermission instead of the be-right-back screen.");
                    case "open":
                        desk.HealthConfig.Save(desk.HealthPath);
                        Open(desk.HealthPath);
                        return Say(true, "Opened health.json.");
                    case "reconnect" when !(desk.Simulating && CasterDesk.IsSimLobby(lobby)):
                        // A real lobby: the page reloads its data link now (see the Live desk's receivers).
                        return Say(true, $"{lobby}: reconnecting its data link.");
                    default:
                        if (!desk.Simulating) return Say(false, "Those buttons are for simulation mode.");
                        return Say(desk.SimFail(lobby, what), what == "reconnect" ? $"{lobby}: reconnecting." : $"{lobby}: simulated {what} problem.");
                }
            }
            case "twitch":
                try { return Say(true, await TwitchActionAsync(twitch, a).ConfigureAwait(false)); }
                catch (Exception e) { return Say(true, "Twitch: " + e.Message); }
            case "interrupted":
            {
                var (command, message) = desk.Decide(id, a["decision"]);
                if (command != null) message += desk.Simulating ? " (Simulation: nothing posted to Discord.)" : " " + await organizer.CommandAsync(command).ConfigureAwait(false);
                return Say(true, message);
            }
            case "show":
            {
                string layout = a.Opt("layout") ?? "full";
                // A sponsor break isn't replaced by another whole-screen break: End break first.
                if (layout is "intermission" or "slate" or "soon" && desk.BreakRefusal() is { } inBreak) return Say(false, inBreak);
                var slots = a.Prop("slots").ValueKind == JsonValueKind.Array ? a.Items("slots").Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : "").ToList() : null;
                var air = desk.Show(lobby, layout, a.Whole("slot"), slots);
                return Say(true, desk.BreakSaid(air) ?? air.Layout switch
                {
                    "full" => $"{FirstLobby(air) ?? lobby} is on stream.",
                    "slate" or "intermission" or "soon" => $"On stream: {Capital(LayoutName(air.Layout))}.",
                    _ => FirstLobby(air) != null ? $"On stream: {string.Join(", ", air.Slots.Select(x => x ?? "empty"))}." : "Nothing on stream.",
                } + desk.DownNote(air.Slots));
            }
            case "watch":
            {
                if (desk.Find(id) is not { } card) return Say(false, "That card is gone.");
                // A card with a saved replay plays it; otherwise its lobby comes back up.
                if (card.ClipId is { } clip && replays.Find(clip)?.State == "ready") return await Play(() => replays.PlayAsync(clip)).ConfigureAwait(false);
                var watched = desk.Show(card.Lobby, desk.OnAir.Layout == "none" ? "full" : desk.OnAir.Layout, 1);
                return Say(true, desk.BreakSaid(watched) ?? $"Back to {card.Lobby}: {NameTag.Plain(card.Text)}.");
            }
            case "obs":
                if (action is "check" or "fix" or "build" && !obs.Connected) return Say(false, "Connect to OBS first.");
                switch (action)
                {
                    case "swoosh":
                        obs.Settings.Swoosh.On = on;
                        obs.SaveSettings();
                        if (on && obs.Connected) await obs.EnsureSwooshAsync().ConfigureAwait(false);
                        return Say(true, on ? "Swoosh on every switch." : "Swoosh off: straight cuts.");
                    case "delay": return Say(true, await obs.SetDelayAsync(a.Num("value")).ConfigureAwait(false));
                    case "check":
                    {
                        int look = (await obs.CheckSetupAsync().ConfigureAwait(false)).Count(c => !c.Ok);
                        return Say(true, look == 0 ? "OBS setup: all good." : $"OBS setup: {look} to look at.");
                    }
                    case "fix":
                        try { return Say(true, await obs.FixAsync(id).ConfigureAwait(false)); }
                        catch (Exception e) { return Say(false, "OBS: " + e.Message); }
                    case "disconnect":
                        await obs.DisconnectAsync().ConfigureAwait(false);
                        return Say(true, "Disconnected from OBS.");
                    case "build":
                        try { return await RebuildAsync(obs, desk).ConfigureAwait(false); }
                        catch (Exception e) { return Say(false, "Rebuilding the TT scenes didn't work: " + e.Message); }
                    default:
                    {
                        // "" is a password too (none); not sent, the saved one is used.
                        string message = await obs.ConnectAsync(a.Opt("host"), a.Whole("port"), a.Text("password")).ConfigureAwait(false);
                        if (obs.Connected && desk.OnAir.Layout != "none" && desk.OnAir.By is "button" or "deck") await obs.ApplyAsync(desk.OnAir).ConfigureAwait(false);
                        return Say(obs.Connected, message);
                    }
                }
            case "replay":
                switch (action)
                {
                    case "save":
                        if (desk.Find(id) is not { } card) return Say(false, "That card is gone.");
                        if (!obs.Connected) return Say(false, "Connect OBS first: replays come from its replay buffer.");
                        _ = Task.Run(() => replays.SaveAsync(card));
                        return Say(true, $"Saving a replay of {card.Lobby}: {NameTag.Plain(card.Text)}.");
                    // A card's id plays its clip.
                    case "play": return await Play(() => replays.PlayAsync(desk.Find(id)?.ClipId ?? id)).ConfigureAwait(false);
                    case "hotkeys":
                        if (a.Prop("map") is { ValueKind: JsonValueKind.Object } map)
                        {
                            foreach (var kv in map.EnumerateObject())
                                if (kv.Value.ValueKind == JsonValueKind.String && obs.Settings.Replay.Hotkeys.ContainsKey(kv.Name)) obs.Settings.Replay.Hotkeys[kv.Name] = kv.Value.GetString() ?? "";
                            obs.SaveSettings();
                        }
                        return Say(true, "Replay keys saved.");
                    default:
                    {
                        string? said = await replays.ControlAsync(action, a.Num("value"), a.Num("value2")).ConfigureAwait(false);
                        return Say(said == null || action == "live" || action == "angle" && said.EndsWith(" angle.", StringComparison.Ordinal), said ?? "");
                    }
                }
            case "montage":
                // Building one (again) needs ffmpeg.
                if (action is "archiveRebuild" or "game" or "round" or "custom" && montages.Builder.Ffmpeg == null) return Say(false, "Get ffmpeg first.");
                switch (action)
                {
                    case "play": return await Play(() => montages.PlayAsync(id)).ConfigureAwait(false);
                    case "discard": return Say(true, montages.Discard(id));
                    case "archivePlay": return await Play(() => montages.ReplayArchivedAsync(id)).ConfigureAwait(false);
                    case "archiveRebuild":
                        if (montages.FindArchived(id) is not { } archived) return Say(false, "That montage isn't in the archive.");
                        _ = Task.Run(() => montages.RebuildAsync(id));
                        return Say(true, $"Rebuilding {NameTag.Plain(archived.Title)}: it shows under Montages when it's ready.");
                    case "archiveOpen" or "archiveFolder":
                    {
                        string? video = montages.FindArchived(id)?.File;
                        if (!File.Exists(video)) return Say(false, "Its video file is gone.");
                        bool play = action == "archiveOpen";
                        Open(play ? video : Path.GetDirectoryName(video));
                        return Say(true, play ? "Opening the video." : "Opening its folder.");
                    }
                    case "archiveDelete":
                        // Only with the page's second click ("Sure? Delete for good").
                        return a["sure"] == "true" ? Say(true, montages.DeleteArchived(id)) : Say(false, "Click Delete again to delete it for good.");
                    case "ffmpeg":
                        if (montages.Builder.Ffmpeg != null) return Say(true, "ffmpeg is already here.");
                        if (!OperatingSystem.IsWindows()) return Say(false, "Install ffmpeg with your package manager.");
                        _ffmpegNote = "Downloading ffmpeg…";
                        _ = Task.Run(async () =>
                        {
                            try { _ffmpegNote = await montages.Builder.DownloadFfmpegAsync(_http).ConfigureAwait(false); }
                            catch (Exception e) { _ffmpegNote = "ffmpeg download failed: " + e.Message; }
                        });
                        return Say(true, "Downloading ffmpeg (about 100 MB)…");
                    case "game":
                        if (desk.Archive.Games.LastOrDefault(g => id.Length == 0 || g.Lobby.Same(id)) is not { } game) return Say(false, "No finished game yet.");
                        _ = Task.Run(() => montages.GameAsync(game));
                        return Say(true, $"Building a montage of {game.Lobby}'s last game…");
                    case "round":
                    {
                        int round = a.Whole("id") ?? desk.Archive.Games.Select(g => g.Round).DefaultIfEmpty(0).Max();
                        if (round <= 0) return Say(false, "No round played yet.");
                        _ = Task.Run(() => montages.RoundAsync(round, again: true));
                        return Say(true, $"Building the round {round} montage…");
                    }
                    case "custom":
                    {
                        var ids = a.Strings("clips").Where(x => x.Length > 0).ToList();
                        if (ids.Count == 0) return Say(false, "Pick some moments first.");
                        _ = Task.Run(() => montages.CustomAsync(ids, a["title"]));
                        return Say(true, $"Building a montage of {ids.Count} moment{(ids.Count == 1 ? "" : "s")}…");
                    }
                    default: return Say(false, "Unknown montage action.");
                }
            case "sponsor":
                switch (action)
                {
                    case "break": return Say(SponsorBreak(desk, a.Opt("name")));
                    case "end":
                        if (desk.BreakRefusal() == null) return Say(false, "No sponsor break is on.");
                        desk.EndBreak("button");
                        return Say(true, "Back to full screen.");
                    case "open":
                        desk.Sponsors.Refresh(force: true);
                        Open(desk.Sponsors.Path);
                        return Say(true, "Opening sponsors.json.");
                    case "export":
                    {
                        if (SideFile("Sponsor reports") is not { } dir) return Say(false, "Nowhere to save it.");
                        var (csv, summary) = desk.Sponsors.Export();
                        string stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm");
                        SafeFile.WriteAllText(Path.Combine(dir, $"sponsor appearances {stamp}.csv"), csv);
                        SafeFile.WriteAllText(Path.Combine(dir, $"sponsor summary {stamp}.txt"), summary);
                        Open(dir);
                        return Say(true, "Saved the appearance log (CSV) and summary in \"Sponsor reports\".");
                    }
                    case "readDone": return Say(true, desk.Sponsors.ReadDone(a["name"], PlayedGames(), desk.Tables.CurrentRound));
                    case "readSnooze": return Say(true, desk.Sponsors.ReadSnooze(a["name"]));
                    default: return Say(false, "Unknown sponsor action.");
                }
            case "numbers":
            {
                string said;
                if (action == "renumber")
                {
                    var order = desk.RenumberOnline();
                    said = order.Count == 0 ? "No lobby is sending: nothing to number." : $"Lobby numbers: {string.Join(", ", order.Select((l, i) => $"{i + 1} {l}"))}. Every other lobby gave its number up.";
                }
                else
                {
                    var want = new List<(string Lobby, int No)>();
                    if (a.Prop("numbers") is { ValueKind: JsonValueKind.Object } nums)
                        foreach (var entry in nums.EnumerateObject())
                            if (int.TryParse(entry.Value.ToString(), out int n))
                            {
                                if (n < 1 || n > CasterDesk.MaxNumber) return Say(false, $"Lobby numbers go from 1 to {CasterDesk.MaxNumber}.");
                                want.Add((entry.Name, n));
                            }
                    if (want.Count == 0) return Say(false, "Give a lobby and its number.");
                    desk.SetNumbers(want);
                    said = string.Join(", ", want.Select(w => $"{w.Lobby} is lobby {w.No}")) + ". Its Stream Deck keys follow (a lobby that had the number takes the old one).";
                }
                DeckPoke();
                return Ok(new { ok = true, message = said, numbers = NumberList() });
            }
            case "cam":
                return a["all"] is "on" or "off" ? Say(true, CamAll(desk, a["all"] == "on")) : Say(CamPress(lobby, a["follow"], arm: false, transition: null, requireObs: false));
            case "roster":
            {
                if (action == "open")
                {
                    Open(desk.Roster.Path);
                    return Say(true, "Opening the roster file.");
                }
                if (a.Opt("key") is not { } key) return Say(false, "Which player?");
                // "auto" goes back to automatic matching; "" means nobody on the roster.
                string pick = a["name"];
                desk.Roster.Override(key, pick == "auto" ? null : pick);
                return Say(true, pick == "auto" ? "Matched automatically again." : pick.Length == 0 ? "Not on the roster." : $"Now {pick}.");
            }
            case "broadcast":
            {
                if (action == "alerts")
                {
                    if (a.Opt("kind") is not { } kind) return await AsDeck("gfx", "alerts", how).ConfigureAwait(false);
                    if (!AlertQueue.Kinds.Contains(kind)) return Say(false, "Unknown alert.");
                    desk.Alerts.SetType(kind, on);
                    return Say(true, $"{kind} alerts {(on ? "on" : "off")}.");
                }
                if (action == "theme")
                {
                    Open(broadcast.Settings.Path);
                    return Say(true, "Opening the theme (broadcast.json).");
                }
                string element = a["element"];
                if (!BroadcastSettings.DefaultElements().ContainsKey(element)) return Say(false, "Unknown element.");
                broadcast.Settings.Set(element, on);
                // Impostor tags without a stream delay is a setup warning: check again.
                if (element == "impostorTags" && obs.Connected) _ = Task.Run(obs.CheckSetupAsync);
                return Say(true, $"{BroadcastSettings.ElementNames[element]} {(on ? "on" : "off")}.");
            }
            case "graphics":
                switch (action)
                {
                    case "skip" or "clear": return await AsDeck("gfx", action).ConfigureAwait(false);
                    case "hold":
                        broadcast.Settings.SetQueue(double.TryParse(a["value"], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec) ? sec : 8, null);
                        return Say(true, $"Each graphic stays {broadcast.Settings.Current.GraphicSeconds} s.");
                    case "afterGameAuto":
                        broadcast.Settings.SetQueue(null, on);
                        return Say(true, on ? "After a game, its table goes up by itself." : "After a game, the Live desk asks first.");
                    case "prompt": return Say(true, desk.AnswerPrompt(id, a["answer"]));
                    default: return Say(false, "Unknown graphics action.");
                }
            case "suggestion": return SuggestionAction(desk, id, action, a["t"]);
            case "note":
                if (action == "show")
                {
                    if (desk.Storylines.Notes(desk.FocusKeys(), 200).FirstOrDefault(n => n.Id == id) is not { } note) return Say(false, "That note is gone.");
                    desk.ShownNote = (note.Text, DateTime.UtcNow);
                    broadcast.Settings.Set("storyline", true);
                    desk.Storylines.Mark(id, "used");
                    string words = NameTag.Plain(note.Text);
                    var g = desk.Graphics.Add("storyline", null, words, note.Text);
                    return Say(true, (desk.Graphics.Current()?.Id == g.Id ? "On stream: " : "Queued (after what's showing): ") + words);
                }
                desk.Storylines.Mark(id, action);
                return Say(true, action switch { "pin" => "Pinned.", "unpin" => "Unpinned.", "used" => "Marked used.", "dismiss" => "Dismissed.", _ => "Done." });
            case "standings":
                if (a.Opt("scope") is { } scope) desk.StandingsScope = scope is "overall" or "round" ? scope : "lobby";
                if (a.Opt("show") is { } show) return await AsDeck("gfx", "standings", show == "true" ? "on" : "off").ConfigureAwait(false);
                return Say(true, $"Standings: {desk.StandingsScope switch { "overall" => "whole tournament", "round" => "the round, every lobby", _ => "the lobby on stream" }}.");
            case "multiview":
            {
                var pick = a.Strings("lobbies");
                if (pick.Count == 0) return Say(false, "Pick one or more lobbies first.");
                var air = desk.ShowPicked(pick, "button", a.Opt("layout"));
                return Say(true, (desk.BreakSaid(air) ?? $"On stream ({Capital(LayoutName(air.Layout))}): {Names(air.Slots)}.") + desk.DownNote(air.Slots));
            }
            case "autoswitch":
                if (action == "dismiss") { desk.DismissAutoSwitch(); return Say(true, "OK."); }
                return UndoAutoSwitch(desk) is { } undone ? Say(true, undone) : Say(false, "Nothing to undo.");
            case "voice":
            {
                var v = obs.Settings.Voice;
                string said;
                switch (action)
                {
                    case "mute": return await AsDeck("voice", "mute", how).ConfigureAwait(false);
                    case "cue":
                        v.HearPreview = OnOff(how, v.HearPreview);
                        said = v.HearPreview ? "Hear Preview on: the lobby in Preview plays in your headphones (OBS's monitoring device), not on stream." : "Hear Preview off.";
                        break;
                    case "pin": said = Listen(v, lobby == v.Pin ? "" : lobby); break;
                    case "volume":
                        v.Volume[lobby] = Math.Round(Math.Clamp(a.Num("value"), -30, 12), 1);
                        said = $"{lobby} voice {v.Volume[lobby]:+0.#;-0.#;0} dB.";
                        break;
                    case "offset":
                        v.Offset[lobby] = (int)Math.Clamp(a.Num("value"), 0, 5000);
                        said = $"{lobby} voice {v.Offset[lobby]} ms later.";
                        break;
                    case "duck":
                        v.DuckUnder = a["name"].Trim();
                        v.DuckPicked = true;
                        said = v.DuckUnder.Length > 0 ? $"Lobby voice ducks under {v.DuckUnder}." : "No ducking.";
                        break;
                    case "hotkey":
                        if (!Hotkey.TryParse(a["value"], out _, out _, out var key))
                            return Say(false, "That key can't be used: hold Ctrl, Shift or Alt with a letter, number or F key (or use an F key or Pause alone).");
                        _settings.MuteHotkey = key;
                        TrySave();
                        obs.MuteHotkey = key;
                        HotkeyProblem = null;
                        MuteHotkeyChanged?.Invoke(key);
                        return Say(true, $"Mute all key: {key}.");
                    case "on":
                        v.On = on;
                        said = on ? "Lobby voice on stream." : "Lobby voice off stream.";
                        break;
                    default: return Say(false, "Unknown voice action.");
                }
                await obs.VoiceChangedAsync(duck: action == "duck", rebuild: action == "on").ConfigureAwait(false);
                return Say(true, said);
            }
            case "intermission":
                switch (action)
                {
                    case "on" or "off" or "toggle":
                        if (desk.BreakRefusal() is { } inBreak) return Say(false, inBreak);
                        if (action == "on" || action == "toggle" && desk.OnAir.Layout != "intermission") { desk.ShowIntermission(); return Say(true, "Intermission on stream."); }
                        return Say(true, $"Back to {Names(desk.EndIntermission().Slots)}.");
                    // Auto intermission was removed: people switch the stream.
                    case "auto": return Say(false, AutoRemoved);
                    case "dismiss": desk.DismissIntermissionOffer(); return Say(true, "OK, not now.");
                    case "next":
                    {
                        // "20" (minutes from now), "19:30" (today, local time), or "" to clear.
                        string v = a["value"].Trim();
                        if (v.Length == 0) { desk.NextRoundAt = null; return Say(true, "Countdown cleared."); }
                        DateTime at;
                        if (int.TryParse(v, out int mins)) at = DateTime.UtcNow.AddMinutes(mins);
                        else if (TimeSpan.TryParse(v, CultureInfo.InvariantCulture, out var tod))
                        {
                            var local = DateTime.Now.Date + tod;
                            if (local < DateTime.Now) local = local.AddDays(1);
                            at = local.ToUniversalTime();
                        }
                        else return Say(false, "Type minutes (20) or a time (19:30).");
                        desk.NextRoundAt = at;
                        return Say(true, $"Next round at {at.ToLocalTime():HH:mm}.");
                    }
                    case "montage": return desk.QueuedMontage is { } queued ? await Play(() => montages.PlayAsync(queued.Id)).ConfigureAwait(false) : Say(false, "No montage waiting.");
                    default: return Say(false, "Unknown intermission action.");
                }
            case "card":
                if (action == "hide") { desk.HidePlayerCard(); return Say(true, "Card off."); }
                return a.Opt("key") is { } player ? Say(true, PlayerCard(desk, broadcast, player, a.Opt("lobby"))) : Say(false, "Which player?");
            case "autogrid":
                desk.AutoGrid = on;
                return Say(true, on ? "Auto grid on: when no lobby is mid-game, the grid goes into Preview. Take shows it." : "Auto grid off.");
            case "sim":
                desk.Simulate(on);
                return Say(true, desk.Simulating ? "Simulation on: four fake lobbies (SIM-1 to SIM-4) are playing." : "Simulation off: every fake lobby, game, clip and OBS source is gone.");
            default: return null;
        }
    }

    private static async Task<string> TwitchActionAsync(TwitchDirector tw, Args a)
    {
        var st = tw.Settings;
        bool on = a["on"] == "true";
        string value = a["value"], name = a["name"], kind = a["kind"];
        string Saved(string said) { tw.Save(); return said; }
        switch (a["action"])
        {
            case "connect": return await tw.ConnectAsync().ConfigureAwait(false);
            case "signin": return await tw.StartSignInAsync().ConfigureAwait(false);
            case "signout": tw.SignOut(); return "Signed out of Twitch.";
            case "off": st.Off = on; return Saved(on ? "Twitch is off: nothing goes to Twitch." : "Twitch is on.");
            case "test": st.TestMode = on; tw.Save(); return await tw.ConnectAsync().ConfigureAwait(false);
            case "clientId": st.ClientId = value.Trim(); return Saved("Client ID saved.");
            case "delay": st.DelaySeconds = Math.Max(0, a.Whole("value") ?? 0); return Saved($"Stream delay: {st.DelaySeconds:0} s.");
            case "featured": st.Featured = value; return Saved(value.Length > 0 ? $"Predictions follow {value}." : "Predictions follow the lobby on stream.");
            case "meetingMode": st.MeetingMode = value is "poll" or "chat" or "both" ? value : "auto"; return Saved("Meeting votes: " + st.MeetingMode + ".");
            case "revealAtEject": st.RevealAtEject = on; return Saved(on ? "Whether chat was right is said at the ejection (only if your lobbies confirm ejects)." : "Whether chat was right is said when the game ends.");
            case "predictionSeconds": st.PredictionSeconds = TwitchLimits.Clamp(a.Whole("value") ?? 90, TwitchLimits.PredictionMinSeconds, TwitchLimits.PredictionMaxSeconds); return Saved($"Predictions lock after {st.PredictionSeconds} s.");
            case "meetingSeconds": st.MeetingSeconds = TwitchLimits.Clamp(a.Whole("value") ?? 40, TwitchLimits.PollMinSeconds, TwitchLimits.PollMaxSeconds); return Saved($"Meeting votes run {st.MeetingSeconds} s.");
            case "feature": st.Features[name] = on; return Saved($"{TwitchSettings.FeatureNames.GetValueOrDefault(name, name)}: {(on ? "on" : "off")}.");
            case "auto": st.Auto[name] = on; return Saved($"Automatic {name}: {(on ? "on" : "off")}.");
            case "start":
                return kind switch
                {
                    "prediction" => await tw.StartGamePredictionAsync(a.Opt("lobby")).ConfigureAwait(false),
                    "first" or "moreWins" => await tw.StartRoundPredictionAsync(kind).ConfigureAwait(false),
                    "meetingPoll" => await tw.StartMeetingFromTabAsync("poll").ConfigureAwait(false),
                    "meetingChat" => await tw.StartMeetingFromTabAsync("chat").ConfigureAwait(false),
                    "lobbyPoll" => await tw.StartLobbyPollAsync().ConfigureAwait(false),
                    "mvpPoll" => await tw.StartMvpPollAsync().ConfigureAwait(false),
                    _ => "Unknown.",
                };
            case "prediction": return await tw.PredictionActionAsync(a["do"], a["outcome"]).ConfigureAwait(false);
            case "endpoll": return await tw.EndPollAsync().ConfigureAwait(false);
            case "redemption": return await tw.DecideAsync(a["id"], on, a.Opt("clip")).ConfigureAwait(false);
            default: return "Unknown.";
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _watch?.Dispose();
        _capture?.Dispose();
        try { _desk?.Replays.Flush(); } catch (Exception) { }
        try { StopDesk().Wait(1500); } catch (Exception) { }
        try { _listener.Stop(); } catch (Exception) { }
    }
}

/// <summary>What a page sent (a JSON object), by name: a value that's missing, or of another kind, reads as "" (or null, or 0).</summary>
internal readonly record struct Args(JsonElement Json)
{
    public static Args Parse(string body)
    {
        try { return body.Length > 0 ? new(JsonDocument.Parse(body).RootElement) : default; }
        catch (Exception) { return default; }
    }

    public JsonElement Prop(string name) => Json.ValueKind == JsonValueKind.Object && Json.TryGetProperty(name, out var v) ? v : default;
    public string? Text(string name) => Prop(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    /// <summary>The text; null when there's none, or it's empty.</summary>
    public string? Opt(string name) => Text(name) is { Length: > 0 } text ? text : null;
    public string this[string name] => Text(name) ?? "";
    public int? Whole(string name) => int.TryParse(this[name], out var n) ? n : null;
    public double Num(string name) => Prop(name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble()
        : double.TryParse(this[name], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    public IEnumerable<JsonElement> Items(string name) => Prop(name) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : Enumerable.Empty<JsonElement>();
    public List<string> Strings(string name) => Items(name).Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToList();
}
