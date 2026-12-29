using System.Diagnostics;

namespace TournamentTracker.App.Broadcast;

/// <summary>
/// The Watch page's pictures: one small JPEG of each lobby, taken from OBS a few times a second in one loop
/// shared by everyone, so however many people watch, the hosts upload nothing more and OBS is asked once per
/// lobby per round, one request at a time. Only while someone is watching (and OBS is connected).
/// </summary>
public sealed class WatchCapture : IDisposable
{
    public const int MaxFps = 5;
    public const int MaxShotsPerSecond = 30;
    public const int MaxLobbies = 16;
    public const int MaxJpegBytes = 400_000;
    /// <summary>A picture older than this isn't shown (the page says "No picture").</summary>
    public static TimeSpan FreshFor { get; set; } = TimeSpan.FromSeconds(4);
    /// <summary>How often the loop looks again while nobody is watching.</summary>
    internal static TimeSpan IdleCheck { get; set; } = TimeSpan.FromMilliseconds(300);

    private readonly Func<bool> _watching;
    private readonly Func<IReadOnlyList<string>> _lobbies;
    private readonly Func<string, int, Task<byte[]?>> _shot;
    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private readonly Dictionary<string, (byte[] Jpg, DateTime At)> _frames = new Dictionary<string, (byte[], DateTime)>(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();

    /// <summary>Pictures taken so far (for tests and the log).</summary>
    public long Shots { get; private set; }
    public bool Running { get; private set; }

    /// <param name="watching">Pictures are worth taking.</param>
    /// <param name="shot">A lobby's picture at a width (null: none).</param>
    /// <param name="run">Start the loop (false for tests, which step it themselves).</param>
    public WatchCapture(Func<bool> watching, Func<IReadOnlyList<string>> lobbies, Func<string, int, Task<byte[]?>> shot, bool run = true, Func<DateTime>? clock = null)
    {
        _watching = watching;
        _lobbies = lobbies;
        _shot = shot;
        _clock = clock ?? (() => DateTime.UtcNow);
        if (run) _ = Task.Run(LoopAsync);
    }

    /// <summary>Pictures a second per lobby for this many lobbies (fewer when there are many).</summary>
    public static int FpsFor(int lobbies) => lobbies <= 0 ? MaxFps : Math.Clamp(MaxShotsPerSecond / lobbies, 1, MaxFps);

    /// <summary>How wide each picture is for this many lobbies (smaller when the grid has more).</summary>
    public static int WidthFor(int lobbies) => lobbies <= 1 ? 960 : lobbies <= 4 ? 640 : lobbies <= 9 ? 480 : 400;

    /// <summary>The pictures a second the page should ask for now.</summary>
    public int Fps => FpsFor(Lobbies().Count);

    public byte[]? Latest(string lobby)
    {
        var now = _clock();
        lock (_lock) return _frames.TryGetValue(lobby, out var f) && now - f.At < FreshFor ? f.Jpg : null;
    }

    public HashSet<string> Fresh()
    {
        var now = _clock();
        lock (_lock) return new HashSet<string>(_frames.Where(kv => now - kv.Value.At < FreshFor).Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase);
    }

    private List<string> Lobbies()
    {
        try { return _lobbies().Take(MaxLobbies).ToList(); } catch (Exception) { return new List<string>(); }
    }

    /// <summary>One round: a picture of each lobby (while someone is watching), and how long to wait before the next.</summary>
    internal async Task<TimeSpan> StepAsync()
    {
        try { Running = _watching(); } catch (Exception) { Running = false; }
        if (!Running) return IdleCheck;
        var lobbies = Lobbies();
        if (lobbies.Count == 0) return IdleCheck;
        var timer = Stopwatch.StartNew();
        int width = WidthFor(lobbies.Count);
        foreach (var lobby in lobbies)
        {
            byte[]? jpg = null;
            try { jpg = await _shot(lobby, width).ConfigureAwait(false); } catch (Exception) { }
            Shots++;
            if (jpg is not { Length: > 0 and <= MaxJpegBytes }) continue;
            lock (_lock) _frames[lobby] = (jpg, _clock());
        }
        lock (_lock) foreach (var k in _frames.Keys.Where(k => !lobbies.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList()) _frames.Remove(k);
        var left = TimeSpan.FromSeconds(1.0 / FpsFor(lobbies.Count)) - timer.Elapsed;
        return left > TimeSpan.FromMilliseconds(20) ? left : TimeSpan.FromMilliseconds(20);
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TimeSpan wait;
            try { wait = await StepAsync().ConfigureAwait(false); } catch (Exception) { wait = IdleCheck; }
            try { await Task.Delay(wait, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_lock) _frames.Clear();
    }
}

public sealed partial class ObsDirector
{
    /// <summary>A lobby's picture as OBS has it (its TT Lobby source), as a small JPEG; null when there's none.</summary>
    public async Task<byte[]?> LobbyShotAsync(string lobby, int width)
    {
        if (_obs is not { Connected: true } obs) return null;
        try
        {
            if (!Settings.Sources.TryGetValue(lobby, out var source) || source.Length == 0) return null;
            var r = await obs.RequestAsync("GetSourceScreenshot", new { sourceName = source, imageFormat = "jpg", imageWidth = Math.Clamp(width, 64, 1280), imageCompressionQuality = 55 }, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            string data = r.Str("imageData") ?? "";
            return Convert.FromBase64String(data.Substring(data.IndexOf(',') + 1));
        }
        catch (Exception) { return null; }
    }
}
