using TournamentTracker.Broadcast;
using TournamentTracker.Stats;

namespace TournamentTracker.App.Broadcast;

/// <summary>A notification card: one play in one lobby, updated in place when it happens again.</summary>
public sealed class Card
{
    public string Id { get; set; } = "";
    public string Lobby { get; set; } = "";
    public string Rule { get; set; } = "";
    public string Tier { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime At { get; set; }
    public DateTime Updated { get; set; }
    public int Repeats { get; set; } = 1;
    public int? Crew { get; set; }
    public int? Imps { get; set; }
    public int? TaskPct { get; set; }
    public double Value { get; set; }
    /// <summary>When it happened while its lobby was on stream (the SHOWN badge), or when it was put on.</summary>
    public DateTime? ShownAt { get; set; }
    public string? ShownHow { get; set; }
    public bool Dismissed { get; set; }
    /// <summary>The event behind it, as the lobby sent it (kill positions etc., for the replay later).</summary>
    public JsonElement? Source { get; set; }
    /// <summary>The replay clip saved for it, and how that's going ("saving", "ready", "failed").</summary>
    public string? ClipId { get; set; }
    public string? ClipState { get; set; }
    /// <summary>The play it's about, once per time it happened (empty: a desk card).</summary>
    internal string PlayKey = "";
    /// <summary>A card from the desk itself (a lobby down or back, a game interrupted), not a play: kept until <see cref="Expires"/>.</summary>
    public bool System { get; set; }
    public DateTime Expires { get; set; } = DateTime.MaxValue;
    /// <summary>An interrupted game waiting for the caster's decision (its id).</summary>
    public string? Interruption { get; set; }
    /// <summary>A button on a desk card: "show:LJ" puts that lobby on (e.g. chat's pick for the next lobby).</summary>
    public string? Action { get; set; }

    /// <summary>A copy as it is now (taken under the desk's lock, read after it's let go).</summary>
    internal Card Snapshot() => (Card)MemberwiseClone();
}

/// <summary>What's on stream: one lobby full screen, two side by side, or four.</summary>
public sealed class OnAir
{
    /// <summary>"full", "2up", "4up", "grid", "break", "cam" (a lobby's player camera), "cams" (2–4 lobbies' player cameras at once), "intermission", "slate" (be right back), "soon" (starting soon), "replay" or "none".</summary>
    public string Layout { get; set; } = "none";
    public List<string?> Slots { get; set; } = new();
    /// <summary>Who set it: "button" (a click here) or "obs" (switched in OBS).</summary>
    public string By { get; set; } = "button";
    /// <summary>The OBS scene that's live, when OBS is connected.</summary>
    public string? Scene { get; set; }
    public DateTime Since { get; set; }
    /// <summary>How this switch goes on: "cut", "swoosh" or "fade" (null: as usual, a swoosh for lobbies and a cut for cameras).</summary>
    public string? Transition { get; set; }

    /// <summary>How many lobbies the caster picks for a layout (the grid and the camera layouts find their own places); 0: a screen of its own, with no lobby in it.</summary>
    public static int SlotsFor(string layout) => layout switch { "4up" or "cams" => 4, "2up" => 2, "full" or "grid" or "break" or "cam" => 1, _ => 0 };

    /// <summary>The lobbies in it, without the empty places.</summary>
    public IEnumerable<string> Lobbies => Slots.OfType<string>();

    /// <summary>A layout with lobbies' pictures (not intermission, be right back, starting soon, a replay or nothing).</summary>
    public bool HasPictures => SlotsFor(Layout) > 0;

    /// <summary>Several lobbies' whole maps, each in its own tile.</summary>
    public bool IsMulti => Layout is "2up" or "4up" or "grid";

    /// <summary>A player camera layout (one lobby's, or several at once).</summary>
    public bool IsCam => Layout is "cam" or "cams";

    /// <summary>"LIVE (full)", "LIVE (2-up, slot 1)", "LIVE (quad, slot 2)", "REPLAY", or null when not on.</summary>
    public string? Label(string lobby)
    {
        int i = Slots.FindIndex(s => s.Same(lobby));
        if (i < 0) return null;
        return Layout switch
        {
            "full" => "LIVE (full)",
            "2up" => $"LIVE (2-up, slot {i + 1})",
            "4up" => $"LIVE (quad, slot {i + 1})",
            "grid" => $"LIVE (grid, tile {i + 1})",
            "break" => "LIVE (sponsor break)",
            "cam" => "LIVE (player cam)",
            "cams" => $"LIVE (player cams, {i + 1})",
            "replay" => "REPLAY",
            _ => null,
        };
    }

    public bool Has(string lobby) => Label(lobby) != null;

    /// <summary>On stream now, live (not its replay).</summary>
    public bool Live(string lobby) => Layout != "replay" && Has(lobby);
}

/// <summary>
/// The caster tab's brain: takes every lobby's feed (or the simulator's), ranks the lobbies,
/// keeps the notification cards (one per play, merged), the history, and what's on stream.
/// Only on the PC with the administration code; may show impostors, so it never goes anywhere else.
/// </summary>
public sealed partial class CasterDesk : IDisposable
{
    private const int KeepHistory = 200;
    private readonly object _lock = new();
    private readonly Func<DateTime> _clock;
    private readonly PriorityConfigFile _file;
    private readonly Func<PriorityConfig> _config;
    private readonly List<Card> _cards = new();
    private readonly List<Card> _history = new();
    private long _cardSeq;
    private OnAir _onAir = new();
    private FeedSimulator? _sim;
    private Timer? _simTimer, _tick;

    /// <summary>What the desk keeps about a lobby, besides how its game stands (the board) and its health. Under the desk's lock.</summary>
    private sealed class Kept
    {
        /// <summary>Its voice as its referee's Button last reported it.</summary>
        public (JsonElement Data, DateTime At)? Voice;
        /// <summary>Its host's Twitch channel.</summary>
        public string? Twitch;
        /// <summary>The feed version its mod sends.</summary>
        public int? Version;
        /// <summary>Down a second ago, and the LOBBY DOWN card for it.</summary>
        public bool Down;
        public Card? DownCard;
        /// <summary>The outage auto switch or the caster has dealt with, by when it started.</summary>
        public DateTime? Handled;
        /// <summary>The game it's playing.</summary>
        public (string Game, int Round)? Playing;
        /// <summary>What its host was last asked for (the sound, the camera's player), and when.</summary>
        public (string Ask, DateTime At)? Sound, Cam;
        /// <summary>Who its camera should follow (null: it picks by itself), for which game: ids are reused.</summary>
        public (int? Pick, string? Game)? CamPick;

        /// <summary>Its LOBBY DOWN card goes.</summary>
        public void CardGone(DateTime now)
        {
            if (DownCard != null) DownCard.Expires = now;
            DownCard = null;
        }
    }
    private readonly Dictionary<string, Kept> _kept = new(StringComparer.OrdinalIgnoreCase);

    private Kept Of(string lobby)
    {
        if (!_kept.TryGetValue(lobby, out var k)) _kept[lobby] = k = new();
        return k;
    }

    /// <summary>The lobbies something is kept for, with it (taken under the desk's lock, looked at after).</summary>
    private List<(string Lobby, T Value)> KeptFor<T>(Func<Kept, T?> what) where T : struct
    {
        lock (_lock) return _kept.Where(kv => what(kv.Value) != null).Select(kv => (kv.Key, what(kv.Value)!.Value)).ToList();
    }

    public LobbyBoard Board { get; }
    /// <summary>Every lobby's recent screen positions, for replays.</summary>
    public Tracks Tracks { get; } = new();
    /// <summary>A new card (replays save a clip for kills from here).</summary>
    public event Action<Card>? CardMade;

    /// <summary>Called to put lobbies on stream (this drives OBS). Gets the new on-air state.</summary>
    public Action<OnAir>? Switch { get; set; }
    private readonly object _switchLock = new();

    /// <summary>
    /// Hands a new on-air state to <see cref="Switch"/>, in the order the desk took them: two presses
    /// at once (the Stream Deck and the desk, say) are served on two threads, and the older one
    /// could otherwise reach OBS last. One that's already been replaced isn't sent at all.
    /// </summary>
    private void Raise(OnAir next)
    {
        bool byHand = next.By is "button" or "deck";
        lock (_switchLock)
        {
            if (!ReferenceEquals(next, OnAir)) return;
            // What was on before a switch by hand, for Undo.
            if (byHand && _raised != null && _raised.Layout is not ("none" or "replay") && !SameAir(_raised, next)) _previous = _raised;
            _raised = next;
            Switch?.Invoke(next);
        }
        // The caster's own switch: a camera armed for another lobby doesn't cut over it later.
        if (byHand) DropArmed(next);
    }

    private OnAir? _raised, _previous;

    private static bool SameAir(OnAir a, OnAir b) => a.Layout == b.Layout && a.Slots.SequenceEqual(b.Slots, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Nothing to undo from here on (after Panic's own undo, say). With <paramref name="only"/>: only when
    /// that is what Undo would put back (a switch made since stays undoable).
    /// </summary>
    public void ForgetBack(OnAir? only = null) { lock (_switchLock) if (only == null || ReferenceEquals(_previous, only)) _previous = null; }

    /// <summary>Undo a switch by hand: what was on before it, on stream again. Null when there's nothing to go back to.</summary>
    public OnAir? Back(string by = "deck")
    {
        OnAir? back;
        lock (_switchLock) { back = _previous; _previous = null; }
        return back == null ? null : Restore(back, by);
    }

    /// <summary>The tournament's players: real names for everyone in the lobbies.</summary>
    public Roster Roster { get; }

    /// <summary>Every finished game (the stats database), standings and storyline notes.</summary>
    public GameArchive Archive { get; }
    public Tables Tables { get; }
    public Storylines Storylines { get; }
    /// <summary>Sponsors, where they show, and the log of every appearance.</summary>
    public SponsorBook Sponsors { get; }
    /// <summary>Banners for plays in lobbies that aren't on screen.</summary>
    public AlertQueue Alerts { get; }
    /// <summary>The production team's "Show this" suggestions from the Watch page (Suggestions on the Live desk).</summary>
    public SuggestionBox Suggestions { get; }
    /// <summary>Each lobby's recent events in words, for the Watch page's feed.</summary>
    public LobbyEvents Events { get; }
    private readonly HashSet<string> _alerted = new();

    /// <summary>Each lobby's voice as its referee's Button reports it: sending, Discord and Among Us found, levels, mic.</summary>
    public List<object> VoiceState()
    {
        var voices = KeptFor(k => k.Voice).ToDictionary(x => x.Lobby, x => x.Value, StringComparer.OrdinalIgnoreCase);
        return Board.Ranking().Select(r => r.Lobby).Union(voices.Keys, StringComparer.OrdinalIgnoreCase).Select(l =>
        {
            if (!voices.TryGetValue(l, out var v)) return (object)new { Lobby = l, Online = false, Reported = false };
            var d = v.Data;
            return new
            {
                Lobby = l, Online = Fresh(v.At), Reported = true,
                Sending = d.Flag("sending"), Problem = d.Str("problem"),
                Discord = d.Str("discord"), Game = d.Str("game"), VoiceDb = d.Num("voiceDb") ?? -60, GameDb = d.Num("gameDb") ?? -60, OutDb = d.Num("outDb"), Mic = d.Flag("mic"),
                Ago = SecondsSince(v.At),
            };
        }).ToList();
    }

    /// <summary>A voice report still counts: the page sends one a second.</summary>
    private bool Fresh(DateTime voiceAt) => (_clock() - voiceAt).TotalSeconds < 5;

    /// <summary>
    /// How loud the lobby's voice stream is as its host's page sends it (dB; the level leaving the
    /// page, or for an older Button the louder of its Discord and Among Us levels), or null when
    /// the host isn't sending it or hasn't reported lately.
    /// </summary>
    public double? VoiceSentDb(string lobby)
    {
        lock (_lock)
            return _kept.GetValueOrDefault(lobby)?.Voice is { } v && Fresh(v.At) && v.Data.Flag("sending")
                ? v.Data.Num("outDb") ?? Math.Max(v.Data.Num("voiceDb") ?? -100, v.Data.Num("gameDb") ?? -100) : null;
    }

    /// <summary>The tournament's scored game records (the organiser view's shared results).</summary>
    public Func<IReadOnlyList<GameRecord>>? ExternalGames { get; set; }
    public Func<int> Advance { get; set; } = () => 5;
    public Func<int> GamesPerRound { get; set; } = () => 3;

    /// <summary>The scored games standings come from: the tournament's, plus the simulator's in simulation mode.</summary>
    public IReadOnlyList<GameRecord> Games
    {
        get
        {
            var list = new List<GameRecord>(ExternalGames?.Invoke() ?? Array.Empty<GameRecord>());
            if (_sim is { } sim) list.AddRange(sim.Games);
            // Interrupted games stay out of the standings until the caster counts them.
            HashSet<(string, int)> held;
            lock (_lock) held = _interruptions.Where(i => i.Decision != "count").Select(i => (i.Game, i.Round)).ToHashSet();
            if (held.Count > 0) list.RemoveAll(g => held.Contains((g.Name, g.Round)));
            return list;
        }
    }

    public CasterDesk(string? configPath, Func<DateTime>? clock = null, PriorityConfig? config = null, string? rosterPath = null, string? dataFolder = null)
    {
        string? In(string name) => dataFolder == null ? null : System.IO.Path.Combine(dataFolder, name);
        _clock = clock ?? (() => DateTime.UtcNow);
        Roster = new Roster(rosterPath);
        Archive = new GameArchive(In("broadcast-games"), clock);
        Tables = new Tables(() => Games, Roster, () => Advance(), () => GamesPerRound());
        Storylines = new Storylines(Archive, Tables, In("notes-state.json"));
        HealthPath = In(HealthSettings.FileName);
        HealthConfig = HealthSettings.Load(HealthPath);
        Health = new LobbyHealth(_clock, () => HealthConfig);
        Sponsors = new SponsorBook(dataFolder, _clock) { Hold = () => Simulating };
        Alerts = new AlertQueue(_clock, In("alerts.json"));
        Graphics = new GraphicsQueue(_clock);
        Replays = new GameReplays(In("game-replays"), clock);
        _file = new PriorityConfigFile(configPath);
        _config = config == null ? () => _file.Refresh() : () => config;
        Board = new LobbyBoard(_config, _clock) { RosterName = (key, discord, name) => Roster.Match(key, discord, name).Entry?.Name };
        Board.PlayChanged += OnPlay;
        Suggestions = new SuggestionBox(_clock, () => OnAir, CamPick);
        Events = new LobbyEvents(_clock, Board);
        Fed += Events.Add;
        _numbersPath = In(NumbersFile);
        LoadNumbers();
        if (clock == null) _tick = Every(1000, Tick, first: 1000);
    }

    /// <summary>
    /// A timer that does one tick at a time: a slow one (the 5 s standings update late in the day) is skipped
    /// over, not run twice at once, or two ticks would make the same automatic switch together.
    /// </summary>
    private static Timer Every(int ms, Action tick, int first)
    {
        int busy = 0;
        return new Timer(_ =>
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try { tick(); } catch (Exception) { }
            finally { Volatile.Write(ref busy, 0); }
        }, null, first, ms);
    }

    /// <summary>Whole seconds left until then, rounded up; 0 once it's passed.</summary>
    private int SecondsTo(DateTime at) => Math.Max(0, (int)Math.Ceiling((at - _clock()).TotalSeconds));
    /// <summary>Whole seconds since then.</summary>
    private int SecondsSince(DateTime at) => Math.Max(0, (int)(_clock() - at).TotalSeconds);

    public bool Simulating => _sim != null;

    // ---- Feed in ------------------------------------------------------------------------

    public void Apply(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            Apply(doc.RootElement);
        }
        catch (Exception) { /* one bad message doesn't stop the rest */ }
    }

    public void Apply(JsonElement item)
    {
        try
        {
            if (item.Str("lobby") is { Length: > 0 } lobby) Take(lobby, item, item.Str("type") ?? "");
        }
        catch (Exception) { }
    }

    private void Take(string lobby, JsonElement item, string type)
    {
        var now = _clock();
        // Sent again after a drop: each message once, in order.
        if (!FirstTime(lobby, item)) return;
        // How up to date the host's mod is (the broadcast feed's version).
        if (FeedProtocol.FromMod(type)) lock (_lock) Of(lobby).Version = FeedProtocol.VersionOf(item);
        switch (type)
        {
            case FeedProtocol.Types.Skip: return;
            case FeedProtocol.Types.Snap or FeedProtocol.Types.Event: NumberOf(lobby); break;
            case FeedProtocol.Types.Host:
                lock (_lock) Of(lobby).Twitch = TwitchHandle(item.Str("twitch"));
                return;
            case FeedProtocol.Types.Health:
                if (item.Str("video") is { } video) Health.Video(lobby, video, item.Str("data"));
                return;
        }
        // Older than a few seconds (held back by a drop, or very late): it still counts for the
        // stats with its own time, but nothing shows it as live.
        DateTime? late = null;
        if (item.Long("t") is { } ms && ms > 0)
        {
            Tracks.Arrived(lobby, ms, now);
            bool resent = item.TryGetProperty("re", out var re) && re.ValueKind is JsonValueKind.True or JsonValueKind.Number;
            if (type != FeedProtocol.Types.Voice) Health.Data(lobby, ms, resent);
            if (Tracks.ToCaster(lobby, ms) is { } at && (now - at).TotalSeconds > HealthConfig.StaleSeconds) late = at;
        }
        switch (type)
        {
            case FeedProtocol.Types.Voice:
                if (late != null) return;
                lock (_lock) Of(lobby).Voice = (item.Clone(), now);
                bool on = item.Flag("on");
                Health.Audio(lobby, on && item.Flag("sending"), item.Num("voiceDb") ?? -60, item.Num("gameDb") ?? -60, on ? item.Str("problem") : null);
                return;
            case FeedProtocol.Types.Replay:
                // Red Alert's own copy of the game's replay (kept even if the host drops out).
                Replays.Add(lobby, item, IsSimLobby(lobby));
                return;
            case FeedProtocol.Types.Track:
                if (late == null) Tracks.Add(lobby, item, now);
                return;
        }
        if (late == null) Board.Apply(item);
        else if (type != FeedProtocol.Types.Event) return;
        Archive.Feed(lobby, item, p => WhoIs(lobby, p), late ?? now);
        TrackGame(lobby, item, late ?? now);
        if (late == null && type == FeedProtocol.Types.Event) Fed?.Invoke(lobby, item);
    }

    private static string PlayKey(string lobby, Play play) => lobby + "|" + play.Key + "|" + play.At.Ticks;

    private void OnPlay(string lobby, Play play)
    {
        var c = _config();
        var rule = c.Rule(play.Rule);
        // Cards only for what's worth a look (medium and up); the ranking still counts the rest.
        if (!rule.On || rule.Points < c.Tiers.Medium) return;
        var live = Board.Lobby(lobby);
        string key = PlayKey(lobby, play);
        // Off-screen banners: once per play (a meeting once its caller is known).
        string? alert = AlertQueue.KindOf(play.Rule, play.Text);
        Card? card;
        bool made;
        lock (_lock)
        {
            card = _cards.FirstOrDefault(x => x.PlayKey == key);
            made = card == null;
            if (card == null) _cards.Add(card = new Card { Id = "c" + (++_cardSeq), Lobby = lobby, Rule = play.Rule, At = play.At, PlayKey = key });
            card.Tier = c.TierOf(rule.Points);
            card.Text = play.Text;
            card.Updated = _clock();
            card.Repeats = play.Repeats;
            card.Source = play.Source;
            card.Crew = live?.Crew;
            card.Imps = live?.Imps;
            card.TaskPct = live?.TaskPct;
            card.Value = rule.Points;
            card.Dismissed = false;
            NoteShown(card);
            if (_onAir.Live(lobby) || alert != null && !_alerted.Add(key + "|" + alert)) alert = null;
            if (_alerted.Count > 2000) _alerted.Clear();
        }
        if (alert != null) Alerts.Push(lobby, alert, play.Text);
        if (made) CardMade?.Invoke(card);
    }

    /// <summary>Notes a card's replay clip.</summary>
    public void SetClip(string cardId, string clipId, string state)
    {
        lock (_lock)
        {
            if (Find(cardId) is not { } card) return;
            card.ClipId = clipId;
            card.ClipState = state;
        }
    }

    /// <summary>A replay of <paramref name="lobby"/> is on stream.</summary>
    public void ReplayOn(string lobby)
    {
        lock (_lock) _onAir = Air("replay", lobby);
    }

    // ---- Simulation -----------------------------------------------------------------------

    /// <summary>A lobby made up by the simulator (SIM-1, SIM-2…).</summary>
    public static bool IsSimLobby(string? lobby) => FeedSimulator.IsSim(lobby);

    /// <summary>
    /// Simulation stopped and the desk is clean: everything else made for its fake lobbies (OBS
    /// sources, clips, montages, Twitch) goes now. Gets which lobbies were fake.
    /// </summary>
    public event Action<Func<string, bool>>? SimStopped;

    /// <summary>
    /// Simulation mode: four fake lobbies (SIM-1…SIM-4) feed the desk, so the tab and switching can
    /// be tried without games. Turning it off removes every trace of them: lobbies, cards, history,
    /// alerts, health, voice, games and standings (on disk too), and whatever on stream was theirs.
    /// Nothing in OBS is switched: a scene only changes when you click.
    /// </summary>
    public void Simulate(bool on)
    {
        bool was;
        lock (_lock)
        {
            was = Simulating;
            _simTimer?.Dispose();
            _simTimer = null;
            _sim = on ? new FeedSimulator(_clock(), 4, Environment.TickCount) : null;
            Roster.Extra.Clear();
            if (on)
            {
                Roster.Extra.AddRange(FeedSimulator.SimRoster());
                _simTimer = Every(500, SimTick, first: 0);
            }
        }
        if (!on && was) ForgetSim();
    }

    /// <summary>Removes everything the simulator left (public for tests).</summary>
    public void ForgetSim()
    {
        Func<string, bool> sim = IsSimLobby;
        bool SimAir(OnAir? air) => air != null && air.Lobbies.Any(sim);
        Board.Forget(sim);
        lock (_numbered) _numbered.RemoveKeys(sim);
        Tracks.Forget(sim);
        Health.Forget(sim);
        Alerts.Forget(sim);
        Archive.Forget(sim);
        Tables.Forget(sim);
        Replays.Forget(sim);
        Suggestions.Forget(sim);
        Events.Forget(sim);
        lock (_lock)
        {
            _cards.RemoveAll(c => sim(c.Lobby));
            _history.RemoveAll(c => sim(c.Lobby));
            _alerted.RemoveWhere(IsSimLobby);
            _kept.RemoveKeys(sim);
            _received.RemoveKeys(sim);
            _armed.RemoveAll(x => sim(x.Lobby));
            _interruptions.RemoveAll(i => sim(i.Lobby));
            _prompts.RemoveAll(x => sim(x.Table.Lobby));
            _savedTables.RemoveAll(x => sim(x.Lobby));
            // Auto grid's suggestion with their lobbies goes as a whole (the caster's own Preview keeps the rest).
            if (_autoPick != null && _autoPick.Slots.Any(sim)) DropSuggestion();
            if (_preview.Slots.Any(sim)) _preview = new PreviewState { Slots = _preview.Slots.Where(x => !sim(x)).ToList(), Chosen = _preview.Chosen };
            // Whatever on stream was theirs: the desk forgets it, OBS stays where it is.
            if (SimAir(_onAir))
            {
                bool left = _onAir.Lobbies.Any(x => !sim(x));
                _onAir = left ? new OnAir { Layout = _onAir.Layout, Slots = _onAir.Slots.Select(x => IsSimLobby(x) ? null : x).ToList(), Scene = _onAir.Scene, By = _onAir.By, Since = _onAir.Since }
                    : new OnAir { Scene = _onAir.Scene, Since = _clock() };
            }
            _before.RemoveKeys(layout => SimAir(_before[layout]));
            if (SimAir(_beforeGrid)) _beforeGrid = null;
            if (SimAir(_gridOver)) _gridOver = null;
            _autoDeclined = null;
        }
        if (IsSimLobby(LiveDuringIntermission)) LiveDuringIntermission = null;
        if (IsSimLobby(Break?.Lobby)) { Break = null; Sponsors.End("break"); }
        if (IsSimLobby(_replayCard?.Lobby)) _replayCard = null;
        // A storyline or note from the fake games may be up: it goes too.
        Graphics.Remove(g => IsSimLobby(g.Lobby) || g.Kind == "storyline");
        if (IsSimLobby(_featured)) _featured = null;
        IntermissionOffer = false;
        _quietSince = null;
        _nextSlowTick = default;
        SimStopped?.Invoke(sim);
    }

    /// <summary>Runs the simulator up to now. Public for tests.</summary>
    public void SimTick()
    {
        if (_sim is not { } sim) return;
        List<string> messages;
        lock (sim) messages = sim.Advance(_clock());
        foreach (var m in messages) Apply(m);
    }

    /// <summary>A player object from a lobby's message as (key, real name, colour), for the stats database.</summary>
    private (string Key, string Name, int Color) WhoIs(string lobby, JsonElement p)
    {
        var l = Board.Lobby(lobby);
        int id = p.Int("id") ?? -1;
        string name = p.Str("display") ?? p.Str("name") ?? "?";
        string key = l != null && l.People.TryGetValue(id, out var lp) && lp.Key.Length > 0 ? lp.Key : p.Str("key") ?? "name:" + name.ToLowerInvariant();
        return (key, l == null ? name : Board.DisplayName(l, id, name), p.Int("color") ?? 0);
    }

    /// <summary>The players a card is about (the key player first), for its Card buttons.</summary>
    private List<(string Key, string Name, int Color)> CardWho(Card card) =>
        card.Source is not { ValueKind: JsonValueKind.Object } src ? new()
        : new[] { "killer", "impostor", "caller", "ejected", "player", "witness", "victim", "body", "crewmate" }
            .Select(prop => src.Obj(prop)).OfType<JsonElement>().Select(p => WhoIs(card.Lobby, p)).DistinctBy(w => w.Key).ToList();

    /// <summary>The top notification's key player (the desk's C key, the Stream Deck's card key), or null.</summary>
    public (string Key, string Lobby)? TopCardPlayer()
    {
        List<Card> cards;
        lock (_lock) cards = _cards.Where(c => !c.Dismissed && !c.System).OrderByDescending(c => c.Value).ThenByDescending(c => c.Updated).Select(c => c.Snapshot()).ToList();
        foreach (var c in cards)
            if (CardWho(c) is { Count: > 0 } who) return (who[0].Key, c.Lobby);
        return null;
    }

    /// <summary>Roster names for a lobby's players (player key → name), for its referee's nameplates and events.</summary>
    public Dictionary<string, string> NamesFor(string lobby)
    {
        var names = new Dictionary<string, string>();
        foreach (var p in People(lobby))
            if (p.Key.Length > 0 && Roster.Match(p.Key, p.Discord, p.Name).Entry is { } e) names[p.Key] = e.Name;
        return names;
    }

    /// <summary>Everyone in a lobby now.</summary>
    private IEnumerable<LobbyPlayer> People(string? lobby) => lobby == null ? Array.Empty<LobbyPlayer>() : Board.Lobby(lobby)?.People.Values.AsEnumerable() ?? Array.Empty<LobbyPlayer>();

    /// <summary>Players in the lobbies on stream: their notes come first.</summary>
    public HashSet<string> FocusKeys() => OnAir.Lobbies.SelectMany(People).Select(p => p.Key).ToHashSet();

    /// <summary>Standings and storyline notes for the caster tab.</summary>
    public object StoryState()
    {
        var table = StandingsTable();
        var focus = FocusKeys();
        return new
        {
            Scope = StandingsScope,
            Round = Tables.CurrentRound,
            table.Title,
            Standings = table.Rows.Take(20).ToList(),
            Notes = Storylines.Notes(focus).Select(n => new { n.Id, n.Text, n.Pinned, Focus = n.Players.Any(focus.Contains) }).ToList(),
            Games = Archive.Today().Count,
        };
    }

    /// <summary>Everyone in every lobby and who they are on the roster, for the caster tab.</summary>
    public object RosterState()
    {
        var entries = Roster.Entries;
        var lobbies = Board.Ranking().Select(r => new
        {
            r.Lobby,
            Players = r.People.Select(p =>
            {
                var (e, how) = Roster.Match(p.Key, p.Discord, p.Name);
                return new { p.Id, p.Name, p.Color, p.Key, Roster = e?.Name, Say = e?.Pronunciation, How = how.ToString() };
            }).ToList(),
        }).ToList();
        return new
        {
            Roster.Problem,
            entries.Count,
            Names = entries.Select(e => e.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
            Unmatched = lobbies.Sum(l => l.Players.Count(p => p.Roster == null)),
            Lobbies = lobbies,
        };
    }

    /// <summary>A spectator view command for a simulated lobby (real lobbies get it over VDO.Ninja from the tab).</summary>
    public bool SimSpec(string lobby, string command) => _sim?.Spec(lobby, command) ?? false;

    // ---- On stream ------------------------------------------------------------------------

    public OnAir OnAir { get { lock (_lock) return _onAir; } }

    /// <summary>Lobbies that can go on stream, the best first: sending, and not down.</summary>
    private IEnumerable<LobbyRank> Up() => Board.Ranking().Where(r => r.Online && !IsDown(r.Lobby));

    private OnAir Air(string layout, string? lobby, string by = "button", string? transition = null) => Air(layout, new List<string?> { lobby }, by, transition);
    private OnAir Air(string layout, List<string?> slots, string by, string? transition) => new() { Layout = layout, Slots = slots, By = by, Since = _clock(), Transition = transition };

    /// <summary>
    /// Puts a lobby on stream. Full screen by default; 2-up or 4-up put it in the given slot (or
    /// the first) and fill the other slots with the top-ranked lobbies.
    /// </summary>
    public OnAir Show(string lobby, string layout = "full", int? slot = null, IEnumerable<string?>? slots = null, string by = "button", string? transition = null)
    {
        if (layout == "grid") return ShowGrid(by, null, transition);
        if (layout is "intermission" or "slate" or "soon") return ShowScreen(layout, by, transition);
        // A sponsor break on: it carries on, and only its lobby changes (the one picked, else the first of them).
        return IntoBreak(lobby.Length > 0 ? lobby : slots?.FirstOrDefault(x => !string.IsNullOrEmpty(x)), by, transition) ?? ShowLayout(lobby, layout, slot, slots, by, transition);
    }

    /// <summary><see cref="Show"/> for a lobby layout, over whatever is on (a sponsor break ends).</summary>
    private OnAir ShowLayout(string lobby, string layout, int? slot, IEnumerable<string?>? slots, string by, string? transition)
    {
        int n = OnAir.SlotsFor(layout);
        if (n == 0 || layout == "break") (layout, n) = ("full", 1);
        var top = Up().Select(r => r.Lobby).ToList();
        return PutOn(() =>
        {
            // The ones picked by hand, else (in the same layout) the ones on now.
            var filled = (slots ?? (_onAir.Layout == layout ? _onAir.Slots : new())).Select(x => string.IsNullOrEmpty(x) || lobby.Length > 0 && x.Same(lobby) ? null : x)
                .Concat(new string?[n]).Take(n).ToList();
            if (lobby.Length > 0) filled[Math.Clamp((slot ?? 1) - 1, 0, n - 1)] = lobby;
            // Empty slots get the top scorers not already on (unless the slots were picked by hand).
            if (slots == null)
                foreach (var next in top.Where(t => filled.Contains(null) && !filled.Any(f => f.Same(t)))) filled[filled.IndexOf(null)] = next;
            return Air(layout, filled, by, transition);
        })!;
    }

    /// <summary>
    /// A switch: the new on-air state (made under the desk's lock; null: no switch after all) is on, cards in it
    /// count as shown, what was on before closes its sponsor appearances, and OBS and the Stream Deck hear of it.
    /// </summary>
    private OnAir? PutOn(Func<OnAir?> make)
    {
        OnAir? next;
        lock (_lock)
        {
            next = make();
            if (next == null) return null;
            _onAir = next;
            _cards.ForEach(NoteShown);
        }
        Left(next);
        Raise(next);
        Touch();
        return next;
    }

    // What was on before each whole-screen break ("intermission", "slate" or "soon"), to go back to.
    private readonly Dictionary<string, OnAir> _before = new();

    /// <summary>
    /// A screen of its own over everything: intermission, be right back or starting soon. Refused (what's on
    /// stays) while a sponsor break is on, unless <paramref name="force"/> (Panic).
    /// </summary>
    private OnAir ShowScreen(string layout, string by, string? transition, bool force = false) => !force && BreakRefusal() != null ? OnAir : PutOn(() =>
    {
        if (_onAir.Layout is not ("intermission" or "replay" or "none" or "slate") && _onAir.Layout != layout) _before[layout] = _onAir;
        if (layout == "intermission") (IntermissionOffer, LiveDuringIntermission) = (false, null);
        return Air(layout, new List<string?>(), by, transition);
    })!;

    /// <summary>Off one of those screens: back to what was on before it, else the top lobby.</summary>
    private OnAir EndScreen(string layout, string by, string? transition)
    {
        OnAir? back;
        lock (_lock) _before.Remove(layout, out back);
        if (layout == "intermission")
        {
            string? live = LiveDuringIntermission;
            LiveDuringIntermission = null;
            if (live != null) return Show(live, by: by, transition: transition);
            // The grid as it is now, not as it was before the break.
            if (back?.Layout == "grid") return ShowGrid(by, null, transition);
        }
        return Restore(back, by, transition);
    }

    /// <summary>"Technical difficulties: be right back", with the standings and storylines taking turns.</summary>
    public OnAir ShowSlate(string by = "button", string? transition = null, bool force = false) => ShowScreen("slate", by, transition, force);

    /// <summary>Starting soon on stream (at once, like the other breaks).</summary>
    public OnAir ShowStartingSoon(string by = "button", string? transition = null) => ShowScreen("soon", by, transition);

    /// <summary>
    /// Off the be-right-back screen, a sponsor break, intermission or starting soon (the Stream Deck's "end break"):
    /// back to what was on before, else the top lobby. Null when none of them is on.
    /// </summary>
    public OnAir? EndBreak(string by = "deck", string? transition = null) => OnAir.Layout switch
    {
        "break" => EndSponsorBreak(by, transition),
        ("intermission" or "slate" or "soon") and var screen => EndScreen(screen, by, transition),
        _ => null,
    };

    /// <summary>What was on before (a layout and its lobbies), on stream again; else the top lobby.</summary>
    public OnAir Restore(OnAir? back, string by = "deck", string? transition = null)
    {
        var lobbies = back?.Lobbies.ToList() ?? new();
        return back?.Layout switch
        {
            "grid" => ShowGrid(by, lobbies.Count > 0 ? lobbies : null, transition),
            "2up" or "4up" or "cams" => Show("", back.Layout, null, back.Slots, by, transition),
            "full" or "cam" or "break" when lobbies.Count > 0 => Show(lobbies[0], back.Layout == "cam" ? "cam" : "full", by: by, transition: transition),
            "intermission" or "soon" => ShowScreen(back.Layout, by, transition),
            _ => Show(Up().FirstOrDefault()?.Lobby ?? "", by: by, transition: transition),
        };
    }

    // ---- Intermission -----------------------------------------------------------

    /// <summary>When the next round starts (set in the tab), for the countdown.</summary>
    public DateTime? NextRoundAt { get; set; }
    /// <summary>How long every lobby must be out of a game before intermission is offered.</summary>
    public double IntermissionAfterSeconds { get; set; } = 45;
    /// <summary>Every lobby is between games: the tab offers intermission.</summary>
    public bool IntermissionOffer { get; private set; }
    /// <summary>During intermission: a lobby went live (the tab says so; a person goes back to it).</summary>
    public string? LiveDuringIntermission { get; private set; }
    /// <summary>A montage waiting to be played (shown as "up next" in intermission).</summary>
    public (string Id, string Title)? QueuedMontage { get; set; }
    private DateTime? _quietSince;

    public OnAir ShowIntermission(string by = "button", string? transition = null) => ShowScreen("intermission", by, transition);

    /// <summary>Out of intermission: the lobby that went live, else what was on before, else the top lobby.</summary>
    public OnAir EndIntermission(string by = "button", string? transition = null) => EndScreen("intermission", by, transition);

    public void DismissIntermissionOffer() { IntermissionOffer = false; _quietSince = _clock(); }

    /// <summary>
    /// Once a second: offers intermission between rounds, and notices a lobby going live during it. It
    /// never switches: a person puts intermission on and takes it off.
    /// </summary>
    private void IntermissionTick(OnAir air)
    {
        var online = Board.Ranking().Where(r => r.Online).ToList();
        var playing = online.FirstOrDefault(r => r.Phase is "ingame" or "meeting");      // the best of them: they come ranked
        if (air.Layout == "intermission") LiveDuringIntermission = playing == null ? null : LiveDuringIntermission ?? playing.Lobby;
        else if (online.Count == 0 || playing != null) (_quietSince, IntermissionOffer) = (null, false);
        else
        {
            _quietSince ??= _clock();
            if ((_clock() - _quietSince.Value).TotalSeconds >= IntermissionAfterSeconds && air.Layout != "break") IntermissionOffer = true;
        }
    }

    // ---- Player cameras: back to the whole map at a meeting or when the game ends --------------

    /// <summary>
    /// On a player camera, once its lobby isn't in play (a meeting, the game over, back in the lobby:
    /// the host's game stops drawing the camera then, and its last picture would sit frozen on
    /// stream), the picture goes back to that lobby's whole map (several cameras: once none of
    /// their games is in play, the same lobbies side by side).
    /// </summary>
    private bool CamTick(OnAir air)
    {
        if (!air.IsCam) return false;
        var on = Board.Ranking().Where(r => air.Lobbies.Contains(r.Lobby, StringComparer.OrdinalIgnoreCase)).ToList();
        if (on.Count == 0 || on.Any(r => r.Phase == "ingame") || HoldBack("The player camera going back to the whole map")) return false;
        ShowPicked(air.Lobbies, "auto");
        return true;
    }

    /// <summary>A command for a host's game (sent over the desk page's link to that host): lobby, command.</summary>
    public event Action<string, string>? HostCommand;

    /// <summary>Noted, and true when it's to be sent: the same ask again only after 2 s (the host's answer comes with its next snapshot).</summary>
    private bool Ask(ref (string Ask, DateTime At)? last, string ask)
    {
        var now = _clock();
        lock (_lock)
        {
            if (last is { } l && l.Ask == ask && (now - l.At).TotalSeconds < 2) return false;
            last = (ask, now);
            return true;
        }
    }

    /// <summary>
    /// Every second, here rather than in the desk page (so it doesn't depend on which page is open):
    /// each host's game sound, and its player camera's picture rate, follow what's on stream. The
    /// lobby whose camera is up hears with the followed player's ears ("cam", and the camera runs
    /// at full rate); every other lobby hears the whole map ("wide"). Only hosts that report it.
    /// </summary>
    private void CamAudioTick(OnAir air)
    {
        string? camOn = air.IsCam ? air.Lobbies.FirstOrDefault() : null;
        foreach (var r in Board.Ranking())
        {
            if (!r.Online || r.Spec?.Str("audio") is not { } has) continue;      // none: an older host
            string want = r.Lobby.Same(camOn) ? "cam" : "wide";
            if (has == want) continue;
            Kept kept;
            lock (_lock) kept = Of(r.Lobby);
            if (Ask(ref kept.Sound, want)) HostCommand?.Invoke(r.Lobby, "spec audio " + want);
        }
    }

    // ---- Player cards ---------------------------------------------------------------

    // A replay's or montage's own player card: who, from which lobby, and since when.
    private (string Key, string? Lobby, DateTime At)? _replayCard;
    public double PlayerCardSeconds { get; set; } = 6;
    /// <summary>A tile narrower than this (canvas pixels) is too small for a card on it.</summary>
    public double PlayerCardMinTile { get; set; } = 760;

    /// <summary>
    /// A player's card as a lower third, through the graphics queue (one big graphic at a time):
    /// on the lobby's tile in a multi-view, waiting while that lobby isn't on screen or its tile is
    /// too small. During a replay or montage, its own key player's card goes straight on.
    /// </summary>
    public string ShowPlayerCard(string key, string? lobby, bool auto = false)
    {
        lobby ??= Board.Ranking().FirstOrDefault(r => r.People.Any(p => p.Key == key))?.Lobby;
        if (auto && OnAir.Layout == "replay")
        {
            _replayCard = (key, lobby, _clock());
            return "Player card on stream.";
        }
        string name = InLobby(lobby, key) is { } p ? Board.NameOf(p) : key;
        var g = Graphics.Add("playerCard", lobby, $"{NameTag.Plain(name)}'s card", key);
        return Graphics.Current()?.Id == g.Id ? "Player card on stream." : Graphics.CanShow(g) ? "Player card queued: it goes on after what's showing." : $"Player card queued: it goes on when {lobby} is on screen with room for it.";
    }

    private LobbyPlayer? InLobby(string? lobby, string key) => People(lobby).FirstOrDefault(p => p.Key == key);

    /// <summary>The card still showing, or null once its time is up (a replay's own card, else the queue's).</summary>
    public (string Key, string? Lobby, DateTime At)? CardNow()
    {
        if (OnAir.Layout == "replay")
            return _replayCard is { } c && (_clock() - c.At).TotalSeconds < PlayerCardSeconds ? c : null;
        return Graphics.Current() is { Kind: "playerCard", Data: string key } g ? (key, g.Lobby, g.Started ?? _clock()) : null;
    }

    public void HidePlayerCard() { _replayCard = null; Graphics.Remove("playerCard"); }

    // ---- Big graphics: one at a time; after-game tables asked about first ----------

    /// <summary>Tables, player cards and storyline notes take turns on stream.</summary>
    public GraphicsQueue Graphics { get; }
    /// <summary>Every game's replay as the hosts send it: watchable even if a host drops out before posting it.</summary>
    public GameReplays Replays { get; }
    /// <summary>After a game: the lobby's table goes straight into the queue (the old way) instead of asking.</summary>
    public Func<bool> AfterGameAuto { get; set; } = () => false;
    /// <summary>The after-game table is switched on in Graphics at all.</summary>
    public Func<bool> AfterGameOn { get; set; } = () => true;
    private sealed record AfterGamePrompt(string Id, TableChange Table, DateTime At);
    private readonly List<AfterGamePrompt> _prompts = new();
    private readonly List<TableChange> _savedTables = new();
    private TableChange? _changeSeen;
    private long _promptSeq;
    /// <summary>How long the "show table?" prompt waits before it counts as Skip.</summary>
    public double PromptSeconds { get; set; } = 60;

    /// <summary>A lobby finished a game and its table changed: ask (or, the old way, queue it).</summary>
    private void AfterGameTick()
    {
        if (Tables.Change is { } change && !ReferenceEquals(change, _changeSeen))
        {
            _changeSeen = change;
            bool on = AfterGameOn();
            if (on && AfterGameAuto()) Graphics.Add("afterGame", change.Lobby, $"{change.Lobby} after the game", change);
            else if (on) lock (_lock)
            {
                _prompts.RemoveAll(x => x.Table.Lobby.Same(change.Lobby));
                _prompts.Add(new("p" + (++_promptSeq), change, _clock()));
            }
        }
        var now = _clock();
        var saved = new List<TableChange>();
        lock (_lock)
        {
            _prompts.RemoveAll(x => (now - x.At).TotalSeconds >= PromptSeconds);     // unanswered: skipped
            // Saved for intermission: they play once it's on.
            if (_onAir.Layout is "intermission" or "slate")
            {
                saved.AddRange(_savedTables);
                _savedTables.Clear();
            }
        }
        foreach (var t in saved) Graphics.Add("afterGame", t.Lobby, $"{t.Lobby} after the game (saved)", t);
    }

    /// <summary>The caster's answer to "show table?": show, skip or save (for intermission).</summary>
    public string AnswerPrompt(string id, string answer)
    {
        TableChange table;
        lock (_lock)
        {
            if (_prompts.FirstOrDefault(x => x.Id == id) is not { } p) return "That table has gone.";
            _prompts.Remove(p);
            table = p.Table;
            if (answer == "save") _savedTables.Add(table);
        }
        string lobby = table.Lobby;
        if (answer == "save") return $"{lobby}'s table plays in the next intermission.";
        if (answer != "show") return "Skipped.";
        var g = Graphics.Add("afterGame", lobby, $"{lobby} after the game", table);
        return Graphics.CanShow(g) ? $"{lobby}'s table is in the queue." : $"{lobby}'s table goes on when {lobby} is on screen with room for it.";
    }

    public object PromptState()
    {
        lock (_lock)
            return new
            {
                Prompts = _prompts.Select(x => new { x.Id, x.Table.Lobby, Left = SecondsTo(x.At.AddSeconds(PromptSeconds)) }).ToList(),
                Saved = _savedTables.Select(x => x.Lobby).ToList(),
            };
    }

    /// <summary>Everything a player card says: name, rank and points, and today's records.</summary>
    public object? PlayerCardData(string key, string? lobby)
    {
        int round = Tables.CurrentRound;
        var rows = round > 0 ? Tables.Round(round) : Tables.Overall();
        var row = rows.FirstOrDefault(r => r.Key == key);
        var today = Archive.Today();
        var games = today.Select(g => (Finished: g.Winner != null, Player: g.P(key)!)).Where(x => x.Player != null).ToList();
        object Record(bool imp)
        {
            var side = games.Where(x => x.Finished && x.Player.Imp == imp).ToList();
            int won = side.Count(x => x.Player.Won == true);
            return new { w = won, l = side.Count - won };
        }
        var live = InLobby(lobby, key);
        var last = games.LastOrDefault().Player;
        if ((live != null ? Board.NameOf(live) : row?.Name ?? last?.Name) is not { } name) return null;
        return new
        {
            key, lobby, name, color = live?.Color ?? row?.Color ?? last?.Color ?? 0,
            pronunciation = Roster.Match(key, live?.Discord, live?.Name ?? name).Entry?.Pronunciation,
            rank = row?.Rank, points = row?.Points, round, of = rows.Count,
            advancing = row?.Advancing,
            imp = Record(imp: true),
            crew = Record(imp: false),
            kills = games.Sum(x => x.Player.Kills),
        };
    }

    // ---- Sponsors on stream -----------------------------------------------------------------

    /// <summary>The split-screen sponsor break on now: who, until when, and the lobby kept on the left.</summary>
    public (Sponsor Sponsor, DateTime Until, string? Lobby)? Break { get; private set; }

    /// <summary>
    /// A split-screen sponsor break: the lobby (the one on now, or the top one) shrinks to the left,
    /// the sponsor's video or logo fills the right. It ends when its time is up, with End break, or with
    /// Panic; nothing else ends it (a lobby picked meanwhile goes into its picture: <see cref="IntoBreak"/>).
    /// </summary>
    public string StartBreak(string? sponsorName = null, string? lobby = null)
    {
        if (BreakRefusal() is { } refused) return refused;
        var list = Sponsors.For("break");
        var sp = sponsorName != null ? list.FirstOrDefault(x => x.Name.Same(sponsorName)) : Sponsors.Next("break");
        if (sp == null) return list.Count == 0 ? "No sponsor has the \"break\" placement: add it in sponsors.json." : "No such sponsor.";
        lobby ??= OnAir.Lobbies.FirstOrDefault() ?? Board.Ranking().FirstOrDefault(r => r.Online)?.Lobby;
        int seconds = Math.Max(5, sp.BreakSeconds);
        PutOn(() =>
        {
            Break = (sp, _clock().AddSeconds(seconds), lobby);
            return Air("break", lobby);
        });
        Sponsors.Begin("break", sp, "break", lobby);
        return $"Sponsor break: {sp.Name} for {seconds}s.";
    }

    /// <summary>Sponsors for the grid's empty tiles (tile number → sponsor), while the grid is on: replaced whole, never changed.</summary>
    public IReadOnlyDictionary<int, Sponsor> GridSponsors { get; private set; } = new Dictionary<int, Sponsor>();

    /// <summary>Whatever was on before has gone: close its sponsor appearances.</summary>
    private void Left(OnAir next)
    {
        foreach (var l in next.Lobbies) Alerts.Seen(l);
        if (next.Layout != "break" && Break != null) { Break = null; Sponsors.End("break"); }
        Sponsors.EndAll("grid:");
        // Empty tiles take turns between the grid's sponsors.
        var tiles = new Dictionary<int, Sponsor>();
        if (next.Layout == "grid")
            for (int i = 0; i < next.Slots.Count; i++)
                if (next.Slots[i] == null && Sponsors.Next("grid") is { } sp) tiles[i + 1] = sp;
        GridSponsors = tiles;
        foreach (var (tile, sp) in tiles) Sponsors.Begin("grid:" + tile, sp, "grid");
    }

    // ---- The grid: every active lobby at once ----------------------------------------------

    /// <summary>
    /// Lobbies in the grid: everyone sending and in a lobby or a game, in name order. A lobby that
    /// drops keeps its tile (RECONNECTING) for a while, then the rest close up.
    /// </summary>
    public List<string> GridLobbies() => Board.Ranking().Where(r => r.Phase != "menu" && KeepsTile(r)).Select(r => r.Lobby).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Not down for a while, nor gone quiet for good.</summary>
    private bool KeepsTile(LobbyRank r) => (r.Online || Reconnecting(r.Lobby)) && !DownLong(r.Lobby);

    /// <summary>The layout picked lobbies go in: 1 full screen, 2 side by side, 3 or 4 the quad, more the grid.</summary>
    public static string LayoutFor(int count) => count <= 1 ? "full" : count == 2 ? "2up" : count <= 4 ? "4up" : "grid";

    /// <summary>
    /// The lobbies picked on the Live desk, sent: in <paramref name="layout"/> when a view was chosen
    /// (extra lobbies left out, empty slots left empty), else the layout for how many there are.
    /// </summary>
    public OnAir ShowPicked(IEnumerable<string> lobbies, string by = "button", string? layout = null, string? transition = null)
    {
        var pick = lobbies.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (pick.Count == 0) return OnAir;
        if (layout is not ("full" or "2up" or "4up" or "grid" or "cams")) layout = LayoutFor(pick.Count);
        if (layout == "grid") return ShowGrid(by, pick, transition);
        return Show("", layout == "cams" && pick.Count == 1 ? "cam" : layout, null, pick, by, transition);
    }

    /// <summary>The grid on stream: one tile per active lobby (or the ones picked), empty tiles left for sponsors or the logo.</summary>
    public OnAir ShowGrid(string by = "button", IReadOnlyCollection<string>? pick = null, string? transition = null)
    {
        if (IntoBreak(pick?.FirstOrDefault(x => x.Length > 0), by, transition) is { } inBreak) return inBreak;
        var lobbies = pick ?? GridLobbies();
        var (cols, rows) = ObsDirector.GridShape(lobbies.Count);
        return PutOn(() => Air("grid", lobbies.Concat(new string?[Math.Max(0, cols * rows - lobbies.Count)]).ToList(), by, transition))!;
    }

    // ---- What the caster puts on stream from the tab ---------------------------------------

    /// <summary>
    /// What the standings show: "lobby" (the lobby on stream, its own round: lobbies can be in
    /// different rounds), "round" (that round, every lobby) or "overall" (the whole tournament).
    /// </summary>
    public string StandingsScope { get; set; } = "lobby";

    /// <summary>The lobby the standings follow: the one full screen, or slot 1 of a multi-view (else the last one).</summary>
    public string? FeaturedLobby => _featured = OnAir.Lobbies.FirstOrDefault() ?? _featured;
    private string? _featured;

    /// <summary>The standings table for <see cref="StandingsScope"/>: its title, round and rows.</summary>
    public (string Title, int Round, string? Lobby, List<TableRow> Rows) StandingsTable()
    {
        string? lobby = FeaturedLobby;
        int round = lobby != null && Board.Lobby(lobby) is { Round: > 0 } live ? live.Round : Tables.CurrentRound;
        if (StandingsScope == "overall" || round == 0) return ("Tournament standings", 0, null, Tables.Overall());
        if (StandingsScope == "round" || lobby == null) return ($"Round {round} · every lobby", round, null, Tables.Round(round));
        var (r, rows) = Tables.LobbyTable(lobby, round);
        return ($"{lobby} · round {r}{(r < round ? " final" : "")}", r, lobby, rows);
    }

    // ---- Hosts' Twitch channels (from their Button: the "host" message) ----------------------

    /// <summary>A lobby host's Twitch channel name, or null.</summary>
    public string? TwitchOf(string lobby) { lock (_lock) return _kept.GetValueOrDefault(lobby)?.Twitch; }

    public static string? TwitchHandle(string? s) => FeedProtocol.TwitchHandle(s);

    /// <summary>
    /// Auto grid, which never switches by itself: when no lobby is mid-game (all in meetings or between
    /// games) it puts the grid into Preview, and when a game starts while the grid it suggested is on
    /// stream, the view to go back to. Take puts either on. See <see cref="AutoGridTick"/>.
    /// </summary>
    public bool AutoGrid { get; set; }
    // What was on before auto grid's grid went on stream: a game starting suggests going back to it.
    private OnAir? _beforeGrid;
    // Auto grid's suggestion in Preview (null: none); what was on while its grid waited there; and the
    // kind ("grid" or "back") the caster cleared or replaced, not suggested again until things change.
    private PreviewState? _autoPick;
    private OnAir? _gridOver;
    private string? _autoDeclined;

    public const string GridNote = "All lobbies quiet: Grid is in Preview. Take to show it.";

    /// <summary>
    /// Once a second (not over a replay, a break, intermission or be right back): auto grid's suggestion.
    /// <list type="bullet">
    /// <item>Every lobby quiet (none "ingame") and something on stream that isn't the grid: the grid into Preview.</item>
    /// <item>A game started while the grid it suggested is on: what was on before (full, 2-up or quad), else
    /// the top lobby, into Preview.</item>
    /// </list>
    /// It fills only an empty Preview or replaces its own suggestion, never one the caster chose; it takes its
    /// suggestion out once it no longer applies (a game started before the grid was taken, auto grid turned
    /// off, switching held, a break on stream: <see cref="DropSuggestion"/>); and one the caster cleared or
    /// replaced isn't made again until things change.
    /// Nothing goes on stream without Take.
    /// </summary>
    private void AutoGridTick(OnAir air, bool quiet)
    {
        bool onGrid = air.Layout == "grid";
        bool changed = false;
        string? kind;
        OnAir? back;
        lock (_lock)
        {
            // Switched since this second's look (a Take, say): the next second sees it as it is.
            if (!ReferenceEquals(_onAir, air)) return;
            if (_autoPick is { } pick)
            {
                // What it suggested is on stream some other way than Take (the grid put on by hand, or off it by hand).
                if ((pick.Auto == "grid") == onGrid)
                {
                    if (onGrid) _beforeGrid = _gridOver;
                    changed = DropSuggestion();
                }
                // The caster cleared it or put something else in Preview.
                else if (!ReferenceEquals(_preview, pick)) (_autoDeclined, _autoPick) = (pick.Auto, null);
            }
            if (!onGrid) _beforeGrid = null;
            kind = !AutoGrid ? null
                : onGrid ? (!quiet && _beforeGrid != null ? "back" : null)
                : quiet && air.Layout != "none" ? "grid" : null;
            if (kind != _autoDeclined) _autoDeclined = null;
            if (kind == "grid") _gridOver = air;
            if (_autoDeclined != null) kind = null;
            back = _beforeGrid;
        }
        // Held: no suggestion (and its own comes out); the desk says what the hold stopped.
        if (kind != null && HoldBack(kind == "grid" ? "Auto grid" : "Auto grid going back to the game")) kind = null;
        var want = kind == null ? null : kind == "grid" ? GridSuggestion() : BackSuggestion(back);
        lock (_lock)
        {
            // Switched meanwhile: left for the next second.
            if (ReferenceEquals(_onAir, air))
            {
                if (want == null) changed |= DropSuggestion();
                // Only an empty Preview or its own: a Preview the caster chose (or just cleared) stays. Its own stays as
                // it is, too: the grid follows the active lobbies, the way back doesn't move under the caster.
                else if (_autoPick == null ? _preview.IsEmpty
                    : ReferenceEquals(_preview, _autoPick) && !(_autoPick.Auto == want.Auto && (want.Auto == "back" || _autoPick.Slots.SequenceEqual(want.Slots, StringComparer.OrdinalIgnoreCase))))
                {
                    _preview = _autoPick = want;
                    changed = true;
                }
            }
        }
        if (changed) Touch();
    }

    /// <summary>Auto grid's suggestion gone, out of Preview too when it's still there (then true).</summary>
    private bool DropSuggestion()
    {
        lock (_lock)
        {
            bool ours = _autoPick != null && ReferenceEquals(_preview, _autoPick);
            if (ours) _preview = new PreviewState();
            _autoPick = null;
            return ours;
        }
    }

    /// <summary>Every active lobby, in the grid, for Preview (null when there's none).</summary>
    private PreviewState? GridSuggestion()
    {
        var lobbies = GridLobbies();
        return lobbies.Count == 0 ? null : new PreviewState { Slots = lobbies, Chosen = "grid", Auto = "grid", Note = GridNote };
    }

    /// <summary>
    /// Off the grid once a game starts: what was on before it (full screen, 2-up or quad, as it was), else
    /// the top lobby that's up, full screen. Null when there's nothing to go back to.
    /// </summary>
    private PreviewState? BackSuggestion(OnAir? before)
    {
        string layout = before?.Layout ?? "";
        var slots = layout is "full" or "2up" or "4up" ? before!.Lobbies.Distinct(StringComparer.OrdinalIgnoreCase).ToList() : new();
        if (slots.Count == 0)
        {
            if (Up().FirstOrDefault() is not { } top) return null;
            slots.Add(top.Lobby);
            layout = "full";
        }
        string name = layout switch { "2up" => "2-up", "4up" => "quad", _ => "full screen" };
        return new PreviewState { Slots = slots, Chosen = layout, Auto = "back", Note = $"A game started: {string.Join(", ", slots)} ({name}) is in Preview. Take to go back." };
    }

    private DateTime _nextSlowTick;

    /// <summary>Once a second: what the desk does by itself.</summary>
    public void Tick()
    {
        if (_clock() >= _nextSlowTick)
        {
            _nextSlowTick = _clock().AddSeconds(5);
            Archive.Merge(Games);
            Tables.Update(Board.Ranking().Select(r => r.Lobby));
        }
        AfterGameTick();
        if (HealthTick()) return;
        var air = OnAir;
        CamAudioTick(air);
        CamFollowTick();
        // A break on stream (be right back, intermission, sponsor): auto grid's suggestion no longer applies.
        if (air.Layout is "slate" or "intermission" or "break" or "soon" && DropSuggestion()) Touch();
        // Starting soon too: nothing switches by itself before the show (the caster Takes a lobby).
        if (air.Layout is "replay" or "slate" or "soon") return;
        // An armed camera waits out intermission and a sponsor break too: it goes on once they're over.
        if (air.Layout is not ("intermission" or "break") && (ArmedTick(air) || CamTick(air))) return;
        IntermissionTick(air);
        if (air.Layout == "intermission") return;
        if (air.Layout == "break")
        {
            if (Break is { } b && _clock() >= b.Until && !HoldBack("The sponsor break ending")) EndSponsorBreak("auto");
            return;
        }
        var ranking = Board.Ranking();
        var active = ranking.Where(r => r.Online && r.Phase != "menu").ToList();
        // Auto grid only fills Preview: the caster's Take switches.
        AutoGridTick(air, quiet: active.Count > 0 && active.All(r => r.Phase != "ingame"));
        // The grid closes up only when a lobby on it has dropped (its RECONNECTING tile goes after a while).
        // Nothing else changes it: a lobby joining, starting to send or going to its menu waits for a person.
        if (air.Layout == "grid")
        {
            var keep = air.Lobbies.Where(l => ranking.Any(r => r.Lobby.Same(l) && KeepsTile(r))).ToList();
            if (keep.Count > 0 && keep.Count < air.Lobbies.Count() && !HoldBack("The grid closing up")) ShowGrid(air.By, keep);
        }
    }

    /// <summary>What's on stream changed without a switch from here (in OBS): the caster pages follow.</summary>
    public event Action<OnAir>? AirChangedInObs;

    /// <summary>OBS switched by itself (you changed scenes there).</summary>
    public void ObsChanged(OnAir state)
    {
        lock (_lock)
        {
            state.By = "obs";
            state.Since = _clock();
            _onAir = state;
            _cards.ForEach(NoteShown);
        }
        Left(state);
        AirChangedInObs?.Invoke(state);
        Touch();
    }

    /// <summary>OBS made the switch the desk asked for (or showed it's on what the desk has): note its scene.</summary>
    public void ObsConfirmed(OnAir air, string scene)
    {
        lock (_lock) if (SameAir(_onAir, air)) _onAir.Scene = scene;
    }

    /// <summary>A card whose lobby is on stream counts as shown from now (or from before). Under the desk's lock.</summary>
    private void NoteShown(Card card)
    {
        if (card.ShownAt != null || !_onAir.Live(card.Lobby)) return;
        card.ShownAt = _clock();
        card.ShownHow = _onAir.Label(card.Lobby);
    }

    public void Dismiss(string id)
    {
        lock (_lock) if (_cards.FirstOrDefault(c => c.Id == id) is { } card) card.Dismissed = true;
    }

    public Card? Find(string id)
    {
        lock (_lock) return _cards.Concat(_history).FirstOrDefault(c => c.Id == id);
    }

    // ---- What the tab shows ----------------------------------------------------------------

    public object State()
    {
        var ranking = Board.Ranking();
        var values = ranking.SelectMany(r => r.Plays.Select(p => (Key: PlayKey(r.Lobby, p), p.Value))).ToDictionary(x => x.Key, x => x.Value);
        var now = _clock();
        // Under the desk's lock only the card lists are tidied and copied. Everything that asks the
        // board, the archive or the roster (names, players, wins) is worked out after it is let go:
        // the feed holds those while it hands the desk new plays, so asking them under the desk's
        // lock could deadlock the two.
        List<Card> cards, history;
        OnAir air;
        lock (_lock)
        {
            // A card that's dismissed, whose play has faded or whose time is up (the desk's own) moves to the history.
            foreach (var card in _cards.ToList())
            {
                if (!card.System) card.Value = values.GetValueOrDefault(card.PlayKey) is >= 5 and var value ? value : 0;
                if (!card.Dismissed && (card.System ? now < card.Expires : card.Value > 0)) continue;
                _cards.Remove(card);
                _history.Insert(0, card);
            }
            if (_history.Count > KeepHistory) _history.RemoveRange(KeepHistory, _history.Count - KeepHistory);
            cards = _cards.OrderByDescending(x => x.Value).ThenByDescending(x => x.Updated).Select(x => x.Snapshot()).ToList();
            history = _history.OrderByDescending(x => x.At).Take(60).Select(x => x.Snapshot()).ToList();
            air = _onAir;
        }

        object View(Card x) => new
        {
            x.Id, x.Lobby, x.Rule, x.Tier, x.Text, x.Repeats, x.Crew, x.Imps, x.TaskPct,
            Ago = SecondsSince(x.At),
            UpdatedAgo = SecondsSince(x.Updated),
            At = x.At.ToString("o"),
            Shown = x.ShownAt?.ToString("o"),
            x.ShownHow,
            OnAir = air.Label(x.Lobby),
            Clip = x.ClipId == null ? null : new { Id = x.ClipId, State = x.ClipState },
            People = CardWho(x).Select(w => new { w.Key, w.Name, w.Color }).ToList(),
            Offline = ranking.Any(r => !r.Online && r.Lobby.Same(x.Lobby)),
            x.System,
            x.Interruption,
            x.Action,
        };
        var preview = Preview;
        return new
        {
            Simulating,
            _file.Problem,
            AutoGrid,
            Health = HealthState(),
            AutoSwitched = AutoSwitched is { } asw ? new { asw.Lobby, asw.Text, At = asw.At.ToString("o") } : null,
            Soon = SoonState(),
            Intermission = new { On = air.Layout == "intermission", Offer = IntermissionOffer, Live = LiveDuringIntermission, NextRoundAt = NextRoundAt?.ToString("o"), Montage = QueuedMontage?.Title },
            Break = Break is { } br ? new { Sponsor = br.Sponsor.Name, Left = SecondsTo(br.Until), br.Lobby } : null,
            OnAir = new { air.Layout, air.Slots, air.By, air.Scene, Since = air.Since == default ? null : air.Since.ToString("o") },
            Preview = new { preview.Layout, preview.Slots, preview.Note, preview.Replay },
            Hold = HoldState(),
            Panic = PanicOn(),
            ArmedDropped = ArmedDropped is { } dropped && (now - dropped.At).TotalSeconds < 15 ? new { dropped.Text, At = dropped.At.ToString("o") } : null,
            Lobbies = ranking.OrderBy(r => NumberOf(r.Lobby)).Select(r => new
            {
                No = NumberOf(r.Lobby),
                People = r.People.Where(p => p.Key.Length > 0).Select(p => new { p.Key, Name = Board.NameOf(p), p.Color }).ToList(),
                r.Lobby, r.Online, r.Score, r.Tier, r.Line, r.Phase, r.Crew, r.Imps, r.TaskPct, r.Game, r.Round, r.Spec,
                r.Sabotage, r.SabotageLeft, r.SabotageCritical,
                Players = r.Players.Select(p => new
                {
                    Id = p.Int("id") ?? 0,
                    Name = p.Str("name") ?? "",
                    Colour = p.Str("colorName") ?? "",
                    Imp = p.Flag("imp"),
                    Color = p.Int("color"),
                    Dead = p.Flag("dead"),
                }).ToList(),
                OnAir = air.Label(r.Lobby),
                Tally = Tally(r.Lobby, air, preview),
                HostTally = HostTally.For(r.Lobby, air, preview),
                Cam = CamView(r.Lobby, r.Spec),
                Health = Health.Status(r.Lobby).Level,
            }).ToList(),
            Cards = cards.Select(View).ToList(),
            History = history.Select(View).ToList(),
            Suggestions = Suggestions.State(),
        };
    }

    public void Dispose()
    {
        _tick?.Dispose();
        lock (_lock) { _simTimer?.Dispose(); _simTimer = null; _sim = null; }
    }
}
