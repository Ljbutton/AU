namespace TournamentTracker.App.Broadcast;

/// <summary>A montage that has played, kept with its clips (montage-archive.json).</summary>
public sealed class ArchivedMontage
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string? File { get; set; }
    public DateTime Created { get; set; }
    public DateTime PlayedAt { get; set; }
    public string? Lobby { get; set; }
    public int Round { get; set; }
    public string? Sponsor { get; set; }
    public double Duration { get; set; }
    public List<MontageMoment> Moments { get; set; } = new();
    public List<ArchivedClip> Clips { get; set; } = new();
    /// <summary>Made in simulation: never saved, and gone when it stops.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Simulated { get; set; }
}

/// <summary>
/// Montages: at the end of each game (its kills, ejections and ending), at the end of each round
/// ("every kill", then the top plays), and custom ones from the Moments library. Built with
/// ffmpeg in the background; the caster tab shows "Montage ready" with Play, Preview and Discard.
/// Once played, a montage moves to the archive (title, date, game or round, its clips) where it
/// can be played again, rebuilt, opened or deleted for good. Its clips stay usable.
/// </summary>
public sealed class MontageManager
{
    public const double CardSeconds = 2.5, SponsorSeconds = 3.5;
    private readonly CasterDesk _desk;
    private readonly ReplayManager _replays;
    private readonly SponsorBook? _sponsors;
    private readonly Func<ReplaySettings> _settings;
    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private readonly List<Montage> _list = new();
    private readonly HashSet<int> _roundsDone = new();
    // Rounds marked done while simulating: not done any more when it stops.
    private readonly HashSet<int> _simRounds = new();
    private readonly SemaphoreSlim _one = new(1, 1);
    private long _seq;

    /// <summary>How many custom montages have played (the Moments library clears its selection after each).</summary>
    public int CustomPlayed { get; private set; }
    /// <summary>A montage is ready (the intermission queues it).</summary>
    public event Action<Montage>? Ready;

    public MontageBuilder Builder { get; }

    private readonly string? _archivePath;
    private readonly List<ArchivedMontage> _archive;
    public const string ArchiveFile = "montage-archive.json";

    public MontageManager(CasterDesk desk, ReplayManager replays, MontageBuilder builder, SponsorBook? sponsors, Func<ReplaySettings> settings, Func<DateTime>? clock = null, string? archivePath = null)
    {
        _archivePath = archivePath;
        _archive = Files.ReadJson<List<ArchivedMontage>>(archivePath, JsonAs.CamelFile) ?? new();
        _desk = desk;
        _replays = replays;
        Builder = builder;
        _sponsors = sponsors;
        _settings = settings;
        _clock = clock ?? (() => DateTime.UtcNow);
        desk.Archive.Finished += g =>
        {
            if (_settings().AutoMontages && Builder.Ffmpeg != null) _ = Task.Run(() => AfterGameAsync(g));
        };
        replays.Ended += OnEnded;
    }

    public List<Montage> All { get { lock (_lock) return _list.ToList(); } }

    /// <summary>Every clip file a montage or the montage archive still needs (old clips are never cleared away from under them).</summary>
    public ISet<string> ClipFiles()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? f) { if (f != null) try { files.Add(Path.GetFullPath(f)); } catch (Exception) { } }
        lock (_lock)
        {
            foreach (var c in _archive.SelectMany(a => a.Clips)) Add(c.File);
            foreach (var c in _list.SelectMany(m => m.Clips)) { Add(c.File); Add(c.CamFile); }
        }
        return files;
    }

    public Montage? Find(string id) { lock (_lock) return _list.FirstOrDefault(m => m.Id == id); }

    /// <summary>A montage started: listed (as building), with the pieces it opens with: its sponsor's card, when a sponsor has the montage placement.</summary>
    private (Montage Montage, List<Segment> Pieces) Start(string kind, string title, string? lobby, int round, List<Clip> clips)
    {
        var sp = _sponsors?.Next("montage");
        var m = new Montage
        {
            Id = "m" + Interlocked.Increment(ref _seq), Kind = kind, Title = title, Lobby = lobby, Round = round, Created = _clock(),
            Clips = clips, Sponsor = sp?.Name, Simulated = _desk.Simulating,
        };
        lock (_lock) _list.Add(m);
        var pieces = new List<Segment>();
        if (sp != null)
            pieces.Add(new Segment
            {
                CardTop = "PRESENTED BY",
                Card = sp.Name,
                CardSmall = sp.Tagline.Length > 0 ? sp.Tagline : null,
                CardLogo = File.Exists(sp.Logo) ? sp.Logo : null,
                Length = SponsorSeconds,
            });
        return (m, pieces);
    }

    // ---- When to build ----------------------------------------------------------------------

    /// <summary>A game ended: once its last clips are saved, build its montage; and the round's, when the round is over.</summary>
    private async Task AfterGameAsync(ArchivedGame g)
    {
        // The game-end clip is saved a couple of seconds after the end.
        var until = _clock().AddSeconds(25);
        await Task.Delay(TimeSpan.FromSeconds(_settings().PostSeconds + 1)).ConfigureAwait(false);
        while (_clock() < until && _replays.Clips.Any(c => c.Lobby == g.Lobby && c.State == "saving"))
            await Task.Delay(500).ConfigureAwait(false);
        await GameAsync(g).ConfigureAwait(false);
        if (g.Round > 0 && RoundOver(g.Round)) await RoundAsync(g.Round).ConfigureAwait(false);
        // A new round started before the last one was finished off: build that one now.
        foreach (int earlier in _desk.Archive.Games.Select(x => x.Round).Where(r => r > 0 && r < g.Round).Distinct().ToList())
            await RoundAsync(earlier).ConfigureAwait(false);
    }

    /// <summary>Every lobby in the round has played its games.</summary>
    private bool RoundOver(int round)
    {
        var games = _desk.Archive.InRound(round);
        int per = Math.Max(1, _desk.GamesPerRound());
        return games.Count > 0 && games.GroupBy(x => x.Lobby, StringComparer.OrdinalIgnoreCase).All(l => l.Count() >= per);
    }

    // ---- What goes in -----------------------------------------------------------------------

    /// <summary>How good a play is for "top plays".</summary>
    public static int Score(Clip c) => c.Rule switch
    {
        "winningKill" => 6,
        "witnessedKill" => 5,
        "eject" when NameTag.Plain(c.Title).EndsWith(": Impostor", StringComparison.Ordinal) => 5,
        "gameEnd" or "eject" => 3,
        "kill" => 2,
        "meeting" => 1,
        _ => 0,
    };

    private static bool Playable(Clip c) => c.State == "ready" && File.Exists(c.File);

    private async Task<List<Segment>> CutAsync(IEnumerable<Clip> clips, double? before = null, double? after = null, Func<Clip, string?>? lower = null)
    {
        var list = new List<Segment>();
        foreach (var c in clips)
        {
            c.Duration ??= await Builder.ProbeAsync(c.File!).ConfigureAwait(false);
            if (c.Duration is not >= 0.5) continue;
            var seg = Builder.Cut(c, before, after);
            if (lower != null) seg.Lower = lower(c);
            list.Add(seg);
        }
        return list;
    }

    private static Segment Card(string title, string? small = null) => new Segment { Card = title, CardSmall = small, Length = CardSeconds };

    /// <summary>The end-of-game montage: the game's best moments in order, 30–60 seconds.</summary>
    public async Task<Montage> GameAsync(ArchivedGame g)
    {
        var s = _settings();
        var end = (g.EndedAt ?? _clock()).AddSeconds(10);
        var clips = _replays.Clips.Where(c => Playable(c) && c.Lobby.Same(g.Lobby) && c.EventAt >= g.StartedAt.AddSeconds(-5) && c.EventAt <= end).ToList();
        var (m, segs) = Start("game", $"{g.Lobby} · {(g.Game.Length > 0 ? g.Game : "game")}", g.Lobby, g.Round, clips);
        var picked = MontageBuilder.Pick(clips, s.GameMontageSeconds - CardSeconds, s.MontageBefore + s.MontageAfter);
        string result = g.Winner == null ? "" : $"{g.Winner} win{(g.How != null ? " by " + g.How : "")}";
        segs.Add(Card(g.Lobby.ToUpperInvariant(), $"{(g.Game.Length > 0 ? g.Game + " · " : "")}{result}"));
        segs.AddRange(await CutAsync(picked).ConfigureAwait(false));
        return await BuildAsync(m, segs).ConfigureAwait(false);
    }

    /// <summary>The end-of-round montage: every kill of the round, then the top plays counting down.</summary>
    public async Task<Montage?> RoundAsync(int round, bool again = false)
    {
        lock (_lock)
        {
            if (!_roundsDone.Add(round) && !again) return null;
            if (_desk.Simulating) _simRounds.Add(round);
        }
        var s = _settings();
        var all = _replays.Clips.Where(c => Playable(c) && c.Round == round).ToList();
        var (m, segs) = Start("round", $"Round {round}", null, round, all);

        // Every kill: about 60% of the time; shorter cuts when there are lots, then the best of them.
        var kills = all.Where(c => c.Rule is "kill" or "winningKill").OrderBy(c => c.EventAt).ToList();
        double budget = s.RoundMontageSeconds * 0.6 - CardSeconds;
        double each = s.MontageBefore + s.MontageAfter;
        if (kills.Count * (each - MontageBuilder.Transition) > budget) each = Math.Max(2.5, budget / Math.Max(1, kills.Count) + MontageBuilder.Transition);
        double scale = each / (s.MontageBefore + s.MontageAfter);
        kills = MontageBuilder.Pick(kills, budget, each);
        if (kills.Count > 0)
        {
            segs.Add(Card($"ROUND {round}", "Every kill"));
            segs.AddRange(await CutAsync(kills, s.MontageBefore * scale, s.MontageAfter * scale).ConfigureAwait(false));
        }

        // Top plays: the five best, from #5 up to #1.
        var top = all.Where(c => Score(c) >= 3).OrderByDescending(Score).ThenBy(c => c.EventAt).Take(5).ToList();
        if (top.Count > 0)
        {
            segs.Add(Card("TOP PLAYS", $"Round {round}"));
            segs.AddRange(await CutAsync(top.AsEnumerable().Reverse(), lower: c => $"#{top.IndexOf(c) + 1} · {MontageBuilder.LowerThird(c)} ({c.Lobby})").ConfigureAwait(false));
        }
        return await BuildAsync(m, segs).ConfigureAwait(false);
    }

    /// <summary>A montage of the clips picked in the Moments library, in that order.</summary>
    public async Task<Montage> CustomAsync(IReadOnlyList<string> clipIds, string? title)
    {
        var clips = clipIds.Select(_replays.Find).OfType<Clip>().Where(Playable).ToList();
        var (m, segs) = Start("custom", string.IsNullOrWhiteSpace(title) ? "Moments" : title.Trim(), null, 0, clips);
        segs.AddRange(await CutAsync(clips).ConfigureAwait(false));
        return await BuildAsync(m, segs).ConfigureAwait(false);
    }

    private async Task<Montage> BuildAsync(Montage m, List<Segment> segs)
    {
        if (segs.All(x => x.Card != null))
        {
            m.State = "failed";
            m.Problem = "No saved clips to put in it.";
            return m;
        }
        await _one.WaitAsync().ConfigureAwait(false);
        try { await Builder.BuildAsync(m, segs).ConfigureAwait(false); }
        finally { _one.Release(); }
        if (m.State == "ready")
        {
            // Up next in intermission (custom montages are for right now, not the queue).
            if (m.Kind != "custom") _desk.QueuedMontage = (m.Id, NameTag.Plain(m.Title));
            Ready?.Invoke(m);
        }
        return m;
    }

    // ---- Playing ----------------------------------------------------------------------------

    public async Task<string> PlayAsync(string id)
    {
        var m = Find(id);
        if (m == null) return "That montage is gone.";
        if (m.State != "ready" || m.File == null) return m.State == "building" ? "Still building." : "Not ready: " + (m.Problem ?? "it failed.");
        string said = await PlayLoggedAsync(m.Id, m.File, m.Title, m.Sponsor, m.Moments, m.Lobby).ConfigureAwait(false);
        if (_replays.Now?.Id == m.Id) Unqueue(m.Id);
        if (m.Kind == "custom") foreach (var c in m.Clips) c.Used = true;
        return said;
    }

    /// <summary>Not up next in intermission any more.</summary>
    private void Unqueue(string id)
    {
        if (_desk.QueuedMontage?.Id == id) _desk.QueuedMontage = null;
    }

    private void OnEnded(Clip clip)
    {
        var m = Find(clip.Id);
        if (m == null) return;
        var a = new ArchivedMontage
        {
            Id = $"{m.Id}-{m.Created:yyyyMMddHHmmss}", Kind = m.Kind, Title = m.Title, File = m.File, Created = m.Created, PlayedAt = _clock(),
            Lobby = m.Lobby, Round = m.Round, Sponsor = m.Sponsor, Duration = m.Duration, Moments = m.Moments, Simulated = m.Simulated,
            Clips = m.Clips.Select(c => new ArchivedClip(c)).ToList(),
        };
        lock (_lock)
        {
            _list.Remove(m);
            _archive.RemoveAll(x => x.Id == a.Id);
            _archive.Add(a);
        }
        Unqueue(m.Id);
        SaveArchive();
        if (m.Kind == "custom") CustomPlayed++;
    }

    private void SaveArchive() => Files.SaveJson(_archivePath, Archive.Where(x => !x.Simulated), JsonAs.CamelFile);

    public List<ArchivedMontage> Archive { get { lock (_lock) return _archive.ToList(); } }
    public ArchivedMontage? FindArchived(string id) { lock (_lock) return _archive.FirstOrDefault(a => a.Id == id); }

    /// <summary>An archived montage on stream again.</summary>
    public async Task<string> ReplayArchivedAsync(string id)
    {
        var a = FindArchived(id);
        if (a == null) return "That montage isn't in the archive.";
        if (!File.Exists(a.File)) return "Its video file is gone: Rebuild makes it again from its clips.";
        return await PlayLoggedAsync(a.Id, a.File, a.Title, a.Sponsor, a.Moments, a.Lobby).ConfigureAwait(false);
    }

    /// <summary>A montage on stream; its sponsor's intro card is logged as an appearance once it's on.</summary>
    private async Task<string> PlayLoggedAsync(string id, string file, string title, string? sponsor, List<MontageMoment> moments, string? lobby)
    {
        string said = await _replays.PlayVideoAsync(id, file, title, sponsor, moments).ConfigureAwait(false);
        if (sponsor != null && _replays.Now?.Id == id)
            _sponsors?.Log(sponsor, "montage", _clock(), _clock().AddSeconds(SponsorSeconds), lobby, title);
        return said;
    }

    /// <summary>Builds an archived montage again from its clips (the ones still on disk), as a new montage ready to play.</summary>
    public async Task<Montage> RebuildAsync(string id)
    {
        var a = FindArchived(id) ?? throw new InvalidOperationException("That montage isn't in the archive.");
        // Today's own clip when it's the same one: clip ids start again at r1 with each start of Red Alert.
        var clips = a.Clips.Select(c => _replays.Find(c.Id) is { } today && today.File == c.File ? today : new Clip(c)).Where(c => File.Exists(c.File)).ToList();
        var (m, segs) = Start(a.Kind, a.Title, a.Lobby, a.Round, clips);
        if (a.Kind != "custom") segs.Add(Card(a.Title.ToUpperInvariant(), a.Kind == "round" ? "Round " + a.Round : null));
        segs.AddRange(await CutAsync(clips).ConfigureAwait(false));
        return await BuildAsync(m, segs).ConfigureAwait(false);
    }

    /// <summary>Deletes an archived montage and its video for good (its clips stay).</summary>
    public string DeleteArchived(string id)
    {
        var a = FindArchived(id);
        if (a == null) return "That montage isn't in the archive.";
        if (_replays.Now?.Id == id) return "It's playing: go back to live first.";
        lock (_lock) _archive.Remove(a);
        Files.Delete(a.File);
        SaveArchive();
        return $"Deleted {NameTag.Plain(a.Title)} for good.";
    }

    public string Discard(string id)
    {
        var m = Find(id);
        if (m == null) return "That montage is gone.";
        if (_replays.Now?.Id == id) return "It's playing: go back to live first.";
        lock (_lock) _list.Remove(m);
        Unqueue(id);
        Files.Delete(m.File);
        return "Montage discarded.";
    }

    /// <summary>Simulation stopped: montages of its lobbies or clips go, files too. Their ids.</summary>
    public HashSet<string> Forget(Func<string, bool> which)
    {
        List<(string Id, string? File)> gone;
        lock (_lock)
        {
            var made = _list.Where(m => m.Simulated || which(m.Lobby ?? "") || m.Clips.Any(c => which(c.Lobby)) || m.Moments.Any(x => which(x.Lobby))).ToList();
            var played = _archive.Where(a => a.Simulated || which(a.Lobby ?? "") || a.Clips.Any(c => which(c.Lobby))).ToList();
            _list.RemoveAll(made.Contains);
            _archive.RemoveAll(played.Contains);
            gone = made.Select(m => (m.Id, m.File)).Concat(played.Select(a => (a.Id, a.File))).ToList();
            _roundsDone.ExceptWith(_simRounds);
            _simRounds.Clear();
        }
        foreach (var (id, file) in gone)
        {
            Unqueue(id);
            Files.Delete(file);
        }
        SaveArchive();
        return gone.Select(m => m.Id).ToHashSet();
    }

    // Whether each archived file is still there, looked at again every 10 s: the desk asks on every
    // poll, and each montage and clip was a disk look each time.
    private readonly Dictionary<string, (bool There, DateTime At)> _exists = new(StringComparer.OrdinalIgnoreCase);

    private bool Exists(string? file)
    {
        if (file == null) return false;
        var now = DateTime.UtcNow;
        lock (_exists)
        {
            if (_exists.TryGetValue(file, out var e) && now - e.At < TimeSpan.FromSeconds(10)) return e.There;
            if (_exists.Count > 2000) _exists.Clear();
        }
        bool there = File.Exists(file);
        lock (_exists) _exists[file] = (there, now);
        return there;
    }

    public object State()
    {
        var now = _clock();
        lock (_lock)
            return new
            {
                Ffmpeg = Builder.Ffmpeg != null,
                CustomPlayed,
                List = _list.AsEnumerable().Reverse().Take(20).Select(m => new
                {
                    m.Id, m.Kind, m.Title, m.State, m.Problem, m.Duration, m.Sponsor,
                    Clips = m.Clips.Count,
                    Ago = Math.Max(0, (int)(now - m.Created).TotalSeconds),
                    Playing = _replays.Now?.Id == m.Id,
                }).ToList(),
                Archive = _archive.AsEnumerable().Reverse().Select(a => new
                {
                    a.Id, a.Kind, a.Title, a.Round, a.Sponsor, a.Duration,
                    Created = a.Created.ToString("o"), Played = a.PlayedAt.ToString("o"),
                    Game = a.Clips.Select(c => c.Game).FirstOrDefault(g => g != null),
                    HasFile = Exists(a.File),
                    Playing = _replays.Now?.Id == a.Id,
                    Clips = a.Clips.Select(c => new { c.Lobby, c.Title, Have = Exists(c.File) }).ToList(),
                }).ToList(),
            };
    }
}
