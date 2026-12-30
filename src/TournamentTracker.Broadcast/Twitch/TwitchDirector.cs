using System.Text.RegularExpressions;

namespace TournamentTracker.App.Broadcast;

/// <summary>One option in a poll, prediction or chat vote, as the stream shows it.</summary>
public sealed class TwitchOption
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>The player's colour (their crewmate head), when it's a player.</summary>
    public int? Color { get; set; }
    /// <summary>"imp" or "crew" for the team outcomes (their heads).</summary>
    public string? Icon { get; set; }
    /// <summary>The player key or lobby it stands for.</summary>
    public string Value { get; set; } = "";
    public long Votes { get; set; }
    public long Points { get; set; }
}

public sealed class TwitchItem
{
    /// <summary>"poll", "prediction" or "chat" (!sus).</summary>
    public string Type { get; set; } = "";
    /// <summary>game, first, moreWins (predictions); meeting, lobby, mvp (polls and chat votes).</summary>
    public string Kind { get; set; } = "";
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public List<TwitchOption> Options { get; set; } = new();
    public string Status { get; set; } = "open";      // open, locked, ended, canceled
    public DateTime EndsAt { get; set; }
    public string? Lobby { get; set; }
    public string? Game { get; set; }
    public int Round { get; set; }
    /// <summary>More wins this round: each lobby's first ending since it opened (null until then).</summary>
    public Dictionary<string, string?> Endings { get; set; } = new();
    /// <summary>!sus: each viewer's latest vote (viewer id → (login, option)).</summary>
    public Dictionary<string, (string Login, string Option)> Voters { get; set; } = new();
    /// <summary>A meeting vote whose ejection has been shown.</summary>
    public bool Done { get; set; }

    /// <summary>What counts for an option: channel points in a prediction, else votes.</summary>
    private long Count(TwitchOption o) => Type == "prediction" ? o.Points : o.Votes;
    public long Total => Options.Sum(Count);
    public int Pct(TwitchOption o) => Total > 0 ? (int)Math.Round(100.0 * Count(o) / Total) : 0;
    /// <summary>The option with the most votes, or null when nobody voted.</summary>
    public TwitchOption? Top => Options.Where(o => o.Votes > 0).MaxBy(o => o.Votes);
}

/// <summary>A Chat Detective: how many of their !sus votes picked an impostor.</summary>
public sealed class Detective
{
    public string Login { get; set; } = "";
    public string Name { get; set; } = "";
    public int Correct { get; set; }
    public int Guesses { get; set; }
    public Dictionary<int, int> RoundCorrect { get; set; } = new();
}

/// <summary>A channel point redemption waiting for the caster.</summary>
public sealed class Redemption
{
    public string Id { get; set; } = "";
    public string RewardId { get; set; } = "";
    public string Kind { get; set; } = "";             // replay, shoutout
    public string What => Kind == "replay" ? "Replay request" : "Shoutout";
    public string User { get; set; } = "";
    public string Input { get; set; } = "";
    public string? PlayerKey { get; set; }
    public string? PlayerName { get; set; }
    public string? Flag { get; set; }
    public string Status { get; set; } = "waiting";    // waiting, approved, denied
}

/// <summary>
/// Twitch. Predictions on the featured lobby's game (opened at its start, locked after a
/// while, resolved at its end, refunded if it's interrupted) and on the round; "who's the
/// impostor?" polls and a !sus chat vote in meetings on stream; Chat Detective; "which lobby
/// next?" (the caster approves the switch) and the round MVP; channel point rewards for replays
/// and shoutouts (approved by the caster); everything shown on stream. Nothing here comes from
/// the caster's own view: options are shuffled and never say who the impostors are; whether chat
/// was right is said only once the game has shown it.
/// </summary>
public sealed class TwitchDirector : IDisposable
{
    private readonly CasterDesk _desk;
    private readonly string? _settingsPath, _detectivesPath;
    private readonly HttpClient _http;
    private readonly Func<DateTime> _clock;
    private readonly Random _random;
    private readonly object _lock = new();
    private readonly List<(DateTime Due, string What, Func<Task> Act)> _due = new();
    private readonly List<(DateTime At, string Text)> _log = new();
    private readonly Dictionary<string, Detective> _detectives;
    private readonly List<Redemption> _redemptions = new();
    private readonly Dictionary<string, string> _rewards = new();     // reward id → kind
    private readonly List<TwitchItem> _toReveal = new();
    private readonly HashSet<int> _roundsDone = new();
    private readonly List<TwitchItem> _meetings = new();
    private TwitchEventSub? _events;
    private DateTime _lastLobbyPoll, _lastHot, _nextFake;

    public TwitchSettings Settings { get; }
    public TwitchAuth Auth { get; }
    public ITwitchApi? Api { get; private set; }
    public TwitchUser? User { get; private set; }
    public string? Problem { get; private set; }
    public TwitchItem? Prediction { get; private set; }
    public TwitchItem? Poll { get; private set; }
    public TwitchItem? Vote { get; private set; }
    /// <summary>The results graphic on stream, until when.</summary>
    public (object Data, DateTime Until)? Result { get; private set; }
    /// <summary>The sign-in code waiting to be entered.</summary>
    public (string Code, string Url, DateTime Until, string Device, int Interval)? SignIn { get; private set; }
    private DateTime _nextSignInPoll;

    /// <summary>Saved replays (id, title, lobby), newest first, and playing one (Part 6).</summary>
    public Func<List<(string Id, string Title, string Lobby)>>? Clips { get; set; }
    public Func<string, Task<string>>? PlayReplay { get; set; }
    /// <summary>Listen to Twitch's events once connected (off in tests).</summary>
    public bool StartEvents { get; set; } = true;
    /// <summary>Test mode's pretend audience (votes, chat, redemptions); off in tests.</summary>
    public bool FakeAudience { get; set; } = true;

    public TwitchDirector(CasterDesk desk, string? folder, HttpClient http, Func<DateTime>? clock = null, Random? random = null)
    {
        _desk = desk;
        _http = http;
        _clock = clock ?? (() => DateTime.UtcNow);
        _random = random ?? new Random();
        string? In(string file) => folder == null ? null : Path.Combine(folder, file);
        _settingsPath = In(TwitchSettings.FileName);
        _detectivesPath = In("twitch-detectives.json");
        Settings = TwitchSettings.Load(_settingsPath);
        Auth = new TwitchAuth(http, () => Settings.ClientId, In("twitch-token.json"), _clock);
        _detectives = Files.ReadJson<Dictionary<string, Detective>>(_detectivesPath) ?? new();
        desk.Fed += OnFed;
        desk.Interrupted += it => Later("interrupted " + it.Game, () => GameOverAsync(it.Lobby, it.Game, null, true, new HashSet<string>()));
    }

    public void Save() => Settings.Save(_settingsPath);

    private void Log(string text)
    {
        lock (_lock)
        {
            _log.Insert(0, (_clock(), text));
            if (_log.Count > 120) _log.RemoveAt(_log.Count - 1);
        }
    }

    /// <summary>Something that mustn't stop the rest: when it fails, the log says why.</summary>
    private async Task TryAsync(string what, Func<Task> act)
    {
        try { await act().ConfigureAwait(false); }
        catch (Exception e) { Log($"{what}: {e.Message}"); }
    }

    private Task SayAsync(string text) => TryAsync("Chat", () => Api!.SendChatAsync(text));

    /// <summary>Polls, predictions and channel points need Affiliate or Partner.</summary>
    public bool CanPoll => Api != null && User?.BroadcasterType is "affiliate" or "partner";
    public bool Connected => Api != null;

    // ---- Connecting ---------------------------------------------------------------------------

    /// <summary>Connects (the fake in test mode, else Twitch with the saved sign-in) and says what won't work.</summary>
    public async Task<string> ConnectAsync()
    {
        Disconnect();
        if (Settings.TestMode)
        {
            Api = new FakeTwitchApi();
            User = await Api.MeAsync().ConfigureAwait(false);
            Problem = null;
            await EnsureRewardsAsync().ConfigureAwait(false);
            Log("Test mode: fake Twitch (nothing is sent).");
            return "Test mode: a fake Twitch channel. Votes, chat and redemptions are made up here.";
        }
        if (Settings.ClientId.Length == 0) return Fail("Put your Twitch application's Client ID in first (dev.twitch.tv → Your Console → Register Your Application, client type Public).");
        if (Auth.Token == null) return Fail("Not signed in: press Sign in.");
        try
        {
            await Auth.ValidateAsync().ConfigureAwait(false);
            var api = new HelixApi(_http, Auth, () => Settings.ClientId);
            User = await api.MeAsync().ConfigureAwait(false);
            Api = api;
            var notes = new List<string>();
            if (!CanPoll) notes.Add("This channel isn't Affiliate or Partner: Twitch only lets those run polls, predictions and channel point rewards, so those are off. The !sus chat vote and Chat Detective still work.");
            var missing = Auth.Missing();
            if (missing.Count > 0) notes.Add("Sign in again to allow: " + string.Join(", ", missing) + ".");
            Problem = notes.Count == 0 ? null : string.Join(" ", notes);
            if (StartEvents)
            {
                _events = new TwitchEventSub(api);
                _events.Event += Handle;
                _events.Start();
            }
            await EnsureRewardsAsync().ConfigureAwait(false);
            Log($"Connected as {User.Name} ({(User.BroadcasterType.Length > 0 ? User.BroadcasterType : "not Affiliate/Partner")}).");
            return $"Connected to Twitch as {User.Name}." + (Problem != null ? " " + Problem : "");
        }
        catch (Exception e) { return Fail("Twitch: " + e.Message); }
    }

    private string Fail(string why) { Problem = why; Log(why); return why; }

    public void Disconnect()
    {
        _events?.Dispose();
        _events = null;
        Api = null;
        User = null;
    }

    /// <summary>Signing in: a code to enter at twitch.tv/activate; The Button waits for it.</summary>
    public async Task<string> StartSignInAsync()
    {
        if (Settings.ClientId.Length == 0) return Fail("Put your Twitch application's Client ID in first.");
        try
        {
            var (device, code, url, interval, expires) = await Auth.StartAsync().ConfigureAwait(false);
            SignIn = (code, url, _clock().AddSeconds(expires), device, interval);
            _nextSignInPoll = _clock().AddSeconds(interval);
            return $"Go to {url} signed in as your channel and enter {code}.";
        }
        catch (Exception e) { return Fail("Twitch sign-in: " + e.Message); }
    }

    private async Task SignInTickAsync()
    {
        if (SignIn is not { } s || _clock() < _nextSignInPoll) return;
        if (_clock() > s.Until) { SignIn = null; Fail("The sign-in code ran out: press Sign in again."); return; }
        _nextSignInPoll = _clock().AddSeconds(Math.Max(1, s.Interval));
        try
        {
            if (await Auth.PollAsync(s.Device).ConfigureAwait(false) == null) return;
            SignIn = null;
            Log("Signed in to Twitch as " + Auth.Token!.Login + ".");
            await ConnectAsync().ConfigureAwait(false);
        }
        catch (Exception e) { SignIn = null; Fail("Twitch sign-in: " + e.Message); }
    }

    public void SignOut() { Disconnect(); Auth.SignOut(); Log("Signed out of Twitch."); }

    /// <summary>The two rewards (made by The Button, so it may manage their redemptions).</summary>
    private Task EnsureRewardsAsync() => !CanPoll ? Task.CompletedTask : TryAsync("Channel point rewards", async () =>
    {
        var have = await Api!.RewardsAsync().ConfigureAwait(false);
        foreach (var (kind, title, cost, prompt) in new[]
        {
            ("replay", "Request a replay", Settings.ReplayCost, "Which moment? The caster picks what plays."),
            ("shoutout", "Shoutout a player", Settings.ShoutoutCost, "Which player? Their name as on the tournament list."),
        })
        {
            string? id = have.FirstOrDefault(x => x.Title == title)?.Id;
            if (id == null && Settings.Feature(kind + "Reward")) id = await Api.CreateRewardAsync(title, cost, prompt, inputRequired: kind == "shoutout").ConfigureAwait(false);
            if (id != null) lock (_lock) _rewards[id] = kind;
        }
    });

    // ---- Timing --------------------------------------------------------------------------------

    /// <summary>After the stream delay (0 by default): Twitch acts when viewers see it happen.</summary>
    private void Later(string what, Func<Task> act)
    {
        lock (_lock) _due.Add((_clock().AddSeconds(Math.Max(0, Settings.DelaySeconds)), what, act));
    }

    /// <summary>Once a second: what's due, sign-in, calm moments, round ends, and test mode's fake traffic.</summary>
    public async Task TickAsync()
    {
        await SignInTickAsync().ConfigureAwait(false);
        var now = _clock();
        List<(DateTime Due, string What, Func<Task> Act)> ready;
        lock (_lock) { ready = _due.Where(d => d.Due <= now).ToList(); _due.RemoveAll(d => d.Due <= now); }
        foreach (var d in ready) await TryAsync(d.What, d.Act).ConfigureAwait(false);
        if (Settings.Off || Api == null) return;
        if (Vote is { Status: "open" } v && now >= v.EndsAt) v.Status = "ended";
        if (Api is FakeTwitchApi && FakeAudience) FakeTraffic();
        if (Prediction is { Status: "open" } p && now >= p.EndsAt) p.Status = "locked";
        if (Poll is { Status: "open" } pl && now >= pl.EndsAt.AddSeconds(3)) await PollEndedAsync(pl).ConfigureAwait(false);

        if (SimHold) return;
        var ranking = _desk.Board.Ranking();
        if (ranking.Any(r => r.Online && r.Tier is "must" or "veryHigh")) _lastHot = now;
        var air = _desk.OnAir;
        // Round over (intermission): the MVP poll and Chat Detective shoutouts.
        int round = _desk.Tables.CurrentRound;
        if (air.Layout == "intermission" && round > 0 && _roundsDone.Add(round))
        {
            if (Settings.AutoOn("mvpPoll")) await StartMvpPollAsync().ConfigureAwait(false);
            if (Settings.Feature("detectives")) await DetectiveShoutoutAsync(round).ConfigureAwait(false);
        }
        // A calm moment: "which lobby next?".
        if (Settings.AutoOn("lobbyPoll") && Poll == null && Vote is not { Status: "open" } && air.Layout is "full" or "2up" or "4up" or "grid"
            && (now - _lastHot).TotalSeconds > 20 && (now - _lastLobbyPoll).TotalMinutes >= Settings.LobbyPollEveryMinutes)
            await StartLobbyPollAsync().ConfigureAwait(false);
    }

    // ---- What the games do ----------------------------------------------------------------------

    /// <summary>The lobby predictions follow: picked by the caster, else the one on stream, else the top one.</summary>
    public string? Featured()
    {
        if (Settings.Featured.Length > 0) return Settings.Featured;
        var air = _desk.OnAir;
        if (air.Layout is "full" or "2up" or "4up" or "break" && air.Slots.FirstOrDefault(x => x != null) is { } on) return on;
        return _desk.Board.Ranking().FirstOrDefault(r => r.Online)?.Lobby;
    }

    private static string KeyOf(LobbyPlayer p) => p.Key.Length > 0 ? p.Key : "id:" + p.Id;

    private string? KeyOf(string lobby, JsonElement player)
    {
        if (player.ValueKind != JsonValueKind.Object) return null;
        int id = player.Int("id") ?? -1;
        if (_desk.Board.Lobby(lobby)?.People.GetValueOrDefault(id) is { Key.Length: > 0 } p) return p.Key;
        return player.Str("key") ?? (id >= 0 ? "id:" + id : null);
    }

    /// <summary>Simulated games never start anything on a real channel by themselves (Twitch's own test mode is fine).</summary>
    private bool SimHold => _desk.Simulating && !Settings.TestMode;

    private void OnFed(string lobby, JsonElement m)
    {
        if (Settings.Off || SimHold && CasterDesk.IsSimLobby(lobby)) return;
        string kind = m.Str("kind") ?? "";
        string game = m.Str("game") ?? "";
        switch (kind)
        {
            case "gameStart":
                if (Settings.AutoOn("predictions") && lobby.Same(Featured()))
                    Later("prediction " + game, () => StartGamePredictionAsync(lobby, game));
                break;
            case "meeting":
            {
                var air = _desk.OnAir;
                if (!Settings.AutoOn("meetings") || !air.Has(lobby) || air.Layout == "replay") break;
                // Who's alive now, as the meeting screen shows everyone.
                var people = Alive(lobby);
                int round = m.Int("round") ?? 0;
                Later("meeting " + game, () => StartMeetingAsync(lobby, game, round, people));
                break;
            }
            case "eject":
            {
                string? ejected = m.TryGetProperty("ejected", out var e) ? KeyOf(lobby, e) : null;
                bool? was = m.Bool("wasImpostor");
                Later("eject " + game, () => EjectAsync(lobby, game, ejected, was));
                break;
            }
            case "gameEnd":
            {
                bool abandoned = m.Flag("abandoned");
                var imps = m.TryGetProperty("impostors", out var ip) && ip.ValueKind == JsonValueKind.Array
                    ? ip.EnumerateArray().Select(x => KeyOf(lobby, x)).OfType<string>().ToHashSet()
                    : new();
                if (imps.Count == 0 && _desk.Board.Lobby(lobby) is { } l) imps = l.People.Values.Where(p => p.Imp == true).Select(p => p.Key).ToHashSet();
                string? winner = m.Str("winner");
                Later("game end " + game, () => GameOverAsync(lobby, game, winner, abandoned, imps));
                break;
            }
        }
    }

    /// <summary>Living players (real names, colours) in a lobby, in a random order: nothing about who they are.</summary>
    private List<TwitchOption> Alive(string lobby)
    {
        var l = _desk.Board.Lobby(lobby);
        if (l == null) return new();
        return Shuffle(l.People.Values.Where(p => p.Dead != true).OrderBy(p => p.Id)
            .Select(p => new TwitchOption { Title = _desk.Board.DisplayName(l, p.Id, p.Name), Color = p.Color, Value = KeyOf(p) }));
    }

    private List<TwitchOption> Shuffle(IEnumerable<TwitchOption> options)
    {
        var list = options.ToList();
        for (int i = list.Count - 1; i > 0; i--) { int j = _random.Next(i + 1); (list[i], list[j]) = (list[j], list[i]); }
        return list;
    }

    private List<TwitchOption> Teams(string imp, string crew) => Shuffle(new TwitchOption[] { new() { Title = imp, Icon = "imp", Value = "Impostors" }, new() { Title = crew, Icon = "crew", Value = "Crewmates" } });
    private List<TwitchOption> Lobbies(IEnumerable<string> lobbies, int most) => Shuffle(lobbies.Take(most).Select(l => new TwitchOption { Title = l, Value = l }));

    // ---- Starting things -------------------------------------------------------------------------

    /// <summary>Null when something can be started now; else that it can't (the log says why).</summary>
    private string? Refused(string what, string feature, string starting, bool needsPartner = true)
    {
        string? why = null;
        if (Settings.Off) why = "Twitch is off.";
        else if (!Settings.Feature(feature)) why = "switched off.";
        else if (Api == null) why = "not connected to Twitch.";
        else if (needsPartner && !CanPoll) why = "needs Affiliate or Partner.";
        if (why == null) return null;
        Log($"{what}: {why}");
        return $"Can't start a {starting} now: see the log.";
    }

    /// <summary>
    /// A poll, a prediction or a !sus chat vote, running from now: made on Twitch (a chat vote is
    /// only counted here), its options as Twitch has them.
    /// </summary>
    private async Task OpenAsync(TwitchItem item, int seconds)
    {
        var titles = item.Options.Select(o => o.Title).ToList();
        seconds = item.Type == "prediction" ? TwitchLimits.PredictionSeconds(seconds) : TwitchLimits.PollSeconds(seconds);
        List<TwitchChoice> made = new();
        if (item.Type == "poll") (item.Id, made) = await Api!.CreatePollAsync(item.Title, titles, seconds).ConfigureAwait(false);
        if (item.Type == "prediction") (item.Id, made) = await Api!.CreatePredictionAsync(item.Title, titles, seconds).ConfigureAwait(false);
        foreach (var (o, twitch) in item.Options.Zip(made)) (o.Id, o.Title) = (twitch.Id, twitch.Title);
        item.EndsAt = _clock().AddSeconds(seconds);
        switch (item.Type)
        {
            case "poll": Poll = item; Log("Poll: " + item.Title); break;
            case "prediction": Prediction = item; Log("Prediction: " + item.Title); break;
            default: Vote = item; Log("Chat vote: " + item.Title); break;
        }
    }

    // ---- Predictions ------------------------------------------------------------------------------

    private async Task<string> OpenPredictionAsync(TwitchItem item)
    {
        if (Prediction is { Status: "open" or "locked" } busy)
        {
            Log($"\"{item.Title}\" not started: \"{busy.Title}\" is still running (Twitch allows one at a time).");
            return "A prediction is already running.";
        }
        await OpenAsync(item, Settings.PredictionSeconds).ConfigureAwait(false);
        return "Prediction open: " + item.Title;
    }

    /// <summary>"LJ: Impostors or Crewmates?" for a lobby's game (the featured lobby's, or the one given).</summary>
    public async Task<string> StartGamePredictionAsync(string? lobby = null, string? game = null)
    {
        lobby ??= Featured();
        if (lobby == null) return "No lobby to predict on.";
        if (Refused("Prediction", "predictions", "prediction") is { } why) return why;
        var l = _desk.Board.Lobby(lobby);
        // From the tab: the game it's playing now. At a game's start the lobby says so before its first snapshot.
        if (game == null && l?.Phase is not ("ingame" or "meeting")) return $"{lobby} isn't in a game.";
        game ??= l?.Game;
        if (game == null) return $"{lobby} isn't in a game.";
        return await OpenPredictionAsync(new()
        {
            Type = "prediction", Kind = "game", Lobby = lobby, Game = game,
            Title = TwitchLimits.Cut($"{lobby}: Impostors or Crewmates?", TwitchLimits.PredictionTitle), Options = Teams("Impostors", "Crewmates"),
        }).ConfigureAwait(false);
    }

    /// <summary>Round predictions: "first" (which lobby finishes first) or "moreWins" (more impostor or crew wins).</summary>
    public async Task<string> StartRoundPredictionAsync(string kind)
    {
        if (Refused("Round prediction", "roundPredictions", "prediction") is { } why) return why;
        var playing = _desk.Board.Ranking().Where(r => r.Online && r.Phase is "ingame" or "meeting").Select(r => r.Lobby).ToList();
        bool first = kind == "first";
        if (first && playing.Count < 2) return "It needs two lobbies mid-game.";
        if (playing.Count < 1) return "No lobby is mid-game.";
        return await OpenPredictionAsync(new()
        {
            Type = "prediction", Kind = first ? "first" : "moreWins",
            Title = first ? "Which lobby finishes first?" : "This round: more impostor or crew wins?",
            Options = first ? Lobbies(playing, TwitchLimits.MaxOutcomes) : Teams("More impostor wins", "More crew wins"),
            Endings = first ? new() : playing.ToDictionary(l => l, _ => (string?)null),
        }).ConfigureAwait(false);
    }

    /// <summary>The caster's buttons: lock, cancel (refund), or resolve with an outcome.</summary>
    public async Task<string> PredictionActionAsync(string action, string? outcome = null)
    {
        var p = Prediction;
        if (p == null || Api == null || p.Status is "ended" or "canceled") return "No prediction running.";
        switch (action)
        {
            case "lock":
                await Api.EndPredictionAsync(p.Id, "LOCKED").ConfigureAwait(false);
                p.Status = "locked";
                return "Prediction locked.";
            case "cancel":
                await CancelPredictionAsync(p, "canceled by the caster").ConfigureAwait(false);
                return "Prediction canceled: everyone gets their points back.";
            default:
                var o = p.Options.FirstOrDefault(x => x.Id == outcome || x.Value == outcome);
                if (o == null) return "Pick the outcome that won.";
                await ResolveAsync(p, o).ConfigureAwait(false);
                return $"Prediction resolved: {o.Title}.";
        }
    }

    private async Task ResolveAsync(TwitchItem p, TwitchOption winner)
    {
        if (p.Status == "open") await Api!.EndPredictionAsync(p.Id, "LOCKED").ConfigureAwait(false);
        await Api!.EndPredictionAsync(p.Id, "RESOLVED", winner.Id).ConfigureAwait(false);
        p.Status = "ended";
        ShowResult(new
        {
            type = "prediction", title = p.Title,
            lines = p.Options.Select(o => new { name = o.Title, color = o.Color, icon = o.Icon, pct = p.Pct(o), win = o == winner }).ToList(),
            text = $"{winner.Title}!",
        });
        Log($"Prediction resolved: {winner.Title}.");
    }

    /// <summary>Simulation stopped: anything running about its fake lobbies is cancelled (points refunded) or ended.</summary>
    public async Task ForgetAsync(Func<string, bool> which)
    {
        bool About(TwitchItem? x) => x != null && (x.Lobby != null && which(x.Lobby) || x.Endings.Keys.Any(which) || x.Options.Any(o => which(o.Value)));
        await TryAsync("Stopping simulation", async () =>
        {
            if (Prediction is { Status: "open" or "locked" } p && About(p) && Api != null) await CancelPredictionAsync(p, "simulation stopped").ConfigureAwait(false);
            if (About(Prediction)) Prediction = null;
            if (Poll is { } pl && About(pl)) { if (Api != null) await Api.EndPollAsync(pl.Id).ConfigureAwait(false); Poll = null; }
            if (About(Vote)) Vote = null;
        }).ConfigureAwait(false);
        lock (_lock)
        {
            _meetings.RemoveAll(About);
            _toReveal.RemoveAll(About);
            _due.RemoveAll(d => d.What.Split(' ').Any(which));
        }
        Result = null;
    }

    private async Task CancelPredictionAsync(TwitchItem p, string why)
    {
        await Api!.EndPredictionAsync(p.Id, "CANCELED").ConfigureAwait(false);
        p.Status = "canceled";
        Log($"Prediction canceled ({why}): points refunded.");
    }

    // ---- Meetings: "who's the impostor?" and !sus ------------------------------------------------

    private async Task StartMeetingAsync(string lobby, string game, int round, List<TwitchOption> people)
    {
        if (people.Count < 2) return;
        string mode = Settings.MeetingMode;
        bool poll = (mode is "poll" or "both" || mode == "auto" && people.Count <= TwitchLimits.PollMaxChoices) && Settings.Feature("meetingPolls") && CanPoll && Poll == null;
        bool chat = (mode is "chat" or "both" || mode == "auto" && !poll) && Settings.Feature("chatVote") && Api != null;
        await StartMeetingVoteAsync(lobby, game, round, people, poll, chat).ConfigureAwait(false);
    }

    /// <summary>From the tab: a poll and/or a !sus vote for the lobby on stream (its meeting now).</summary>
    public async Task<string> StartMeetingFromTabAsync(string type)
    {
        var air = _desk.OnAir;
        string? lobby = air.Slots.FirstOrDefault(x => x != null);
        var l = lobby == null ? null : _desk.Board.Lobby(lobby);
        if (l == null || l.Phase != "meeting") return "The lobby on stream isn't in a meeting.";
        bool poll = type == "poll";
        if ((poll ? Refused("Who's the impostor? poll", "meetingPolls", "poll") : Refused("!sus vote", "chatVote", "chat vote", needsPartner: false)) is { } why) return why;
        await StartMeetingVoteAsync(lobby!, l.Game ?? "", l.Round, Alive(lobby!), poll, !poll).ConfigureAwait(false);
        return poll ? "Poll open: who's the impostor?" : "Chat vote open: !sus <name>.";
    }

    private async Task StartMeetingVoteAsync(string lobby, string game, int round, List<TwitchOption> people, bool poll, bool chat)
    {
        async Task Open(string type, List<TwitchOption> options)
        {
            var item = new TwitchItem { Type = type, Kind = "meeting", Title = TwitchLimits.Cut($"Who's the impostor? ({lobby})", TwitchLimits.PollTitle), Options = options, Lobby = lobby, Game = game, Round = round };
            await OpenAsync(item, Settings.MeetingSeconds).ConfigureAwait(false);
            lock (_lock) { _meetings.Add(item); if (_meetings.Count > 20) _meetings.RemoveAt(0); }
        }
        // Up to five: a random five when more are alive (never picked by who they are).
        if (poll && Poll == null)
            await Open("poll", people.Take(TwitchLimits.PollMaxChoices).Select(o => new TwitchOption { Title = o.Title, Color = o.Color, Value = o.Value }).ToList()).ConfigureAwait(false);
        if (!chat) return;
        foreach (var o in people) o.Id = o.Value;
        await Open("chat", people).ConfigureAwait(false);
        await SayAsync($"Who's the impostor in {lobby}? Type !sus and a name: {string.Join(", ", people.Select(p => p.Title))}").ConfigureAwait(false);
    }

    /// <summary>A chat message: "!sus jake" (a name, a first name, an in-game name or a colour) counts once per viewer.</summary>
    public void Chat(string userId, string login, string text)
    {
        if (Vote is not { Status: "open" } v || Settings.Off) return;
        var m = Regex.Match(text.Trim(), @"^!sus\s+(.+)$", RegexOptions.IgnoreCase);
        if (!m.Success) return;
        var pick = MatchPlayer(m.Groups[1].Value, v);
        if (pick == null) return;
        lock (_lock) v.Voters[userId] = (login, pick.Value);
        foreach (var o in v.Options) o.Votes = v.Voters.Values.Count(x => x.Option == o.Value);
    }

    private static string Norm(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]", "");

    private TwitchOption? MatchPlayer(string said, TwitchItem v)
    {
        string n = Norm(said);
        if (n.Length == 0) return null;
        var l = v.Lobby == null ? null : _desk.Board.Lobby(v.Lobby);
        IEnumerable<string> Names(TwitchOption o)
        {
            yield return o.Title;
            yield return o.Title.Split(' ')[0];
            var p = l?.People.Values.FirstOrDefault(x => x.Key == o.Value || "id:" + x.Id == o.Value);
            if (p != null) { yield return p.Name; yield return Colors.Name(p.Color); }
        }
        if (v.Options.FirstOrDefault(o => Names(o).Any(x => Norm(x) == n)) is { } exact) return exact;
        // Three letters or more, when only one player's name starts with them.
        var starts = v.Options.Where(o => Names(o).Any(x => Norm(x).StartsWith(n, StringComparison.Ordinal))).ToList();
        return n.Length >= 3 && starts.Count == 1 ? starts[0] : null;
    }

    private async Task EjectAsync(string lobby, string game, string? ejected, bool? wasImpostor)
    {
        List<TwitchItem> open;
        lock (_lock) open = _meetings.Where(x => !x.Done && x.Lobby == lobby && x.Game == game).ToList();
        foreach (var item in open)
        {
            item.Done = true;
            if (item.Type == "poll" && item.Status == "open") await TryAsync("Ending the poll", () => Api!.EndPollAsync(item.Id)).ConfigureAwait(false);
            item.Status = "ended";
            var top = item.Top;
            string? ejName = ejected == null ? null : item.Options.FirstOrDefault(o => o.Value == ejected)?.Title ?? Alive(lobby).FirstOrDefault(o => o.Value == ejected)?.Title;
            ShowResult(new
            {
                type = "chatThinks", title = "CHAT THINKS", lobby,
                lines = item.Options.OrderByDescending(o => o.Votes).Take(3).Select(o => new { name = o.Title, color = o.Color, pct = item.Pct(o) }).ToList(),
                text = ejName != null ? $"{ejName} was ejected" : "Nobody was ejected",
                // Whether chat was right only when the game itself shows it (confirm ejects on).
                right = Settings.RevealAtEject && top != null && top.Value == ejected ? wasImpostor : null,
            });
            if (top != null) lock (_lock) _toReveal.Add(item);
            if (item == Poll) Poll = null;
        }
    }

    private async Task GameOverAsync(string lobby, string game, string? winner, bool interrupted, HashSet<string> impostors)
    {
        if (interrupted) winner = null;
        // Predictions.
        if (Prediction is { Status: "open" or "locked" } p && Api != null)
        {
            if (p.Kind == "game" && p.Lobby == lobby && p.Game == game)
            {
                if (winner == null) await CancelPredictionAsync(p, $"{game} was interrupted").ConfigureAwait(false);
                else if (p.Options.FirstOrDefault(o => o.Value == winner) is { } o) await ResolveAsync(p, o).ConfigureAwait(false);
            }
            else if (p.Kind == "first" && !interrupted && p.Options.FirstOrDefault(o => o.Value == lobby) is { } first)
                await ResolveAsync(p, first).ConfigureAwait(false);
            else if (p.Endings.TryGetValue(lobby, out var ended) && ended == null)
            {
                if (winner == null) p.Endings.Remove(lobby); else p.Endings[lobby] = winner;
                if (p.Endings.Count == 0) await CancelPredictionAsync(p, "no game finished").ConfigureAwait(false);
                else if (!p.Endings.ContainsValue(null))
                {
                    int imp = p.Endings.Values.Count(x => x == "Impostors"), crew = p.Endings.Values.Count(x => x == "Crewmates");
                    if (imp == crew) await CancelPredictionAsync(p, "a tie").ConfigureAwait(false);
                    else await ResolveAsync(p, p.Options.First(o => o.Value == (imp > crew ? "Impostors" : "Crewmates"))).ConfigureAwait(false);
                }
            }
        }
        // Was chat right? Said now the game has shown the impostors; Chat Detective scores.
        List<TwitchItem> votes;
        lock (_lock) { votes = _toReveal.Where(x => x.Game == game).ToList(); _toReveal.RemoveAll(votes.Contains); }
        if (interrupted) return;
        var lines = new List<object>();
        foreach (var v in votes)
        {
            if (v.Top is { } top) lines.Add(new { name = top.Title, color = top.Color, right = impostors.Contains(top.Value) });
            if (v.Type != "chat" || !Settings.Feature("detectives")) continue;
            lock (_lock)
                foreach (var (viewer, (login, pick)) in v.Voters)
                {
                    if (!_detectives.TryGetValue(viewer, out var d)) _detectives[viewer] = d = new Detective { Login = login, Name = login };
                    d.Guesses++;
                    if (!impostors.Contains(pick)) continue;
                    d.Correct++;
                    d.RoundCorrect[v.Round] = d.RoundCorrect.GetValueOrDefault(v.Round) + 1;
                }
        }
        // (Only changed here, one game at a time: no lock to save them.)
        if (votes.Any(v => v.Type == "chat")) Files.SaveJson(_detectivesPath, _detectives);
        if (lines.Count > 0) ShowResult(new { type = "reveal", title = $"{lobby}: WAS CHAT RIGHT?", lines });
    }

    /// <summary>The best detectives (of a round, or so far), those with the fewest guesses first when level.</summary>
    public List<Detective> Detectives(int? round = null, int take = 10)
    {
        int Correct(Detective d) => round is { } r ? d.RoundCorrect.GetValueOrDefault(r) : d.Correct;
        lock (_lock) return _detectives.Values.Where(d => Correct(d) > 0).OrderByDescending(Correct).ThenBy(d => d.Guesses).Take(take).ToList();
    }

    private async Task DetectiveShoutoutAsync(int round)
    {
        var top = Detectives(round, 3);
        if (top.Count == 0) return;
        ShowResult(new { type = "detectives", title = $"ROUND {round} CHAT DETECTIVES", lines = top.Select(d => new { name = d.Name, n = d.RoundCorrect.GetValueOrDefault(round) }).ToList() }, 15);
        await SayAsync($"Round {round} Chat Detectives: " + string.Join(", ", top.Select(d => $"@{d.Login} ({d.RoundCorrect.GetValueOrDefault(round)})")) + ". Nice sleuthing!").ConfigureAwait(false);
    }

    // ---- Lobby and MVP polls --------------------------------------------------------------------

    /// <summary>Why a poll can't be started now, or null.</summary>
    private string? NoPoll(string what, string feature) =>
        Refused(what, feature, "poll") ?? (Poll != null ? "A poll is already running (Twitch allows one at a time)." : null);

    public async Task<string> StartLobbyPollAsync()
    {
        _lastLobbyPoll = _clock();
        if (NoPoll("Which lobby next?", "lobbyPoll") is { } why) return why;
        var air = _desk.OnAir;
        string? on = air.Layout == "full" ? air.Slots.FirstOrDefault() : null;
        var lobbies = _desk.Board.Ranking().Where(r => r.Online && r.Phase != "menu" && !_desk.IsDown(r.Lobby) && !r.Lobby.Same(on)).Select(r => r.Lobby).ToList();
        if (lobbies.Count < 2) return "It needs two lobbies to choose from.";
        return await OpenPollAsync("lobby", "Which lobby should we watch next?", Lobbies(lobbies, TwitchLimits.PollMaxChoices), Settings.LobbyPollSeconds).ConfigureAwait(false);
    }

    public async Task<string> StartMvpPollAsync()
    {
        if (NoPoll("Round MVP", "mvpPoll") is { } why) return why;
        int round = _desk.Tables.CurrentRound;
        var rows = (round > 0 ? _desk.Tables.Round(round) : _desk.Tables.Overall()).Take(TwitchLimits.PollMaxChoices).ToList();
        if (rows.Count < 2) return "Not enough results for an MVP poll yet.";
        var opts = Shuffle(rows.Select(r => new TwitchOption { Title = r.Name, Color = r.Color, Value = r.Key }));
        return await OpenPollAsync("mvp", round > 0 ? $"Round {round} MVP?" : "Tournament MVP so far?", opts, Settings.MvpPollSeconds).ConfigureAwait(false);
    }

    private async Task<string> OpenPollAsync(string kind, string title, List<TwitchOption> options, int seconds)
    {
        await OpenAsync(new() { Type = "poll", Kind = kind, Title = title, Options = options }, seconds).ConfigureAwait(false);
        return "Poll open: " + title;
    }

    public async Task<string> EndPollAsync()
    {
        var p = Poll;
        if (p == null || Api == null) return "No poll running.";
        await Api.EndPollAsync(p.Id).ConfigureAwait(false);
        await PollEndedAsync(p).ConfigureAwait(false);
        return "Poll ended.";
    }

    private async Task PollEndedAsync(TwitchItem p)
    {
        if (Poll != p) return;
        Poll = null;
        p.Status = "ended";
        if (p.Top is not { } top) return;
        var lines = p.Options.OrderByDescending(o => o.Votes).Select(o => new { name = o.Title, color = o.Color, pct = p.Pct(o), win = o == top }).ToList();
        switch (p.Kind)                                                     // a meeting's is shown at the ejection
        {
            case "lobby":
                // The caster decides: a card with a button to put it on.
                _desk.AddNotice(top.Value, "twitchLobby", "high", $"Chat picked {top.Value} next ({p.Pct(top)}% of {p.Total} votes).", 72, 180, "show:" + top.Value);
                ShowResult(new { type = "poll", title = "CHAT PICKED", lines });
                Log($"Chat picked {top.Value} next: waiting for the caster.");
                break;
            case "mvp":
                ShowResult(new { type = "poll", title = p.Title.ToUpperInvariant(), lines, text = $"Chat's MVP: {top.Title}" }, 15);
                await SayAsync($"Chat's {p.Title.TrimEnd('?')}: {top.Title} with {p.Pct(top)}% of the vote!").ConfigureAwait(false);
                break;
        }
    }

    // ---- Channel points --------------------------------------------------------------------------

    private static readonly string[] Banned =
    {
        "fuck", "shit", "bitch", "cunt", "dick", "cock", "pussy", "nigg", "fag", "retard", "whore", "slut", "rape", "nazi", "kys", "porn", "penis", "vagina",
    };

    /// <summary>The shoutout filter: banned words, even spelled with numbers or symbols.</summary>
    public bool Profane(string text)
    {
        const string written = "013457@$!", meant = "oieastasi";
        string Letters(string s) => Regex.Replace(string.Concat(s.Select(c => written.Contains(c) ? meant[written.IndexOf(c)] : c)).ToLowerInvariant(), "[^a-z]", "");
        string said = Letters(text);
        // A word without letters ("69") is looked for as it's written.
        return Banned.Concat(Settings.BannedWords).Select(w => w.Trim()).Any(w => w.Any(char.IsAsciiLetter)
            ? said.Contains(Letters(w), StringComparison.Ordinal) : w.Length > 0 && text.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    private async Task RedeemedAsync(JsonElement ev)
    {
        string rewardId = ev.TryGetProperty("reward", out var rw) ? rw.Str("id") ?? "" : "";
        string? kind;
        lock (_lock) kind = _rewards.GetValueOrDefault(rewardId);
        if (kind == null) return;                                           // someone else's reward
        var r = new Redemption { Id = ev.Str("id") ?? "", RewardId = rewardId, Kind = kind, User = ev.Str("user_name") ?? ev.Str("user_login") ?? "?", Input = (ev.Str("user_input") ?? "").Trim() };
        if (!Settings.Feature(kind + "Reward")) return;
        if (kind == "shoutout")
        {
            if (Profane(r.Input))
            {
                r.Status = "denied";
                r.Flag = "turned away by the filter";
                await TryAsync("Refund", () => Api!.UpdateRedemptionAsync(rewardId, r.Id, false)).ConfigureAwait(false);
                Log($"Shoutout from {r.User} turned away by the filter (points refunded).");
            }
            else if (FindPlayer(r.Input) is { } p) { r.PlayerKey = p.Key; r.PlayerName = p.Name; }
            else r.Flag = "not on the tournament list";
        }
        lock (_lock) { _redemptions.Insert(0, r); if (_redemptions.Count > 60) _redemptions.RemoveAt(_redemptions.Count - 1); }
        if (r.Status == "waiting") Log($"{r.What} from {r.User}{(r.Input.Length > 0 ? ": " + r.Input : "")} (waiting for you).");
    }

    /// <summary>A roster player by name (full, first name or in-game name).</summary>
    private (string Key, string Name)? FindPlayer(string said)
    {
        string n = Norm(said);
        if (n.Length < 2) return null;
        var rows = _desk.Tables.Overall();
        foreach (var e in _desk.Roster.Entries)
            if (Norm(e.Name) == n || Norm(e.Name.Split(' ')[0]) == n || e.InGameNames.Any(x => Norm(x) == n))
            {
                var row = rows.FirstOrDefault(x => x.Name == e.Name);
                var live = _desk.Board.Ranking().SelectMany(x => x.People).FirstOrDefault(x => _desk.Roster.Match(x.Key, x.Discord, x.Name).Entry == e);
                return (row?.Key ?? live?.Key ?? "name:" + e.Name.ToLowerInvariant(), e.Name);
            }
        return null;
    }

    /// <summary>The caster's answer: approve (a replay plays, or the player's card goes up) or deny (points back).</summary>
    public async Task<string> DecideAsync(string id, bool approve, string? clipId = null)
    {
        Redemption? r;
        lock (_lock) r = _redemptions.FirstOrDefault(x => x.Id == id && x.Status == "waiting");
        if (r == null || Api == null) return "That request is gone.";
        string message;
        if (!approve) message = $"Denied: {r.User}'s points are refunded.";
        else if (r.Kind == "replay")
        {
            clipId ??= Clips?.Invoke().FirstOrDefault().Id;
            if (clipId == null || PlayReplay == null) return "No saved replay to play yet.";
            message = await PlayReplay(clipId).ConfigureAwait(false);
        }
        else
        {
            if (r.PlayerKey == null) return "That isn't a player on the list: deny it, or pick the player in the Players card.";
            message = _desk.ShowPlayerCard(r.PlayerKey, null);
            await SayAsync($"Shoutout to {r.PlayerName}, requested by @{r.User}!").ConfigureAwait(false);
        }
        await Api.UpdateRedemptionAsync(r.RewardId, r.Id, approve).ConfigureAwait(false);
        r.Status = approve ? "approved" : "denied";
        Log($"{r.What} from {r.User}: {(approve ? "approved" : "denied")}.");
        return message;
    }

    // ---- Twitch's events -------------------------------------------------------------------------

    /// <summary>One EventSub notification (real, or test mode's).</summary>
    public void Handle(string type, JsonElement ev)
    {
        try
        {
            switch (type)
            {
                case "channel.chat.message":
                    Chat(ev.Str("chatter_user_id") ?? "", ev.Str("chatter_user_login") ?? "", ev.TryGetProperty("message", out var msg) ? msg.Str("text") ?? "" : "");
                    break;
                case "channel.poll.progress" or "channel.poll.end":
                    if (Poll is { } poll && Counted(poll, ev, "choices") && type == "channel.poll.end") _ = PollEndedAsync(poll);
                    break;
                case "channel.prediction.progress" or "channel.prediction.lock" or "channel.prediction.end":
                    if (Prediction is not { } p || !Counted(p, ev, "outcomes")) break;
                    if (type == "channel.prediction.lock" && p.Status == "open") p.Status = "locked";
                    if (type == "channel.prediction.end" && p.Status is "open" or "locked") p.Status = ev.Str("status") == "canceled" ? "canceled" : "ended";
                    break;
                case "channel.channel_points_custom_reward_redemption.add":
                    Later("redemption", () => RedeemedAsync(ev));
                    break;
            }
        }
        catch (Exception e) { Log($"{type}: {e.Message}"); }
    }

    /// <summary>Takes the votes and points an event brings for a poll or prediction; false when it's about another one.</summary>
    private static bool Counted(TwitchItem item, JsonElement ev, string options)
    {
        if (ev.Str("id") != item.Id) return false;
        foreach (var c in ev.GetProperty(options).EnumerateArray())
            if (item.Options.FirstOrDefault(o => o.Id == c.Str("id")) is { } o)
            {
                o.Votes = c.Long("votes") ?? c.Long("users") ?? o.Votes;
                o.Points = c.Long("channel_points") ?? o.Points;
            }
        return true;
    }

    // ---- Test mode: a pretend audience ----------------------------------------------------------

    private static readonly string[] FakeViewers = { "sus_hunter", "ventwatcher", "crewmate4life", "emergencybtn", "taskmaster99", "redwasvented", "skeldwalker", "o2fixer", "polusfan", "miramira", "cafeteriaguy", "cardswipe", "lightsoff", "admintable", "medscanner", "asteroidpro" };

    private void FakeTraffic()
    {
        var now = _clock();
        // Votes trickle in on the poll, points on the prediction, !sus in chat (picked at random: test mode knows nothing either).
        if (Poll is { Status: "open" } p)
            foreach (var o in p.Options) o.Votes += _random.Next(0, 4);
        if (Prediction is { Status: "open" } pr)
            foreach (var o in pr.Options) { int n = _random.Next(0, 3); o.Votes += n; o.Points += n * _random.Next(50, 2000); }
        if (Vote is { Status: "open" } v && v.Options.Count > 0)
            for (int i = _random.Next(0, 4); i > 0; i--)
            {
                var who = FakeViewers[_random.Next(FakeViewers.Length)];
                Chat("fake-" + who, who, "!sus " + v.Options[_random.Next(v.Options.Count)].Title.Split(' ')[0]);
            }
        // Now and then someone spends points.
        if (_nextFake == default) _nextFake = now.AddSeconds(20);
        if (now >= _nextFake && _rewards.Count > 0)
        {
            _nextFake = now.AddSeconds(_random.Next(45, 120));
            var (rid, kind) = _rewards.ElementAt(_random.Next(_rewards.Count));
            string input = kind == "replay" ? "that last kill!" : _random.Next(5) == 0 ? "sh1t player" : _desk.Roster.Entries.Count > 0 ? _desk.Roster.Entries[_random.Next(_desk.Roster.Entries.Count)].Name.Split(' ')[0] : "nobody";
            var who = FakeViewers[_random.Next(FakeViewers.Length)];
            Handle("channel.channel_points_custom_reward_redemption.add", JsonSerializer.SerializeToElement(new { id = "fake" + now.Ticks, user_login = who, user_name = who, user_input = input, reward = new { id = rid, title = kind } }));
        }
    }

    // ---- What the tab and the stream show --------------------------------------------------------

    private void ShowResult(object data, double seconds = 10) => Result = (data, _clock().AddSeconds(seconds));

    private object View(TwitchItem i) => new
    {
        i.Type, i.Kind, i.Title, i.Status, i.Lobby, i.Game,
        Left = Math.Max(0, (int)Math.Ceiling((i.EndsAt - _clock()).TotalSeconds)),
        i.Total,
        Voters = i.Type == "chat" ? i.Voters.Count : i.Options.Sum(o => o.Votes),
        Options = i.Options.Select(o => new { o.Id, o.Title, o.Color, o.Icon, o.Value, o.Votes, o.Points, Pct = i.Pct(o) }).ToList(),
    };

    /// <summary>The graphic on stream: what's running now (a meeting vote first), and the last result for a few seconds.</summary>
    public object? Overlay()
    {
        if (Settings.Off || Api == null) return null;
        var now = _clock();
        // A meeting's vote or poll only while its lobby is on stream (never between rounds).
        var air = _desk.OnAir;
        bool between = air.Layout is "intermission" or "slate";
        bool Shown(TwitchItem? x) => (x is { Status: "open" } or { Type: "prediction", Status: "locked" }) && (x.Kind != "meeting" || !between && air.Has(x.Lobby ?? ""));
        var active = new[] { Vote, Poll, Prediction }.FirstOrDefault(Shown);
        return new
        {
            active = active == null ? null : View(active),
            result = Result is { } r && now < r.Until ? r.Data : null,
            detectives = Settings.Feature("detectives") ? Detectives(null, 5).Select(d => new { name = d.Name, n = d.Correct }).ToList() : null,
        };
    }

    public object State()
    {
        List<object> log, reds;
        lock (_lock)
        {
            log = _log.Take(40).Select(l => (object)new { At = l.At.ToString("o"), l.Text }).ToList();
            reds = _redemptions.Take(20).Select(r => (object)new { r.Id, r.Kind, r.User, r.Input, r.PlayerName, r.Flag, r.Status }).ToList();
        }
        return new
        {
            Settings.Off, Settings.TestMode, Settings.ClientId, Settings.DelaySeconds, Settings.Featured, Settings.MeetingMode, Settings.RevealAtEject,
            Settings.PredictionSeconds, Settings.MeetingSeconds,
            Features = Settings.Features, Auto = Settings.Auto, Names = TwitchSettings.FeatureNames,
            Connected, User = User == null ? null : new { User.Name, Type = User.BroadcasterType },
            SignedIn = Auth.Token != null,
            SignIn = SignIn is { } s ? new { s.Code, s.Url } : null,
            Events = _events?.State, EventsProblem = _events?.Problem,
            Problem,
            FeaturedNow = Featured(),
            Prediction = Prediction is { Status: "open" or "locked" } p ? View(p) : null,
            Poll = Poll is { } poll ? View(poll) : null,
            Vote = Vote is { Status: "open" } v ? View(v) : null,
            Redemptions = reds,
            Clips = (Clips?.Invoke() ?? new()).Take(15).Select(c => new { c.Id, c.Title, c.Lobby }).ToList(),
            Detectives = Detectives(null, 10).Select(d => new { d.Name, d.Correct, d.Guesses }).ToList(),
            Log = log,
        };
    }

    public void Dispose() => Disconnect();
}

/// <summary>Test mode: a pretend Twitch channel (an Affiliate) that takes everything and sends nothing.</summary>
public sealed class FakeTwitchApi : ITwitchApi
{
    private int _n;
    public List<string> Calls { get; } = new();
    public List<string> ChatSent { get; } = new();
    public string BroadcasterType { get; set; } = "affiliate";
    private string Id(string kind) => $"{kind}-{++_n}";

    public Task<TwitchUser> MeAsync() => Task.FromResult(new TwitchUser("1", "test_channel", "Test channel", BroadcasterType));

    private Task<(string, List<TwitchChoice>)> Create(string kind, string choice, string title, IList<string> choices, int most, int seconds)
    {
        Calls.Add($"{kind} {title} [{string.Join("|", choices)}] {seconds}");
        return Task.FromResult((Id(kind), TwitchLimits.Choices(choices, most).Select(c => new TwitchChoice(Id(choice), c)).ToList()));
    }

    public Task<(string Id, List<TwitchChoice> Choices)> CreatePollAsync(string title, IList<string> choices, int seconds) => Create("poll", "choice", title, choices, TwitchLimits.PollMaxChoices, seconds);
    public Task<(string Id, List<TwitchChoice> Outcomes)> CreatePredictionAsync(string title, IList<string> outcomes, int seconds) => Create("prediction", "outcome", title, outcomes, TwitchLimits.MaxOutcomes, seconds);
    public Task EndPollAsync(string id) { Calls.Add("endpoll " + id); return Task.CompletedTask; }
    public Task EndPredictionAsync(string id, string status, string? winningOutcomeId = null) { Calls.Add($"{status.ToLowerInvariant()} {id}{(winningOutcomeId != null ? " " + winningOutcomeId : "")}"); return Task.CompletedTask; }
    public Task<List<TwitchChoice>> RewardsAsync() => Task.FromResult(new List<TwitchChoice>());
    public Task<string> CreateRewardAsync(string title, int cost, string prompt, bool inputRequired) { Calls.Add($"reward {title} {cost}"); return Task.FromResult(Id("reward")); }
    public Task UpdateRedemptionAsync(string rewardId, string redemptionId, bool fulfilled) { Calls.Add($"{(fulfilled ? "fulfilled" : "refunded")} {redemptionId}"); return Task.CompletedTask; }
    public Task SendChatAsync(string text) { ChatSent.Add(text); return Task.CompletedTask; }
    public Task SubscribeAsync(string type, string sessionId) { Calls.Add("subscribe " + type); return Task.CompletedTask; }
}
