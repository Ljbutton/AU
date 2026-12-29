using TournamentTracker.Stats;
using static TournamentTracker.Discord.ReportFormatter;

namespace TournamentTracker.Discord;

public static class StandingsFormatter
{
    private const int RoundColor = 0x8B5CF6;
    private const int ServerColor = 0x14B8A6;

    /// <summary>One lobby's round standings with the cut line under the players who move on.</summary>
    public static WebhookMessage Lobby(string tournament, string lobby, int round, IReadOnlyList<StandingRow> rows, int advance,
        int played = 0, int gamesPerRound = 0) =>
        Message($"{lobby} — Round {round} standings{Progress(played, gamesPerRound)}", RoundColor, Table(rows, advance),
            $"{tournament} · top {advance} move on · Total = every round so far");

    /// <summary>" · game 2 of 3", " · final" when the round is played out, or "" when games per round isn't set.</summary>
    public static string Progress(int played, int gamesPerRound) =>
        gamesPerRound <= 0 || played <= 0 ? ""
        : played == gamesPerRound ? $" · final (game {played} of {gamesPerRound})"
        : $" · after game {played} of {gamesPerRound}";

    /// <summary>Every lobby's players in one table for a round, with how far each lobby has got.</summary>
    public static WebhookMessage Round(string tournament, int round, IReadOnlyList<StandingRow> rows,
        IReadOnlyList<(string Lobby, int Played)> progress, int gamesPerRound)
    {
        string lobbies = string.Join(" · ", progress.Select(p =>
            $"{p.Lobby} {p.Played}{(gamesPerRound > 0 ? "/" + gamesPerRound : "")}{(gamesPerRound > 0 && p.Played >= gamesPerRound ? " ✓" : "")}"));
        return Message($"{tournament} — Round {round}, all lobbies", RoundColor,
            (lobbies.Length > 0 ? "Games played: " + lobbies + "\n" : "") + Table(rows.Take(25).ToList(), 0),
            $"{progress.Count} lobb{(progress.Count == 1 ? "y" : "ies")} · Total = every round so far");
    }


    /// <summary>
    /// A lobby's round is played out: every player's score for the round, in order, with where
    /// the points came from (each source added up over the round's games). For the staff
    /// channel: it doesn't say who moves on.
    /// </summary>
    public static WebhookMessage RoundSummary(string tournament, string lobby, int round, IReadOnlyList<StandingRow> rows,
        IReadOnlyList<GameRecord> roundGames)
    {
        var sources = PointSources(roundGames);
        bool withTotal = rows.Any(r => Math.Abs(r.Total - r.Stats.Points) > 0.001);
        var sb = new StringBuilder();
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            sb.Append($"**{i + 1}. {r.Stats.Name}** · {Pts(r.Stats.Points)} pts");
            if (withTotal) sb.Append($" (total {Pts(r.Total)})");
            sb.AppendLine($" · {r.Stats.Wins}-{r.Stats.Losses}");
            var lines = sources.GetValueOrDefault(r.Stats.Key)?.ToList() ?? new();
            // Anything the games don't explain (a referee's !adjust, a tiebreak) shows as its own item.
            double rest = r.Stats.Points - lines.Sum(l => l.Points);
            if (Math.Abs(rest) > 0.001) lines.Add(("Referee adjustment", rest));
            sb.AppendLine(lines.Count == 0 ? "↳ no points" : "↳ " + string.Join(" · ", lines.Select(l => $"{l.Source} {Signed(l.Points)}")));
        }
        var highlights = new List<string>();
        if (rows.Select(r => r.Stats).MaxBy(t => t.Kills) is { Kills: > 0 } killer)
            highlights.Add($"Most kills: {killer.Name} ({killer.Kills})");
        if (rows.Select(r => r.Stats).MaxBy(t => (t.CorrectVotes, t.VoteAccuracy)) is { CorrectVotes: > 0 } voter)
            highlights.Add($"Best votes: {voter.Name} ({voter.CorrectVotes} right)");
        if (highlights.Count > 0) sb.AppendLine().Append(string.Join(" · ", highlights));
        return Message($"{lobby} — round {round} scores", RoundColor, sb.ToString().TrimEnd(),
            $"{tournament} · {Count(roundGames.Count(g => g.Counted), "game")} · staff only");
    }

    /// <summary>Each player's points by source over the given games: "Kill x2" and "Kill" both count as Kill.</summary>
    public static Dictionary<string, List<(string Source, double Points)>> PointSources(IEnumerable<GameRecord> games)
    {
        var bySource = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in games.Where(g => g.Counted))
            foreach (var p in g.Players)
            {
                if (!bySource.TryGetValue(p.Key, out var mine)) bySource[p.Key] = mine = new();
                foreach (var line in p.PointBreakdown)
                {
                    string source = SourceOf(line.Rule);
                    mine[source] = mine.GetValueOrDefault(source) + line.Points;
                }
            }
        return bySource.ToDictionary(kv => kv.Key, kv => kv.Value.Where(x => Math.Abs(x.Value) > 0.001)
            .OrderByDescending(x => x.Value).Select(x => (x.Key, x.Value)).ToList(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A point rule without its per-game detail: "Kill x2" → "Kill", "Tasks 80%" → "Tasks", "Reads 3/4 on impostors" → "Reads".</summary>
    public static string SourceOf(string rule)
    {
        string s = System.Text.RegularExpressions.Regex.Replace(rule ?? "", @" x\d+$", "");
        s = s.Replace(" (left the game)", "");
        if (s.StartsWith("Tasks ")) return "Tasks";
        if (s.StartsWith("Reads ")) return "Reads";
        if (s.StartsWith("Died first")) return "Died first";
        return s;
    }

    private static string Table(IReadOnlyList<StandingRow> rows, int advance)
    {
        var lines = rows.Select((r, i) =>
            $"{i + 1,2}  {Pad(r.Stats.Name, 16)} {Pts(r.Stats.Points),5} {Pts(r.Total),6} {$"{r.Stats.Wins}-{r.Stats.Losses}",5}").ToList();
        if (advance > 0 && lines.Count > advance) lines.Insert(advance, $"──────── top {advance} move on ────────");
        if (lines.Count == 0) lines.Add("No games in this round yet.");
        return ReportFormatter.Table(" #  Player           Round  Total   W-L", lines);
    }

    /// <summary>Servers ranked by their players' total points, with each server's furthest player.</summary>
    public static WebhookMessage Servers(string tournament, IReadOnlyList<ServerStanding> servers)
    {
        var sb = new StringBuilder();
        if (servers.Count == 0) sb.Append("No players with a preliminary server yet.");
        for (int i = 0; i < servers.Count && i < 25; i++)
        {
            var s = servers[i];
            string furthest = s.StillIn ? "still in the running" : s.FurthestRound > 0 ? $"reached round {s.FurthestRound}" : "";
            sb.Append($"`{i + 1,2}.` **{Escape(s.Server)}** — {Pts(s.Points)} pts · {Count(s.Players, "player")}");
            if (s.Furthest.Length > 0) sb.Append($"\n      furthest: {Escape(s.Furthest)}{(furthest.Length > 0 ? " (" + furthest + ")" : "")}");
            sb.AppendLine();
        }
        return Message($"{tournament} — Server standings", ServerColor, sb.ToString().TrimEnd(),
            "Unofficial · a player's server is where they played the most preliminary games");
    }

    /// <summary>A short end-of-game summary for the host's chat (preliminaries).</summary>
    public static List<string> ChatSummary(GameRecord game)
    {
        var lines = new List<string>
        {
            game.Voided ? $"Game {game.Name} is void and doesn't count."
            : game.Winner == null ? $"Game {game.Name}: no result, not counted." : $"Game {game.Name}: {game.Winner} win ({Outcome.Describe(game.EndReason)}).",
        };
        if (game.Counted)
        {
            var best = game.Players.OrderByDescending(p => p.Points).Take(5).Select(p => $"{p.Name} {Signed(p.Points)}");
            lines.Add("Points: " + string.Join(", ", best));
        }
        lines.Add("The full report is in the Discord channel.");
        return lines;
    }
}
