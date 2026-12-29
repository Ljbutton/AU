using System.Collections.Concurrent;
using TournamentTracker.Discord;

namespace TournamentTracker.Stats;

public sealed class SharedLoad
{
    public StatsStore Store { get; set; } = new();
    public int Hosts { get; set; }
    public bool SinceReset { get; set; }

    /// <summary>Other bots' messages came back empty: their files can't be read without the Message Content intent.</summary>
    public bool MissingContentIntent { get; set; }

    /// <summary>This tournament's games since the last reset, with referee adjustments applied.</summary>
    public List<GameRecord> GameRecords { get; set; } = new();
    public List<AdjustmentResult> Adjustments { get; set; } = new();
    public List<VoidResult> Voids { get; set; } = new();

    /// <summary>What the bots have written in the channel (e.g. tiebreak notes), so nothing is posted twice.</summary>
    public HashSet<string> Notes { get; set; } = new();

    /// <summary>Games a !void or !unvoid changed that haven't been reposted yet (see <see cref="SharedResults.Unsettled"/>).</summary>
    public List<(GameRecord Game, byte[] File, List<VoidResult> Commands)> Unsettled { get; set; } = new();
}

/// <summary>Everything read from one channel (back to the newest reset message).</summary>
public sealed class ChannelData
{
    /// <summary>Fresh copies, newest first; a game posted twice appears once.</summary>
    public List<GameRecord> Games { get; set; } = new();
    public List<RefereeAdjustment> Adjustments { get; set; } = new();
    public List<RefereeVoid> Voids { get; set; } = new();
    public HashSet<string> Notes { get; set; } = new();
    public bool SinceReset { get; set; }
    public bool MissingContentIntent { get; set; }
}

/// <summary>
/// A private Discord channel used as the shared record of a tournament run by several
/// hosts. Each host's mod posts every finished game there as a JSON file; any host can
/// read them all back to build one leaderboard. A bot's message saying !resetleaderboard
/// (posted by The Button's Reset…; typed by a person it does nothing) starts the leaderboard
/// over: only games posted after the newest one count. Deleting it undoes the reset.
/// </summary>
public sealed class SharedResults(DiscordRest rest, string botToken, string resultsChannelId, ILog log)
{
    public const string ResetCommand = "!resetleaderboard";
    private const string FilePrefix = "tt-game-";
    private const int MaxPages = 100;

    // Downloaded files by message/file, kept as JSON so every read gets fresh copies to adjust.
    private readonly ConcurrentDictionary<string, string> _downloaded = new();

    public string ChannelId => resultsChannelId;
    public string Token => botToken;

    /// <summary>True when it was sent; logged as an error when it wasn't.</summary>
    private async Task<bool> SentAsync(Task<DiscordResult> sending, string failed)
    {
        var result = await sending.ConfigureAwait(false);
        if (!result.Ok) log.Error($"{failed}: {result}");
        return result.Ok;
    }

    /// <summary>A plain message from the bot, e.g. a note for the referees.</summary>
    public Task PostNoteAsync(string text) => SentAsync(rest.PostMessageAsync(botToken, resultsChannelId, text), "Could not post to the results channel");

    /// <summary>Marks a referee's message so they can see it was picked up (✅) or couldn't be matched (❓).</summary>
    public Task ReactAsync(string messageId, string emoji) => rest.AddReactionAsync(botToken, resultsChannelId, messageId, emoji);

    public static bool IsReset(string content) => content.Trim().Split('\n')[0].Trim().Same(ResetCommand);

    public Task PublishAsync(GameRecord game)
    {
        string summary = $"Game {game.Name}{(game.Round > 0 ? $" · round {game.Round}" : "")} · {game.Winner ?? "no result"} · {game.Map}"
            + (game.Voided ? $" · VOID{(game.VoidReason.Length > 0 ? ": " + game.VoidReason : "")}" : "");
        return SentAsync(rest.PostFileAsync(botToken, resultsChannelId, summary, FileNameFor(game), FileFor(game)), $"Could not post game {game.Name} to the results channel");
    }

    /// <summary>The reset message: the command alone on its first line, then who did it.</summary>
    public static string ResetMessage(string who) => $"{ResetCommand}\n(Leaderboard reset by {who}. Delete this message to undo it.)";

    public Task<bool> PostResetAsync(string who) =>
        SentAsync(rest.PostMessageAsync(botToken, resultsChannelId, ResetMessage(who)), "Could not post the reset to the results channel");

    /// <summary>Every game of the tournament since the last reset, from every host, with referee adjustments applied.</summary>
    public async Task<SharedLoad?> LoadAsync(string tournamentId, string tournament)
    {
        var data = await ReadAsync(resultsChannelId).ConfigureAwait(false);
        if (data == null) return null;
        // Games recorded before tournament IDs existed match by name.
        var games = data.Games.Where(g => g.TournamentId.Length > 0 ? g.TournamentId.Same(tournamentId) : g.Tournament.Same(tournament)).ToList();
        var load = new SharedLoad
        {
            SinceReset = data.SinceReset,
            MissingContentIntent = data.MissingContentIntent,
            GameRecords = games,
            Hosts = games.Select(g => g.Host).Distinct().Count(),
            Notes = data.Notes,
            Voids = Standings.ApplyVoids(games, data.Voids),
        };
        load.Unsettled = Unsettled(load.Voids);
        load.Adjustments = Standings.Apply(games.Where(g => g.Counted).ToList(), data.Adjustments);
        load.Store = Standings.Build(games, tournament);
        if (load.MissingContentIntent)
            log.Warn("Some results-channel messages came back empty. Turn on the Message Content Intent for the bot, or the standings will miss games.");
        return load;
    }

    /// <summary>Reads a channel: game files, referee changes, and where the last reset was (the last two from bots only).</summary>
    public async Task<ChannelData?> ReadAsync(string channelId)
    {
        var data = new ChannelData();
        var files = new List<(string Key, string Url)>();
        string? before = null;
        for (int page = 0; page < MaxPages; page++)
        {
            var messages = await rest.GetMessagesAsync(botToken, channelId, before).ConfigureAwait(false);
            if (messages == null) return null;
            foreach (var m in messages)
            {
                // Resets and referee changes count only when an app posted them (The Button, Red Alert
                // or a mod, all as bots): the same command typed by a person in the channel does nothing.
                if (m.FromBotAccount)
                {
                    if (IsReset(m.Content))
                    {
                        data.SinceReset = true;
                        goto done;
                    }
                    var at = RefereeAdjustment.TimeOfSnowflake(m.Id);
                    if (RefereeAdjustment.TryParse(m.Content, m.Id, at) is { } adjustment) data.Adjustments.Add(adjustment);
                    if (RefereeVoid.TryParse(m.Content, m.Id, at) is { } voiding) data.Voids.Add(voiding);
                }
                // Notes the lobbies posted (a webhook's too), so the same note isn't posted twice.
                if (m.AuthorIsBot && m.Content.Length > 0 && m.Attachments.Count == 0) data.Notes.Add(m.Content);
                foreach (var (name, url) in m.Attachments)
                    if (name.StartsWith(FilePrefix, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
                        files.Add((m.Id + "/" + name, url));
                if (m.AuthorIsBot && m.Content.Length == 0 && m.Attachments.Count == 0 && m.Embeds == 0)
                    data.MissingContentIntent = true;
            }
            if (messages.Count < 100) break;
            before = messages[messages.Count - 1].Id;
        }
        done:

        var seen = new HashSet<string>();
        foreach (var (key, url) in files)
        {
            if (!_downloaded.TryGetValue(key, out var json))
            {
                json = await rest.DownloadAsync(url).ConfigureAwait(false);
                if (json == null) continue;       // try again next time
                _downloaded[key] = json;
            }
            GameRecord? game;
            try { game = JsonSerializer.Deserialize<GameRecord>(json); }
            catch (JsonException) { game = null; }
            if (game == null) continue;
            if (seen.Add(game.Id.Length > 0 ? game.Id : key)) data.Games.Add(game);   // newest first: a resent game counts once
        }
        return data;
    }

    /// <summary>
    /// Copies to repost of the games a new !void or !unvoid changed, listing those commands
    /// as built in. Call before referee point changes are applied, so the copies are clean.
    /// </summary>
    public static List<(GameRecord Game, byte[] File, List<VoidResult> Commands)> Unsettled(IEnumerable<VoidResult> voids) =>
        voids.Where(v => v.Game != null && !v.Settled).GroupBy(v => v.Game!).Select(byGame =>
        {
            var clean = JsonSerializer.Deserialize<GameRecord>(FileFor(byGame.Key))!;
            clean.VoidCommands.AddRange(byGame.Select(v => v.Command.MessageId));
            return (byGame.Key, FileFor(clean), byGame.ToList());
        }).ToList();

    /// <summary>
    /// Posts a game's new void state as its newest copy, so the !void or !unvoid message can
    /// be deleted without undoing it, then ticks the referee's messages.
    /// </summary>
    public async Task<bool> SettleVoidAsync(string channelId, GameRecord game, byte[] file, IEnumerable<VoidResult> commands)
    {
        if (!await SentAsync(rest.PostFileAsync(botToken, channelId, VoidNotice(game), FileNameFor(game), file), $"Could not repost game {game.Name}").ConfigureAwait(false)) return false;
        foreach (var c in commands)
            await rest.AddReactionAsync(botToken, channelId, c.Command.MessageId, "✅").ConfigureAwait(false);
        return true;
    }

    /// <summary>"Game LJ-3 is void: reason. It no longer counts." or "Game LJ-3 counts again."</summary>
    public static string VoidNotice(GameRecord game) => game.Voided
        ? $"Game {game.Name} is void{(game.VoidReason.Length > 0 ? ": " + game.VoidReason : "")}. It no longer counts."
        : $"Game {game.Name} counts again.";

    public static string FileNameFor(GameRecord game) => FilePrefix + game.Id + ".json";

    public static byte[] FileFor(GameRecord game) => JsonSerializer.SerializeToUtf8Bytes(game);
}
