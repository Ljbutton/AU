namespace TournamentTracker.App.Broadcast;

/// <summary>Replay settings (the "replay" part of obs.json).</summary>
public sealed class ReplaySettings
{
    public bool On { get; set; } = true;
    /// <summary>How much of each lobby OBS keeps in memory (Source Record's replay buffer).</summary>
    public int BufferSeconds { get; set; } = 30;
    /// <summary>The bitrate each lobby's replay buffer is kept at (kbps): high, since replays zoom in.</summary>
    public int Kbps { get; set; } = 15000;
    /// <summary>A clip runs from this long before the play…</summary>
    public double PreSeconds { get; set; } = 8;
    /// <summary>…to this long after it.</summary>
    public double PostSeconds { get; set; } = 2;
    /// <summary>Save clips by themselves (the plays listed in AutoSave).</summary>
    public bool OnEveryKill { get; set; } = true;
    /// <summary>Which plays get a clip by themselves: kills, ejections, the game's end, witnessed kills, meetings.</summary>
    public List<string> AutoSave { get; set; } = new() { "kill", "winningKill", "eject", "gameEnd", "witnessedKill", "meeting" };
    /// <summary>ffmpeg for montages (empty: The Button's own copy, or one on the PATH).</summary>
    public string Ffmpeg { get; set; } = "";
    /// <summary>Montage clips: this long before each moment and after it.</summary>
    public double MontageBefore { get; set; } = 3.5;
    public double MontageAfter { get; set; } = 2.0;
    /// <summary>About how long the end-of-game montage is, and the end-of-round one.</summary>
    public double GameMontageSeconds { get; set; } = 45;
    public double RoundMontageSeconds { get; set; } = 120;
    /// <summary>Build montages by themselves at the end of each game and each round.</summary>
    public bool AutoMontages { get; set; } = true;
    /// <summary>The closest the crop zooms in (1 = the whole screen).</summary>
    public double MaxZoom { get; set; } = 2.5;
    /// <summary>The slow push-in from the wide shot takes this long.</summary>
    public double PushInSeconds { get; set; } = 1.8;
    /// <summary>Room left around the players in the crop, as a share of the screen.</summary>
    public double Margin { get; set; } = 0.12;
    /// <summary>If the video arrives later than the data, by this much (milliseconds): shifts the crop to match.</summary>
    public int VideoDelayMs { get; set; }
    /// <summary>
    /// Old clips are cleared away (oldest first; never one a montage or the archive uses) once Red
    /// Alert's clips take more than this many GB (0: no limit)…
    /// </summary>
    public double KeepGb { get; set; } = 30;
    /// <summary>…or are older than this many days (0: no limit)…</summary>
    public double KeepDays { get; set; } = 7;
    /// <summary>…and more while the disk has less than this many GB free (0: not by that).</summary>
    public double MinFreeGb { get; set; } = 15;
    /// <summary>Where OBS saves the clips. Empty: Videos\TT Replays.</summary>
    public string Folder { get; set; } = "";
    public string Format { get; set; } = "mp4";
    public string Scene { get; set; } = "TT Replay";
    public string ClipSource { get; set; } = "TT Replay Clip";
    public string TagSource { get; set; } = "TT Replay Tag";
    public string FilterName { get; set; } = "TT Replay";

    /// <summary>Keys for the replay controls (JavaScript key names, e.g. "Space", "ArrowLeft", "KeyJ"). Change them here or in the Caster tab.</summary>
    public Dictionary<string, string> Hotkeys { get; set; } = DefaultHotkeys();

    public static Dictionary<string, string> DefaultHotkeys() => new()
    {
        ["playPause"] = "Space",
        ["back"] = "ArrowLeft",
        ["forward"] = "ArrowRight",
        ["frameBack"] = "Comma",
        ["frameForward"] = "Period",
        ["restart"] = "KeyR",
        ["zoomIn"] = "Equal",
        ["zoomOut"] = "Minus",
        ["panLeft"] = "KeyA",
        ["panRight"] = "KeyD",
        ["panUp"] = "KeyW",
        ["panDown"] = "KeyS",
        ["follow"] = "KeyF",
        ["live"] = "KeyL",
        // The other angle: the player camera, or the whole map.
        ["angle"] = "KeyP",
        // Spectator view of the lobby on stream (slot 1).
        ["specLit"] = "KeyM",
        ["specVision"] = "KeyV",
        ["specEye"] = "KeyE",
        // Layouts.
        ["grid"] = "KeyG",
        ["intermission"] = "KeyI",
        // Graphics.
        ["alertsPause"] = "KeyB",
        ["playerCard"] = "KeyC",
        ["voiceMute"] = "KeyU",
    };
}

/// <summary>One moment of a lobby's screen: each player's position on it (0–1, from the top left).</summary>
public sealed class TrackSample
{
    public DateTime At { get; set; }
    public Dictionary<int, (double X, double Y, bool Vent)> P { get; set; } = new();
}

/// <summary>
/// Every lobby's recent screen positions, on the caster's clock. The host's clock may differ,
/// so each lobby's offset is learned from when its messages arrive (the quickest arrival wins).
/// </summary>
public sealed class Tracks
{
    private static readonly TimeSpan Keep = TimeSpan.FromSeconds(90);
    private readonly object _lock = new();
    private readonly Dictionary<string, (List<TrackSample> Samples, Queue<double> Offsets)> _lobbies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A lobby's samples and clock offsets (called under the lock).</summary>
    private (List<TrackSample> Samples, Queue<double> Offsets) Of(string lobby)
    {
        if (!_lobbies.TryGetValue(lobby, out var l)) _lobbies[lobby] = l = (new(), new());
        return l;
    }

    public void Forget(Func<string, bool> which)
    {
        lock (_lock) foreach (var k in _lobbies.Keys.Where(which).ToList()) _lobbies.Remove(k);
    }

    /// <summary>Notes when a message from a lobby, stamped <paramref name="hostMs"/>, arrived.</summary>
    public void Arrived(string lobby, long hostMs, DateTime now)
    {
        if (hostMs <= 0) return;
        lock (_lock)
        {
            var q = Of(lobby).Offsets;
            q.Enqueue((now - DateTimeOffset.FromUnixTimeMilliseconds(hostMs).UtcDateTime).TotalMilliseconds);
            while (q.Count > 60) q.Dequeue();
        }
    }

    /// <summary>A host time on the caster's clock.</summary>
    public DateTime ToCaster(string lobby, long hostMs)
    {
        lock (_lock) return DateTimeOffset.FromUnixTimeMilliseconds(hostMs).UtcDateTime.AddMilliseconds(Of(lobby).Offsets.DefaultIfEmpty().Min());
    }

    /// <summary>A lobby's "track" message.</summary>
    public void Add(string lobby, JsonElement msg, DateTime now)
    {
        if (!msg.TryGetProperty("samples", out var samples) || samples.ValueKind != JsonValueKind.Array) return;
        var list = new List<TrackSample>();
        foreach (var s in samples.EnumerateArray())
        {
            if (!s.TryGetProperty("t", out var t) || !s.TryGetProperty("p", out var p)) continue;
            var sample = new TrackSample { At = ToCaster(lobby, t.GetInt64()) };
            foreach (var e in p.EnumerateArray())
                if (e.GetArrayLength() >= 3)
                    sample.P[e[0].GetInt32()] = (e[1].GetInt32() / 1000.0, e[2].GetInt32() / 1000.0, e.GetArrayLength() > 3 && e[3].GetInt32() == 1);
            list.Add(sample);
        }
        lock (_lock)
        {
            var all = Of(lobby).Samples;
            all.AddRange(list);
            all.Sort((a, b) => a.At.CompareTo(b.At));
            all.RemoveAll(x => now - x.At > Keep);
        }
    }

    public List<TrackSample> Between(string lobby, DateTime from, DateTime to)
    {
        lock (_lock) return Of(lobby).Samples.Where(x => x.At >= from && x.At <= to).ToList();
    }
}

/// <summary>What a clip is about and where its file is: all a montage's archive keeps of it, enough to build the montage again.</summary>
public class ArchivedClip
{
    public string Id { get; set; } = "";
    public string Lobby { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>The play it's of (kill, eject, gameEnd, meeting, witnessedKill…), the game and round.</summary>
    public string Rule { get; set; } = "";
    public string? Game { get; set; }
    public int Round { get; set; }
    /// <summary>When the play happened (caster's clock).</summary>
    public DateTime EventAt { get; set; }
    /// <summary>When OBS saved the clip: its last frame is about now.</summary>
    public DateTime? SavedAt { get; set; }
    public string? File { get; set; }
    /// <summary>The clip's length once OBS has loaded it.</summary>
    public double? Duration { get; set; }
    public double Pre { get; set; }
    public double Post { get; set; }
    /// <summary>The key player (the card shows them): killer, reporter, caller, ejected.</summary>
    public string? KeyPlayer { get; set; }
    public int? KeyPlayerId { get; set; }

    public ArchivedClip() { }
    public ArchivedClip(ArchivedClip c)
    {
        Id = c.Id; Lobby = c.Lobby; Title = c.Title; Rule = c.Rule; Game = c.Game; Round = c.Round;
        EventAt = c.EventAt; SavedAt = c.SavedAt; File = c.File; Duration = c.Duration; Pre = c.Pre; Post = c.Post;
        KeyPlayer = c.KeyPlayer; KeyPlayerId = c.KeyPlayerId;
    }
}

/// <summary>A saved replay clip (or a montage's video, while it plays) and what it's about.</summary>
public sealed class Clip : ArchivedClip
{
    public Clip() { }
    /// <summary>An archived montage's clip, to cut again.</summary>
    public Clip(ArchivedClip c) : base(c) => State = "ready";

    public string? Room { get; set; }
    /// <summary>A still for the Moments library, and whether a custom montage has used it.</summary>
    public string? Thumbnail { get; set; }
    public bool Used { get; set; }
    public string? CardId { get; set; }
    /// <summary>When it first played as a replay (Best replay passes it over after that), or null.</summary>
    public DateTime? PlayedAt { get; set; }
    /// <summary>Who the crop keeps in frame (killer and victim; or whoever the play is about).</summary>
    public List<int> Focus { get; set; } = new();
    /// <summary>Fixed points to keep in frame from a time on (the body, where the kill was).</summary>
    public List<(DateTime From, double X, double Y)> Marks { get; set; } = new();
    public List<TrackSample> Samples { get; set; } = new();
    /// <summary>"saving", "ready", or "failed".</summary>
    public string State { get; set; } = "saving";
    public string? Problem { get; set; }
    /// <summary>
    /// The other angle: the lobby's player camera at the same moment (saved with the wide clip
    /// when the camera was on), and who it was following. File, Duration and SavedAt are always
    /// the angle on screen; switching swaps them with these.
    /// </summary>
    public string? CamFile { get; set; }
    public double? CamDuration { get; set; }
    public DateTime? CamSavedAt { get; set; }
    public int? CamPlayerId { get; set; }
    /// <summary>"wide" (the host's whole-map screen, cropped to the play) or "cam" (the player camera, full frame).</summary>
    public string Angle { get; set; } = "wide";
    /// <summary>A montage's sponsor, and its moments (for their player cards).</summary>
    public string? Sponsor { get; set; }
    public List<MontageMoment> Moments { get; set; } = new();

    /// <summary>Puts the other angle on (there has to be one): swaps the files, lengths and save times.</summary>
    public void SwapAngle()
    {
        (File, CamFile) = (CamFile, File);
        (Duration, CamDuration) = (CamDuration, Duration);
        (SavedAt, CamSavedAt) = (CamSavedAt, SavedAt);
        Angle = Angle == "cam" ? "wide" : "cam";
    }

    /// <summary>A moment of the clip (seconds from its start) on the caster's clock.</summary>
    public DateTime TimeAt(double clipSeconds, int videoDelayMs) =>
        (SavedAt ?? EventAt).AddSeconds(-(Duration ?? 0) + clipSeconds).AddMilliseconds(-videoDelayMs);

    /// <summary>Where the play is in the clip (its length known), in seconds.</summary>
    public double PlayAt(int videoDelayMs) => Duration!.Value - ((SavedAt ?? EventAt) - EventAt).TotalSeconds - videoDelayMs / 1000.0;

    /// <summary>Where in the clip the replay starts (Pre seconds before the play), in seconds.</summary>
    public double StartAt(int videoDelayMs) =>
        Duration is { } length && SavedAt != null ? Math.Max(0, Math.Min(length, PlayAt(videoDelayMs) - Pre)) : 0;
}

/// <summary>Where the replay crop looks at one moment: centre (0–1 of the screen) and zoom (1 = whole screen).</summary>
public readonly record struct View(double X, double Y, double Zoom)
{
    public static readonly View Whole = new(0.5, 0.5, 1);
}

public static class Framing
{
    /// <summary>
    /// The tightest view (up to <paramref name="maxZoom"/>) that keeps every point in frame with
    /// <paramref name="margin"/> around them, kept inside the screen.
    /// </summary>
    public static View Fit(IReadOnlyCollection<(double X, double Y)> points, double maxZoom, double margin)
    {
        if (points.Count == 0) return View.Whole;
        double minX = points.Min(p => p.X) - margin, maxX = points.Max(p => p.X) + margin;
        double minY = points.Min(p => p.Y) - margin, maxY = points.Max(p => p.Y) + margin;
        double need = Math.Max(maxX - minX, maxY - minY);
        return Clamp(new View((minX + maxX) / 2, (minY + maxY) / 2, Math.Min(maxZoom, 1 / Math.Max(need, 1e-6))));
    }

    /// <summary>Keeps the view on the screen (no black edges).</summary>
    private static View Clamp(View v)
    {
        double z = Math.Max(1, v.Zoom), half = 0.5 / z;
        return new View(Math.Clamp(v.X, half, 1 - half), Math.Clamp(v.Y, half, 1 - half), z);
    }

    /// <summary>Where the focus players are around <paramref name="at"/> (averaged over a short window so the crop doesn't shake).</summary>
    public static List<(double X, double Y)> PointsAt(Clip clip, DateTime at)
    {
        double Away(TrackSample s) => Math.Abs((s.At - at).TotalSeconds);
        var near = clip.Samples.Where(s => Away(s) <= 0.4).ToList();
        if (near.Count == 0 && clip.Samples.MinBy(Away) is { } closest && Away(closest) <= 2) near.Add(closest);
        var points = new List<(double X, double Y)>();
        foreach (int id in clip.Focus)
        {
            var seen = near.Where(s => s.P.ContainsKey(id) && !s.P[id].Vent).Select(s => s.P[id]).ToList();
            if (seen.Count == 0) continue;
            double x = seen.Average(p => p.X), y = seen.Average(p => p.Y);
            // Far off screen means they're not in this shot: don't chase them.
            if (x > -0.25 && x < 1.25 && y > -0.25 && y < 1.25) points.Add((x, y));
        }
        points.AddRange(clip.Marks.Where(m => at >= m.From).Select(m => (m.X, m.Y)));
        return points.Select(p => (Math.Clamp(p.X, 0, 1), Math.Clamp(p.Y, 0, 1))).ToList();
    }

    /// <summary>
    /// The replay's view at a moment: the crop that keeps the focus players in frame, eased in
    /// from the wide shot over the push-in, with any manual zoom and pan on top.
    /// </summary>
    public static View At(Clip clip, ReplaySettings s, double clipSeconds, double playedSeconds, double zoomBy = 1, double panX = 0, double panY = 0)
    {
        var target = Fit(PointsAt(clip, clip.TimeAt(clipSeconds, s.VideoDelayMs)), s.MaxZoom, s.Margin);
        double t = s.PushInSeconds <= 0 ? 1 : Math.Clamp(playedSeconds / s.PushInSeconds, 0, 1);
        double k = t * t * (3 - 2 * t);        // slow in, slow out
        double zoom = 1 + (target.Zoom - 1) * k;
        double x = 0.5 + (target.X - 0.5) * k, y = 0.5 + (target.Y - 0.5) * k;
        return Clamp(new View(x + panX, y + panY, Math.Min(Math.Max(s.MaxZoom, 1) * 2, zoom * zoomBy)));
    }

    /// <summary>The media source's place on the canvas for a view: scaled up, with the view's centre in the middle.</summary>
    public static (double X, double Y, double W, double H) Place(View v, double canvasW, double canvasH)
    {
        double w = canvasW * v.Zoom, h = canvasH * v.Zoom;
        return (canvasW / 2 - v.X * w, canvasH / 2 - v.Y * h, w, h);
    }
}
