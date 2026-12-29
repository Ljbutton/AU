using System.Globalization;

namespace TournamentTracker.App.Broadcast;

/// <summary>A sponsor and where they appear.</summary>
public sealed class Sponsor
{
    public string Name { get; set; } = "";
    /// <summary>A logo file on this PC or a web link.</summary>
    public string Logo { get; set; } = "";
    public string Tagline { get; set; } = "";
    /// <summary>Optional video or graphic for the split-screen break (a file on this PC or a web link).</summary>
    public string Video { get; set; } = "";
    /// <summary>Where they appear: killcam, replay, montage, standings, grid, multiview, break.</summary>
    public List<string> Placements { get; set; } = new();
    /// <summary>How long a split-screen break lasts, in seconds.</summary>
    public int BreakSeconds { get; set; } = 30;
    /// <summary>Optional: what the caster says out loud for them (a reminder on the Live desk, never on stream).</summary>
    public string ReadScript { get; set; } = "";
    /// <summary>How often the read is due: every so many minutes, games or rounds (0: not by that).</summary>
    public int ReadEveryMinutes { get; set; }
    public int ReadEveryGames { get; set; }
    public int ReadEveryRounds { get; set; }
    public bool HasRead => ReadScript.Trim().Length > 0 && (ReadEveryMinutes > 0 || ReadEveryGames > 0 || ReadEveryRounds > 0);
}

/// <summary>A sponsor read that's due: who, what to say and why now.</summary>
public sealed class ReadDue
{
    public string Sponsor { get; set; } = "";
    public string Script { get; set; } = "";
    public string Why { get; set; } = "";
}

/// <summary>
/// Sponsors (sponsors.json next to The Button's settings) and proof of delivery: every appearance
/// (placement, start, seconds on screen, lobby and moment) goes to sponsor-log.jsonl, exported as a
/// CSV and a short summary to send to sponsors.
/// </summary>
public sealed class SponsorBook
{
    public const string FileName = "sponsors.json";
    public const string LogName = "sponsor-log.jsonl";

    private readonly WatchedFile<List<Sponsor>> _file;
    private readonly string? _logPath;
    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _turn = new();
    private readonly Dictionary<string, Open> _open = new();

    /// <summary>An appearance on stream now (Held: it began during simulation, so it's never logged).</summary>
    private sealed record Open(Sponsor Sponsor, string Placement, DateTime Start, string? Lobby, string? Moment, bool Held);

    /// <summary>True while nothing may be logged (simulation: fake games are never proof of delivery).</summary>
    public Func<bool>? Hold { get; set; }
    private bool Held => Hold?.Invoke() == true;

    public string? Path => _file.Path;
    public string? Problem => _file.Problem;

    public SponsorBook(string? folder, Func<DateTime>? clock = null)
    {
        _clock = clock ?? (() => DateTime.UtcNow);
        // An example with no placements, so nothing shows until it's filled in.
        _file = new(folder == null ? null : System.IO.Path.Combine(folder, FileName), file => file.Write(JsonSerializer.Serialize(new { sponsors = new[] { new Sponsor { Name = "Example Sponsor", Tagline = "Fill this in, then list its placements: killcam, replay, montage, standings, grid, multiview, break", Logo = "C:\\\\Sponsors\\\\example-logo.png", ReadScript = "(Optional) What you say out loud for them; set readEveryMinutes, readEveryGames or readEveryRounds" } } }, JsonAs.Edited)), Parse, "");
        _logPath = folder == null ? null : System.IO.Path.Combine(folder, LogName);
    }

    /// <summary>Everyone in sponsors.json with a name.</summary>
    public List<Sponsor> Sponsors => _file.Refresh();

    public void Refresh(bool force = false) => _file.Refresh(force);

    private static List<Sponsor> Parse(string text)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var list = doc.RootElement.TryGetProperty("sponsors", out var s) ? s.Deserialize<List<Sponsor>>(JsonAs.Edited) ?? new() : new();
        foreach (var x in list) x.Placements = x.Placements.Select(p => p.Trim().ToLowerInvariant()).ToList();
        return list.Where(x => x.Name.Length > 0).ToList();
    }

    /// <summary>The sponsors that have a placement.</summary>
    public List<Sponsor> For(string placement) => Sponsors.Where(s => s.Placements.Contains(placement)).ToList();

    // ---- Verbal reads: reminders for the caster ----------------------------------------------

    private sealed class ReadTrack { public DateTime Last; public int Games, Rounds; public DateTime Snoozed; }
    private readonly Dictionary<string, ReadTrack> _reads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The reads due now, given how many games and rounds have been played. The first time a
    /// sponsor is seen counts as its last read, so nothing is due the moment the app starts.
    /// </summary>
    public List<ReadDue> ReadsDue(int games, int rounds)
    {
        var now = _clock();
        var due = new List<ReadDue>();
        foreach (var sp in Sponsors.Where(x => x.HasRead))
        {
            ReadTrack t;
            lock (_lock)
            {
                if (!_reads.TryGetValue(sp.Name, out t!)) _reads[sp.Name] = t = new ReadTrack { Last = now, Games = games, Rounds = rounds };
                // Fewer than before (simulation's games removed): count from here.
                if (games < t.Games) t.Games = games;
                if (rounds < t.Rounds) t.Rounds = rounds;
            }
            if (now < t.Snoozed) continue;
            static string? Every(int every, double since, string unit) => every > 0 && since >= every ? $"every {every} {unit}{(every == 1 || unit == "min" ? "" : "s")}" : null;
            string? why = Every(sp.ReadEveryMinutes, (now - t.Last).TotalMinutes, "min") ?? Every(sp.ReadEveryGames, games - t.Games, "game") ?? Every(sp.ReadEveryRounds, rounds - t.Rounds, "round");
            if (why != null) due.Add(new ReadDue { Sponsor = sp.Name, Script = sp.ReadScript.Trim(), Why = why });
        }
        return due;
    }

    /// <summary>The caster read it: logged as an appearance ("read"), and the next one counts from now.</summary>
    public string ReadDone(string name, int games, int rounds)
    {
        var sp = Sponsors.FirstOrDefault(x => x.Name.Same(name));
        if (sp == null) return "No such sponsor.";
        var now = _clock();
        lock (_lock) _reads[sp.Name] = new ReadTrack { Last = now, Games = games, Rounds = rounds };
        Log(sp.Name, "read", now, now, null, sp.ReadScript.Trim());
        return Held ? $"{sp.Name}: read (simulation, so not logged)." : $"{sp.Name}: read logged.";
    }

    /// <summary>Remind again in a few minutes.</summary>
    public string ReadSnooze(string name, int minutes = 5)
    {
        lock (_lock)
        {
            if (!_reads.TryGetValue(name, out var t)) return "No such read.";
            t.Snoozed = _clock().AddMinutes(minutes);
        }
        return $"{name}: reminding you again in {minutes} minutes.";
    }

    /// <summary>The next sponsor for a placement (they take turns), or null when nobody has it.</summary>
    public Sponsor? Next(string placement)
    {
        var list = For(placement);
        if (list.Count == 0) return null;
        lock (_lock)
        {
            int turn = _turn.GetValueOrDefault(placement);
            _turn[placement] = turn + 1;
            return list[turn % list.Count];
        }
    }

    /// <summary>The sponsor already on for a placement (for steady placements like the standings), or the next one.</summary>
    public Sponsor? Current(string placement)
    {
        var list = For(placement);
        if (list.Count == 0) return null;
        lock (_lock)
            return _open.Values.FirstOrDefault(o => o.Placement == placement)?.Sponsor is { } on && list.Any(s => s.Name == on.Name) ? on
                : list[_turn.GetValueOrDefault(placement) % list.Count];
    }

    /// <summary>A sponsor appearance starts (key: anything unique to it).</summary>
    public void Begin(string key, Sponsor sponsor, string placement, string? lobby = null, string? moment = null)
    {
        lock (_lock) _open.TryAdd(key, new Open(sponsor, placement, _clock(), lobby, moment, Held));
    }

    /// <summary>The appearance ends: it's logged with its seconds on screen.</summary>
    public void End(string key)
    {
        Open? o;
        lock (_lock) _open.Remove(key, out o);
        if (o is { Held: false }) Log(o.Sponsor.Name, o.Placement, o.Start, _clock(), o.Lobby, o.Moment);
    }

    /// <summary>Ends every appearance whose key starts with this (e.g. all grid tiles).</summary>
    public void EndAll(string prefix)
    {
        List<string> keys;
        lock (_lock) keys = _open.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        foreach (var k in keys) End(k);
    }

    /// <summary>A whole appearance at once (e.g. a montage's intro card, whose length is known).</summary>
    public void Log(string sponsor, string placement, DateTime start, DateTime end, string? lobby, string? moment)
    {
        if (_logPath == null || Held) return;
        var line = JsonSerializer.Serialize(new { sponsor, placement, start = start.ToString("o"), end = end.ToString("o"), seconds = Math.Round((end - start).TotalSeconds, 1), lobby, moment });
        lock (_lock)
            try { File.AppendAllText(_logPath, line + "\n"); } catch (Exception) { }
    }

    // The log as last read, with the file's size and time then: read again only when the file changed.
    private (long Length, DateTime Stamp, List<Appearance> List)? _log;

    public sealed class Appearance
    {
        public string Sponsor { get; set; } = "";
        public string Placement { get; set; } = "";
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public double Seconds { get; set; }
        public string? Lobby { get; set; }
        public string? Moment { get; set; }
    }

    /// <summary>
    /// Every appearance logged. The Live desk asks for the counts several times a second: the file is
    /// read only when its size or time changed, so emptying or editing it by hand shows at once.
    /// </summary>
    public IReadOnlyList<Appearance> Appearances()
    {
        lock (_lock)
        {
            try
            {
                var info = _logPath == null ? null : new FileInfo(_logPath);
                if (info?.Exists != true) return Array.Empty<Appearance>();
                if (_log is { } log && log.Length == info.Length && log.Stamp == info.LastWriteTimeUtc) return log.List;
                var list = new List<Appearance>();
                foreach (var line in File.ReadAllLines(_logPath!))
                    try { if (JsonSerializer.Deserialize<Appearance>(line, JsonAs.Camel) is { } a) list.Add(a); } catch (Exception) { }
                _log = (info.Length, info.LastWriteTimeUtc, list);
                return list;
            }
            catch (Exception) { return Array.Empty<Appearance>(); }
        }
    }

    /// <summary>Each sponsor's totals from the log: reads, other appearances and seconds on screen.</summary>
    public Dictionary<string, (int Reads, int Shown, double Seconds)> Tallies() => Appearances().GroupBy(a => a.Sponsor)
        .ToDictionary(g => g.Key, g => (g.Count(a => a.Placement == "read"), g.Count(a => a.Placement != "read"), g.Sum(a => a.Seconds)));

    /// <summary>Proof of delivery: every appearance as CSV, and a summary per sponsor and placement.</summary>
    public (string Csv, string Summary) Export()
    {
        var all = Appearances();
        var csv = new StringBuilder("sponsor,placement,start (UTC),end (UTC),seconds,lobby,moment\n");
        string Q(string? s) => s == null ? "" : s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        foreach (var a in all)
            csv.Append(string.Join(",", Q(a.Sponsor), a.Placement, a.Start.ToString("yyyy-MM-dd HH:mm:ss"), a.End.ToString("yyyy-MM-dd HH:mm:ss"),
                a.Seconds.ToString("0.0", CultureInfo.InvariantCulture), Q(a.Lobby), Q(NameTag.Plain(a.Moment ?? "")))).Append('\n');
        var sum = new StringBuilder();
        foreach (var s in all.GroupBy(a => a.Sponsor).OrderBy(g => g.Key))
        {
            sum.AppendLine($"{s.Key}: {s.Count()} appearances, {Math.Round(s.Sum(a => a.Seconds) / 60, 1)} minutes on screen");
            foreach (var p in s.GroupBy(a => a.Placement).OrderBy(g => g.Key))
                sum.AppendLine($"  {Placement(p.Key)}: {p.Count()} times{(p.Key == "read" ? "" : $", {Math.Round(p.Sum(a => a.Seconds))} s")}");
            sum.AppendLine($"  From {s.Min(a => a.Start).ToLocalTime():yyyy-MM-dd HH:mm} to {s.Max(a => a.End).ToLocalTime():yyyy-MM-dd HH:mm}");
        }
        if (sum.Length == 0) sum.AppendLine("No sponsor appearances logged yet.");
        return (csv.ToString(), sum.ToString());
    }

    /// <summary>Where a page on the caster port gets the sponsor's logo (a web link as it is, a file through The Button).</summary>
    public static string? LogoUrl(Sponsor s) => Url(s.Logo, "logo", s);
    public static string? VideoUrl(Sponsor s) => Url(s.Video, "video", s);
    private static string? Url(string file, string what, Sponsor s) => file.Length == 0 ? null : IsWeb(file) ? file : $"/sponsorfile?what={what}&name={Uri.EscapeDataString(s.Name)}";

    public static bool IsWeb(string path) => path.StartsWith("http", StringComparison.OrdinalIgnoreCase);

    /// <summary>A sponsor's logo or video file on this PC, for the caster port.</summary>
    public (string Type, byte[] Body)? MediaFile(string name, string what)
    {
        var sp = Sponsors.FirstOrDefault(x => x.Name.Same(name));
        return LocalFile(what == "video" ? sp?.Video : sp?.Logo);
    }

    /// <summary>A picture or video on this PC as a page gets it; null for a web link, or when there's no such file.</summary>
    public static (string Type, byte[] Body)? LocalFile(string? path) =>
        string.IsNullOrEmpty(path) || IsWeb(path) || !File.Exists(path) ? null : (MediaType(path), File.ReadAllBytes(path));

    public static string MediaType(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".svg" => "image/svg+xml", ".gif" => "image/gif", ".webp" => "image/webp",
        ".mp4" => "video/mp4", ".webm" => "video/webm", ".mov" => "video/quicktime", ".mp3" => "audio/mpeg", ".wav" => "audio/wav", ".ogg" => "audio/ogg",
        _ => "application/octet-stream",
    };

    public static string Placement(string p) => p switch
    {
        "killcam" => "Kill Cam (kill replays)",
        "replay" => "Replays",
        "multiview" => "Multiview (4 or more lobbies)",
        "montage" => "Montage intro",
        "standings" => "Standings graphic",
        "grid" => "Grid tile",
        "break" => "Split-screen break",
        "startingsoon" => "Starting soon screen",
        "read" => "Verbal read (said by the caster)",
        _ => p,
    };
}
