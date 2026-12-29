using System.Globalization;
using TournamentTracker.Stats;

namespace TournamentTracker.Discord;

/// <summary>Builds the Discord messages. Pure functions, so the layout is unit-tested.</summary>
public static class ReportFormatter
{
    public const string BotName = "Among Us Tournament";
    private const int CrewColor = 0x3B82F6;
    private const int ImpostorColor = 0xDC2626;
    private const int NeutralColor = 0x6B7280;
    private const int LeaderboardColor = 0xF59E0B;

    public static WebhookMessage GameReport(GameRecord game)
    {
        string name = $"Game {game.Name}" + (game.Round > 0 ? $" · Round {game.Round}" : "");
        var (title, color) = game.Winner switch
        {
            Outcome.Impostors => ($"{name} — Impostors win", ImpostorColor),
            Outcome.Crewmates => ($"{name} — Crewmates win", CrewColor),
            _ => ($"{name} — no result (not counted)", NeutralColor),
        };
        if (game.Voided) (title, color) = ($"VOID · {name} — not counted", NeutralColor);

        string settings = game.SettingsIssues.Count > 0 ? "⚠ **Wrong settings:** " + string.Join(", ", game.SettingsIssues) + "\n" : "";
        var summary = new Embed
        {
            Title = Clip(title, Embed.TitleLimit),
            Color = color,
            Description = Clip(settings + (game.Voided ? VoidLabel(game) + " Kept for the record; no points or stats count.\n" : "") + PlayerTable(game), Embed.DescriptionLimit),
            Fields = GameFields(game)
                .Append(Field("Impostors", string.Join("\n", game.Players.Where(p => p.IsImpostor).Select(p => $"{p.Label} — {Count(p.Kills, "kill")}"))))
                .Append(Field("Meetings", MeetingSummary(game)))
                .Append(Field("MVP", Mvp(game)))
                .ToList(),
            Footer = new EmbedFooter { Text = $"{game.Tournament}{(game.Server.Length > 0 ? " · " + game.Server : "")} · {(game.Id.Length > 0 ? game.Id : "game " + game.GameNumber)} · Lobby {game.LobbyCode}" },
            Timestamp = (game.EndedUtc ?? game.StartedUtc).ToString("o", CultureInfo.InvariantCulture),
        };

        var points = new Embed
        {
            Title = "Points",
            Color = NeutralColor,
            Description = Clip(PointsBlock(game), 1500),
        };

        // Discord caps a message at 6000 characters across its embeds, so the timeline
        // gets whatever the other two leave.
        return new WebhookMessage { Username = BotName, Embeds = new List<Embed> { summary, points, Timeline(game, 2600) } };
    }

    /// <summary>
    /// The public channel's copy of a game: who won and how, each player's role, result and total, and the
    /// timeline. Nothing else: no points breakdown, MVP, vote counts, settings warnings or lobby code.
    /// </summary>
    public static WebhookMessage PublicReport(GameRecord game)
    {
        var full = GameReport(game).Embeds![0];
        var results = new Embed
        {
            Title = full.Title,
            Color = full.Color,
            Description = Clip((game.Voided ? VoidLabel(game) + " Not counted.\n" : "") + PublicTable(game), Embed.DescriptionLimit),
            Fields = GameFields(game).ToList(),
            Timestamp = full.Timestamp,
        };
        return new WebhookMessage { Username = BotName, Embeds = new List<Embed> { results, Timeline(game, 3500) } };
    }

    private static Embed Timeline(GameRecord game, int limit) =>
        new() { Title = "Timeline", Color = NeutralColor, Description = TimelineBlock(game.Timeline, limit) };

    /// <summary>A table in a code block, where every character is as wide.</summary>
    internal static string Table(string? header, IEnumerable<string> rows)
    {
        var sb = new StringBuilder("```\n");
        if (header != null) sb.AppendLine(header);
        foreach (var row in rows) sb.AppendLine(row);
        return sb.Append("```").ToString();
    }

    /// <summary>"1 game", "2 games".</summary>
    internal static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    private static string PublicTable(GameRecord game) =>
        Table("Player           Role          Pts Result", TableOrder(game).Select(p =>
            $"{WhoAndRole(p)} {(game.Counted ? Signed(p.Points) : "-"),5} {ResultOf(game, p)}"));

    /// <summary>One line per player: their total, then each rule that scored.</summary>
    private static string PointsBlock(GameRecord game)
    {
        if (!game.Counted) return "Not counted: the game ended without a result.";
        return Table(null, game.Players.OrderByDescending(p => p.Points).ThenBy(p => p.ColorId).Select(p =>
        {
            string rules = p.PointBreakdown.Count == 0
                ? "nothing scored"
                : string.Join(", ", p.PointBreakdown.Select(l => $"{l.Rule} {Signed(l.Points)}"));
            return $"{Pad(p.Name, 12)}{Signed(p.Points),6}  {rules}";
        }));
    }

    public static string Pts(double points) => points.ToString("0.##", CultureInfo.InvariantCulture);

    public static string Signed(double points) => points > 0 ? "+" + Pts(points) : Pts(points);

    /// <param name="minGames">Players with fewer counted games are left off.</param>
    /// <param name="mentionFor">When given, players linked to Discord are shown as @mentions (this doesn't ping them).</param>
    public static WebhookMessage Leaderboard(StatsStore store, int size, int minGames = 1, Func<string, string?>? mentionFor = null)
    {
        var eligible = store.Leaderboard().Where(t => t.Games >= Math.Max(1, minGames)).ToList();
        var rows = eligible.Take(Math.Max(1, size)).ToList();
        var lines = rows.Select((t, i) =>
        {
            int votes = t.CorrectVotes + t.IncorrectVotes;
            if (mentionFor == null)
                return $"{i + 1,2}  {Pad(t.Name, 15)} {Pts(t.Points),5} {$"{t.Wins}-{t.Losses}",5} {t.Kills,3} {Percent(t.VoteAccuracy, votes),6} {Percent(t.TaskCompletion, t.TasksTotal),6}";
            string who = mentionFor(t.Key) is string id ? $"<@{id}>" : Escape(t.Name);
            return $"`{i + 1,2}.` {who} — **{Pts(t.Points)}** pts · {t.Wins}-{t.Losses} · {t.Kills} K"
                + (votes > 0 ? $" · votes {Percent(t.VoteAccuracy, votes)}" : "")
                + (t.TasksTotal > 0 ? $" · tasks {Percent(t.TaskCompletion, t.TasksTotal)}" : "");
        }).ToList();
        if (lines.Count == 0) lines.Add(minGames > 1 ? $"No one has played {minGames} games yet." : "No games recorded yet.");
        int hidden = store.Players.Count - eligible.Count;

        // Mentions only render outside code blocks, so with them the layout is a list.
        return Message($"{store.Tournament} — Leaderboard", LeaderboardColor,
            mentionFor == null ? Table(" #  Player            Pts   W-L   K  Vote%  Task%", lines) : string.Concat(lines.Select(l => l + Environment.NewLine)),
            Count(store.GamesRecorded, "game") + (hidden > 0 ? $" · {Count(hidden, "player")} under {minGames} games not shown" : ""));
    }

    /// <summary>A message from the bot with one embed.</summary>
    internal static WebhookMessage Message(Embed embed) =>
        new() { Username = BotName, Embeds = new List<Embed> { embed } };

    internal static WebhookMessage Message(string title, int color, string description, string footer) => Message(new Embed
    {
        Title = Clip(title, Embed.TitleLimit),
        Color = color,
        Description = Clip(description, Embed.DescriptionLimit),
        Footer = new EmbedFooter { Text = footer },
    });

    private static string PlayerTable(GameRecord game) =>
        Table("Player           Role        K Tasks  ✓  ✗   Pts Result", TableOrder(game).Select(p =>
        {
            string tasks = p.IsImpostor || p.TasksTotal == 0 ? "-" : $"{p.TasksCompleted}/{p.TasksTotal}";
            return $"{WhoAndRole(p)} {p.Kills} {tasks,5} {p.EjectVotesOnImpostor,2} {p.EjectVotesOnCrewmate,2} {Signed(p.Points),5} {ResultOf(game, p)}";
        }));

    private static string WhoAndRole(GamePlayer p) => $"{Pad(Colors.Name(p.ColorId) + " " + p.Name, 16)} {Pad(p.Role, 11)}";

    private static IEnumerable<GamePlayer> TableOrder(GameRecord game) =>
        game.Players.OrderByDescending(p => p.IsImpostor).ThenByDescending(p => p.Points).ThenBy(p => p.ColorId);

    private static string ResultOf(GameRecord game, GamePlayer p) =>
        (game.Winner == null ? "" : p.Won ? "Won" : "Lost")
        + (p.DeathCause == null ? "" : (game.Winner == null ? "" : ", ") + p.DeathCause.ToLowerInvariant());

    private static string VoidLabel(GameRecord game) => $"**Void{(game.VoidReason.Length > 0 ? ": " + game.VoidReason : "")}.**";

    /// <summary>The result, map and length, at the start of both reports' fields.</summary>
    private static IEnumerable<EmbedField> GameFields(GameRecord game) => new[]
    {
        Field("Result", Outcome.Describe(game.EndReason)),
        Field("Map", game.Map),
        Field("Length", Clock(game.DurationSeconds)),
    };

    private static string TimelineBlock(IReadOnlyList<TimelineEvent> events, int limit)
    {
        var lines = events.Select(e => $"{Clock(e.AtSeconds)}  {e.Text}").ToList();
        const string open = "```\n", close = "```";
        int budget = limit - open.Length - close.Length - 40;

        // Keep the start and the end of a long game; drop from the middle.
        int total = lines.Sum(l => l.Length + 1);
        int dropped = 0;
        while (total > budget && lines.Count > 2)
        {
            int mid = lines.Count / 2;
            total -= lines[mid].Length + 1;
            lines.RemoveAt(mid);
            dropped++;
        }
        if (dropped > 0) lines.Insert(lines.Count / 2, $"… {Count(dropped, "more event")} …");

        string body = string.Join("\n", lines.Select(l => Clip(l, budget)));
        return open + (body.Length == 0 ? "Nothing happened." : body) + "\n" + close;
    }

    private static string MeetingSummary(GameRecord game)
    {
        if (game.Meetings.Count == 0) return "None";
        int Ejected(bool impostor) => game.Meetings.Count(m => m.EjectedWasImpostor == impostor);
        return $"{game.Meetings.Count} ({Count(game.Meetings.Count(m => m.BodyKey != null), "report")})\n{Count(Ejected(true), "impostor")} / {Ejected(false)} crew ejected";
    }

    private static string Mvp(GameRecord game)
    {
        var best = game.Players.Where(p => p.Won).OrderByDescending(p => p.Points).ThenByDescending(p => p.Kills).FirstOrDefault()
            ?? game.Players.OrderByDescending(p => p.Points).FirstOrDefault();
        return best == null ? "—" : $"{best.Label} ({Signed(best.Points)})";
    }

    private static EmbedField Field(string name, string value) =>
        new() { Name = name, Value = Clip(string.IsNullOrWhiteSpace(value) ? "—" : value, Embed.FieldValueLimit), Inline = true };

    public static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    private static string Percent(double value, int sample) => sample == 0 ? "-" : Math.Round(value * 100) + "%";

    internal static string Pad(string s, int width)
    {
        s = s.Replace("`", "'");
        return s.Length > width ? s.Substring(0, width - 1) + "…" : s.PadRight(width);
    }

    public static string Clip(string s, int limit) => s.Length <= limit ? s : s.Substring(0, limit - 1) + "…";

    internal static string Escape(string s) => s.Replace("`", "'").Replace("*", "\\*").Replace("_", "\\_").Replace("~", "\\~");
}
