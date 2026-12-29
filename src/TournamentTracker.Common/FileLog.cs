namespace TournamentTracker.App;

/// <summary>
/// A plain log file next to an app's settings (red-alert.log, the-button.log): one line per
/// message with the time. Kept small: when it passes 1 MB it starts again, or (with
/// <c>keepPrevious</c>, Red Alert's) moves to *.log.1 first (the one before that goes), so what
/// led up to a problem mid-event is still there to read.
/// </summary>
public sealed class FileLog : ILog
{
    public const long MaxBytes = 1_000_000;
    private readonly bool _keepPrevious;
    private readonly object _lock = new();

    /// <param name="folder">Where the app keeps its settings; null logs nowhere.</param>
    public FileLog(string? folder, string fileName, bool keepPrevious = false)
    {
        _keepPrevious = keepPrevious;
        if (string.IsNullOrEmpty(folder)) return;
        try { Directory.CreateDirectory(folder); FilePath = Path.Combine(folder, fileName); }
        catch (Exception) { }
    }

    public string? FilePath { get; }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        if (FilePath == null) return;
        lock (_lock)
        {
            try
            {
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > MaxBytes)
                {
                    if (_keepPrevious) File.Move(FilePath, FilePath + ".1", overwrite: true);
                    else file.Delete();
                }
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {message}{Environment.NewLine}");
            }
            catch (Exception) { }
        }
    }
}
