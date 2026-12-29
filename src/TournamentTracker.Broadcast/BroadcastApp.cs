namespace TournamentTracker.App.Broadcast;

/// <summary>The tournament's look on stream: colours, fonts and logo.</summary>
public sealed class BroadcastTheme
{
    public string TournamentName { get; set; } = "";
    public string Primary { get; set; } = "#1fa143";
    public string Accent { get; set; } = "#ffc15a";
    public string Danger { get; set; } = "#ff2d55";
    public string Text { get; set; } = "#ffffff";
    public string Panel { get; set; } = "rgba(8,10,14,0.82)";
    /// <summary>Font for text and for headings: a Google Fonts family name (loaded from Google), or the built-in Rajdhani / Teko.</summary>
    public string Font { get; set; } = "Rajdhani";
    public string HeadingFont { get; set; } = "Teko";
    /// <summary>The tournament logo: a file on this PC or a web link (shown on the grid's empty tiles and the standings).</summary>
    public string Logo { get; set; } = "";
}

/// <summary>
/// The on-stream graphics: the theme, and which elements are on (switched from the caster tab).
/// In broadcast.json next to The Button's settings.
/// </summary>
public sealed class BroadcastSettings
{
    public const string FileName = "broadcast.json";

    public BroadcastTheme Theme { get; set; } = new();
    public Dictionary<string, bool> Elements { get; set; } = DefaultElements();
    /// <summary>Which one-off changes to the switches have been made to this file.</summary>
    public int ElementsVersion { get; set; }
    /// <summary>How long each big graphic (a table, a player card, a note) stays before the next, in seconds.</summary>
    public double GraphicSeconds { get; set; } = 8;
    /// <summary>After a game, put the lobby's table up by itself (the old way) instead of asking on the Live desk.</summary>
    public bool AfterGameAuto { get; set; }
    /// <summary>Where Among Us shows the room code on the lobby screen, as a share of the game picture (covered by "Room code hidden").</summary>
    public CodeBox RoomCodeBox { get; set; } = new();

    public sealed class CodeBox
    {
        public double X { get; set; } = 0.34;
        public double Y { get; set; } = 0.84;
        public double W { get; set; } = 0.32;
        public double H { get; set; } = 0.14;
    }

    private static readonly (string Key, string Name, bool On)[] AllElements =
    {
        ("lobbyLabels", "Lobby labels", true),              // the lobby's name on each feed
        ("gridTiles", "Grid tiles", true),                  // Part 12: grid tiles' status line, pulsing border, logo in empty tiles
        ("top3", "Top 3 by lobby", true),                   // the top 3 of a lobby's round, top left, taking turns through the lobbies
        ("ticker", "Stats ticker", true),                   // leader boards along the bottom (vote %, kills…), taking turns
        ("impostorTags", "Impostor tags", true),            // Part 10: "IMPOSTORS: …" on each feed
        ("sabotage", "Sabotage countdown", true),           // Part 10: reactor/O2 countdown, lights/comms icon
        ("standings", "Standings", false),                  // Part 14: the standings table
        ("pointsOnTheLine", "Points on the line", false),   // Part 14: what each outcome does to the standings
        ("standingsChange", "After-game table", true),      // Part 14: arrows after each game
        ("storyline", "Storyline note", false),             // Part 13: a note as a lower third
        ("alerts", "Off-screen alerts", true),              // Part 18: banners for plays in lobbies that aren't on screen
        ("playerCards", "Player cards", true),              // Part 21: a player's card as a lower third
        ("hideRoomCode", "Hide room code", false),          // a "Room code hidden" box over the room code in the lobby (off: hosts use streamer mode)
    };

    public static Dictionary<string, bool> DefaultElements() => AllElements.ToDictionary(e => e.Key, e => e.On);
    public static readonly Dictionary<string, string> ElementNames = AllElements.ToDictionary(e => e.Key, e => e.Name);

    public bool On(string element) => Elements.GetValueOrDefault(element);

    public string ToJson() => JsonSerializer.Serialize(this, JsonAs.Edited);

    public static BroadcastSettings Parse(string json)
    {
        var s = JsonSerializer.Deserialize<BroadcastSettings>(json, JsonAs.Edited) ?? new BroadcastSettings();
        s.Theme ??= new BroadcastTheme();
        s.RoomCodeBox ??= new CodeBox();
        var el = s.Elements = new Dictionary<string, bool>(s.Elements ?? new(), StringComparer.OrdinalIgnoreCase);
        if (s.ElementsVersion < 2)
        {
            // The status bar is gone (it sat on the stats ticker), and the room code box is off by
            // default now: everyone streams with Among Us's streamer mode on.
            el.Remove("statusBar");
            el["hideRoomCode"] = false;
            s.ElementsVersion = 2;
        }
        // The win counter is gone: a file written before still has its switch, which is dropped.
        el.Remove("winCounter");
        foreach (var (key, on) in DefaultElements()) el.TryAdd(key, on);
        return s;
    }
}

/// <summary>broadcast.json: written with defaults if missing, re-read when it changes; switches are saved back.</summary>
public sealed class BroadcastSettingsFile : WatchedFile<BroadcastSettings>
{
    public BroadcastSettingsFile(string? path) : base(path, Save, BroadcastSettings.Parse) { }

    // What's in use is what's written: it isn't read back.
    private static void Save(WatchedFile<BroadcastSettings> file) => file.Write(file.Current.ToJson(), inUse: true);

    public void Set(string element, bool on)
    {
        Current.Elements[element] = on;
        Save(this);
    }

    /// <summary>The graphics queue's hold time and the after-game choice, saved.</summary>
    public void SetQueue(double? seconds, bool? afterGameAuto)
    {
        if (seconds is { } sec) Current.GraphicSeconds = Math.Clamp(Math.Round(sec), 3, 60);
        Current.AfterGameAuto = afterGameAuto ?? Current.AfterGameAuto;
        Save(this);
    }
}

/// <summary>
/// The on-stream graphics app (/broadcast on the caster port, a transparent 1920×1080 page added to
/// every TT scene in OBS): this builds what it draws from, including where each lobby's picture
/// is on screen right now, so per-lobby graphics land on the right feed in every layout.
/// </summary>
public sealed partial class BroadcastApp
{
    private readonly CasterDesk _desk;
    private readonly Func<ObsDirector?> _obs;
    public BroadcastSettingsFile Settings { get; }
    /// <summary>Extra pieces later parts add to the state (standings, notes, sponsors…), by name.</summary>
    public Dictionary<string, Func<object?>> Extras { get; } = new();

    public BroadcastApp(CasterDesk desk, Func<ObsDirector?> obs, string? settingsPath)
    {
        _desk = desk;
        _obs = obs;
        Settings = new BroadcastSettingsFile(settingsPath);
        // The big graphics take turns, each where it belongs (or waiting for its lobby).
        desk.Graphics.CanShow = CanShow;
        // Simulation stopped: the ticker's boards (kept for 10 s) go at once, fake names and all.
        desk.SimStopped += _ => _ticker = null;
        desk.AfterGameAuto = () => Settings.Current.AfterGameAuto;
        desk.AfterGameOn = () => Settings.Current.On("standingsChange");
        // Part 16: sponsors on the standings, the grid's empty tiles and the split-screen break.
        Extras["standingsSponsor"] = () => Present("standings", Settings.Current.On("standings"));
        Extras["sponsorTiles"] = () => desk.OnAir.Layout == "grid" ? desk.GridSponsors.ToDictionary(kv => kv.Key.ToString(), kv => Shown(kv.Value)) : null;
        // A multiview (quad or grid) with 4 or more lobbies on it, presented by a "multiview" sponsor.
        Extras["multiviewSponsor"] = () => Present("multiview", desk.OnAir is { Layout: "4up" or "grid" } air && air.Lobbies.Count() >= 4);
        Extras["sponsorBreak"] = () => desk.OnAir.Layout == "break" && desk.Break is { } b
            ? new { name = b.Sponsor.Name, logo = SponsorBook.LogoUrl(b.Sponsor), video = SponsorBook.VideoUrl(b.Sponsor), tagline = b.Sponsor.Tagline, left = Math.Max(0, Math.Ceiling((b.Until - DateTime.UtcNow).TotalSeconds)), total = Math.Max(5, b.Sponsor.BreakSeconds) }
            : null;
    }

    /// <summary>A sponsor as the graphics page shows them.</summary>
    private static object? Shown(Sponsor? s) => s == null ? null : new { name = s.Name, logo = SponsorBook.LogoUrl(s), tagline = s.Tagline };

    /// <summary>The sponsor of something that's on screen or not: their appearance starts when it comes on, and ends (it's logged) when it goes.</summary>
    private object? Present(string placement, bool on)
    {
        var sponsor = on ? _desk.Sponsors.Current(placement) : null;
        if (sponsor == null) _desk.Sponsors.End(placement);
        else _desk.Sponsors.Begin(placement, sponsor, placement);
        return Shown(sponsor);
    }

    /// <summary>
    /// Whether a big graphic can be on stream now: one about a lobby only on that lobby (full screen,
    /// or its tile when the tile is big enough) or in intermission; the standings table not over
    /// intermission's own; nothing over a replay.
    /// </summary>
    public bool CanShow(Graphic g)
    {
        var air = _desk.OnAir;
        // Starting soon is the whole screen before the show: tables and cards wait until a lobby is on.
        if (air.Layout is "replay" or "none" or "soon") return false;
        bool brk = air.Layout is "intermission" or "slate";
        if (g.Kind == "standings") return !brk;
        if (g.Lobby == null) return !brk || g.Kind == "playerCard";
        if (brk) return true;
        var (_, _, slots) = Layout(air);
        int i = slots.FindIndex(x => x.Lobby.Same(g.Lobby));
        if (i < 0) return false;
        return air.Layout is "full" or "break" or "cam" || slots[i].Box.W >= _desk.PlayerCardMinTile;
    }

    /// <summary>The lobby's tile in a multi-view, where a graphic about it goes; null: the whole screen.</summary>
    private static Box? Tile(OnAir air, string? lobby, List<(string? Lobby, Box Box)> slots)
    {
        int i = air.IsMulti && lobby != null ? slots.FindIndex(x => x.Lobby.Same(lobby)) : -1;
        return i < 0 ? null : slots[i].Box;
    }

    /// <summary>The canvas and where each lobby is on it, for the layout on stream.</summary>
    public (double W, double H, List<(string? Lobby, Box Box)> Slots) Layout(OnAir air)
    {
        var obs = _obs();
        var (w, h) = obs?.Connected == true ? (obs.Width, obs.Height) : (1920.0, 1080.0);
        if (!air.HasPictures) return (w, h, new());
        var boxes = air.Boxes ?? ObsDirector.Slots(air.Layout, w, h, air.Layout == "full" ? 0 : obs?.Settings.Gap ?? 8, air.Slots.Count);
        return (w, h, boxes.Select((box, i) => (air.Slots.ElementAtOrDefault(i), box)).ToList());
    }

    public object State()
    {
        var s = Settings.Refresh();
        _desk.Graphics.HoldSeconds = s.GraphicSeconds;
        // The standings switch: a table that stays up while it's on (others wait their turn).
        if (!s.On("standings")) _desk.Graphics.Remove("standings");
        else if (!_desk.Graphics.Has("standings")) _desk.Graphics.Add("standings", null, "Standings", persistent: true);
        var big = _desk.Graphics.Current();
        var air = _desk.OnAir;
        var (w, h, slots) = Layout(air);
        var ranking = _desk.Board.Ranking();
        var lobbies = new Dictionary<string, object>();
        int round = _desk.Tables.CurrentRound;
        // The number viewers see: in a multi-view, where the lobby is on screen (1 top left…);
        // otherwise its fixed number (the order lobbies connected, the same as on the desk).
        var numbers = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in ranking.OrderBy(r => _desk.NumberOf(r.Lobby)))
        {
            int at = slots.FindIndex(x => x.Lobby.Same(r.Lobby)), no = _desk.NumberOf(r.Lobby);
            int? number = numbers[r.Lobby] = !air.IsMulti ? no : at >= 0 ? at + 1 : null;
            var live = _desk.Board.Lobby(r.Lobby);
            // Part 22: a lobby that's dropped keeps its last state, marked, and nothing of it counts down as if live.
            var health = _desk.Health.Find(r.Lobby);
            bool reconnecting = health != null && (health.Level == "red" || health.DataAge >= _desk.HealthConfig.DataYellowSeconds);
            string Who(LobbyPlayer p) => live == null ? p.Name : _desk.Board.DisplayName(live, p.Id, p.Name);
            lobbies[r.Lobby] = new
            {
                number,
                order = number ?? 100 + no,
                onScreen = at >= 0,
                online = r.Online,
                phase = r.Phase,
                crew = r.Crew, imps = r.Imps, tasks = r.TaskPct,
                tier = r.Tier, score = r.Score,
                map = r.Map,
                clock = r.Clock,
                sabotage = r.Sabotage == null ? null : new { system = r.Sabotage, critical = r.SabotageCritical, left = r.SabotageLeft, fixing = r.SabotageFixing },
                impostors = r.People.Where(p => p.Imp == true).Select(p => new { name = Who(p), color = p.Color, dead = p.Dead == true }).ToList(),
                onTheLine = s.On("pointsOnTheLine") && live != null && Close(r)
                    ? _desk.Tables.OnTheLine(r.Lobby, r.Round > 0 ? r.Round : round, live.IfEnded, r.TaskPct ?? 0, r.People.Where(p => p.Key.Length > 0).DistinctBy(p => p.Key).ToDictionary(p => p.Key, p => (Who(p), p.Color)))
                    : null,
                game = r.Game,
                round = r.Round,
                twitch = _desk.TwitchOf(r.Lobby),
                health = health?.Level ?? "green",
                reconnecting,
            };
        }
        object Place(Box? tile)
        {
            var b = tile ?? new Box(0, 0, w, h);
            return new { x = b.X, y = b.Y, w = b.W, h = b.H, full = tile == null };
        }
        return new
        {
            canvas = new { w, h },
            layout = air.Layout,
            scene = air.Scene,
            slots = slots.Select((x, i) => new { lobby = x.Lobby, slot = i + 1, x = x.Box.X, y = x.Box.Y, w = x.Box.W, h = x.Box.H }).ToList(),
            theme = s.Theme,
            logo = string.IsNullOrEmpty(s.Theme.Logo) ? null : SponsorBook.IsWeb(s.Theme.Logo) ? s.Theme.Logo : "/broadcast/logo",
            elements = s.Elements,
            codeBox = s.RoomCodeBox,
            lobbies,
            // One big graphic at a time (the graphics queue): which, and where.
            big = big == null ? null : new { kind = big.Kind, lobby = big.Lobby, id = big.Id },
            standings = big?.Kind == "standings" ? Standings() : null,
            top3 = s.On("top3") ? Top3(ranking) : null,
            ticker = s.On("ticker") ? Ticker() : null,
            standingsChange = big?.Kind == "afterGame" ? new { change = big.Data, at = Place(Tile(air, big.Lobby, slots)) } : null,
            storyline = big?.Kind == "storyline" ? big.Data as string : null,
            intermission = air.Layout is "intermission" or "slate" ? Intermission(round, air.Layout == "slate") : null,
            soon = StartingSoon(air),
            playerCard = s.On("playerCards") || air.Layout == "replay" ? PlayerCard(air, w, h, slots) : null,
            alerts = s.On("alerts") ? _desk.Alerts.Active().Select(a => new { a.Id, a.Lobby, number = numbers.GetValueOrDefault(a.Lobby), a.Kind, a.Text, a.Count }).ToList() : null,
            extras = Extras.ToDictionary(kv => kv.Key, kv => { try { return kv.Value(); } catch (Exception) { return null; } }),
        };
    }

    /// <summary>The intermission screen: countdown to the next round, standings, notes taking turns, the montage up next.</summary>
    private object Intermission(int round, bool slate)
    {
        var notes = _desk.Storylines.Notes(new HashSet<string>(), 6);
        int turn = notes.Count == 0 ? 0 : (int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond / 8 % notes.Count);
        return new
        {
            title = Settings.Current.Theme.TournamentName,
            // Part 22: "Technical difficulties: be right back" when every lobby is down.
            slate,
            nextRoundAt = _desk.NextRoundAt?.ToString("o"),
            nextRoundIn = _desk.NextRoundAt is { } at ? Math.Max(0, (int)Math.Ceiling((at - DateTime.UtcNow).TotalSeconds)) : (int?)null,
            round,
            standings = _desk.StandingsScope == "overall" || round == 0 ? new { title = "Tournament standings", rows = Top10(_desk.Tables.Overall()) }
                : new { title = $"Round {round} standings", rows = Top10(_desk.Tables.Round(round)) },
            note = notes.Count > 0 ? notes[turn].Text : null,
            montage = _desk.QueuedMontage?.Title,
        };
    }

    /// <summary>The player card: what it says, and where (on its lobby's tile in a multi-view, else the bottom left).</summary>
    private object? PlayerCard(OnAir air, double w, double h, List<(string? Lobby, Box Box)> slots)
    {
        if (_desk.CardNow() is not { } c || _desk.PlayerCardData(c.Key, c.Lobby) is not { } data) return null;
        var tile = Tile(air, c.Lobby, slots);
        var b = tile ?? new Box(0, 0, w, h);
        return new { id = c.Key + "|" + c.At.Ticks, lobby = c.Lobby, data, x = b.X, y = b.Y, w = b.W, h = b.H, full = tile == null };
    }

    /// <summary>Close to ending: worth showing what's on the line.</summary>
    private static bool Close(LobbyRank r) =>
        r.Phase is "ingame" or "meeting" && r.Plays.Any(p => p.Rule is "oneKillFromWin" or "taskBar" or "finalPlayers" or "criticalSabotage" or "closeCounts");

    /// <summary>The standings on stream: the featured lobby's own round, every lobby's round, or the tournament.</summary>
    private object Standings()
    {
        var (title, round, lobby, rows) = _desk.StandingsTable();
        return new { title, round, lobby, rows = Top10(rows) };
    }

    private static object Top10(List<TableRow> rows) => rows.Take(10).Select(r => new { r.Rank, r.Name, r.Color, r.Points, r.Games, r.Wins, r.Advancing }).ToList();

    /// <summary>Each playing lobby's top 3 for its own round (they take turns on stream).</summary>
    private object Top3(IReadOnlyList<LobbyRank> ranking)
    {
        var list = new List<object>();
        foreach (var r in ranking.Where(r => r.Online || r.Phase != "menu").OrderBy(r => r.Lobby, StringComparer.OrdinalIgnoreCase))
        {
            var (round, rows) = _desk.Tables.LobbyTable(r.Lobby, r.Round > 0 ? r.Round : _desk.Tables.CurrentRound);
            if (rows.Count == 0) continue;
            list.Add(new { lobby = r.Lobby, twitch = _desk.TwitchOf(r.Lobby), round, rows = rows.Take(3).Select(x => new { x.Rank, x.Name, x.Color, x.Points }).ToList() });
        }
        return list;
    }

    /// <summary>The stats ticker's boards (worked out at most every 10 s: every counted game is read).</summary>
    private object Ticker()
    {
        var now = DateTime.UtcNow;
        if (_ticker == null || now - _tickerAt > TimeSpan.FromSeconds(10))
        {
            _ticker = _desk.Tables.Leaders().Select(b => new { title = b.Title, unit = b.Unit, rows = b.Rows.Select((x, i) => new { rank = i + 1, name = x.Name, color = x.Color, value = x.Value }).ToList() }).ToList<object>();
            _tickerAt = now;
        }
        return _ticker;
    }
    private List<object>? _ticker;
    private DateTime _tickerAt;

    /// <summary>The logo file, when the theme names one on this PC.</summary>
    public (string Type, byte[] Body)? Logo() => SponsorBook.LocalFile(Settings.Current.Theme.Logo);
}
