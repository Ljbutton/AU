namespace TournamentTracker.App.Broadcast;

/// <summary>One line of a lobby's event feed on the Watch page: when, what kind, and in words (with name tags).</summary>
public sealed class LobbyEvent
{
    public DateTime At { get; set; }
    /// <summary>"kill", "body", "meeting", "votes", "eject", "sabotage", "start", "end".</summary>
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>
/// Each lobby's recent events in words for the Watch page's feed: kills (who and where), bodies
/// reported, emergency meetings, the votes, ejections, sabotages, and the game starting and ending.
/// Fed with the same live events the desk's cards come from (stale ones never reach it). The last
/// <see cref="Keep"/> per lobby, at most <see cref="MaxLobbies"/> lobbies. Names as the desk shows
/// them (the roster's), and impostors are named: the Watch page is behind its code.
/// </summary>
public sealed class LobbyEvents
{
    public const int Keep = 30;
    public const int MaxLobbies = 64;
    private readonly object _lock = new();
    private readonly Func<DateTime> _clock;
    private readonly LobbyBoard _board;
    private readonly Dictionary<string, List<LobbyEvent>> _lobbies = new(StringComparer.OrdinalIgnoreCase);

    public LobbyEvents(Func<DateTime> clock, LobbyBoard board)
    {
        _clock = clock;
        _board = board;
    }

    /// <summary>A lobby's event, as the lobby sent it.</summary>
    public void Add(string lobby, JsonElement m)
    {
        if (_board.Lobby(lobby) is not { } live) return;
        var now = _clock();
        var lines = Lines(live, m).ToList();
        if (lines.Count == 0) return;
        lock (_lock)
        {
            if (!_lobbies.TryGetValue(lobby, out var list))
            {
                if (_lobbies.Count >= MaxLobbies) _lobbies.Remove(_lobbies.OrderBy(kv => kv.Value.LastOrDefault()?.At ?? default).First().Key);
                _lobbies[lobby] = list = new();
            }
            foreach (var (kind, text) in lines) list.Add(new LobbyEvent { At = now, Kind = kind, Text = text });
            if (list.Count > Keep) list.RemoveRange(0, list.Count - Keep);
        }
    }

    /// <summary>A lobby's last <paramref name="count"/> events, newest first.</summary>
    public List<LobbyEvent> Recent(string lobby, int count = 8)
    {
        lock (_lock) return (_lobbies.GetValueOrDefault(lobby) ?? new()).AsEnumerable().Reverse().Take(count).ToList();
    }

    public void Forget(Func<string, bool> which)
    {
        lock (_lock) _lobbies.RemoveKeys(which);
    }

    private IEnumerable<(string Kind, string Text)> Lines(LobbyLive l, JsonElement m)
    {
        string? Who(string prop) => _board.Tag(l, m, prop);
        switch (m.Str("kind"))
        {
            case "kill":
                yield return ("kill", EventWords.Kill(m, Who));
                break;
            case "meeting":
                bool emergency = m.Flag("emergency") || m.Obj("body") == null;
                yield return (emergency ? "meeting" : "body", EventWords.Meeting(emergency, Who));
                break;
            case "eject":
                if (Votes(l, m) is { } votes) yield return ("votes", votes);
                yield return ("eject", Who("ejected") is { } who ? EventWords.Ejected(m, who) : m.Flag("tie") ? "Tied vote: nobody ejected" : "Vote skipped: nobody ejected");
                break;
            case "sabotage" when m.Str("state") == "start" && m.Str("system") is { } system:
                yield return ("sabotage", $"{system} sabotaged{(m.Num("timeLeft") is { } left ? $" ({Math.Ceiling(left):0} s)" : "")}");
                break;
            case "gameStart":
                yield return ("start", $"Game started{(m.Str("map") is { } map ? " on " + map : "")}");
                break;
            case "gameEnd":
                yield return ("end", EventWords.End(m));
                break;
        }
    }

    /// <summary>The meeting's votes in a line ("Votes: Ann 4, Bob 1, skipped 2"), or null when the lobby didn't send them.</summary>
    private string? Votes(LobbyLive l, JsonElement m)
    {
        string Voted(int id) => l.People.TryGetValue(id, out var p) ? NameTag.Make(p.Color, _board.DisplayName(l, id, p.Name)) : "someone";
        // A vote with no target is a skip (or none at all).
        var targets = m.Items("votes").Where(v => v.ValueKind == JsonValueKind.Object).Select(v => v.Int("target")).ToList();
        var parts = targets.Where(t => t != null).GroupBy(t => t!.Value).OrderByDescending(g => g.Count()).Select(g => $"{Voted(g.Key)} {g.Count()}").ToList();
        int skipped = targets.Count(t => t == null);
        if (skipped > 0) parts.Add($"skipped {skipped}");
        return parts.Count == 0 ? null : "Votes: " + string.Join(", ", parts);
    }
}
