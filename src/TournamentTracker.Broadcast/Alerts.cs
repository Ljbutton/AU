namespace TournamentTracker.App.Broadcast;

/// <summary>Which off-screen alerts show, for how long, and how many at once (alerts.json).</summary>
public sealed class AlertSettings
{
    public bool Paused { get; set; }
    /// <summary>The kinds switched on (<see cref="AlertQueue.Kinds"/>).</summary>
    public Dictionary<string, bool> Types { get; set; } = new();
    public double Seconds { get; set; } = 4;
}

/// <summary>One banner: a lobby that isn't on screen, and what just happened there.</summary>
public sealed record Alert
{
    public long Id { get; set; }
    public string Lobby { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>With name tags ("[[colour|Name]]").</summary>
    public string Text { get; set; } = "";
    public int Count { get; set; } = 1;
    public DateTime Queued { get; set; }
    public DateTime? Until { get; set; }
}

/// <summary>
/// Banners for kills, wins, body reports and emergency buttons in lobbies that aren't on
/// screen. About four seconds each, one at a time, the rest wait their turn; a second
/// play in the same lobby joins its banner (×2) instead of adding one. Each kind can be switched
/// off, and all of them paused (a key in the caster tab).
/// </summary>
public sealed class AlertQueue
{
    public static readonly string[] Kinds = { "kill", "win", "report", "button" };
    private readonly Func<DateTime> _clock;
    private readonly string? _path;
    private readonly object _lock = new();
    private readonly List<Alert> _list = new();
    private long _seq;

    public AlertSettings Settings { get; } = new();

    public AlertQueue(Func<DateTime> clock, string? path)
    {
        _clock = clock;
        _path = path;
        if (Files.ReadJson<AlertSettings>(path, JsonAs.CamelFile) is { Types: not null } saved) Settings = saved;
        foreach (var k in Kinds) Settings.Types.TryAdd(k, true);
    }

    public void Save() => Files.SaveJson(_path, Settings, JsonAs.CamelFile);

    public void SetPaused(bool paused)
    {
        Settings.Paused = paused;
        if (paused) lock (_lock) _list.Clear();
        Save();
    }

    public void SetType(string kind, bool on)
    {
        Settings.Types[kind] = on;
        if (!on) lock (_lock) _list.RemoveAll(a => a.Kind == kind);
        Save();
    }

    /// <summary>The alert kind for a play, or null: kills, the game's end, a reported body, the emergency button.</summary>
    public static string? KindOf(string rule, string text) => rule switch
    {
        "kill" or "winningKill" => "kill",
        "gameEnd" when text != "Game abandoned" => "win",
        "meeting" when text.Contains("emergency meeting", StringComparison.Ordinal) => "button",
        "meeting" when text.Contains("reported", StringComparison.Ordinal) => "report",
        _ => null,
    };

    /// <summary>A play in a lobby that isn't on screen.</summary>
    public void Push(string lobby, string kind, string text)
    {
        if (Settings.Paused || !Settings.Types.GetValueOrDefault(kind, true)) return;
        var now = _clock();
        lock (_lock)
        {
            var same = _list.FirstOrDefault(a => a.Lobby.Same(lobby));
            if (same != null)
            {
                same.Count++;
                same.Text = text;
                // The win is the bigger news.
                if (kind == "win" || same.Kind != "win") same.Kind = kind;
                if (same.Until != null) same.Until = now.AddSeconds(Settings.Seconds);
                return;
            }
            _list.Add(new Alert { Id = ++_seq, Lobby = lobby, Kind = kind, Text = text, Queued = now });
        }
    }

    /// <summary>A lobby came on screen: its banner goes.</summary>
    public void Seen(string lobby)
    {
        lock (_lock) _list.RemoveAll(a => a.Lobby.Same(lobby));
    }

    public void Forget(Func<string, bool> which) { lock (_lock) _list.RemoveAll(a => which(a.Lobby)); }

    /// <summary>The banners showing now (oldest first); the next in line come up as others finish.</summary>
    public List<Alert> Active()
    {
        var now = _clock();
        lock (_lock)
        {
            if (Settings.Paused) _list.Clear();
            _list.RemoveAll(a => a.Until == null ? (now - a.Queued).TotalSeconds > 30 : a.Until <= now);
            // One at a time: off-screen alerts stay small and never pile up over the game.
            if (_list.Count > 0 && _list.All(a => a.Until == null)) _list[0].Until = now.AddSeconds(Settings.Seconds);
            return _list.Where(a => a.Until != null).Select(a => a with { }).ToList();
        }
    }

    public int Waiting { get { lock (_lock) return _list.Count(a => a.Until == null); } }
}
