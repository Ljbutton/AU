namespace TournamentTracker.App;

/// <summary>
/// The caster's tally for this host's lobby, for Home: red "ON STREAM" while Red Alert has the lobby on
/// Program (and how: full screen, in the quad…), "NEXT" while it's in Preview, nothing otherwise. Red Alert
/// sends it over the send page's VDO.Ninja link (only this lobby's own state, nothing about other lobbies
/// or the players), when it changes and every few seconds; the send page hands it to The Button. Heard
/// nothing for <see cref="StaleSeconds"/> (the link dropped, the send page closed, an older Red Alert that
/// doesn't send it): Home shows nothing.
/// </summary>
public sealed class StreamTally
{
    /// <summary>No word from Red Alert for this long: the tally isn't shown.</summary>
    public const double StaleSeconds = 10;

    public const string Hint = "You're on stream: stay in the game window, no menus.";

    private readonly object _lock = new();
    private (string? State, string? View, DateTime At) _last;

    /// <summary>
    /// What Red Alert said: "pgm" (on stream), "pvw" (in Preview) or "none", and for "pgm" the view it's in
    /// (see <see cref="Words"/>). False (and nothing kept) for any other state.
    /// </summary>
    public bool Set(string? state, string? view, DateTime now)
    {
        if (state is not ("pgm" or "pvw" or "none")) return false;
        lock (_lock) _last = (state, view, now);
        return true;
    }

    /// <summary>Forgotten at once (sending switched off).</summary>
    public void Clear()
    {
        lock (_lock) _last = default;
    }

    /// <summary>For Home: the tally and what it says, or null when there's nothing to show (or it's stale).</summary>
    public object? View(DateTime now)
    {
        (string? State, string? View, DateTime At) last;
        lock (_lock) last = _last;
        if ((now - last.At).TotalSeconds > StaleSeconds) return null;
        return last.State switch
        {
            "pgm" => new { State = "pgm", Badge = "ON STREAM", Text = Words(last.View), Hint = (string?)Hint },
            "pvw" => new { State = "pvw", Badge = "NEXT", Text = "Next: the caster has your lobby in Preview.", Hint = (string?)null },
            _ => null,
        };
    }

    /// <summary>"On stream (full screen)", "On stream (in the quad)"…; plain "On stream" for a view this version doesn't know.</summary>
    public static string Words(string? view) => view switch
    {
        "full" => "On stream (full screen)",
        "2up" => "On stream (in the 2-up)",
        "4up" => "On stream (in the quad)",
        "grid" => "On stream (in the grid)",
        "cam" or "cams" => "On stream (player camera)",
        "break" => "On stream (sponsor break)",
        _ => "On stream",
    };
}
