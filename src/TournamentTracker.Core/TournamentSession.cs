using System.Collections.Concurrent;
using TournamentTracker.Broadcast;
using TournamentTracker.Discord;
using TournamentTracker.Stats;
using TournamentTracker.Voice;

namespace TournamentTracker;

/// <summary>A line to show in the in-game chat. Public lines are sent to the whole lobby.</summary>
public sealed class ChatReply(string text, bool isPublic)
{
    public string Text { get; } = text;
    public bool Public { get; } = isPublic;
}

/// <summary>
/// Everything the mod does, independent of the game. The plugin reports what happens
/// in the match; this records it, keeps the tournament totals, talks to Discord and
/// runs automute. All public methods are called from the game's main thread.
/// </summary>
public sealed partial class TournamentSession : IDisposable
{
    private readonly TrackerSettings _settings;
    private readonly ILog _log;
    private readonly Func<DateTime> _clock;
    private readonly string _dataDir;
    private readonly string _statsPath;
    private readonly string _gamesDir;
    private readonly DiscordRest _rest;
    private readonly MuteDispatcher? _dispatcher;
    private readonly ConcurrentQueue<Action> _mainThread = new();
    private readonly List<ChatReply> _outbox = new();
    private readonly object _postLock = new();
    private Task _postChain = Task.CompletedTask;

    public TournamentSession(TrackerSettings settings, string dataDir, ILog log,
        HttpClient? http = null, Func<DateTime>? clock = null, IVoiceApi? voiceApi = null, IVoicePresence? presence = null,
        Setup.SetupCode? setup = null)
    {
        // A setup code overrides the settings file; applied on a copy so the caller's object stays as it was.
        if (setup != null)
        {
            settings = JsonSerializer.Deserialize<TrackerSettings>(JsonSerializer.Serialize(settings))!;
            setup.ApplyTo(settings);
            // The host's own bots and channels, set in The Button, on top of the code.
            TournamentTracker.Setup.HostDiscord.Load(dataDir)?.ApplyTo(settings);
            Setup = setup;
        }
        _settings = settings;
        _log = log;
        Work = new BackgroundWork(log);
        _clock = clock ?? (() => DateTime.UtcNow);
        _dataDir = dataDir;
        string slug = settings.EffectiveTournamentId;
        _statsPath = Path.Combine(dataDir, $"stats-{slug}.json");
        _gamesDir = Path.Combine(dataDir, "games", slug);

        // Side files a crash left behind (a save cut short) go; the saved files themselves are whole.
        SafeFile.RemoveLeftovers(dataDir);
        SafeFile.RemoveLeftovers(_gamesDir);
        Store = StatsStore.Load(_statsPath, settings.TournamentName, m => log.Warn(m + " The totals start again from this game."));
        LoadState();
        if (_state.OverlayOn) StartOverlay();
        Links = LinkRegistry.Load(Path.Combine(dataDir, "links.json"), log);
        Tracker = new GameTracker(settings.Scoring);

        // In the game, Discord only goes through The Button (none when it isn't open).
        _viaButton = http == null;
        _rest = new DiscordRest(http ?? ButtonBridge.CreateClient(dataDir), log);

        var mute = settings.AutoMute;
        if (mute.IsConfigured)
        {
            _dispatcher = new MuteDispatcher(voiceApi ?? new DiscordVoiceApi(_rest, mute.GuildId), mute.BotTokens, log);
            AutoMute = new AutoMuteController(mute, Links, _dispatcher, _clock);
            // Switched off by the host before: stays off (the bot never touches voice).
            if (_state.AutoMuteOff) AutoMute.Enabled = false;
            _log.Info($"Automute ready with {mute.BotTokens.Count} bot token(s)");

            // Spectator muting and auto-link need to see who is in voice; that only
            // comes over the gateway, which uses the first bot token.
            Presence = presence;
            // The gateway also carries /link and /unlink, so it always runs. The Button keeps the
            // connection; the mod asks it what happened.
            if (Presence == null)
            {
                bool listen = settings.ResultsChannelId.Length > 0 && InTournament;
                _gateway = new ButtonGateway(dataDir, mute.BotTokens[0], mute.GuildId, listen, log);
                _gateway.ButtonChanged += open => _mainThread.Enqueue(() => ButtonChanged(open));
                _gateway.Start();
                Presence = _gateway;
            }
            if (PresenceState is { } state)
            {
                state.MessageCreated += OnChannelMessage;
                state.InteractionCreated += OnInteraction;
                state.Ready += OnGatewayReady;
            }
        }
        else if (mute.Enabled)
        {
            _log.Warn("Automute is enabled but BotTokens or GuildId is empty; it stays off.");
        }

        if (settings.ResultsChannelId.Length > 0 && BotToken is { } token)
        {
            Shared = new SharedResults(_rest, token, settings.ResultsChannelId, log);
            Chain(RefreshCombinedAsync);
        }
        else if (settings.ResultsChannelId.Length > 0)
        {
            _log.Warn("ResultsChannelId is set but there is no bot token; the combined leaderboard is off.");
        }

        if (string.IsNullOrWhiteSpace(settings.StatsWebhookUrl))
            _log.Warn("StatsWebhookUrl is empty: games are saved locally but not posted to Discord.");
        StartControl();
    }

    public StatsStore Store { get; private set; }
    public LinkRegistry Links { get; }
    public GameTracker Tracker { get; }
    public AutoMuteController? AutoMute { get; }
    public IVoicePresence? Presence { get; }

    /// <summary>The shared results channel, when several hosts share one leaderboard.</summary>
    public SharedResults? Shared { get; }

    /// <summary>The latest combined leaderboard read from the results channel.</summary>
    public SharedLoad? Combined { get; private set; }

    private readonly ButtonGateway? _gateway;

    /// <summary>What the bot knows of the server's voice channels (null: automute isn't set up).</summary>
    private VoicePresenceState? PresenceState => Presence as VoicePresenceState ?? _gateway?.State;

    private bool InTournament => _settings.Mode == TrackerMode.Tournament;

    /// <summary>The first bot: posts in channels, keeps the live message and hears the gateway.</summary>
    private string? BotToken => _settings.AutoMute.BotTokens.FirstOrDefault();

    private string? DiscordIdOf(string playerKey) => Links.Find(playerKey)?.DiscordUserId is { Length: > 0 } id ? id : null;

    /// <summary>The most recent player list the plugin reported, used to resolve chat command targets.</summary>
    public IReadOnlyList<PlayerSnapshot> Players { get; private set; } = Array.Empty<PlayerSnapshot>();

    /// <summary>Completes when every Discord post queued so far has been sent (or failed).</summary>
    public Task PendingPosts
    {
        get { lock (_postLock) return _postChain; }
    }

    // ---- Game events ---------------------------------------------------------------

    public void GameStarted(string lobbyCode, string map, IReadOnlyList<PlayerSnapshot> players)
    {
        if (Tracker.InGame) return;
        // Safe mode is held for the whole game (the mod holds it as the roles are handed out, just
        // before this), so who counts as the referee can't change half way through.
        if (SafeMode is { HeldForGame: false }) SafeMode.HoldForGame();
        // The caster's picks were for the last game's players, and ids are used again: this game's
        // camera and vision pick by themselves until the caster picks (Red Alert sends a pick made
        // between games again once this game shows in the feed).
        Spectator.CamPlayer = null;
        Spectator.Focus = null;
        Players = players;
        string label = LobbyLabel();
        players = WithoutReferee(players);
        var game = Tracker.Start(Store.NextGameNumber(label), _settings.TournamentName, lobbyCode, map, players, _clock());
        game.Host = label;
        game.TournamentId = _settings.EffectiveTournamentId;
        game.Mode = _settings.Mode.ToString();
        game.Server = _settings.ServerName;
        game.Round = Round;
        game.Id = $"{(label.Length > 0 ? TrackerSettings.Dashed(label, "host") + "-" : "")}{game.GameNumber}-{game.StartedUtc:yyyyMMdd-HHmmss}";
        _log.Info($"Tracking game {game.Name} on {map} with {players.Count} players");
        StartReplay(game);
        FeedGameStarted(game);
        WarnIfNoButton();
        if (InTournament && Round == 0)
            Reply($"No round set, so this game counts as round 0. {HowTo("Next round").Cap()} before the next game.");
        else if (InTournament && _settings.GamesPerRound > 0 && GamesThisRound >= _settings.GamesPerRound)
            Reply($"This lobby has already played {GamesThisRound} of {_settings.GamesPerRound} games in round {Round}, so this one is extra. " +
                  $"If it shouldn't count, {HowTo("Void")}. If a new round has started, {HowTo("Next round")} before the next game.");
    }

    /// <summary>A kill. <paramref name="at"/>: where it happened (for the caster's feed), when the plugin can tell.</summary>
    public void Kill(byte killerId, byte victimId, FeedPlace? at = null)
    {
        bool before = Tracker.Current?.ById(victimId)?.DeathCause == null;
        Tracker.Kill(killerId, victimId, _clock());
        if (before) FeedKill(killerId, victimId, at);
    }

    public void MeetingCalled(byte? callerId, byte? bodyId)
    {
        int before = Tracker.Current?.Meetings.Count ?? 0;
        Tracker.MeetingCalled(callerId, bodyId, _clock());
        Active(callerId);
        FeedMeeting(before, callerId, bodyId);
    }

    public void VotingComplete(IReadOnlyList<VoteCast> votes, byte? exiledId, bool tie)
    {
        Tracker.VotingComplete(votes, exiledId, tie, _clock());
        if (Tracker.InGame) FeedVote();
    }

    public void MeetingClosed()
    {
        Tracker.MeetingClosed();
        if (Tracker.InGame) FeedMeetingClosed();
    }

    public void TaskCompleted(byte playerId)
    {
        Tracker.TaskCompleted(playerId, _clock());
        Active(playerId);
        if (Tracker.InGame) FeedTask();
    }

    public void Sabotage(byte playerId, string system)
    {
        Tracker.Sabotage(playerId, system, _clock());
        FeedSabotageBy(playerId, system);
    }

    /// <summary>A player left mid-game: recorded, and the host is told what their options are.</summary>
    public void PlayerLeft(byte playerId)
    {
        if (Tracker.Current is not { } game || game.ById(playerId) is not { DeathCause: not "Disconnected" } p) return;
        Tracker.Disconnected(playerId, _clock());

        bool early = game.Meetings.Count == 0;
        string at = Clock(p.DiedAtSeconds ?? 0) + (early ? ", before the first meeting" : "");
        if (early) Reply($"{p.Name} left at {at}. To restart, {HowTo("Void")}, then start a new game.");
        // Nothing to do mid-game: kept out of the chat (the referee's screen shows it), on Home only.
        else Note($"{p.Name} left at {at}. The game plays on: they keep the points they'd earned and take the loss if their team loses. (To throw the game out instead, {HowTo("Void")}.)");
        NoteForReferees($"Disconnect · {game.Name}: {p.Name} ({(p.IsImpostor ? "impostor" : "crewmate")}) left at {at}.");
    }

    /// <summary>A tournament's note in the private results channel, for the referees.</summary>
    private void NoteForReferees(string note)
    {
        if (Shared != null && InTournament) Chain(() => Shared.PostNoteAsync(note));
    }

    /// <summary>A moment in the game as "m:ss".</summary>
    private static string Clock(double seconds) => TimeSpan.FromSeconds(seconds).ToString(@"m\:ss");

    /// <summary>The game ended normally. <paramref name="reason"/> is the GameOverReason name.</summary>
    public GameRecord? GameEnded(string reason, IReadOnlyList<PlayerSnapshot> players) =>
        Finish(reason, Outcome.WinnerFromReason(reason), players);

    /// <summary>The game stopped without a result (host left, lobby closed). Saved but not counted.</summary>
    public GameRecord? GameAbandoned(IReadOnlyList<PlayerSnapshot> players) => Finish("Abandoned", null, players);

    private GameRecord? Finish(string reason, string? winner, IReadOnlyList<PlayerSnapshot> players)
    {
        players = WithoutReferee(players);
        var game = Tracker.End(reason, winner, players, _clock());
        if (game == null) return null;
        FeedGameEnded(game, reason);
        LastGame = game;
        foreach (var p in game.Players) p.DiscordId = DiscordIdOf(p.Key);
        bool roundDone = false;
        if (game.Counted)
        {
            Count(game, 1);
            roundDone = InTournament && _settings.GamesPerRound > 0 && GamesThisRound == _settings.GamesPerRound && game.Round == Round;
            if (roundDone)
                Reply($"That was game {GamesThisRound} of {_settings.GamesPerRound}: round {Round} is done for this lobby." + (Shared != null ? " The round's scores are posted in the results channel." : ""));
        }
        Store.NoteFinished(game);
        SaveStatsAndGame(game);
        FinishReplay(game);

        _log.Info($"Game {game.Name} over: {game.Winner ?? "no result"} ({reason})");
        if (_settings.Mode == TrackerMode.Preliminary)
            foreach (var line in StandingsFormatter.ChatSummary(game)) Reply(line);
        // Nothing goes to Discord until the host has checked the game in The Button (Referee).
        if (PostsResults && _settings.VerifyResults) Hold(game, roundDone);
        else PostResults(game, roundDone);
        BumpLive();
        ApplyPendingRound();
        ReloadIfSaved();
        return game;
    }

    /// <summary>A game's results to Discord: its report, then the standings (and the round's summary when it closed the round).</summary>
    private void PostResults(GameRecord game, bool roundDone)
    {
        var report = ReportFormatter.GameReport(game);
        if (_settings.Mode == TrackerMode.Preliminary) PostPrelim(game, report, leaderboard: game.Counted);
        else Post(_settings.StatsWebhookUrl, report);

        if (Shared != null)
        {
            ShowInCombinedNow(game);
            if (game.Counted || game.Voided)
                Chain(async () =>
                {
                    await PublishAndPostStandingsAsync(game).ConfigureAwait(false);
                    if (roundDone) await PostRoundSummaryAsync(game.Round).ConfigureAwait(false);
                });
        }
        else if (game.Counted && _settings.PostLeaderboardAfterEachGame)
        {
            Post(_settings.StatsWebhookUrl, LeaderboardMessage());
        }
        // Move the live status below the report so it stays at the bottom of the channel.
        RepostStatus();
    }

    /// <summary>
    /// A preliminary game's message to Discord with its data file riding along, so the organiser's
    /// job can build standings; then the standings (private too), the lobby's count last so it
    /// sits at the bottom, and the public report.
    /// </summary>
    private void PostPrelim(GameRecord game, WebhookMessage message, bool leaderboard)
    {
        string url = _settings.StatsWebhookUrl;
        if (!string.IsNullOrWhiteSpace(url))
            Chain(async () =>
            {
                var result = await _rest.ExecuteWebhookWithFileAsync(url, message, SharedResults.FileNameFor(game), SharedResults.FileFor(game)).ConfigureAwait(false);
                if (!result.Ok) _log.Error("Discord webhook post failed: " + result);
            });
        if (leaderboard) Post(url, LeaderboardMessage());
        UpdatePrelimCount();
        // The public channel gets the game's results and timeline, and nothing else (no standings, no data).
        Post(_settings.PublicWebhookUrl, ReportFormatter.PublicReport(game));
    }

    /// <summary>The game to the results channel, then the standings it changed (else the Referee page's board).</summary>
    private async Task PublishAndPostStandingsAsync(GameRecord game)
    {
        await Shared!.PublishAsync(game).ConfigureAwait(false);
        if (InTournament) await PostLobbyStandingsAsync().ConfigureAwait(false);
        else if (_settings.PostLeaderboardAfterEachGame) await PostCombinedAsync().ConfigureAwait(false);
        else await RefreshCombinedAsync().ConfigureAwait(false);
    }

    private WebhookMessage LeaderboardMessage(StatsStore? store = null, string? note = null)
    {
        var message = ReportFormatter.Leaderboard(store ?? Store, _settings.LeaderboardSize,
            _settings.LeaderboardMinGames, _settings.LeaderboardMentions ? DiscordIdOf : null);
        if (note != null) message.Embeds![0].Footer!.Text = $"{note} · {message.Embeds[0].Footer!.Text}";
        return message;
    }

    /// <summary>
    /// The Referee page's board straight away: the game goes into the combined games now, ahead
    /// of reading it back from the results channel (which takes a few seconds).
    /// </summary>
    private void ShowInCombinedNow(GameRecord game)
    {
        if (Combined?.GameRecords is not { } games) return;
        int at = games.FindIndex(g => g.Id.Length > 0 && g.Id == game.Id);
        if (at >= 0) games[at] = game;
        else games.Add(game);
        _points = null;
        _nextPoints = default;
    }

    /// <summary>Reads the results channel again. False when it couldn't be read (the last read stands).</summary>
    private async Task<bool> RefreshCombinedAsync()
    {
        if (Shared == null || await Shared.LoadAsync(_settings.EffectiveTournamentId, _settings.TournamentName).ConfigureAwait(false) is not { } load) return false;
        Combined = load;
        await SettleVoidsAsync(load).ConfigureAwait(false);
        return true;
    }

    /// <summary>Reads every host's games from the results channel and posts the combined leaderboard.</summary>
    private async Task PostCombinedAsync()
    {
        await RefreshCombinedAsync().ConfigureAwait(false);
        if (Combined == null) return;
        string note = $"All lobbies ({Combined.Hosts.Of("host")})" + (Combined.SinceReset ? " since the last reset" : "");
        await PostNowAsync(LeaderboardMessage(Combined.Store, note)).ConfigureAwait(false);
    }

    // ---- Voice ---------------------------------------------------------------------

    /// <summary>Emergency stop: gives everyone their voice back and turns automute off.</summary>
    public void UnmuteEveryone()
    {
        if (AutoMute != null) AutoMute.Enabled = false;
    }

    // ---- Main-thread plumbing --------------------------------------------------------

    /// <summary>Runs work finished in the background and returns chat lines to show. Call every frame.</summary>
    public IReadOnlyList<ChatReply> Pump()
    {
        while (_mainThread.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception e) { _log.Error("Deferred action failed: " + e); }
        }
        if (_outbox.Count == 0) return Array.Empty<ChatReply>();
        var replies = _outbox.ToList();
        _outbox.Clear();
        return replies;
    }

    /// <summary>Discord goes through The Button (false in tests, which talk to a pretend Discord).</summary>
    private readonly bool _viaButton;
    private bool _buttonClosedOnce;

    private bool UsesDiscord => AutoMute != null || Shared != null || !string.IsNullOrWhiteSpace(_settings.StatsWebhookUrl) || !string.IsNullOrWhiteSpace(_settings.StatusWebhookUrl);

    /// <summary>The Button is open, so Discord works (always true when the mod talks to Discord itself).</summary>
    public bool ButtonOpen => !_viaButton || (_gateway?.ButtonOpen ?? ButtonBridge.Read(_dataDir) != null);

    /// <summary>The Button opened or closed while the game runs (seen by the bot's gateway).</summary>
    private void ButtonChanged(bool open)
    {
        if (!open)
        {
            _buttonClosedOnce = true;
            Reply("The Button closed, so Discord is off: automute stops and results won't post until it's open again.");
        }
        else if (_buttonClosedOnce)
        {
            Reply("The Button is open again: Discord is back on.");
            _dispatcher?.ResendAll();
        }
        RefreshStatus();
    }

    /// <summary>A game starting without The Button, in a lobby that posts to Discord: the host should know.</summary>
    private void WarnIfNoButton()
    {
        if (UsesDiscord && !ButtonOpen)
            Reply("The Button isn't open, so this game won't post to Discord" + (AutoMute != null ? " and automute is off" : "") + ". Open The Button to turn Discord on.");
    }

    /// <summary>Worth knowing but not worth a chat line (links): the log and The Button's Home only.</summary>
    private void Note(string text)
    {
        Log(text);
        AddNotice(text);
    }

    /// <summary>How the host does something, for messages: the button in The Button ("press Void in The Button").</summary>
    private static string HowTo(string button) => $"press {button} in The Button";

    /// <summary>A command's first word ("on", "off"…) in lower case, or "".</summary>
    private static string FirstWord(string[] args) => args.FirstOrDefault()?.ToLowerInvariant() ?? "";

    /// <param name="isPublic">For the whole lobby's chat (when PublicChat is on), not just the host's.</param>
    private void Reply(string text, bool isPublic = false)
    {
        Log(text);
        // Something the game said on its own (not an answer to a button): Home shows it.
        if (!_answeringApp) AddNotice(text);
        _outbox.Add(new ChatReply(text, isPublic && _settings.PublicChat));
    }

    /// <summary>Queues a webhook post. Posts go out one at a time, in order, off the game thread.</summary>
    private void Post(string webhookUrl, WebhookMessage message)
    {
        if (!string.IsNullOrWhiteSpace(webhookUrl)) Chain(() => PostNowAsync(message, webhookUrl));
    }

    /// <param name="webhookUrl">Null: the results webhook.</param>
    private async Task PostNowAsync(WebhookMessage message, string? webhookUrl = null)
    {
        webhookUrl ??= _settings.StatsWebhookUrl;
        if (string.IsNullOrWhiteSpace(webhookUrl)) return;
        var result = await _rest.ExecuteWebhookAsync(webhookUrl, message).ConfigureAwait(false);
        if (!result.Ok) _log.Error("Discord webhook post failed: " + result);
    }

    /// <summary>Runs Discord work in order with the posts, off the game thread.</summary>
    private void Chain(Func<Task> work)
    {
        lock (_postLock)
        {
            _postChain = _postChain.ContinueWith(async _ =>
            {
                try { await work().ConfigureAwait(false); }
                catch (Exception e) { _log.Error("Discord task failed: " + e.Message); }
            }, TaskScheduler.Default).Unwrap();
        }
    }

    private void TrySave(Action save, string what)
    {
        try { save(); }
        catch (Exception e) { _log.Error($"Could not save {what}: {e.Message}"); }
    }

    private string _hostLabel = "";

    /// <summary>The configured LobbyLabel, else the host's in-game name.</summary>
    public string LobbyLabel()
    {
        if (_settings.LobbyLabel.Trim().Length > 0) return Clean(_settings.LobbyLabel);
        var host = Players.FirstOrDefault(p => p.IsHost);
        if (host != null && host.Name.Trim().Length > 0) _hostLabel = Clean(host.Name);
        return _hostLabel;

        static string Clean(string s)
        {
            s = s.Trim().Replace("`", "'");
            return s.Length > 20 ? s.Substring(0, 20) : s;
        }
    }

    /// <summary>"LJ's lobby", or <paramref name="unnamed"/> while the lobby has no name.</summary>
    private string LobbyName(string unnamed) => LobbyLabel() is { Length: > 0 } label ? label + "'s lobby" : unnamed;

    /// <summary>JSON work kept off the game's main thread (inline until <see cref="BackgroundWork.Start"/>).</summary>
    public BackgroundWork Work { get; }

    /// <summary>Gives everyone their voice back and waits briefly for Discord, for when the game closes.</summary>
    /// <remarks>
    /// The "lobby closed" status goes first: it's made on the background thread, and only then is its
    /// edit queued with the posts that are waited for. If that edit fails it's tried once more, queued
    /// after them: that's waited for too, in the same time.
    /// </remarks>
    public async Task ShutdownAsync(TimeSpan timeout)
    {
        CloseStatus();
        Work.Flush(timeout);
        AutoMute?.ReleaseAll();
        if (_dispatcher != null) await _dispatcher.WaitIdleAsync(timeout).ConfigureAwait(false);
        var until = DateTime.UtcNow + timeout;
        for (var posts = PendingPosts; !posts.IsCompleted; posts = PendingPosts)
        {
            var left = until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero || await Task.WhenAny(posts, Task.Delay(left)).ConfigureAwait(false) != posts) break;
        }
    }

    public void Dispose()
    {
        Work.Dispose();
        _dispatcher?.Dispose();
        _gateway?.Dispose();
        Overlay?.Dispose();
        Control?.Dispose();
        Cam.Dispose();
    }
}
