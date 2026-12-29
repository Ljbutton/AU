using TournamentTracker.Broadcast;

namespace TournamentTracker.App.Broadcast;

/// <summary>A game cut short by a referee's crash or restart: kept out of the standings until the caster decides.</summary>
public sealed class Interruption
{
    public string Id { get; set; } = "";
    public string Lobby { get; set; } = "";
    public string Game { get; set; } = "";
    public int Round { get; set; }
    public DateTime At { get; set; }
    public string Why { get; set; } = "";
    /// <summary>null (waiting), "count", "void" or "replay".</summary>
    public string? Decision { get; set; }
    /// <summary>Its card on the desk, up until it's decided (or carries on after all).</summary>
    internal Card Card = null!;
}

/// <summary>
/// Backup for lobby drops: each lobby's health (green, yellow, red), what happens on stream
/// when one goes down or comes back, messages sent again after a drop taken once and in order, and
/// games cut short by a crash held back until the caster counts, voids or replays them.
/// </summary>
public sealed partial class CasterDesk
{
    public HealthSettings HealthConfig { get; set; }
    /// <summary>Every live event from a lobby (not late ones), as it's taken: Twitch follows the games from here.</summary>
    public event Action<string, JsonElement>? Fed;
    /// <summary>A game was cut short (Twitch cancels its prediction).</summary>
    public event Action<Interruption>? Interrupted;
    /// <summary>health.json (thresholds and what happens), next to The Button's other files.</summary>
    public string? HealthPath { get; }
    public LobbyHealth Health { get; }

    /// <summary>Auto switch on or off (saved in health.json), and what the desk and the Stream Deck say.</summary>
    public string SetAutoSwitch(bool on)
    {
        HealthConfig.AutoSwitch = on;
        HealthConfig.Save(HealthPath);
        return on ? "Auto switch away from a lobby that drops: on." : "Auto switch away from a lobby that drops: off.";
    }

    // Per lobby and run of its mod: every message up to Base arrived; Above: later ones that came first.
    private sealed class Received
    {
        public long Base;
        public readonly SortedSet<long> Above = new();
        public DateTime GapSince;
        public DateTime Seen;
    }
    private readonly Dictionary<string, Received> _received = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"host needs update" for a lobby whose mod sends an older feed than this app expects, else null.</summary>
    public string? HostNeedsUpdate(string lobby)
    {
        lock (_lock) return _kept.GetValueOrDefault(lobby)?.Version is { } v ? FeedProtocol.NeedsUpdate(v) : null;
    }

    private readonly List<Interruption> _interruptions = new();
    private int _interruptionSeq;
    // Auto switch reacts once per outage (each time a lobby goes down), and an outage is "handled" once auto switch moved off it, or the caster put the lobby on while down
    // (or pressed Keep). A switch by hand always wins until the lobby comes back and drops again.
    private OnAir? _seenAir;

    /// <summary>What auto switch last did, for the Live desk's banner (with Undo), or null.</summary>
    public AutoSwitchNote? AutoSwitched { get; private set; }

    public sealed record AutoSwitchNote(string Lobby, string Why, string To, DateTime At, OnAir Previous)
    {
        public string Text => $"Auto switch: {Lobby}: {Why} → {To}";
    }

    /// <summary>Down, in an outage auto switch hasn't dealt with yet (and the caster hasn't chosen to keep it).</summary>
    private bool FreshlyDown(string lobby)
    {
        if (Health.Find(lobby)?.DownSince is not { } since) return false;
        lock (_lock) return _kept.GetValueOrDefault(lobby)?.Handled != since;
    }

    private void Handled(string lobby)
    {
        if (Health.Find(lobby)?.DownSince is { } since) lock (_lock) Of(lobby).Handled = since;
    }

    /// <summary>"LJ is down: no data for 244s." for each lobby in the list that's down (for the caster's switch), or "".</summary>
    public string DownNote(IEnumerable<string?> lobbies) =>
        string.Concat(lobbies.OfType<string>().Where(IsDown).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(l => $" {l} is down: {string.Join(", ", Health.Status(l).Problems)}."));

    /// <summary>
    /// Undo on the auto switch banner: back to what was on, and auto switch leaves that lobby alone
    /// until it comes back and drops again. Null when there's nothing to undo.
    /// </summary>
    public OnAir? UndoAutoSwitch()
    {
        if (AutoSwitched is not { } note) return null;
        AutoSwitched = null;
        foreach (var l in note.Previous.Lobbies) Handled(l);
        var back = Restore(note.Previous, "button");
        lock (_lock) _seenAir = back;
        return back;
    }

    public void DismissAutoSwitch() => AutoSwitched = null;

    /// <summary>
    /// True the first time a message arrives. The referee's page sends each one again until the
    /// caster says it has it, so after a drop some arrive twice: those are dropped here.
    /// </summary>
    private bool FirstTime(string lobby, JsonElement item)
    {
        if (item.Str("src") is not { } src || item.Long("seq") is not { } seq) return true;
        string key = lobby + "|" + src;
        var now = _clock();
        lock (_lock)
        {
            if (!_received.TryGetValue(key, out var r)) _received[key] = r = new Received { Base = seq - 1 };
            void Catch() { while (r.Above.Remove(r.Base + 1)) r.Base++; }
            r.Seen = now;
            if (seq <= r.Base || r.Above.Contains(seq)) return false;
            if (r.Above.Count == 0 && seq != r.Base + 1) r.GapSince = now;
            r.Above.Add(seq);
            Catch();
            // A gap that never fills (the referee's page lost those): stop waiting for it.
            if (r.Above.Count > 0 && (now - r.GapSince).TotalSeconds > 30)
            {
                r.Base = r.Above.Min - 1;
                r.GapSince = now;
                Catch();
            }
            if (_received.Count > 200) _received.RemoveKeys(old => (now - _received[old].Seen).TotalHours > 6);
            return true;
        }
    }

    /// <summary>What to tell each lobby's referee page it can stop sending again: run of the mod → last message had.</summary>
    public Dictionary<string, long> Acks(string lobby)
    {
        var now = _clock();
        lock (_lock)
            return _received.Where(x => x.Key.StartsWith(lobby + "|", StringComparison.OrdinalIgnoreCase) && (now - x.Value.Seen).TotalMinutes < 30)
                .ToDictionary(x => x.Key.Substring(lobby.Length + 1), x => x.Value.Base);
    }

    public bool IsDown(string lobby) => Health.Find(lobby)?.Level == "red";

    /// <summary>Down for longer than the grid keeps its tile.</summary>
    private bool DownLong(string lobby) => Health.Find(lobby)?.DownSince is { } d && (_clock() - d).TotalSeconds >= HealthConfig.ReflowAfterSeconds;

    /// <summary>Heard from recently enough that it's worth waiting for (its tile says RECONNECTING).</summary>
    private bool Reconnecting(string lobby) => Health.DataAge(lobby) is { } age && age < HealthConfig.DataRedSeconds + HealthConfig.ReflowAfterSeconds;

    /// <summary>Every lobby's health for the caster tab's panel, and the interrupted games.</summary>
    public object HealthState()
    {
        var lobbies = Health.Lobbies.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Select(l =>
        {
            var st = Health.Status(l);
            return new
            {
                st.Lobby, st.Level, st.Problems, st.DataAge, st.Video, st.Audio, st.LagMs,
                Down = st.DownSince is { } d ? SecondsSince(d) : (int?)null,
                Sim = _sim?.Failures(l),
                Update = HostNeedsUpdate(l),
            };
        }).ToList();
        var interrupted = Interruptions.OrderByDescending(i => i.At).Take(20).Select(i => new { i.Id, i.Lobby, i.Game, i.Round, i.Why, i.Decision, At = i.At.ToString("o") }).ToList();
        return new { Lobbies = lobbies, Interrupted = interrupted, Settings = HealthConfig, PageWait };
    }

    // ---- Cards from the desk ---------------------------------------------------------------

    /// <summary>A card from the desk itself, up until its time is up or it's dismissed (Twitch's too: chat's pick for the next lobby, with a button to put it on).</summary>
    public Card AddNotice(string lobby, string rule, string tier, string text, double value, double? seconds, string? action = null)
    {
        var now = _clock();
        lock (_lock)
        {
            var card = new Card
            {
                Id = "c" + (++_cardSeq), Lobby = lobby, Rule = rule, Tier = tier, Text = text, At = now, Updated = now, Value = value,
                System = true, Expires = seconds is { } s ? now.AddSeconds(s) : DateTime.MaxValue, Action = action,
            };
            _cards.Add(card);
            return card;
        }
    }

    // ---- Games cut short ---------------------------------------------------------------------

    /// <summary>Follows each lobby's game from its start to its end, and notices one that never ended.</summary>
    private void TrackGame(string lobby, JsonElement m, DateTime at)
    {
        string? type = m.Str("type"), kind = type == "event" ? m.Str("kind") : null, phase = type == "snap" ? m.Str("phase") : null;
        string game = m.Str("game") ?? "";
        int round = m.Int("round") ?? 0;
        bool start = kind == "gameStart", over = kind == "gameEnd", restarted = phase is "lobby" or "menu";
        // The same game carrying on (data back after a drop): it wasn't interrupted after all.
        if ((type == "event" ? !over : phase is "ingame" or "meeting") && game.Length > 0) Resumed(lobby, game, round);
        (string Game, int Round)? was;
        lock (_lock)
        {
            was = Of(lobby).Playing;
            if (start) Of(lobby).Playing = (game, round);
            else if (over || restarted) Of(lobby).Playing = null;
        }
        if (over && m.Flag("abandoned")) Interrupt(lobby, game, round, "the referee's game was abandoned", at);
        else if (was is { } cut && (start && cut.Game != game || restarted))
            Interrupt(lobby, cut.Game, cut.Round, start ? "a new game started before it ended" : "the referee's game restarted mid-game", at);
    }

    private void Interrupt(string lobby, string game, int round, string why, DateTime at)
    {
        if (game.Length == 0) return;
        Interruption it;
        lock (_lock)
        {
            if (_interruptions.Any(x => x.Game == game && x.Round == round && x.Lobby.Same(lobby))) return;
            it = new Interruption { Id = "i" + (++_interruptionSeq), Lobby = lobby, Game = game, Round = round, At = at, Why = why };
            it.Card = AddNotice(lobby, "interrupted", "must", $"INTERRUPTED: {game} (round {round}): {why}. Not in the standings until you count, void or replay it.", 95, null);
            it.Card.Interruption = it.Id;
            _interruptions.Add(it);
        }
        Interrupted?.Invoke(it);
    }

    /// <summary>A game marked interrupted (and not decided yet) is being played again: take the mark off and follow it.</summary>
    private void Resumed(string lobby, string game, int round)
    {
        lock (_lock)
        {
            if (_interruptions.FirstOrDefault(x => x.Decision == null && x.Game == game && x.Lobby.Same(lobby)) is not { } it) return;
            _interruptions.Remove(it);
            it.Card.Expires = _clock();
            Of(lobby).Playing = (game, it.Round > 0 ? it.Round : round);
        }
        AddNotice(lobby, "lobbyBack", "high", $"{game} carries on: it isn't interrupted after all.", 60, 60);
    }

    /// <summary>
    /// A game whose lobby has sent no data for the red threshold and then the grace time (the host
    /// didn't come back): interrupted. Data back for the same game takes it off again (Resumed).
    /// </summary>
    private void CheckSilentGames()
    {
        foreach (var (lobby, (game, round)) in KeptFor(k => k.Playing))
        {
            if (Health.DataAge(lobby) is not { } age || age < HealthConfig.DataRedSeconds + HealthConfig.InterruptAfterSeconds) continue;
            lock (_lock) Of(lobby).Playing = null;
            Interrupt(lobby, game, round, $"no game data for {(int)age}s and the host didn't come back", _clock());
        }
    }

    public List<Interruption> Interruptions { get { lock (_lock) return _interruptions.ToList(); } }

    /// <summary>
    /// The caster's decision on an interrupted game: "count" (into the standings), "void" (posts !void
    /// for the tournament) or "replay" (void, and the lobby plays it again). Returns what to post (or
    /// null) and what to say.
    /// </summary>
    public (string? Command, string Message) Decide(string id, string decision)
    {
        Interruption? it;
        lock (_lock)
        {
            it = _interruptions.FirstOrDefault(x => x.Id == id);
            if (it == null) return (null, "That game isn't on the list.");
            if (decision is not ("count" or "void" or "replay")) return (null, "Count, void or replay.");
            it.Decision = decision;
            it.Card.Expires = _clock();
        }
        _nextSlowTick = default;      // standings now
        if (decision == "void") return ($"!void {it.Game} interrupted", $"{it.Game} voided.");
        if (decision == "count")
            return (null, Games.Any(g => g.Name == it.Game && g.Round == it.Round) ? $"{it.Game} counts: it's in the standings."
                : $"{it.Game} counts, but no result was saved for it (the referee's game didn't finish one), so the standings don't change.");
        AddNotice(it.Lobby, "replayGame", "high", $"REPLAY: {it.Game} is void; {it.Lobby} plays it again.", 70, 120);
        return ($"!void {it.Game} interrupted, to be replayed", $"{it.Game} voided; {it.Lobby} replays it.");
    }

    // ---- What happens on stream ------------------------------------------------------------------

    /// <summary>
    /// Once a second: cards for lobbies going down and coming back, and (with auto switch on, even
    /// when switching by hand) moving off a lobby that's down. True when it changed what's on.
    /// </summary>
    private bool HealthTick()
    {
        var now = _clock();
        var wentDown = new List<string>();
        // The desk page (every lobby's data link) is gone or just back: no lobby counts as newly down yet (CasterDeskPage).
        bool pageWait = PageWait;
        foreach (var lobby in Health.Lobbies)
        {
            bool down = IsDown(lobby), was;
            if (pageWait && down) continue;
            lock (_lock)
            {
                var k = Of(lobby);
                was = k.Down;
                k.Down = down;
                if (was && !down) k.CardGone(now);
            }
            if (down && !was) wentDown.Add(lobby);
            if (!was || down) continue;
            AddNotice(lobby, "lobbyBack", "high", $"{lobby} is back.", 60, 60);
            if (lobby.Same(AutoSwitched?.Lobby)) AutoSwitched = null;
        }
        if (AutoSwitched is { } note && (now - note.At).TotalMinutes > 10) AutoSwitched = null;

        if (!pageWait) CheckSilentGames();
        var air = OnAir;
        // The caster (or anything but auto switch) put a lobby on while it's down: their choice wins
        // for this outage.
        bool fresh;
        lock (_lock) { fresh = !ReferenceEquals(air, _seenAir); _seenAir = air; }
        if (fresh && air.By != "health")
            foreach (var l in air.Lobbies)
                if (Health.Find(l)?.DownSince <= air.Since) Handled(l);   // already down when chosen

        bool changed = false;
        string? moved = null;
        // Held: a lobby that drops stays on stream until the caster moves (its card still comes up). The desk page
        // gone or just back: its lobbies aren't down, their data is on its way again.
        if (HealthConfig.AutoSwitch && !pageWait && OffDown(air) is { } off && !HoldBack("Auto switch off a lobby that dropped"))
        {
            string? to = off.Go();
            changed = to != null;
            if (changed && off.From is { } from)
            {
                moved = to;
                // Once per outage: every lobby that was on and is down now counts as dealt with.
                foreach (var l in air.Lobbies.Append(from)) Handled(l);
                AutoSwitched = new(from, string.Join(", ", Health.Status(from).Problems), to!, now, air);
            }
            if (changed) lock (_lock) _seenAir = OnAir;
        }
        foreach (var lobby in wentDown)
        {
            bool on = air.Has(lobby);
            string text = $"LOBBY {lobby} DOWN: {string.Join(", ", Health.Status(lobby).Problems)}." + (moved != null && on ? $" Switched to {moved}." : "");
            var card = AddNotice(lobby, "lobbyDown", on ? "must" : "high", text, on ? 100 : 80, null);
            lock (_lock)
            {
                Of(lobby).CardGone(now);
                Of(lobby).DownCard = card;
            }
        }
        return changed;
    }

    /// <summary>
    /// What auto switch would do now about a lobby on stream that's down: the lobby it moves off (null: nothing
    /// for the banner), and the switch, which says where it went (null: nowhere to go). Null: nothing to do.
    /// </summary>
    private (string? From, Func<string?> Go)? OffDown(OnAir air)
    {
        var on = air.Lobbies.ToList();
        switch (air.Layout)
        {
            case "full" when on.Any(FreshlyDown):
                return (on[0], AwayFrom);
            // A sponsor break carries on: a healthy lobby goes into its picture (none: the break stays, RECONNECTING).
            case "break" when on.Any(FreshlyDown):
                return (on[0], () =>
                {
                    if ((Hot() ?? Showable().FirstOrDefault()) is { } to && IntoBreak(to.Lobby, "health", null) != null) return $"{to.Lobby} (the sponsor break carries on)";
                    Handled(on[0]);
                    return null;
                });
            case "2up" or "4up" when on.All(IsDown) && on.Any(FreshlyDown):
                return (on.First(FreshlyDown), AwayFrom);
            // A tile down for a while: the next lobby takes its place.
            case "2up" or "4up" when on.Any(l => DownLong(l) && FreshlyDown(l)):
                return (null, () =>
                {
                    var slots = air.Slots.ToList();
                    for (int i = 0; i < slots.Count; i++)
                    {
                        if (slots[i] is not { } l || !DownLong(l) || !FreshlyDown(l)) continue;
                        Handled(l);
                        slots[i] = Showable().FirstOrDefault(r => !slots.Contains(r.Lobby, StringComparer.OrdinalIgnoreCase))?.Lobby;
                    }
                    Show("", air.Layout, null, slots, "health");
                    return "";
                });
            case "grid" when on.Count > 0 && GridLobbies().Union(on, StringComparer.OrdinalIgnoreCase).ToList() is var grid && grid.All(IsDown) && grid.Any(FreshlyDown):
                return (grid.First(FreshlyDown), AwayFrom);
            // Something to show again: the top lobby if it's worth it, else the grid.
            case "slate" when air.By == "health" && Showable().Any():
                return (null, AwayFrom);
            default: return null;
        }
    }

    /// <summary>The lobbies auto switch can go to, the best first.</summary>
    private IEnumerable<LobbyRank> Showable() => Up().Where(r => r.Phase != "menu");

    /// <summary>The best of them, when something's going on there.</summary>
    private LobbyRank? Hot() => Showable().FirstOrDefault(r => r.Tier is "must" or "veryHigh" or "high");

    /// <summary>
    /// Off a lobby that's down: the next lobby worth showing, else the grid, else the "be right back"
    /// slate (or intermission when nobody was mid-game). Says where it went.
    /// </summary>
    private string AwayFrom()
    {
        if (Hot() is { } hot) { Show(hot.Lobby, by: "health"); return hot.Lobby; }
        if (Showable().Any()) { ShowGrid("health"); return "the grid"; }
        // Nobody was mid-game (between games or rounds): intermission says it better.
        if (HealthConfig.Slate && Board.Ranking().Any(r => r.Phase is "ingame" or "meeting")) { ShowSlate("health"); return "the be-right-back screen"; }
        ShowIntermission("health");
        return "intermission";
    }

    /// <summary>Removes a lobby from the health panel (its referee has gone for the day).</summary>
    public void ForgetHealth(string lobby)
    {
        Health.Forget(lobby);
        lock (_lock)
        {
            Of(lobby).Down = false;
            Of(lobby).CardGone(_clock());
        }
    }

    /// <summary>Simulation: a lobby's video, audio or data drops, everything drops, lag, the referee crashes, or it reconnects.</summary>
    public bool SimFail(string lobby, string what)
    {
        if (_sim is not { } sim) return false;
        lock (sim) return sim.Fail(lobby, what, _clock());
    }
}
