using TournamentTracker.Discord;
using TournamentTracker.Stats;

namespace TournamentTracker;

/// <summary>Tournament mode: per-lobby round standings, all-lobby standings, server standings, referee adjustments.</summary>
public sealed partial class TournamentSession
{
    private readonly HashSet<string> _acknowledged = new();

    private List<StandingRow> LobbyRows(IReadOnlyList<GameRecord> games, int round) =>
        Standings.Lobby(games, LobbyLabel(), round, _settings.AdvanceCount, _settings.GamesPerRound);

    private List<StandingRow> RoundRows(IReadOnlyList<GameRecord> games) =>
        Standings.Round(games, Round, _settings.AdvanceCount, _settings.GamesPerRound);

    /// <summary>
    /// The results channel as the lobby standings just read it, and when. The next step of the
    /// same job (the round summary after a game, the round standings after !standings) uses it
    /// instead of reading the whole channel again a second later. Only the post chain touches these.
    /// </summary>
    private SharedLoad? _freshLoad;
    private DateTime _freshLoadAt;
    private static readonly TimeSpan FreshLoadFor = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Reads the results channel unless the lobby standings read it moments ago and nothing has
    /// read it since (any other read could have been after a new post, e.g. a void).
    /// </summary>
    private Task RefreshCombinedUnlessFreshAsync()
    {
        bool fresh = _freshLoad != null && ReferenceEquals(_freshLoad, Combined) && DateTime.UtcNow - _freshLoadAt < FreshLoadFor;
        _freshLoad = null;              // used once
        return fresh ? Task.CompletedTask : RefreshCombinedAsync();
    }

    /// <summary>This lobby's standings for the current round, with the cut line.</summary>
    private async Task PostLobbyStandingsAsync()
    {
        _freshLoad = await RefreshCombinedAsync().ConfigureAwait(false) ? Combined : null;
        _freshLoadAt = DateTime.UtcNow;
        if (Combined == null) return;
        await AcknowledgeAdjustmentsAsync(Combined).ConfigureAwait(false);
        string lobby = LobbyLabel();
        int played = Standings.GamesPlayed(Combined.GameRecords, lobby, Round);
        await PostNowAsync(StandingsFormatter.Lobby(_settings.TournamentName, lobby.Length > 0 ? lobby : "This lobby", Round, LobbyRows(Combined.GameRecords, Round),
            _settings.AdvanceCount, played, _settings.GamesPerRound)).ConfigureAwait(false);
        await NoteTiebreaksAsync(Combined).ConfigureAwait(false);
    }

    /// <summary>
    /// The lobby played its last game of the round: post every player's score and where it
    /// came from in the private results channel (staff only, so it needs the bot).
    /// </summary>
    private async Task PostRoundSummaryAsync(int round)
    {
        if (Shared == null) return;
        await RefreshCombinedUnlessFreshAsync().ConfigureAwait(false);
        var games = Combined?.GameRecords ?? LocalGames();
        var rows = LobbyRows(games, round);
        if (rows.Count == 0) return;
        string lobby = LobbyLabel();
        var roundGames = games.Where(g => g.Round == round && g.Host.Same(lobby)).ToList();
        var message = StandingsFormatter.RoundSummary(_settings.TournamentName, LobbyName("This lobby"), round, rows, roundGames);
        var result = await _rest.PostEmbedsAsync(Shared.Token, Shared.ChannelId, message).ConfigureAwait(false);
        if (!result.Ok) _log.Warn("Couldn't post the round summary: " + result);
    }

    /// <summary>Everyone in the current round across every lobby.</summary>
    private async Task PostRoundStandingsAsync()
    {
        await RefreshCombinedUnlessFreshAsync().ConfigureAwait(false);
        if (Combined == null) return;
        var progress = Combined.GameRecords.Where(g => g.Round == Round && g.Counted)
            .GroupBy(g => g.Host, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, g.Count()))
            .ToList();
        await PostNowAsync(StandingsFormatter.Round(_settings.TournamentName, Round, RoundRows(Combined.GameRecords), progress, _settings.GamesPerRound)).ConfigureAwait(false);
    }

    /// <summary>Servers ranked by their players' total points; home servers come from the preliminary channels.</summary>
    private async Task PostServerStandingsAsync()
    {
        if (Shared == null) return;
        await RefreshCombinedAsync().ConfigureAwait(false);
        if (Combined == null) return;
        var prelims = new List<GameRecord>();
        foreach (var channel in _settings.PrelimChannelIds)
        {
            var data = await Shared.ReadAsync(channel).ConfigureAwait(false);
            if (data != null) prelims.AddRange(data.Games.Where(g => g.Mode == nameof(TrackerMode.Preliminary)));
        }
        var servers = Standings.Servers(prelims, Combined.GameRecords, Round);
        await PostNowAsync(StandingsFormatter.Servers(_settings.TournamentName, servers)).ConfigureAwait(false);
    }

    /// <summary>
    /// Reacts to referee adjustments for this lobby's games: ✅ applied, ❓ player not found.
    /// Only the lobby's own bot reacts, so each message gets one answer.
    /// </summary>
    private async Task AcknowledgeAdjustmentsAsync(SharedLoad load)
    {
        if (Shared == null) return;
        string lobby = LobbyLabel();
        foreach (var r in load.Adjustments)
        {
            if (r.Game == null || !r.Game.Host.Same(lobby) || !_acknowledged.Add(r.Adjustment.MessageId)) continue;
            await Shared.ReactAsync(r.Adjustment.MessageId, r.Applied ? "✅" : "❓").ConfigureAwait(false);
        }
    }

    private readonly HashSet<string> _notedTiebreaks = new();

    /// <summary>Tells the referees, in the private results channel, about cut-line ties in this lobby's finished rounds.</summary>
    private async Task NoteTiebreaksAsync(SharedLoad load)
    {
        if (Shared == null) return;
        string lobby = LobbyLabel();
        foreach (var tie in Standings.Tiebreaks(load.GameRecords, _settings.AdvanceCount, _settings.GamesPerRound))
        {
            if (!tie.Host.Same(lobby)) continue;
            string text = "Tiebreak · " + tie.Describe();
            if (!_notedTiebreaks.Add(text) || load.Notes.Contains(text)) continue;   // (already posted before a restart)
            await Shared.PostNoteAsync(text).ConfigureAwait(false);
        }
    }
}
