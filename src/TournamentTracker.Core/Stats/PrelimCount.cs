using System.Globalization;
using TournamentTracker.Discord;
using static TournamentTracker.Discord.ReportFormatter;

namespace TournamentTracker.Stats;

/// <summary>
/// The organiser's balance check for preliminaries: of all the points scored, how many went to
/// impostors and how many to crewmates, with wins and games, per lobby and for every lobby
/// together. Each host's mod keeps its own lobby's count up to date in the organiser's private
/// reports channel; the scheduled job keeps the all-lobbies count there.
/// </summary>
public static class PrelimCount
{
    public sealed class Tally
    {
        public string Lobby { get; set; } = "";
        public int Games { get; set; }
        public int Voided { get; set; }
        public int ImpostorWins { get; set; }
        public int CrewWins { get; set; }
        public double ImpostorPoints { get; set; }
        public double CrewPoints { get; set; }
        public int ImpostorSeats { get; set; }
        public int CrewSeats { get; set; }

        /// <summary>Share of the points that went to impostors, 0–100 (50 with no points yet).</summary>
        /// <remarks>
        /// By absolute size, so negative points (losses) still count as points that went
        /// to that side's players: what's balanced is how much each side's results move the table.
        /// </remarks>
        public double ImpostorShare
        {
            get
            {
                double imp = Math.Abs(ImpostorPoints), crew = Math.Abs(CrewPoints);
                return imp + crew <= 0 ? 50 : Math.Round(imp * 100 / (imp + crew), 1);
            }
        }
        public double CrewShare => 100 - ImpostorShare;
    }

    public static Tally Count(IEnumerable<GameRecord> games, string lobby = "")
    {
        var t = new Tally { Lobby = lobby };
        foreach (var g in games)
        {
            if (g.Voided) { t.Voided++; continue; }
            if (!g.Counted) continue;
            t.Games++;
            if (g.Winner == Outcome.Impostors) t.ImpostorWins++;
            else if (g.Winner == Outcome.Crewmates) t.CrewWins++;
            foreach (var p in g.Players)
            {
                if (p.IsImpostor) { t.ImpostorPoints += p.Points; t.ImpostorSeats++; }
                else { t.CrewPoints += p.Points; t.CrewSeats++; }
            }
        }
        return t;
    }

    /// <summary>"Server · host" for a game's lobby.</summary>
    public static string LobbyOf(GameRecord g) =>
        g.Server.Length + g.Host.Length == 0 ? "Lobby" : string.Join(" · ", new[] { g.Server, g.Host }.Where(s => s.Length > 0));

    /// <summary>One lobby's count: the message each host's mod keeps up to date.</summary>
    public static WebhookMessage LobbyMessage(string tournament, Tally t) =>
        Message($"{tournament} — Count: {t.Lobby}", 0x5865F2, Lines(t), "Updates after every game · only in this private channel");

    /// <summary>Every lobby together, then each lobby on its own line.</summary>
    public static WebhookMessage AllMessage(string tournament, IReadOnlyList<GameRecord> games)
    {
        var all = Count(games, "All lobbies");
        var lobbies = games.GroupBy(LobbyOf).Select(g => Count(g, g.Key)).Where(x => x.Games + x.Voided > 0)
            .OrderByDescending(x => x.Games).ThenBy(x => x.Lobby, StringComparer.OrdinalIgnoreCase).ToList();
        var rows = lobbies.Select(x =>
            $"**{x.Lobby}** — {x.Games.Of("game")} · imp {Pct(x.ImpostorShare)} / crew {Pct(x.CrewShare)} of points · imp wins {x.ImpostorWins}/{x.Games}");
        string text = Lines(all) + (lobbies.Count > 0 ? "\n\n" + string.Join("\n", rows) : "");
        return Message(tournament + " — Count, all preliminary games", 0xED4245, text, $"{lobbies.Count} lobb{(lobbies.Count == 1 ? "y" : "ies")} · updates every few minutes");
    }

    private static WebhookMessage Message(string title, int color, string text, string footer) => new()
    {
        Username = "Tournament Tracker",
        Embeds = new()
        {
            new() { Title = Clip(title, Embed.TitleLimit), Color = color, Description = Clip(text, Embed.DescriptionLimit), Footer = new() { Text = footer } },
        },
    };

    private static string Lines(Tally t)
    {
        if (t.Games == 0) return "No counted games yet." + (t.Voided > 0 ? $" ({t.Voided} voided)" : "");
        string avgImp = t.ImpostorSeats > 0 ? Pts(t.ImpostorPoints / t.ImpostorSeats) : "–";
        string avgCrew = t.CrewSeats > 0 ? Pts(t.CrewPoints / t.CrewSeats) : "–";
        return $"**Points: impostors {Pct(t.ImpostorShare)} · crew {Pct(t.CrewShare)}**\n"
             + $"Impostors {Pts(t.ImpostorPoints)} pts · crew {Pts(t.CrewPoints)} pts\n"
             + $"Per player per game: impostor {avgImp} · crewmate {avgCrew}\n"
             + $"Wins: impostors {t.ImpostorWins} ({Pct(t.ImpostorWins * 100.0 / t.Games)}) · crew {t.CrewWins} ({Pct(t.CrewWins * 100.0 / t.Games)})\n"
             + $"Games: {t.Games}" + (t.Voided > 0 ? $" ({t.Voided} voided, not counted)" : "");
    }

    private static string Pct(double v) => Math.Round(v).ToString("0", CultureInfo.InvariantCulture) + "%";
}
