namespace TournamentTracker.App.Broadcast;

/// <summary>
/// What OBS is sending out, like vMix's status bar: streaming and recording (with their time), the
/// stream's bitrate and dropped frames, OBS keeping up with rendering and encoding, and the disk
/// space left (replay clips, Source Record's buffers and the recording share it). Read every few
/// seconds, and at once when the stream or the recording starts or stops. Warnings say what's
/// wrong in plain words for the Live desk and the Stream Deck.
/// </summary>
public sealed partial class ObsDirector
{
    private sealed class Outputs
    {
        public bool Known, Streaming, Reconnecting, Recording, RecordPaused;
        public string? StreamTime, RecordTime;
        public double? Kbps, DroppedPct, Congestion, Cpu, Fps, DiskGb, RenderLagPct, EncoderLagPct;
    }

    private readonly object _outLock = new();
    private Outputs _out = new();
    private (long Bytes, DateTime At)? _lastBytes;
    private (long Skipped, long Total)? _lastDropped, _lastRender, _lastEncoder;
    private DateTime? _streamStoppedAt;
    /// <summary>Under this much free disk (GB) the desk warns; under a quarter of it, in red.</summary>
    private const double LowDiskGb = 20;

    /// <summary>The stream or the recording started or stopped (OBS's Outputs events): noted at once.</summary>
    private void OnOutputEvent(string type, JsonElement data)
    {
        bool active = data.Flag("outputActive");
        string state = data.Str("outputState") ?? "";
        lock (_outLock)
        {
            if (type == "StreamStateChanged")
            {
                if (active) _streamStoppedAt = null;
                else if (_out.Streaming && state.EndsWith("STOPPED", StringComparison.Ordinal)) _streamStoppedAt = DateTime.UtcNow;
                _out.Streaming = active;
                _out.Reconnecting = state.EndsWith("RECONNECTING", StringComparison.Ordinal);
            }
            else
            {
                _out.Recording = active;
                _out.RecordPaused = state.EndsWith("PAUSED", StringComparison.Ordinal);
            }
            _out.Known = true;
        }
        OutputChanged?.Invoke();
    }

    /// <summary>Streaming or recording started or stopped (the Stream Deck's state answers at once).</summary>
    public event Action? OutputChanged;

    /// <summary>Every few seconds (with the upkeep): the stream, the recording and OBS's own figures, in one request.</summary>
    internal async Task OutputsAsync()
    {
        var obs = _obs;
        if (obs == null) return;
        List<ObsResult> r;
        try { r = await obs.BatchAsync(new (string, object?)[] { ("GetStreamStatus", null), ("GetRecordStatus", null), ("GetStats", null) }).ConfigureAwait(false); }
        catch (Exception) { return; }
        var now = DateTime.UtcNow;
        JsonElement? Answer(int i) => i < r.Count && r[i].Ok ? r[i].Data : null;
        // "01:23:45" from OBS's "01:23:45.678".
        static string? Time(JsonElement e) => e.Str("outputTimecode")?.Split('.')[0];
        // A share of frames lost since the last look (not since the stream began, which hides a new problem).
        static double? Lost(ref (long Skipped, long Total)? last, JsonElement e, string of)
        {
            if (e.Num(of + "SkippedFrames") is not { } skipped || e.Num(of + "TotalFrames") is not { } total) return null;
            var was = last;
            last = ((long)skipped, (long)total);
            if (was is not { } w || total < w.Total) return null;
            long frames = (long)total - w.Total;
            return frames <= 0 ? 0 : Math.Round(100.0 * Math.Max(0, (long)skipped - w.Skipped) / frames, 2);
        }
        static double? Round(double? value) => value is { } v ? Math.Round(v, 1) : null;
        bool changed;
        lock (_outLock)
        {
            var was = _out;
            var o = new Outputs { Known = true };
            if (Answer(0) is { } stream)
            {
                o.Streaming = stream.Flag("outputActive");
                o.Reconnecting = stream.Flag("outputReconnecting");
                o.StreamTime = Time(stream);
                o.Congestion = Round(stream.Num("outputCongestion") * 100);
                if (stream.Num("outputBytes") is { } bytes && o.Streaming)
                {
                    if (_lastBytes is { } last && bytes >= last.Bytes && (now - last.At).TotalSeconds is > 0.5 and var seconds)
                        o.Kbps = Math.Round((bytes - last.Bytes) * 8 / 1000 / seconds);
                    _lastBytes = ((long)bytes, now);
                }
                else _lastBytes = null;
                if (o.Streaming) { o.DroppedPct = Lost(ref _lastDropped, stream, "output"); _streamStoppedAt = null; }
                else if (was.Streaming) _streamStoppedAt ??= now;
            }
            if (Answer(1) is { } record)
            {
                o.Recording = record.Flag("outputActive");
                o.RecordPaused = record.Flag("outputPaused");
                o.RecordTime = Time(record);
            }
            if (Answer(2) is { } stats)
            {
                o.Cpu = Round(stats.Num("cpuUsage"));
                o.Fps = Round(stats.Num("activeFps"));
                o.DiskGb = Round(stats.Num("availableDiskSpace") / 1024);
                o.RenderLagPct = Lost(ref _lastRender, stats, "render");
                o.EncoderLagPct = Lost(ref _lastEncoder, stats, "output");
            }
            changed = was.Streaming != o.Streaming || was.Recording != o.Recording || was.Reconnecting != o.Reconnecting;
            _out = o;
        }
        if (changed) OutputChanged?.Invoke();
    }

    /// <summary>What's wrong with what OBS is sending out: ("bad" or "warn", what to say). Empty when all is well.</summary>
    public List<(string Level, string Text)> OutputWarnings()
    {
        var list = new List<(string, string)>();
        if (!Connected) return list;
        lock (_outLock)
        {
            var o = _out;
            if (!o.Known) return list;
            if (o.Reconnecting) list.Add(("bad", "The stream is reconnecting: OBS lost its connection to the streaming service."));
            else if (_streamStoppedAt is { } stopped && DateTime.UtcNow - stopped < TimeSpan.FromMinutes(10)) list.Add(("bad", $"The stream stopped in OBS at {stopped.ToLocalTime():HH:mm}."));
            if (o.Streaming && !o.Recording) list.Add(("warn", "Streaming, but OBS isn't recording."));
            if (o.DroppedPct is > 1.0) list.Add(("warn", $"The stream is dropping frames ({o.DroppedPct:0.#}%): the upload can't keep up."));
            if (o.RenderLagPct is > 1.0) list.Add(("warn", $"OBS can't keep up drawing the picture ({o.RenderLagPct:0.#}% of frames missed): close other programs or lighten the scenes."));
            if (o.EncoderLagPct is > 1.0) list.Add(("warn", $"The encoder is overloaded ({o.EncoderLagPct:0.#}% of frames skipped): lower the stream's resolution or encoder preset."));
            if (o.DiskGb is { } gb && gb < LowDiskGb) list.Add((gb < LowDiskGb / 4 ? "bad" : "warn", $"Only {gb:0.#} GB free on OBS's disk: replays and the recording need room."));
        }
        return list;
    }

    public bool Streaming { get { lock (_outLock) return Connected && _out.Streaming; } }
    public bool Recording { get { lock (_outLock) return Connected && _out.Recording; } }

    /// <summary>For the Live desk and Setup: LIVE and REC with their time, bitrate, dropped frames, CPU and disk.</summary>
    public object OutputView()
    {
        var warnings = OutputWarnings().Select(w => new { w.Level, w.Text });
        lock (_outLock)
        {
            var o = _out;
            return new
            {
                Known = Connected && o.Known,
                Streaming = Connected && o.Streaming, o.Reconnecting, o.StreamTime, o.Kbps, o.DroppedPct, o.Congestion,
                Recording = Connected && o.Recording, o.RecordPaused, o.RecordTime,
                o.Cpu, o.Fps, o.DiskGb, o.RenderLagPct, o.EncoderLagPct,
                Warnings = warnings,
            };
        }
    }

    // ---- The program picture (a confidence monitor for the Live desk) ----------------------------

    private readonly SemaphoreSlim _shotOne = new(1, 1);
    private (byte[] Jpg, DateTime At)? _shot;
    /// <summary>How long a program picture is used again before OBS is asked for a new one.</summary>
    private static readonly TimeSpan ShotCache = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// What's on stream now as a small JPEG (OBS's own screenshot of the program scene, graphics,
    /// replays and swooshes included), or null when OBS isn't connected. One request at a time;
    /// pictures are reused for <see cref="ShotCache"/>, so however often the desk asks, OBS isn't
    /// asked more than about twice a second.
    /// </summary>
    public async Task<byte[]?> ProgramShotAsync(int width = 448)
    {
        if (_obs is not { Connected: true } obs) return null;
        await _shotOne.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_shot is { } last && DateTime.UtcNow - last.At < ShotCache) return last.Jpg;
            string scene = Scene ?? await obs.ProgramSceneAsync().ConfigureAwait(false);
            var jpg = await ShotAsync(obs, scene, Math.Clamp(width, 8, 1920), 60).ConfigureAwait(false);
            _shot = (jpg, DateTime.UtcNow);
            return jpg;
        }
        catch (Exception) { return _shot?.Jpg; }
        finally { _shotOne.Release(); }
    }

    /// <summary>A scene's or source's picture as a JPEG this wide.</summary>
    private static async Task<byte[]> ShotAsync(ObsClient obs, string source, int width, int quality, TimeSpan? timeout = null)
    {
        var r = await obs.RequestAsync("GetSourceScreenshot", new { sourceName = source, imageFormat = "jpg", imageWidth = width, imageCompressionQuality = quality }, timeout).ConfigureAwait(false);
        string data = r.Str("imageData") ?? "";
        return Convert.FromBase64String(data[(data.IndexOf(',') + 1)..]);     // after "data:image/jpg;base64,"
    }
}
