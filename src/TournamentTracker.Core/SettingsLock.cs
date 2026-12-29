namespace TournamentTracker;

/// <summary>
/// Keeps the host's lobby on the tournament's settings. Only in tournament or preliminary
/// mode with settings in the setup code; !lock off frees them until the game restarts
/// (for a casual game), and games still get checked when they start.
/// </summary>
public sealed partial class TournamentSession
{
    private bool _lockOn = true;
    /// <summary>The host has been told settings were put back (once until the next game, not on every join).</summary>
    private bool _lockNoticed;

    /// <summary>The settings to hold the lobby to right now, or null to leave the lobby alone.</summary>
    public LobbySettings? LockedSettings => _lockOn ? TournamentLobbySettings : null;

    /// <summary>The tournament's settings, locked or not (games are checked against them either way).</summary>
    public LobbySettings? TournamentLobbySettings => _settings.Mode != TrackerMode.Standard ? _settings.LobbySettings : null;

    /// <summary>The plugin put settings back; tells the host, in their own chat only, once until the next game.</summary>
    public void SettingsRestored(IReadOnlyList<string> changed)
    {
        if (changed.Count == 0 || _lockNoticed) return;
        _lockNoticed = true;
        Reply($"Settings are locked for {_settings.TournamentName}: put back {string.Join(", ", changed)}. " +
              $"For a casual game, {HowTo("the Settings lock switch")}.");
    }

    /// <summary>Compares the settings a game started with against the tournament's and flags the game if they differ.</summary>
    public void CheckSettings(LobbySettings actual)
    {
        _lockNoticed = false;
        if (TournamentLobbySettings is not { } want || Tracker.Current is not { } game) return;
        game.SettingsIssues = want.Differences(actual);
        if (game.SettingsIssues.Count == 0) return;
        string issues = string.Join(", ", game.SettingsIssues);
        Reply($"This game started with the wrong settings: {issues}. Its report will say so. If it shouldn't count, {HowTo("Void")}.");
        NoteForReferees($"Settings · {game.Name} started with {issues}.");
    }

    private void LockCommand(string[] args)
    {
        if (TournamentLobbySettings is not { } settings)
        {
            Reply("No tournament settings to lock: they come with a tournament or preliminary setup code.");
            return;
        }
        string arg = FirstWord(args);
        if (arg is "on" or "off") _lockOn = arg == "on";
        _lockNoticed = false;
        Reply(_lockOn
            ? $"Settings locked to the tournament's ({settings.Describe()}). Turn Settings lock off in The Button for a casual game."
            : $"Settings unlocked until you restart Among Us or turn Settings lock back on. Games still count for {_settings.TournamentName} while its setup code is in use (remove the code in The Button to stop).");
    }
}
