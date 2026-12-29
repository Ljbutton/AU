using TournamentTracker.Stats;

namespace TournamentTracker;

/// <summary>
/// Point totals for The Button's Points page: for the host and the referees only (players
/// never see these in the game or in Discord commands).
/// </summary>
public sealed partial class TournamentSession
{
    private static readonly TimeSpan PointsInterval = TimeSpan.FromSeconds(3);
    private object? _points;
    private string _pointsKey = "";
    private DateTime _nextPoints;

    /// <summary>The standings sections, rebuilt when the games behind them change (checked every few seconds).</summary>
    private object? PointsForApp()
    {
        var now = _clock();
        if (_points != null && now < _nextPoints) return _points;
        _nextPoints = now + PointsInterval;

        var local = LocalGameFilesRead();
        string key = $"{Combined?.GameRecords.Count}|{Combined?.GetHashCode()}|{Round}|{LobbyLabel()}|{Links.Version}|{local.Count}|{(local.Count > 0 ? local.Max(x => x.File.LastWriteTimeUtc).Ticks : 0)}";
        if (_points != null && key == _pointsKey) return _points;
        _pointsKey = key;
        try { _points = BuildPoints(); }
        catch (Exception e) { _log.Warn("Couldn't build the points view: " + e.Message); }
        return _points;
    }

    // This PC's game files, listed and read off the game's main thread (every few seconds, with
    // the points view): what the last look found, each file with its game.
    private volatile List<(FileInfo File, GameRecord? Game)> _localGames = new();
    private int _localGamesQueued;

    /// <summary>The game files as last read (and another look queued). Inline (tests, tools): read now.</summary>
    private List<(FileInfo File, GameRecord? Game)> LocalGameFilesRead()
    {
        if (Interlocked.Exchange(ref _localGamesQueued, 1) == 0)
            Work.Post(() =>
            {
                try
                {
                    // Only a file written since the last look is read again.
                    var known = _localGames.ToDictionary(x => (x.File.FullName, x.File.LastWriteTimeUtc), x => x.Game);
                    _localGames = LocalGameFiles().Select(f => (f, known.TryGetValue((f.FullName, f.LastWriteTimeUtc), out var game) ? game : ReadGameFile(f.FullName))).ToList();
                }
                finally { Interlocked.Exchange(ref _localGamesQueued, 0); }
            });
        return _localGames;
    }

    private List<FileInfo> LocalGameFiles()
    {
        try
        {
            var dir = new DirectoryInfo(_gamesDir);
            return dir.Exists ? dir.GetFiles("game-*.json").ToList() : new List<FileInfo>();
        }
        catch (Exception) { return new List<FileInfo>(); }
    }

    /// <summary>This PC's saved games for the tournament (every game file in the games folder).</summary>
    private List<GameRecord> LocalGames() => LocalGameFiles().Select(f => ReadGameFile(f.FullName)).OfType<GameRecord>().ToList();

    /// <summary>The same as last read by <see cref="LocalGameFilesRead"/>.</summary>
    private IEnumerable<GameRecord> LocalGamesRead => _localGames.Select(x => x.Game).OfType<GameRecord>();

    private static GameRecord? ReadGameFile(string path)
    {
        try { return JsonSerializer.Deserialize<GameRecord>(File.ReadAllText(path)); }
        catch (Exception) { return null; }
    }

    private object BuildPoints()
    {
        bool combined = Combined != null;
        var games = Combined?.GameRecords ?? LocalGamesRead.ToList();
        var counted = games.Where(g => g.Counted).ToList();
        var sections = new List<object>();

        if (InTournament && Round > 0)
        {
            sections.Add(Section($"Round {Round} · {LobbyName("this lobby")}",
                $"After game {Standings.GamesPlayed(games, LobbyLabel(), Round)} of {_settings.GamesPerRound}. The top {_settings.AdvanceCount} move on.",
                LobbyRows(games, Round), _settings.AdvanceCount, withTotal: Round > 1));
            if (combined)
                sections.Add(Section($"Round {Round} · every lobby", "Players move on per lobby, so there's no cut line here.",
                    RoundRows(games), 0, withTotal: Round > 1));
        }
        // In the first round the running total is the round table again: only show it once there's more.
        if (!InTournament || Round <= 0 || counted.Any(g => g.Round != Round))
        {
            var all = Standings.Build(counted, "").Leaderboard().Select(t => new StandingRow { Stats = t, Total = t.Points }).ToList();
            string note = InTournament ? "Every counted game in every round" + (combined ? ", every lobby." : " this lobby played.")
                : "Every counted game in this lobby." + (_settings.Mode == TrackerMode.Preliminary ? " The organiser's bot posts the combined preliminary board every 10 minutes." : "");
            sections.Add(Section(InTournament ? "Running total" : "Leaderboard", note, all, 0, withTotal: false));
        }

        return new
        {
            Combined = combined,
            Games = counted.Count,
            Voided = games.Count(g => g.Voided),
            Sections = sections,
        };
    }

    private object Section(string title, string note, List<StandingRow> rows, int cut, bool withTotal) => new
    {
        Title = title,
        Note = note,
        Cut = cut,
        WithTotal = withTotal,
        Rows = rows.Select((r, i) => new
        {
            Rank = i + 1,
            r.Stats.Name,
            Discord = Links.Find(r.Stats.Key)?.DiscordName is { Length: > 0 } d ? d : null,
            Color = r.Stats.LastColorId,
            Points = Math.Round(r.Stats.Points, 2),
            Total = Math.Round(r.Total, 2),
            r.Stats.Games,
            r.Stats.Wins,
            r.Stats.Losses,
            Impostor = $"{r.Stats.ImpostorWins}/{r.Stats.ImpostorGames}",
            r.Stats.Kills,
            Votes = $"{r.Stats.CorrectVotes}✓ {r.Stats.IncorrectVotes}✗",
            r.Advancing,
        }).ToList(),
    };
}
