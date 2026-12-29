namespace TournamentTracker.App.Broadcast;

/// <summary>
/// A sponsor break can't be interrupted: it runs its time with its sponsor on screen. A lobby picked
/// meanwhile (Take, a cut, a Stream Deck key, a player camera) goes into the break's picture; anything
/// that would replace the whole screen (a replay, a montage, BRB, intermission, starting soon, another
/// break) is refused. Only its time running out, End break and Panic end it.
/// </summary>
public sealed partial class CasterDesk
{
    /// <summary>"A sponsor break is on: 18 s left. End break first." while a break is on stream, else null.</summary>
    public string? BreakRefusal() => Break is { } b && OnAir.Layout == "break" ? $"A sponsor break is on: {SecondsTo(b.Until)} s left. End break first." : null;

    /// <summary>What a lobby switch says when it went into a sponsor break that carries on, else null.</summary>
    public string? BreakSaid(OnAir air) =>
        air.Layout == "break" && Break is { } b ? $"Sponsor break on ({SecondsTo(b.Until)} s left): {b.Lobby} is in the break's picture now." : null;

    /// <summary>
    /// While a sponsor break is on: <paramref name="lobby"/> (null or empty: the break's own) goes into the
    /// break's picture, and the break carries on with its sponsor, its time and its sponsor appearance.
    /// Null when no break is on (the switch goes ahead as usual).
    /// </summary>
    private OnAir? IntoBreak(string? lobby, string by, string? transition) => PutOn(() =>
    {
        if (_onAir.Layout != "break" || Break is not { } b) return null;
        if (string.IsNullOrEmpty(lobby)) lobby = b.Lobby;
        Break = (b.Sponsor, b.Until, lobby);
        return Air("break", lobby, by, transition);
    });

    /// <summary>The break over: its lobby (as it is now) full screen. Its time up, End break.</summary>
    private OnAir EndSponsorBreak(string by, string? transition = null) =>
        ShowLayout(Break?.Lobby ?? OnAir.Lobbies.FirstOrDefault() ?? "", "full", null, null, by, transition);

    /// <summary>
    /// Undo now would replace the whole screen of a sponsor break (what was on before it was intermission,
    /// say): the break's refusal, else null (Undo goes ahead; a lobby goes into the break's picture).
    /// </summary>
    public string? BackRefused()
    {
        OnAir? back;
        lock (_switchLock) back = _previous;
        return back is { HasPictures: false } ? BreakRefusal() : null;
    }
}
