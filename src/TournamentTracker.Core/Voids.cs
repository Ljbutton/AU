using TournamentTracker.Discord;
using TournamentTracker.Stats;

namespace TournamentTracker;

/// <summary>
/// Void games: a game that had to be stopped and restarted is kept for the record but
/// scores nothing and doesn't count toward any leaderboard or round. The host presses Void in
/// The Button's Referee tab (during the game, or after it for the last one); a referee with the
/// administration code voids LJ-3 from the same tab, which posts !void LJ-3 reason in the private
/// results channel as the administration bot (typed by a person it does nothing). Only !unvoid
/// brings a game back: once seen, the void is reposted with the game, so deleting the message
/// changes nothing.
/// </summary>
public sealed partial class TournamentSession
{
    private readonly HashSet<string> _settledVoids = new();

    /// <summary>The last game this session finished, for !void after the fact.</summary>
    public GameRecord? LastGame { get; private set; }

    private void VoidCommand(bool makeVoid, string[] args)
    {
        string reason = string.Join(" ", args).Trim();

        var current = Tracker.Current;
        if (current != null && (makeVoid || current.Voided))
        {
            current.Voided = makeVoid;
            current.VoidReason = makeVoid ? reason : "";
            Reply(makeVoid
                ? $"Game {current.Name} is void: it's kept for the record but won't count. Restart when ready."
                : $"Game {current.Name} counts again.", true);
        }
        else if (LastGame != null) VoidFinished(LastGame, makeVoid, reason, isPublic: true);
        else Reply($"No game to {(makeVoid ? "void" : "unvoid")} since the mod started: pick the game in The Button's Referee tab, under Games.");
    }

    /// <summary>Voids (or brings back) a finished game, waiting for Submit or already sent, and says so.</summary>
    /// <param name="isPublic">The line for the game's chat goes to everyone.</param>
    private void VoidFinished(GameRecord game, bool makeVoid, string reason, bool isPublic = false)
    {
        if (game.Voided == makeVoid)
        {
            Reply($"Game {game.Name} is already {(makeVoid ? "void" : "counted")}.");
            return;
        }
        ApplyVoid(game, makeVoid, reason);
        _points = null;
        if (IsWaiting(game))
        {
            Reply(makeVoid ? $"Game {game.Name} is void: it won't count, and won't go to Discord." : $"Game {game.Name} counts again (still waiting for Submit).");
            return;
        }
        string text = SharedResults.VoidNotice(game);
        Reply(text, isPublic);
        AnnounceChange(game, text);
    }

    /// <summary>Tells Discord, and republishes the game so the combined standings pick it up.</summary>
    private void AnnounceChange(GameRecord game, string text)
    {
        if (Shared != null) ShowInCombinedNow(game);
        var message = new WebhookMessage { Username = ReportFormatter.BotName, Content = text };
        if (_settings.Mode == TrackerMode.Preliminary)
        {
            // The new copy of the data file is what the organiser's job goes by.
            PostPrelim(game, message, leaderboard: true);
            if (Shared != null) Chain(async () => { await Shared.PublishAsync(game).ConfigureAwait(false); await RefreshCombinedAsync().ConfigureAwait(false); });   // Red Alert's copy, then the Referee page's board
            return;
        }

        Post(_settings.StatsWebhookUrl, message);
        if (Shared != null) Chain(() => PublishAndPostStandingsAsync(game));
        else if (_settings.PostLeaderboardAfterEachGame) Post(_settings.StatsWebhookUrl, LeaderboardMessage());
    }

    /// <summary>
    /// Reposts this lobby's games that a referee voided or unvoided in the results channel,
    /// so the change sticks, and keeps the local copy in step.
    /// </summary>
    private async Task SettleVoidsAsync(SharedLoad load)
    {
        string lobby = LobbyLabel();
        foreach (var (game, file, commands) in load.Unsettled)
        {
            // Changed by its host since the channel was read (while an earlier one was being reposted): the next read settles it.
            if (!game.Host.Same(lobby) || !load.GameRecords.Contains(game)) continue;
            var built = commands.Select(c => c.Command.MessageId).ToList();
            // This very copy, so a slow read of the channel doesn't repost it; one its host changed during the repost is another, built in next time.
            string key = Encoding.UTF8.GetString(file);
            if (!_settledVoids.Add(key)) continue;
            if (await Shared!.SettleVoidAsync(Shared.ChannelId, game, file, commands).ConfigureAwait(false))
                _mainThread.Enqueue(() => MatchLocal(game.Id, game.Voided, game.VoidReason, built));
            else _settledVoids.Remove(key);
        }
    }

    private void MatchLocal(string id, bool voided, string reason, List<string> built)
    {
        var game = LastGame?.Id == id ? LastGame : LoadGameFile(id);
        if (game == null) return;
        // Keep the referee's commands on the local copy, so a later !void or !unvoid here builds on them.
        game.VoidCommands.AddRange(built.Where(b => !game.VoidCommands.Contains(b)));
        if (game.Voided == voided)
        {
            SaveGameFile(game);
            return;
        }
        ApplyVoid(game, voided, reason);
        Reply(voided ? $"A referee voided game {game.Name}." : $"A referee brought back game {game.Name}.");
    }

    /// <summary>Marks the game void (or not), takes it out of everything it counts in (or puts it back), and saves.</summary>
    private void ApplyVoid(GameRecord game, bool voided, string reason)
    {
        if (voided && game.Counted) Count(game, -1);
        game.Voided = voided;
        game.VoidReason = voided ? reason : "";
        if (!voided && game.Counted) Count(game, 1);
        SaveStatsAndGame(game);
    }

    /// <summary>Puts a counted game into the totals, its round and the impostor rotation (1), or takes it out again (-1).</summary>
    private void Count(GameRecord game, int change)
    {
        if (change > 0) Store.Apply(game);
        else Store.Remove(game);
        CountRoundGame(game, change);
        CountImpostorGames(game, change);
    }

    /// <summary>Saves the totals and the game's file after the game changed.</summary>
    private void SaveStatsAndGame(GameRecord game)
    {
        TrySave(() => Store.Save(_statsPath), "stats");
        SaveGameFile(game);
    }

    private static readonly string[] GameFileSuffixes = { "", "-abandoned", "-void" };

    private string GamePath(string id, string suffix) => Path.Combine(_gamesDir, $"game-{id}{suffix}.json");

    private void SaveGameFile(GameRecord game) => TrySave(() =>
    {
        // The new copy is saved whole first; only then does a copy under another name (before a void, say) go.
        string tag = game.Voided ? "-void" : game.Counted ? "" : "-abandoned";
        SafeFile.WriteAllText(GamePath(game.Id, tag), JsonSerializer.Serialize(game, JsonAs.Indented));
        foreach (var suffix in GameFileSuffixes)
            if (suffix != tag && File.Exists(GamePath(game.Id, suffix))) File.Delete(GamePath(game.Id, suffix));
    }, "game record");

    private GameRecord? LoadGameFile(string id)
    {
        foreach (var suffix in GameFileSuffixes)
        {
            string path = GamePath(id, suffix);
            if (!File.Exists(path)) continue;
            try { return JsonSerializer.Deserialize<GameRecord>(File.ReadAllText(path)); }
            catch (Exception e) { _log.Error($"Could not read {path}: {e.Message}"); }
        }
        return null;
    }
}
