using System.Globalization;
using TournamentTracker.Stats;

namespace TournamentTracker.App.Broadcast;

/// <summary>A standings row for the caster: rank, real name, points.</summary>
public sealed class TableRow
{
    public int Rank { get; init; }
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public int Color { get; init; }
    /// <summary>Points in this table's scope (the round, or the tournament); what it's ranked by.</summary>
    public double Points { get; init; }
    public int Games { get; init; }
    public int Wins { get; init; }
    public bool Advancing { get; init; }
}

/// <summary>A lobby's table after a game, with where each player was before it (as the graphics page gets it).</summary>
public sealed record TableChange(string Lobby, int Round, object Rows);

/// <summary>A board on the stats ticker.</summary>
public sealed record Leaderboard(string Title, string Unit, List<(string Name, int Color, string Value)> Rows);

/// <summary>
/// Standings for the broadcast, from the tournament's own scoring: the scored game records
/// (shared results, read by the organiser view) through <see cref="Stats.Standings"/> — the
/// same tables the Points page and Discord show. Nothing is scored here. Also works out
/// "points on the line" (each ending's points, scored by the referee's mod with the same point
/// sheet, added to the lobby's table) and the standings change after each game.
/// </summary>
public sealed class Tables
{
    private readonly Func<IReadOnlyList<GameRecord>> _games;
    private readonly Roster _roster;
    private readonly Func<int> _advance, _perRound;
    private readonly object _lock = new();
    private readonly Dictionary<string, (int Count, Dictionary<string, int> Ranks)> _seen = new();

    /// <summary>The latest change after a game (shown for a while on stream).</summary>
    public TableChange? Change { get; private set; }

    public Tables(Func<IReadOnlyList<GameRecord>> games, Roster roster, Func<int> advance, Func<int> perRound)
    {
        _games = games;
        _roster = roster;
        _advance = advance;
        _perRound = perRound;
    }

    public IReadOnlyList<GameRecord> Games => _games();

    // ---- Worked out once per set of games ------------------------------------------------------
    // The overlay asks for the standings 4 times a second and the Live desk on every poll; each was
    // a full scoring of every game. They are kept until the games behind them change (another
    // game counted, an edit, a game held back or let in), the roster changes, or the cut does.
    private readonly object _memoLock = new();
    // The games the kept answers came from (a copy of the list: the one handed in may be changed in place).
    private GameRecord[]? _memoGames;
    private (int Advance, int PerRound, int Roster) _memoKey;
    private readonly Dictionary<string, object> _memo = new(StringComparer.Ordinal);

    /// <summary>Goes up each time the games, the roster or the cut changed (what's worked out from them is new).</summary>
    public int Version { get; private set; }

    private T Memo<T>(string key, Func<IReadOnlyList<GameRecord>, T> make) where T : notnull
    {
        var games = Games;
        var stamp = (_advance(), _perRound(), _roster.Version);
        lock (_memoLock)
        {
            if (_memoGames == null || stamp != _memoKey || !SameGames(games, _memoGames))
            {
                _memo.Clear();
                _memoGames = games.ToArray();
                _memoKey = stamp;
                Version++;
            }
            if (_memo.TryGetValue(key, out var hit)) return (T)hit;
        }
        var made = make(games);
        lock (_memoLock) if (stamp == _memoKey && _memoGames != null && SameGames(games, _memoGames)) _memo[key] = made;
        return made;
    }

    /// <summary>The same games, record for record (the organiser's records are new objects whenever they're read again).</summary>
    private static bool SameGames(IReadOnlyList<GameRecord> a, GameRecord[] b) => a.Count == b.Length && a.SequenceEqual(b, ReferenceEqualityComparer.Instance);

    /// <summary>The round being played (the latest with games).</summary>
    public int CurrentRound => Memo("current", games => games.Where(g => g.Counted).Select(g => g.Round).DefaultIfEmpty(0).Max());

    /// <summary>A player's roster name (by the Discord ID their games have, too), else the game's.</summary>
    private string NameOf(PlayerTotals p)
    {
        var discords = Memo("discord", games => games.SelectMany(g => g.Players).Where(x => !string.IsNullOrEmpty(x.DiscordId)).DistinctBy(x => x.Key).ToDictionary(x => x.Key, x => x.DiscordId!));
        return _roster.Match(p.Key, discords.GetValueOrDefault(p.Key), p.Name).Entry?.Name ?? p.Name;
    }

    private List<TableRow> Rows(IEnumerable<StandingRow> rows) => rows.Select((r, i) => new TableRow
    {
        Rank = i + 1, Key = r.Stats.Key, Name = NameOf(r.Stats), Color = r.Stats.LastColorId,
        Points = Math.Round(r.Stats.Points, 2), Games = r.Stats.Games, Wins = r.Stats.Wins, Advancing = r.Advancing,
    }).ToList();

    /// <summary>The whole round, every lobby.</summary>
    public List<TableRow> Round(int round) => Memo("round|" + round, games => Rows(Standings.Round(games, round, _advance(), _perRound())));

    /// <summary>One lobby's table for the round (who moves on is decided per lobby).</summary>
    public List<TableRow> Lobby(string lobby, int round) => Memo("lobby|" + lobby.ToLowerInvariant() + "|" + round, games => Rows(Standings.Lobby(games, lobby, round, _advance(), _perRound())));

    /// <summary>Every counted game of the tournament.</summary>
    public List<TableRow> Overall() => Memo("overall", games => Rows(Totals(games).Select(t => new StandingRow { Stats = t })));

    private static IEnumerable<PlayerTotals> Totals(IReadOnlyList<GameRecord> games) => Standings.Build(games.Where(g => g.Counted), "").Leaderboard();

    /// <summary>
    /// A lobby's table for its own round. Lobbies can be in different rounds (a big tournament starts
    /// round 2 in one lobby while another finishes round 1), so each keeps its own; before the new
    /// round's first game, the last round's final table stays up.
    /// </summary>
    public (int Round, List<TableRow> Rows) LobbyTable(string lobby, int round)
    {
        for (int r = round; r >= 1; r--)
        {
            var rows = Lobby(lobby, r);
            if (rows.Count > 0) return (r, rows);
            if (r == round && Standings.GamesPlayed(Games, lobby, r) > 0) return (r, rows);
        }
        return (round, new List<TableRow>());
    }

    /// <summary>
    /// Leader boards for the stats ticker: the top ten in each, over the tournament's counted games
    /// (vote % needs 3 votes, impostor win % 2 impostor games).
    /// </summary>
    public List<Leaderboard> Leaders() => Memo("leaders", games =>
    {
        var all = Totals(games).ToList();
        string Pct(double v) => Math.Round(v * 100).ToString(CultureInfo.InvariantCulture) + "%";
        double ImpostorRate(PlayerTotals p) => (double)p.ImpostorWins / p.ImpostorGames;
        Leaderboard Board(string title, string unit, Func<PlayerTotals, bool> counts, Func<PlayerTotals, double> by, Func<PlayerTotals, double> then, Func<PlayerTotals, string> value) =>
            new(title, unit, all.Where(counts).OrderByDescending(by).ThenByDescending(then).Take(10).Select(p => (NameOf(p), p.LastColorId, value(p))).ToList());
        return new[]
        {
            Board("Tournament points", "pts", _ => true, p => p.Points, _ => 0, p => p.Points.ToString("0.##", CultureInfo.InvariantCulture)),
            Board("Sharpest voters", "right", p => p.CorrectVotes + p.IncorrectVotes >= 3, p => p.VoteAccuracy, p => p.CorrectVotes, p => Pct(p.VoteAccuracy)),
            Board("Most kills", "kills", p => p.Kills > 0, p => p.Kills, p => -p.Games, p => p.Kills.ToString()),
            Board("Impostor win %", "", p => p.ImpostorGames >= 2, ImpostorRate, p => p.ImpostorWins, p => Pct(ImpostorRate(p))),
            Board("Task machines", "tasks", p => p.TasksCompleted > 0, p => p.TasksCompleted, _ => 0, p => p.TasksCompleted.ToString()),
            Board("Survivors", "games", p => p.Survived > 0, p => p.Survived, p => -p.Games, p => p.Survived + "/" + p.Games),
        }.Where(b => b.Rows.Count >= 3).ToList();
    });

    /// <summary>
    /// "If impostors win: Jake moves to 1st": each ending's points (from the referee's mod) added
    /// to the lobby's table, and who that moves, compared with now.
    /// </summary>
    public List<object> OnTheLine(string lobby, int round, JsonElement? ifEnded, int taskPct, IDictionary<string, (string Name, int Color)> live)
    {
        var lines = new List<object>();
        if (ifEnded is not { ValueKind: JsonValueKind.Object } outcomes) return lines;
        var now = Lobby(lobby, round);
        int cut = _advance();
        // A crew win by tasks is the likely one once the bar is well along.
        var endings = new[] { ("impostors", "If impostors win"), (taskPct >= 70 ? "crewTasks" : "crewVote", "If crewmates win") };
        foreach (var (name, title) in endings)
        {
            if (outcomes.Obj(name) is not { } points) continue;
            var totals = now.ToDictionary(r => r.Key, r => r.Points);
            foreach (var p in points.EnumerateObject()) totals[p.Name] = totals.GetValueOrDefault(p.Name) + p.Value.GetDouble();
            var moves = new List<string>();
            int rank = 0;
            foreach (var (key, _) in totals.OrderByDescending(kv => kv.Value))
            {
                rank++;
                if (!live.TryGetValue(key, out var who)) continue;
                int was = now.FirstOrDefault(r => r.Key == key)?.Rank ?? now.Count + 1;
                string tag = NameTag.Make(who.Color, who.Name);
                if (rank == 1 && was != 1) moves.Add($"{tag} moves to 1st");
                else if (cut > 0 && rank <= cut && was > cut) moves.Add($"{tag} moves into the top {cut}");
                else if (cut > 0 && rank > cut && was <= cut) moves.Add($"{tag} drops below the cut");
            }
            lines.Add(new { ending = name, title, moves = moves.Take(3).ToList() });
        }
        return lines;
    }

    /// <summary>Drops what was noted about these lobbies (the simulator's, when it stops).</summary>
    public void Forget(Func<string, bool> which)
    {
        lock (_lock)
        {
            _seen.RemoveKeys(k => which(k.Split('|')[0]));
            if (Change != null && which(Change.Lobby)) Change = null;
        }
    }

    /// <summary>Checks each lobby's table for a new game; when there is one, notes who went up and down.</summary>
    public void Update(IEnumerable<string> lobbies)
    {
        int round = CurrentRound;
        foreach (var lobby in lobbies)
        {
            int count = Standings.GamesPlayed(Games, lobby, round);
            var table = Lobby(lobby, round);
            lock (_lock)
            {
                string key = lobby + "|" + round;
                if (_seen.TryGetValue(key, out var was) && was.Count < count)
                    Change = new(lobby, round, table.Select(r => new { r.Rank, r.Name, r.Color, r.Points, r.Advancing, Was = was.Ranks.TryGetValue(r.Key, out var w) ? w : (int?)null }).ToList());
                _seen[key] = (count, table.ToDictionary(r => r.Key, r => r.Rank));
            }
        }
    }
}
