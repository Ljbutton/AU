namespace TournamentTracker.App.Broadcast;

/// <summary>
/// How The Button talks to OBS and what it builds there, in obs.json next to The Button's
/// settings. <see cref="Sources"/> is the lobby → OBS source mapping, kept up to date by The Button.
/// The password is stored on this PC only.
/// </summary>
public sealed class ObsSettings
{
    public const string FileName = "obs.json";

    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 4455;
    public string Password { get; set; } = "";
    /// <summary>Connect when The Button starts (after the first successful connect).</summary>
    public bool AutoConnect { get; set; }
    /// <summary>The scenes The Button builds and switches between: full screen, 2-up, quad.</summary>
    public Dictionary<string, string> Scenes { get; set; } = new() { ["full"] = "TT Full", ["2up"] = "TT 2-up", ["4up"] = "TT Quad", ["grid"] = "TT Grid", ["break"] = "TT Sponsor Break", ["intermission"] = "TT Intermission", ["slate"] = "TT Be Right Back", ["cam"] = "TT Player Cam", ["soon"] = "TT Starting Soon" };
    /// <summary>Each lobby's VDO.Ninja source is called this plus the lobby name.</summary>
    public string SourcePrefix { get; set; } = "TT Lobby ";
    /// <summary>Each lobby's player camera source (only in the TT Player Cam scene) is called this plus the lobby name.</summary>
    public string CamPrefix { get; set; } = "TT Cam ";
    /// <summary>Lobby → its player camera source in OBS, as built.</summary>
    public Dictionary<string, string> CamSources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// The bitrate OBS asks each host's VDO.Ninja video for (kbps; 0 = VDO.Ninja's own, about 2500).
    /// Higher keeps the picture sharp when a replay zooms in. Only OBS's own copy asks for it, not
    /// the small previews, so the host's upload isn't spent on those.
    /// </summary>
    public int VideoKbps { get; set; } = 8000;
    /// <summary>Space between the pictures in 2-up and quad, in canvas pixels.</summary>
    public int Gap { get; set; } = 8;
    /// <summary>Whose game sound plays: "slot1" (the full-screen lobby, or slot 1) or "none".</summary>
    public string Audio { get; set; } = "slot1";
    /// <summary>Replays: clip lengths, zoom, where clips are saved, and the replay keys.</summary>
    public ReplaySettings Replay { get; set; } = new();
    /// <summary>The swoosh on every switch.</summary>
    public SwooshSettings Swoosh { get; set; } = new();
    /// <summary>The lobbies' voice.</summary>
    public VoiceSettings Voice { get; set; } = new();
    /// <summary>
    /// Red Alert's broadcast delay, in seconds (0 to <see cref="BroadcastDelay.Max"/>): every lobby picture,
    /// voice and camera in OBS plays this late (VDO.Ninja's playout buffer), and the on-stream graphics
    /// wait the same. The Live desk stays live.
    /// </summary>
    public double BroadcastDelay { get; set; } = TournamentTracker.App.Broadcast.BroadcastDelay.Default;
    /// <summary>Lobby → OBS source, as built. The Button keeps this up to date.</summary>
    public Dictionary<string, string> Sources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Red Alert's own sources that had to move to a fresh name ("TT Broadcast" → "TT Broadcast 2") because OBS kept a removed one.</summary>
    public Dictionary<string, string> Renamed { get; set; } = new();

    public static ObsSettings Load(string? path)
    {
        static Dictionary<string, T> NoCase<T>(Dictionary<string, T>? d) => new(d ?? new(), StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Files.ReadJson<ObsSettings>(path, JsonAs.Edited) is { } s)
            {
                s.Sources = NoCase(s.Sources);
                s.CamSources = NoCase(s.CamSources);
                s.Renamed ??= new();
                s.Replay ??= new();
                s.Swoosh ??= new();
                s.Voice ??= new();
                s.Voice.Volume = NoCase(s.Voice.Volume);
                s.Voice.Offset = NoCase(s.Voice.Offset);
                foreach (var (action, key) in ReplaySettings.DefaultHotkeys()) s.Replay.Hotkeys.TryAdd(action, key);
                foreach (var (layout, scene) in new ObsSettings().Scenes) s.Scenes.TryAdd(layout, scene);
                return s;
            }
        }
        catch (Exception) { }
        return new ObsSettings();
    }

    /// <summary>Saved when there's a path for it; nothing said when it can't be.</summary>
    public void Save(string? path) => Files.SaveJson(path, this, JsonAs.Edited);
}

/// <summary>A rectangle on the OBS canvas.</summary>
public readonly record struct Box(double X, double Y, double W, double H)
{
    public double Cx => X + W / 2;
    public double Cy => Y + H / 2;
}

/// <summary>
/// Builds the TT scenes in OBS (one VDO.Ninja source per lobby, in every TT scene), puts
/// lobbies on stream by showing and placing their sources and switching scene, plays only
/// slot 1's game sound, and reads back what's on when you switch in OBS yourself. Only
/// touches scenes and sources it made (named TT …).
/// </summary>
public sealed partial class ObsDirector : IAsyncDisposable
{
    /// <summary>A host's VDO.Ninja link as OBS opens it: asking for <see cref="ObsSettings.VideoKbps"/>.</summary>
    internal string WithBitrate(string url) =>
        Settings.VideoKbps > 0 && url.Contains("vdo.ninja", StringComparison.OrdinalIgnoreCase) && !url.Contains("videobitrate=", StringComparison.OrdinalIgnoreCase)
            ? url + "&videobitrate=" + Settings.VideoKbps : url;

    private readonly string? _path;
    private readonly CasterDesk _desk;
    private readonly Func<IReadOnlyList<(string Lobby, string Url)>> _feeds;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private ObsClient? _obs;
    private Timer? _timer;
    /// <summary>A switch Red Alert asked OBS for, until OBS says the scene changed (CurrentProgramSceneChanged). Air: null for a replay.</summary>
    private sealed class Expect(string scene, OnAir? air)
    {
        public readonly string Scene = scene;
        public readonly OnAir? Air = air;
    }
    private Expect? _expect;
    /// <summary>How long OBS gets to make a switch before the Live desk says it didn't.</summary>
    public static TimeSpan SwitchTimeout { get; set; } = TimeSpan.FromSeconds(2.5);
    /// <summary>The last switch OBS didn't make (shown on the Live desk), or null.</summary>
    public string? SwitchProblem { get; private set; }
    /// <summary>The scene Red Alert is waiting for OBS to switch to, or null.</summary>
    public string? SwitchingTo => _expect?.Scene;
    private DateTime _nextReconnect;
    private bool _wantConnected;

    public ObsSettings Settings { get; }
    /// <summary>Each lobby's player camera link (only lobbies whose host sends one).</summary>
    public Func<IReadOnlyList<(string Lobby, string Url)>>? CamFeeds { get; set; }
    public double Width { get; private set; } = 1920;
    public double Height { get; private set; } = 1080;
    public string? Problem { get; private set; }
    public bool Connected => _obs?.Connected == true;
    private ObsClient Client => _obs ?? throw new InvalidOperationException("Not connected to OBS.");
    public string? ObsVersion => _obs?.ObsVersion;
    public string? Scene { get; private set; }

    /// <summary>
    /// For the support bundle: OBS's version, obs-websocket's and the platform OBS runs on, asked of
    /// OBS now (GetVersion), else what it said when it connected. All null while OBS isn't connected.
    /// </summary>
    public async Task<(string? Obs, string? WebSocket, string? Platform)> VersionsAsync()
    {
        if (_obs is not { Connected: true } obs) return default;
        try
        {
            var v = await obs.RequestAsync("GetVersion", null, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            return (v.Str("obsVersion") ?? obs.ObsVersion, v.Str("obsWebSocketVersion") ?? obs.WebSocketVersion, v.Str("platformDescription"));
        }
        catch (Exception) { return (obs.ObsVersion, obs.WebSocketVersion, null); }
    }

    /// <param name="feeds">Each lobby's video link (with sound), as OBS should load it.</param>
    public ObsDirector(string? settingsPath, CasterDesk desk, Func<IReadOnlyList<(string Lobby, string Url)>> feeds)
    {
        _path = settingsPath;
        _desk = desk;
        _feeds = feeds;
        Settings = ObsSettings.Load(settingsPath);
        _wantConnected = Settings.AutoConnect;
        // Hear Preview: the headphones follow Preview.
        desk.Changed += QueueCue;
    }

    /// <summary>Starts the background upkeep: reconnecting, and adding sources for new lobbies.</summary>
    public void Start() => _timer ??= new Timer(_ =>
    {
        // One upkeep at a time: a slow one (OBS busy) is skipped over, not run again on top of itself.
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        _ = Task.Run(async () => { try { await TickAsync().ConfigureAwait(false); } finally { Volatile.Write(ref _ticking, 0); } });
    }, null, 500, 3000);
    private int _ticking;

    // ---- Connecting -------------------------------------------------------------------------

    public async Task<string> ConnectAsync(string? host = null, int? port = null, string? password = null)
    {
        if (host != null) Settings.Host = host.Trim().Length > 0 ? host.Trim() : "127.0.0.1";
        if (port > 0) Settings.Port = port.Value;
        if (password != null) Settings.Password = password;
        _wantConnected = true;
        await DropAsync().ConfigureAwait(false);
        try
        {
            var obs = await ObsClient.ConnectAsync(Settings.Host, Settings.Port, Settings.Password, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            ForgetKnown();
            obs.Event += OnEvent;
            obs.Closed += why => Problem = "Lost OBS: " + why + " Reconnecting…";
            _obs = obs;
            Problem = null;
            Settings.AutoConnect = true;
            Save();
            var video = await obs.RequestAsync("GetVideoSettings").ConfigureAwait(false);
            Width = video.GetProperty("baseWidth").GetDouble();
            Height = video.GetProperty("baseHeight").GetDouble();
            // Fake lobbies left from a simulation (or an older version's stand-ins) go first.
            if (!_desk.Simulating) await ForgetSimAsync(CasterDesk.IsSimLobby).ConfigureAwait(false);
            await BuildAsync().ConfigureAwait(false);
            await EnsureReplaySceneAsync().ConfigureAwait(false);
            await EnsureBroadcastAsync().ConfigureAwait(false);
            await EnsureSwooshAsync().ConfigureAwait(false);
            lock (_voices) _voices.Clear();
            ForgetCue();
            _duckWas = null;
            await EnsureVoiceAsync().ConfigureAwait(false);
            await ReadBackAsync(force: true).ConfigureAwait(false);
            try { await CheckSetupAsync().ConfigureAwait(false); } catch (Exception) { }
            return $"Connected to OBS{(ObsVersion != null ? " " + ObsVersion : "")}. The TT scenes are ready.";
        }
        catch (Exception e)
        {
            Problem = e.Message;
            return e.Message;
        }
    }

    public async Task DisconnectAsync()
    {
        _wantConnected = false;
        Settings.AutoConnect = false;
        Save();
        await DropAsync().ConfigureAwait(false);
        Problem = null;
    }

    private async Task DropAsync()
    {
        var old = _obs;
        _obs = null;
        if (old != null) await old.DisposeAsync().ConfigureAwait(false);
    }

    public void SaveSettings() => Settings.Save(_path);
    private void Save() => SaveSettings();

    private async Task TickAsync()
    {
        try
        {
            if (_wantConnected && !Connected && DateTime.UtcNow >= _nextReconnect)
            {
                _nextReconnect = DateTime.UtcNow.AddSeconds(10);
                await ConnectAsync().ConfigureAwait(false);
                return;
            }
            if (!Connected) return;
            await OutputsAsync().ConfigureAwait(false);
            await AddSourcesAsync().ConfigureAwait(false);
            await EnsureVoiceAsync().ConfigureAwait(false);
            await VoiceHealAsync().ConfigureAwait(false);
            await CueAsync().ConfigureAwait(false);
        }
        catch (Exception e) { Problem = e.Message; }
    }

    // ---- Building the TT scenes --------------------------------------------------------------

    /// <summary>The grid for a number of lobbies: 1 full, 2 side by side, 3–4 2×2, 5–6 3×2, 7–9 3×3, 10–12 4×3, 13–16 4×4.</summary>
    public static (int Cols, int Rows) GridShape(int count) => count switch
    {
        <= 1 => (1, 1),
        2 => (2, 1),
        <= 4 => (2, 2),
        <= 6 => (3, 2),
        <= 9 => (3, 3),
        <= 12 => (4, 3),
        <= 16 => (4, 4),
        _ => (5, (count + 4) / 5),
    };

    /// <summary>Where each lobby's player camera goes: full screen for one, else 2-up or quad boxes by slot.</summary>
    public List<Box> CamBoxes(OnAir air) => air.Layout switch
    {
        "cam" => Slots("full", Width, Height, 0),
        "cams" => Slots(air.Slots.Count(s => s != null) <= 2 ? "2up" : "4up", Width, Height, Settings.Gap),
        _ => new(),
    };

    /// <summary>The slots of a layout on the canvas. <paramref name="count"/>: how many lobbies a grid has.</summary>
    public static List<Box> Slots(string layout, double w, double h, double gap, int count = 0)
    {
        List<Box> Grid((int Cols, int Rows) of)
        {
            double bw = (w - (of.Cols + 1) * gap) / of.Cols, bh = (h - (of.Rows + 1) * gap) / of.Rows;
            return Enumerable.Range(0, of.Cols * of.Rows).Select(i => new Box(gap + i % of.Cols * (bw + gap), gap + i / of.Cols * (bh + gap), bw, bh)).ToList();
        }
        switch (layout)
        {
            case "grid": return Grid(GridShape(count));
            case "4up": return Grid((2, 2));
            case "2up":
            {
                double bw = (w - 3 * gap) / 2, bh = bw * 9 / 16, y = (h - bh) / 2;
                return new() { new(gap, y, bw, bh), new(2 * gap + bw, y, bw, bh) };
            }
            case "cams":
                return new();     // only the cameras (placed by CamBoxes), no whole-map pictures
            case "cam":
            {
                // The player camera fills the screen (its own source); the lobby's whole map sits small in the bottom right.
                double bw = Math.Round(w * 0.27), bh = Math.Round(bw * 9 / 16), m = Math.Round(w * 0.015);
                return new() { new(w - bw - m, h - bh - m, bw, bh) };
            }
            case "break":
            {
                // The lobby on the left two thirds; the sponsor's panel (drawn by the graphics app) on the right.
                double bw = Math.Round(w * 0.66), bh = bw * 9 / 16;
                return new() { new(Math.Round(w * 0.025), (h - bh) / 2, bw, bh) };
            }
            default:
                return new() { new(0, 0, w, h) };
        }
    }

    /// <summary>Makes the TT scenes (if missing) and a source for every lobby sending video.</summary>
    public async Task BuildAsync()
    {
        var obs = Client;
        await _busy.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var scene in Settings.Scenes.Values.Except(await obs.SceneNamesAsync().ConfigureAwait(false)))
                await obs.RequestAsync("CreateScene", new { sceneName = scene }).ConfigureAwait(false);
        }
        finally { _busy.Release(); }
        await AddSourcesAsync(now: true).ConfigureAwait(false);
    }

    /// <summary>One of Simulation's lobbies while it isn't running: a late tick mustn't build them again after it stopped.</summary>
    private bool LeftOver(string lobby) => !_desk.Simulating && CasterDesk.IsSimLobby(lobby);

    /// <summary>A VDO.Ninja source for each lobby that has video, in every TT scene (hidden until it's on).</summary>
    /// <param name="now">Try lobbies that failed lately too (Rebuild), not only when their wait is over.</param>
    private async Task AddSourcesAsync(bool now = false)
    {
        var obs = _obs;
        if (obs == null) return;
        bool changed = false;
        await _busy.WaitAsync().ConfigureAwait(false);
        try
        {
            var inputs = await obs.InputNamesAsync().ConfigureAwait(false);
            bool full = FullCheckDue(now);
            foreach (var (lobby, url) in _feeds())
            {
                if (LeftOver(lobby) || !now && _sourceProblems.TryGetValue(lobby, out var failed) && DateTime.UtcNow < failed.RetryAt) continue;
                try
                {
                    var (name, _, added, moved) = await EnsurePictureAsync(obs, lobby, url, Settings.Sources, Settings.SourcePrefix, Settings.Scenes.Values, inputs, full).ConfigureAwait(false);
                    if (added) _gameMuted.TryRemove(name, out _);
                    if (moved) Settings.Sources[lobby] = name;
                    changed |= added || moved;
                    _sourceProblems.TryRemove(lobby, out _);
                    await EnsureReplayFilterAsync(obs, lobby, name).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    // One lobby's trouble doesn't hold up the others; it's tried again later (or by Rebuild).
                    _sourceProblems[lobby] = (e.Message, DateTime.UtcNow + SourceRetry);
                }
            }
            changed |= await AddCamSourcesAsync(obs, inputs, full).ConfigureAwait(false);
            if (changed) Save();
        }
        finally { _busy.Release(); }
        if (!changed) return;
        // New lobby pictures go on top: put the graphics back above them.
        await EnsureBroadcastAsync().ConfigureAwait(false);
        await EnsureSwooshAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A lobby's picture or player camera in these scenes: made if it's missing, and given its link again if
    /// that changed. Moved: it isn't under the name <paramref name="sources"/> has for it (the caller notes the new one).
    /// </summary>
    private async Task<(string Name, Dictionary<string, int> Items, bool Added, bool Moved)> EnsurePictureAsync(ObsClient obs, string lobby, string link,
        Dictionary<string, string> sources, string prefix, IEnumerable<string> scenes, HashSet<string> inputs, bool full)
    {
        string url = ForObs(link), root = prefix + lobby;
        string? was = sources.GetValueOrDefault(lobby);
        // Stays connected while hidden, so switching is instant. "Control audio via OBS" on.
        var (name, items, added) = await EnsureInputAsync(obs, root, was is { Length: > 0 } ? was : root, scenes, inputs, "browser_source",
            new { url, width = 1920, height = 1080, reroute_audio = true, shutdown = false, restart_when_active = false, fps_custom = false },
            enabled: false, existing: n => CheckLinkAsync(obs, n, url, full)).ConfigureAwait(false);
        return (name, items, added, name != was);
    }

    /// <summary>
    /// A player camera source for each lobby whose host sends one, in the TT Player Cam scene only,
    /// at the bottom (the lobby's own picture and the graphics go over it). True if any changed.
    /// </summary>
    private async Task<bool> AddCamSourcesAsync(ObsClient obs, HashSet<string> inputs, bool full)
    {
        if (CamFeeds?.Invoke() is not { } feeds || !Settings.Scenes.TryGetValue("cam", out var scene)) { CamProblem = null; return false; }
        bool changed = false;
        string? problem = null;
        foreach (var (lobby, url) in feeds)
        {
            if (LeftOver(lobby)) continue;
            try
            {
                var (name, items, added, moved) = await EnsurePictureAsync(obs, lobby, url, Settings.CamSources, Settings.CamPrefix, new[] { scene }, inputs, full).ConfigureAwait(false);
                await EnsureReplayFilterAsync(obs, "Cam " + lobby, name).ConfigureAwait(false);
                if (added) await obs.LayerAsync(scene, items[scene], 0).ConfigureAwait(false);
                if (moved) Settings.CamSources[lobby] = name;
                changed |= added || moved;
                // The camera's own sound stays off (muted when it's made, and again at each full look).
                if (added || moved || full) await TryAsync(obs.MuteAsync(name, true)).ConfigureAwait(false);
            }
            catch (Exception e) { problem = $"Player camera for {lobby}: {e.Message}"; }
        }
        CamProblem = problem;
        return changed;
    }

    /// <summary>Why a player camera source couldn't be made the last time they were looked over, or null.</summary>
    public string? CamProblem { get; private set; }

    /// <summary>Waits for a request that OBS may refuse without harm; whether it did it.</summary>
    private static async Task<bool> TryAsync(Task request)
    {
        try { await request.ConfigureAwait(false); return true; }
        catch (ObsException) { return false; }
    }

    /// <summary>A source in a scene, and where it is.</summary>
    private sealed record Item(int Id, string Source, bool Enabled, Box At);

    private static async Task<List<Item>> ItemsAsync(ObsClient obs, string scene)
    {
        var r = await obs.RequestAsync("GetSceneItemList", new { sceneName = scene }).ConfigureAwait(false);
        return r.GetProperty("sceneItems").EnumerateArray().Select(i =>
        {
            double Num(string p) => i.TryGetProperty("sceneItemTransform", out var t) && t.ValueKind == JsonValueKind.Object ? t.Num(p) ?? 0 : 0;
            double Size(string bounds, string own) => Num(bounds) is > 0 and var b ? b : Num(own);
            return new Item(i.GetProperty("sceneItemId").GetInt32(), i.Str("sourceName") ?? "", i.GetProperty("sceneItemEnabled").GetBoolean(),
                new(Num("positionX"), Num("positionY"), Size("boundsWidth", "width"), Size("boundsHeight", "height")));
        }).ToList();
    }

    private string? CamLobbyOf(string source) => LobbyOf(source, Settings.CamSources, Settings.CamPrefix);
    private string? LobbyOf(string source) => LobbyOf(source, Settings.Sources, Settings.SourcePrefix);

    /// <summary>The lobby one of our sources shows (as mapped, else by its name), or null for anything else.</summary>
    private string? LobbyOf(string source, Dictionary<string, string> sources, string prefix)
    {
        if (_dead.Contains(source)) return null;
        foreach (var (lobby, name) in sources) if (name == source) return lobby;
        return source.StartsWith(prefix, StringComparison.Ordinal) ? source[prefix.Length..] : null;
    }

    /// <summary>A SetSceneItemTransform request: the item fitted inside the box, uncropped.</summary>
    private static object Transform(string scene, int id, Box b) => new
    {
        sceneName = scene,
        sceneItemId = id,
        sceneItemTransform = new
        {
            positionX = b.X, positionY = b.Y, alignment = 5, rotation = 0.0,
            boundsType = "OBS_BOUNDS_SCALE_INNER", boundsAlignment = 0, boundsWidth = b.W, boundsHeight = b.H,
            cropLeft = 0, cropRight = 0, cropTop = 0, cropBottom = 0,
        },
    };

    // ---- When you switch in OBS yourself ------------------------------------------------------

    /// <summary>The switch isn't waited for any more. False when it wasn't already (done, or a newer one came in).</summary>
    private bool Settle(Expect ex) => Interlocked.CompareExchange(ref _expect, null, ex) == ex;

    /// <summary>OBS made the switch we asked for: what's on stream is now what the desk thinks.</summary>
    private void Confirm(Expect ex)
    {
        if (!Settle(ex)) return;
        SwitchProblem = null;
        Scene = ex.Scene;
        if (ex.Air != null) _desk.ObsConfirmed(ex.Air, ex.Scene);
    }

    /// <summary>OBS didn't switch in time: say so, and show what OBS really has.</summary>
    private void TimedOut(Expect ex)
    {
        if (!Settle(ex)) return;
        SwitchProblem = $"OBS didn't switch to {ex.Scene} (still on {Scene ?? "another scene"}). Check OBS, then try again.";
        ReadBackSoon(force: true);
    }

    private void OnEvent(string type, JsonElement data)
    {
        switch (type)
        {
            case "InputVolumeMeters": OnMeters(data); break;      // 20 times a second
            case "VendorEvent": OnVendorEvent(data); break;
            case "InputMuteStateChanged": OnMuted(data); break;
            case "InputAudioMonitorTypeChanged": OnCueMonitor(data); break;
            case "StreamStateChanged" or "RecordStateChanged": OnOutputEvent(type, data); break;
            case "SceneItemCreated" or "SceneItemRemoved" or "SceneItemListReindexed": ForgetItems(data.Str("sceneName")); break;
            case "SceneCreated" or "SceneRemoved" or "SceneNameChanged": ForgetItems(); break;
            case "InputCreated" or "InputRemoved" or "InputNameChanged":
                foreach (var name in new[] { data.Str("inputName"), data.Str("oldInputName") })
                {
                    if (name == null) continue;
                    // Its mute isn't known any more (one made again under the same name starts unmuted): the next switch sets it.
                    _gameMuted.TryRemove(name, out _);
                    // The headphones' source gone or renamed: made again at the next look.
                    if (type != "InputCreated" && name == _cueName) { DropCue(); CueSoon(); }
                }
                ForgetItems();
                break;
            case "CurrentProgramSceneChanged": OnSceneChanged(data.Str("sceneName") ?? ""); break;
            // A picture shown, hidden or moved by hand in the live scene (while a switch of ours is under way it's us arranging it).
            case "SceneItemEnableStateChanged" or "SceneItemTransformChanged" when _expect == null && _busy.CurrentCount > 0:
                if ((data.Str("sceneName") ?? Scene) == Scene) QueueReadBack();
                break;
        }
    }

    private void OnSceneChanged(string name)
    {
        var ex = _expect;
        if (ex != null && name == ex.Scene) { Confirm(ex); if (ex.Air == null) Scene = name; return; }
        Scene = name;
        if (name == Settings.Replay.Scene) return;           // the replay manager keeps track of replays
        // Someone switched in OBS (or OBS went elsewhere while we waited): OBS is right.
        if (ex != null) { _expect = null; SwitchProblem = null; }
        ReadBackSoon();
    }

    // Dragging a picture in OBS sends a burst of events: one read a moment after they stop.
    private int _readQueued;
    private void QueueReadBack()
    {
        if (Interlocked.Exchange(ref _readQueued, 1) == 1) return;
        _ = Task.Delay(300).ContinueWith(_ => { Volatile.Write(ref _readQueued, 0); ReadBackSoon(); });
    }

    private void ReadBackSoon(bool force = false) =>
        _ = Task.Run(async () => { try { await ReadBackAsync(force).ConfigureAwait(false); } catch (Exception) { } });

    /// <summary>Works out what's on stream from OBS's program scene and tells the desk (on-air labels follow).</summary>
    public async Task ReadBackAsync(bool force = false)
    {
        var obs = _obs;
        if (obs == null || _expect != null && !force) return;
        string scene = await obs.ProgramSceneAsync().ConfigureAwait(false);
        Scene = scene;
        if (scene == Settings.Replay.Scene) return;           // the replay manager keeps track of replays
        string? layout = Settings.Scenes.FirstOrDefault(kv => kv.Value == scene).Key;
        if (layout == null)
        {
            _desk.ObsChanged(new OnAir { Layout = "none", Scene = scene });
            return;
        }
        var shown = (await ItemsAsync(obs, scene).ConfigureAwait(false)).Where(i => i.Enabled)
            .Select(i => (Lobby: LobbyOf(i.Source), i.At)).Where(i => i.Lobby != null).ToList();
        var boxes = Slots(layout, Width, Height, Settings.Gap, shown.Count);
        var slots = new List<string?>(new string?[boxes.Count]);
        foreach (var (lobby, at) in shown)
        {
            // Whichever slot its picture's middle is nearest (or the first free one, when another is there).
            int slot = Enumerable.Range(0, boxes.Count).MinBy(i => Math.Pow(boxes[i].Cx - at.Cx, 2) + Math.Pow(boxes[i].Cy - at.Cy, 2));
            if (slots[slot] != null) slot = slots.IndexOf(null);
            if (slot >= 0) slots[slot] = lobby;
        }
        // The same as the desk has (our own switch, read again): just note the scene. A screen with no lobby
        // in it (be right back, intermission) is the same however many empty places each counts, so the
        // desk keeps that very switch (a panic knows its own be-right-back screen by it).
        var now = _desk.OnAir;
        if (now.Layout == layout && (now.Slots.Concat(slots).All(x => x == null) || now.Slots.SequenceEqual(slots, StringComparer.OrdinalIgnoreCase)))
            _desk.ObsConfirmed(now, scene);
        else _desk.ObsChanged(new OnAir { Layout = layout, Slots = slots, Scene = scene });
    }

    /// <summary>What the Live desk needs about OBS several times a second: connected, the switch, missing pictures, what's going out. No setup checks.</summary>
    public object LiveStatus() => new
    {
        Connected,
        Problem,
        Scene,
        SwitchingTo, SwitchProblem,
        Swoosh = new { Settings.Swoosh.On, Problem = SwooshProblem },
        Output = OutputView(),
        Missing = Missing(),
        DesktopAudioOn = Connected ? DesktopAudioOn : new(),
    };

    public object Status() => new
    {
        Connected,
        Version = ObsVersion,
        Problem,
        Scene,
        Settings.Host,
        Settings.Port,
        HasPassword = Settings.Password.Length > 0,
        Settings.Scenes,
        Settings.Sources,
        Canvas = $"{Width}×{Height}",
        BroadcastDelay = DelaySeconds,
        Swoosh = new { Settings.Swoosh.On, Stinger = _stinger, Problem = SwooshProblem, File = SwooshFile, Count = Swooshes },
        SwitchingTo, SwitchProblem,
        Output = OutputView(),
        Checks = Connected ? Checks : new(),
        CheckedAt = CheckedAt?.ToString("o"),
        DesktopAudioOn = Connected ? DesktopAudioOn : new(),
        SourceRecord, ReplayProblem, CamProblem,
        Missing = Missing(),
        SourceProblems,
    };

    /// <summary>Lobbies on stream whose picture isn't in OBS, and why (the Live desk warns, with Fix).</summary>
    private Dictionary<string, string?> Missing() => _desk.OnAir.Slots.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(l => (Lobby: l, Why: SourceIssue(l))).Where(x => x.Why != null).ToDictionary(x => x.Lobby, x => x.Why);

    public async ValueTask DisposeAsync()
    {
        _desk.Changed -= QueueCue;
        _timer?.Dispose();
        await DropAsync().ConfigureAwait(false);
    }
}
