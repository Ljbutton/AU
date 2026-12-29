namespace TournamentTracker.App.Broadcast;

/// <summary>Finding a clip Source Record has just written, by its file (when it sends no event).</summary>
public static class ClipFiles
{
    /// <summary>
    /// The first file in <paramref name="folder"/> named <paramref name="prefix"/>… written after
    /// <paramref name="since"/> (UTC), once its size has stopped changing; null if none by <paramref name="timeout"/>.
    /// </summary>
    public static async Task<string?> WaitForNewAsync(string folder, string prefix, DateTime since, TimeSpan timeout, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + timeout;
        // File times can be a little behind the clock that stamped the request.
        var after = since.AddSeconds(-2);
        (string Path, long Size) seen = default;
        while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
        {
            try
            {
                var newest = Directory.Exists(folder)
                    ? new DirectoryInfo(folder).EnumerateFiles(prefix + "*")
                        .Where(f => f.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && f.LastWriteTimeUtc >= after)
                        .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()
                    : null;
                if (newest != null)
                {
                    newest.Refresh();
                    if (newest.Length > 0 && seen == (newest.FullName, newest.Length)) return newest.FullName;
                    seen = (newest.FullName, newest.Length);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            try { await Task.Delay(200, ct).ConfigureAwait(false); }
            catch (TaskCanceledException) { break; }
        }
        return null;
    }
}
