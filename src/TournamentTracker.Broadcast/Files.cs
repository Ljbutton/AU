namespace TournamentTracker.App.Broadcast;

/// <summary>
/// Red Alert's own files: its small JSON ones (settings, saved picks, the montage archive) read and written
/// whole (never half a file: see SafeFile), and clips gone.
/// </summary>
internal static class Files
{
    /// <summary>Where a file that couldn't be read is reported (red-alert.log, once the app's server is up).</summary>
    public static Action<string>? Warn { get; set; }

    /// <summary>
    /// The file's contents; null when there's no path, no file, or it can't be read. One that's there but
    /// broken is kept as name.corrupt-… first, so saving the defaults over it later loses nothing.
    /// </summary>
    public static T? ReadJson<T>(string? path, JsonSerializerOptions? options = null) where T : class
    {
        try { return path == null ? null : SafeFile.ReadOrRecover(path, text => JsonSerializer.Deserialize<T>(text, options), m => Warn?.Invoke(m)); }
        catch (Exception) { return null; }
    }

    /// <summary>Writes the file (its folder made first), whole or not at all. Throws when it can't.</summary>
    public static void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null) =>
        SafeFile.WriteAllText(path, JsonSerializer.Serialize(value, options));

    /// <summary>Writes the file when there's a path for it; nothing said when it can't be.</summary>
    public static void SaveJson<T>(string? path, T value, JsonSerializerOptions? options = null)
    {
        try { if (path != null) WriteJson(path, value, options); } catch (Exception) { }
    }

    /// <summary>A file gone, if it's there (nothing said when it can't be).</summary>
    public static void Delete(string? path)
    {
        try { if (path != null && File.Exists(path)) File.Delete(path); } catch (Exception) { }
    }
}

/// <summary>
/// A file people edit by hand (sponsors.json, roster.csv…): made when it's missing, and read again
/// only when it changes, looked at every 2 s at most (unless forced). A mistake in it keeps the last good contents.
/// </summary>
public class WatchedFile<T> where T : class, new()
{
    private readonly Action<WatchedFile<T>> _create;
    private readonly Func<string, T> _parse;
    private readonly string _kept;
    private DateTime _stamp, _nextCheck;
    private bool _broken;

    /// <summary>Null: no file, just the defaults.</summary>
    public string? Path { get; }
    /// <summary>What it says, as last read without a mistake (replaced whole, never changed by reading).</summary>
    public T Current { get; private set; } = new();
    /// <summary>Goes up each time what's read is in <see cref="Current"/>.</summary>
    public int Reads { get; private set; }
    /// <summary>Why it couldn't be read, for the desk; null when it's fine.</summary>
    public string? Problem { get; private set; }

    /// <param name="create">Makes the file when it's missing (an example, or the defaults).</param>
    /// <param name="kept">The end of <see cref="Problem"/>: what's used meanwhile.</param>
    public WatchedFile(string? path, Action<WatchedFile<T>> create, Func<string, T> parse, string kept = "; using the last good settings")
    {
        Path = path;
        _create = create;
        _parse = parse;
        _kept = kept;
        Refresh(force: true);
    }

    public T Refresh(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (Path == null || !force && now < _nextCheck) return Current;
        _nextCheck = now.AddSeconds(2);
        try
        {
            if (!File.Exists(Path)) _create(this);
            var stamp = File.GetLastWriteTimeUtc(Path);
            if (stamp == _stamp) return Current;
            // Read without blocking an editor saving it (tried again while it's busy); a read that fails is tried again next time.
            string text = SafeFile.ReadAllText(Path);
            _stamp = stamp;
            _broken = false;
            Current = _parse(text);
            Reads++;
            Problem = null;
        }
        catch (Exception e)
        {
            Problem = $"{System.IO.Path.GetFileName(Path)} couldn't be read ({e.Message}){_kept}.";
            // Read, but with a mistake in it: a copy is kept as name.corrupt-… before the app next writes over it.
            if (e is not IOException) _broken = true;
        }
        return Current;
    }

    /// <summary>Writes the file (its folder made first), whole or not at all. <paramref name="inUse"/>: what's written is what's in use already, so it isn't read back.</summary>
    public void Write(string text, Encoding? encoding = null, bool inUse = false)
    {
        if (Path == null) return;
        if (_broken) SafeFile.KeepCorrupt(Path);
        _broken = false;
        SafeFile.WriteAllText(Path, text, encoding ?? new UTF8Encoding(false));
        if (inUse) _stamp = File.GetLastWriteTimeUtc(Path);
    }
}
