namespace TournamentTracker.App.Broadcast;

/// <summary>
/// One answer worked out for everyone asking at the same moment, and reused for a moment: polls overlap.
/// Never across an action (a new version): a click is seen at once.
/// </summary>
internal sealed class SharedAnswer
{
    private readonly object _lock = new();
    private Task<byte[]>? _running;
    private long _runningVersion = -1;
    private (byte[] Body, DateTime At, long Version)? _last;

    public Task<byte[]> GetAsync(Func<object> make, TimeSpan fresh, long version)
    {
        lock (_lock)
        {
            if (_last is { } l && l.Version == version && DateTime.UtcNow - l.At < fresh) return Task.FromResult(l.Body);
            if (_running != null && _runningVersion == version) return _running;
            _runningVersion = version;
            return _running = Task.Run(() =>
            {
                try
                {
                    var body = JsonSerializer.SerializeToUtf8Bytes(make(), JsonAs.Camel);
                    lock (_lock) if (_last is not { } had || had.Version <= version) _last = (body, DateTime.UtcNow, version);
                    return body;
                }
                finally { lock (_lock) if (_runningVersion == version) _running = null; }
            });
        }
    }
}

public sealed partial class BroadcastServer
{
    // Goes up with anything posted to /app/ (an action).
    private long _postVersion;
    private readonly SharedAnswer _deskAnswer = new(), _liveAnswer = new();
    internal static TimeSpan DeskFresh { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>Everything the desk page shows (every page's data): the full answer.</summary>
    private object DeskPayload()
    {
        var desk = _desk!;
        var caster = _caster!;
        var broadcast = _broadcast!.Settings;
        var links = caster.DataLinks();
        return new
        {
            desk = desk.State(), obs = _obs!.Status(), replay = _replays!.State(), roster = desk.RosterState(), story = desk.StoryState(),
            montages = _montages!.State(), moments = _replays.Moments(), sponsors = SponsorState(desk),
            voice = new { status = desk.VoiceState(), obs = _obs.VoiceStatus() },
            twitch = _twitch!.State(),
            broadcast = new
            {
                url = caster.Url == null ? null : caster.Url + "broadcast",
                elements = broadcast.Refresh().Elements, names = BroadcastSettings.ElementNames, problem = broadcast.Problem,
                alerts = desk.Alerts.Settings, alertsWaiting = desk.Alerts.Waiting, queue = desk.Graphics.State(), afterGame = desk.PromptState(),
                afterGameAuto = broadcast.Current.AfterGameAuto, hold = broadcast.Current.GraphicSeconds,
            },
            names = links.ToDictionary(d => d.Lobby, d => desk.NamesFor(d.Lobby)), receivers = links.Select(d => new { lobby = d.Lobby, url = d.Url }).ToList(),
            previews = SmallFeeds(caster, desk).Select(f => new { lobby = f.Lobby, url = f.Url }).ToList(),
            cached = links.Where(d => _organizer?.IsCached(d.Lobby) == true).Select(d => d.Lobby).ToList(), gameReplays = desk.Replays.List(),
            twitchHandles = desk.Board.Ranking().ToDictionary(r => r.Lobby, r => desk.TwitchOf(r.Lobby)),
            deck = DeckPort(),
        };
    }

    /// <summary>
    /// The Live desk's own answer, small and quick for polling several times a second (OBS without its setup
    /// checks, only the replays that are ready…). The rest is <see cref="DeskPayload"/>'s.
    /// </summary>
    private object LivePayload()
    {
        var desk = _desk!;
        var obs = _obs!;
        var replays = _replays!;
        return new
        {
            desk = desk.State(),
            obs = obs.LiveStatus(),
            replay = new
            {
                now = replays.NowState(),
                ready = replays.ReadyClips().Take(10).Select(c => new { id = c.Id, title = c.Title, lobby = c.Lobby }).ToList(),
                problem = replays.Problem ?? obs.ReplayProblem,
            },
            voice = new { obs = obs.VoiceStatus() },
            broadcast = new { queue = desk.Graphics.State(), afterGame = desk.PromptState(), alertsWaiting = desk.Alerts.Waiting },
            reads = desk.Sponsors.ReadsDue(PlayedGames(), desk.Tables.CurrentRound),
            deck = DeckPort(),
        };
    }

    private async Task<Reply> ShareAsync(SharedAnswer shared, Func<object> payload) =>
        (200, "application/json", await shared.GetAsync(payload, DeskFresh, Interlocked.Read(ref _postVersion)).ConfigureAwait(false));
}
