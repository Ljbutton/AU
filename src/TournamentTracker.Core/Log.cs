namespace TournamentTracker;

public interface ILog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message) { }
}

/// <summary>Forwards to three delegates, so the plugin can hand over BepInEx's logger.</summary>
public sealed class DelegateLog(Action<string> info, Action<string> warn, Action<string> error) : ILog
{
    public void Info(string message) => info(message);
    public void Warn(string message) => warn(message);
    public void Error(string message) => error(message);
}
