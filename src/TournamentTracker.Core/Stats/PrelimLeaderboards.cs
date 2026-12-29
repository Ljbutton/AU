using TournamentTracker.Discord;

namespace TournamentTracker.Stats;

/// <summary>
/// Run by the organiser's scheduled GitHub job, not by the mod. Preliminary hosts have no
/// bot, so no single game can see the others; this reads every preliminary game file in
/// the organiser's preliminary channels (with the organiser's bot) and keeps one
/// leaderboard message per preliminary up to date, edited in place, with the count of
/// impostor against crew points across every lobby (see <see cref="PrelimCount"/>).
/// </summary>
public sealed class PrelimLeaderboards(DiscordRest rest, string botToken, ILog log)
{
    public const string TitleSuffix = " — Preliminary leaderboard";

    /// <summary>Updates the leaderboards for each channel. Returns how many messages were posted or edited.</summary>
    /// <param name="postTo">Where leaderboards go; empty: into the same preliminary channel.</param>
    public async Task<int> UpdateAsync(IEnumerable<string> channels, string? postTo = null)
    {
        int changed = 0;
        var reader = new SharedResults(rest, botToken, "", log);
        foreach (var channel in channels.Select(c => c.Trim()).Where(c => c.Length > 0))
        {
            var data = await reader.ReadAsync(channel).ConfigureAwait(false);
            if (data == null) continue;
            if (data.MissingContentIntent)
                log.Warn($"Channel {channel}: some messages came back empty. Turn on the bot's Message Content Intent.");
            var games = data.Games.Where(g => g.Mode == nameof(TrackerMode.Preliminary)).ToList();
            var voids = Standings.ApplyVoids(games, data.Voids);
            foreach (var (game, file, commands) in SharedResults.Unsettled(voids))
                await reader.SettleVoidAsync(channel, game, file, commands).ConfigureAwait(false);
            Standings.Apply(games.Where(g => g.Counted).ToList(), data.Adjustments);
            string target = string.IsNullOrWhiteSpace(postTo) ? channel : postTo.Trim();
            var existing = await rest.GetMessagesAsync(botToken, target).ConfigureAwait(false) ?? Array.Empty<ChannelMessage>();

            foreach (var prelim in games.GroupBy(g => g.TournamentId.Length > 0 ? g.TournamentId : g.Tournament))
            {
                string name = prelim.OrderByDescending(g => g.StartedUtc).First().Tournament;
                if (await PostOrEditAsync(target, existing, Board(name, prelim.ToList(), size: 15), name + " leaderboard").ConfigureAwait(false)) changed++;
                if (await PostOrEditAsync(target, existing, PrelimCount.AllMessage(name, prelim.ToList()), name + " count").ConfigureAwait(false)) changed++;
            }
        }
        return changed;
    }

    /// <summary>Posts the message, or edits the bot's own one with the same title when it shows something else. True when it was sent.</summary>
    private async Task<bool> PostOrEditAsync(string channel, IReadOnlyList<ChannelMessage> existing, WebhookMessage message, string what)
    {
        var embed = message.Embeds![0];
        var mine = existing.FirstOrDefault(m => m.AuthorIsBot && m.EmbedTitle == embed.Title);
        if (mine != null && mine.EmbedDescription == embed.Description && mine.EmbedFooter == embed.Footer?.Text) return false;
        var result = mine == null
            ? await rest.PostEmbedsAsync(botToken, channel, message).ConfigureAwait(false)
            : await rest.EditEmbedsAsync(botToken, channel, mine.Id, message).ConfigureAwait(false);
        if (!result.Ok) log.Error($"Could not update the {what}: {result}");
        return result.Ok;
    }

    public static WebhookMessage Board(string name, IReadOnlyList<GameRecord> games, int size)
    {
        var store = Standings.Build(games, name);
        var message = ReportFormatter.Leaderboard(store, size);
        var embed = message.Embeds![0];
        embed.Title = ReportFormatter.Clip(name + TitleSuffix, Embed.TitleLimit);
        var servers = games.Select(g => g.Server).Where(s => s.Length > 0).Distinct().OrderBy(s => s).ToList();
        int lobbies = games.Select(g => g.Host).Distinct().Count();
        embed.Footer = new EmbedFooter
        {
            Text = $"{store.GamesRecorded.Of("game")} · {lobbies} lobb{(lobbies == 1 ? "y" : "ies")}"
                 + (servers.Count > 0 ? " · " + string.Join(", ", servers) : "") + " · updates every few minutes",
        };
        return message;
    }
}
