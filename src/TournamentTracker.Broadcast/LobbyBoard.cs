namespace TournamentTracker.App.Broadcast;

/// <summary>One reason a lobby is worth showing right now, with its points after fading.</summary>
public sealed record Play
{
    /// <summary>Merges repeats: the same key updates the same play (e.g. "sabotage:Reactor").</summary>
    public string Key { get; set; } = "";
    /// <summary>The config rule it scores by.</summary>
    public string Rule { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime At { get; set; }
    /// <summary>Last time it happened again (repeats bump it).</summary>
    public DateTime Updated { get; set; }
    /// <summary>For states (danger, meeting): when it stopped. Null while it lasts, or for one-off plays.</summary>
    public DateTime? Ended { get; set; }
    public bool IsState { get; set; }
    public int Repeats { get; set; } = 1;
    public double Value { get; set; }
    /// <summary>The event that made it, as the lobby sent it (for the card and the replay).</summary>
    public JsonElement? Source { get; set; }
    /// <summary>A state that's still on (it doesn't fade until it stops).</summary>
    public bool Lasting => IsState && Ended == null;
}

/// <summary>A player in a lobby, with what's needed to match them to the roster.</summary>
public sealed class LobbyPlayer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Color { get; set; }
    public string Key { get; set; } = "";
    public string? Discord { get; set; }
    public bool? Imp { get; set; }
    public bool? Dead { get; set; }
}

/// <summary>How a lobby's game stands, from its latest snapshot.</summary>
public record LobbyNow
{
    public string Lobby { get; init; } = "";
    public string Phase { get; set; } = "menu";
    /// <summary>In a game, or its meeting.</summary>
    public bool InGame => Phase is "ingame" or "meeting";
    public string? Game { get; set; }
    public int Round { get; set; }
    public string? Map { get; set; }
    public int? Crew { get; set; }
    public int? Imps { get; set; }
    public int? TaskPct { get; set; }
    public string? Sabotage { get; set; }
    public bool SabotageCritical { get; set; }
    public double? SabotageLeft { get; set; }
    public double? SabotageFixing { get; set; }
    public bool Danger { get; set; }
    public double? Clock { get; set; }
    /// <summary>The spectator view on the host's screen (lit, vision, "!", eye, focus), as it last said.</summary>
    public JsonElement? Spec { get; set; }
    /// <summary>This game's players (from its start), for picking whose vision to show.</summary>
    public List<JsonElement> Players { get; set; } = new();
}

/// <summary>A lobby as the caster sees it: the latest snapshot plus what's been happening.</summary>
public sealed record LobbyLive : LobbyNow
{
    public DateTime LastSeen { get; set; }
    public string? DangerText { get; set; }
    public JsonElement? DangerSource { get; set; }
    public string? MeetingText { get; set; }
    /// <summary>The meeting event (caller and body), for the meeting card's players and replay.</summary>
    public JsonElement? MeetingSource { get; set; }
    /// <summary>Each ending's points for this game, from the referee's mod ("points on the line").</summary>
    public JsonElement? IfEnded { get; set; }
    /// <summary>
    /// Everyone in the lobby now (from the snapshots), by player id. Replaced whole by each snapshot,
    /// never changed in place: the desk, the deck and the overlay read it without the board's lock.
    /// </summary>
    public Dictionary<int, LobbyPlayer> People { get; internal set; } = new();
    public Dictionary<string, Play> Plays { get; } = new();
}

/// <summary>A lobby's ranking: its score, tier, a one-line status and the plays behind it, with a copy of how its game stands.</summary>
public sealed record LobbyRank : LobbyNow
{
    public LobbyRank(LobbyNow now) : base(now) { }
    public bool Online { get; init; }
    public double Score { get; init; }
    public string Tier { get; init; } = "low";
    public string Line { get; init; } = "";
    public List<LobbyPlayer> People { get; init; } = new();
    public List<Play> Plays { get; init; } = new();
}

/// <summary>A lobby's events in words, for the desk's cards and the Watch page's feed (who: the name tag of the player in that property of the event).</summary>
internal static class EventWords
{
    public static string In(JsonElement m) => m.Str("room") is { Length: > 0 } room ? " in " + room : "";

    public static string Kill(JsonElement m, Func<string, string?> who) =>
        $"{who("killer") ?? "Someone"} killed {who("victim") ?? "someone"}{In(m)}{(m.Flag("winning") ? ": impostors win" : "")}";

    public static string Meeting(bool emergency, Func<string, string?> who) =>
        (who("caller") ?? "Someone") + (emergency ? " called an emergency meeting" : $" reported {who("body") ?? "a"}'s body");

    public static string Ejected(JsonElement m, string who) => $"{who} ejected: {(m.Flag("wasImpostor") ? "Impostor" : "not the Impostor")}";

    public static string End(JsonElement m)
    {
        if (m.Flag("abandoned")) return "Game abandoned";
        string how = m.Str("how") switch { "tasks" => " on tasks", "vote" => " by vote", "kills" => " by kills", "sabotage" => " by sabotage", "disconnect" => " (someone left)", _ => "" };
        return m.Str("winner") is { Length: > 0 } winner ? $"{winner} win{how}" : "Game over";
    }
}

/// <summary>
/// Every lobby's live state, fed with the messages the lobbies send (events and 1 s
/// snapshots), and the ranking: who's most worth showing right now.
/// </summary>
public sealed class LobbyBoard
{
    private readonly Func<PriorityConfig> _config;
    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private readonly Dictionary<string, LobbyLive> _lobbies = new(StringComparer.OrdinalIgnoreCase);

    public LobbyBoard(Func<PriorityConfig> config, Func<DateTime>? clock = null)
    {
        _config = config;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>A player's roster name (key, Discord ID, in-game name), or null to use the game's name.</summary>
    public Func<string, string?, string, string?>? RosterName { get; set; }

    /// <summary>
    /// Raised for every new or updated play, for the notification cards. Raised after the board's
    /// lock is let go, with a copy of the play: the desk's handler takes the desk's lock, and the
    /// desk asks the board for lobbies while holding its own, so raising it inside would deadlock.
    /// </summary>
    public event Action<string, Play>? PlayChanged;
    // Plays changed by the message being taken, raised once the lock is let go (only touched under it).
    private readonly List<(string Lobby, Play Play)> _changed = new();

    /// <summary>Removes lobbies altogether (the simulator's, when it stops).</summary>
    public void Forget(Func<string, bool> which)
    {
        lock (_lock) _lobbies.RemoveKeys(which);
    }

    public LobbyLive? Lobby(string name)
    {
        lock (_lock) return _lobbies.GetValueOrDefault(name);
    }

    // ---- Taking messages ----------------------------------------------------------------

    /// <summary>One message from a lobby (a feed item, as JSON).</summary>
    public void Apply(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Apply(doc.RootElement);
    }

    public void Apply(JsonElement m)
    {
        string lobby = m.Str("lobby") ?? "";
        if (lobby.Length == 0) return;
        List<(string Lobby, Play Play)> changed;
        lock (_lock)
        {
            if (!_lobbies.TryGetValue(lobby, out var l)) _lobbies[lobby] = l = new LobbyLive { Lobby = lobby };
            var now = _clock();
            l.LastSeen = now;
            l.Game = m.Str("game") ?? l.Game;
            l.Round = m.Int("round") ?? l.Round;
            l.Clock = m.Num("clock");
            try
            {
                if (m.Str("type") == "snap") Snapshot(l, m, now);
                else if (m.Str("type") == "event") Event(l, m, now);
            }
            finally
            {
                changed = _changed.ToList();
                _changed.Clear();
            }
        }
        foreach (var (name, play) in changed) PlayChanged?.Invoke(name, play);
    }

    /// <summary>A play changed: noted under the lock, raised after it (see <see cref="PlayChanged"/>).</summary>
    private void Changed(LobbyLive l, Play p) => _changed.Add((l.Lobby, p with { }));

    private void Snapshot(LobbyLive l, JsonElement m, DateTime now)
    {
        l.Phase = m.Str("phase") ?? l.Phase;
        l.Map = m.Str("map") ?? l.Map;
        l.Crew = m.Int("crewAlive");
        l.Imps = m.Int("impAlive");
        l.TaskPct = m.Int("taskPct");
        l.Danger = m.Flag("danger");
        if (m.Obj("spec") is { } spec) l.Spec = spec.Clone();
        People(l, m.Arr("players"));
        l.IfEnded = m.Obj("ifEnded")?.Clone();
        var sabotage = m.Obj("sabotage");
        l.Sabotage = sabotage?.Str("system");
        l.SabotageCritical = sabotage?.Flag("critical") == true;
        l.SabotageLeft = sabotage?.Num("timeLeft");
        l.SabotageFixing = sabotage?.Num("fixing");
        States(l, now);
    }

    /// <summary>The ongoing states, from the latest snapshot. A state that stops fades out.</summary>
    private void States(LobbyLive l, DateTime now)
    {
        var c = _config();
        bool inGame = l.InGame;
        int crew = l.Crew ?? 0, imps = l.Imps ?? 0;
        double Limit(string rule, double usual) => c.Rule(rule).Threshold ?? usual;
        // A state's play is named after the rule it scores by.
        void State(string rule, bool on, string text, JsonElement? source = null)
        {
            var p = l.Plays.GetValueOrDefault(rule);
            if (!on)
            {
                if (p != null) p.Ended ??= now;
                return;
            }
            if (p is not { Ended: null }) l.Plays[rule] = p = new Play { Key = rule, Rule = rule, IsState = true, At = now, Source = source };
            else if (p.Text == text) return;
            p.Text = text;
            p.Updated = now;
            Changed(l, p);
        }

        State("lobby", !inGame, l.Phase == "ended" ? "Game over" : l.Phase == "menu" ? "Not in a lobby" : "In the lobby");
        State("inGame", inGame, "Playing");
        State("meeting", l.Phase == "meeting", l.MeetingText ?? "Meeting", l.MeetingSource);
        State("danger", inGame && l.Danger, l.DangerText ?? "Danger: an impostor is alone with a crewmate", l.DangerSource);
        bool critical = inGame && l.SabotageCritical && l.SabotageLeft < Limit("criticalSabotage", 15);
        string sabText = l.Sabotage + (l.SabotageLeft is { } left ? $" {Math.Ceiling(left)}s" : " sabotaged");
        State("criticalSabotage", critical, sabText + ", nobody fixing");
        State("sabotage", inGame && l.Sabotage != null && !critical, sabText);
        State("oneKillFromWin", inGame && imps > 0 && crew - imps == 1, $"One kill from an impostor win ({crew} crew v {imps})");
        State("taskBar", inGame && (l.TaskPct ?? 0) >= Limit("taskBar", 85), $"Task bar {l.TaskPct}%");
        State("finalPlayers", inGame && crew + imps > 0 && crew + imps <= Limit("finalPlayers", 3), $"Final {crew + imps}");
        State("closeCounts", inGame && imps > 0 && crew - imps > 1 && crew - imps <= Limit("closeCounts", 2), $"Close: {crew} crew v {imps}");
    }

    /// <summary>Who's in the lobby (nothing changes when the message doesn't say): a new dictionary each time, so readers holding the old one are never disturbed.</summary>
    private static void People(LobbyLive l, JsonElement? list)
    {
        if (list == null) return;
        var people = new Dictionary<int, LobbyPlayer>();
        foreach (var p in list.Value.EnumerateArray())
        {
            if (p.Int("id") is not { } id || id < 0) continue;
            people[id] = new LobbyPlayer
            {
                Id = id, Name = p.Str("name") ?? "", Color = p.Int("color") ?? 0, Key = p.Str("key") ?? "",
                Discord = p.Str("discord"), Imp = p.Bool("imp"), Dead = p.Bool("dead"),
            };
        }
        l.People = people;
    }

    /// <summary>A player's name as the caster shows it: the roster's, else the game's.</summary>
    public string DisplayName(LobbyLive l, int id, string fallback) =>
        l.People.TryGetValue(id, out var p) && RosterName?.Invoke(p.Key, p.Discord, p.Name) is { } real ? real : fallback;

    public string NameOf(LobbyPlayer p) => RosterName?.Invoke(p.Key, p.Discord, p.Name) ?? p.Name;

    /// <summary>A name tag ([[colour|name]]) for a player object in an event.</summary>
    internal string? Tag(LobbyLive l, JsonElement m, string prop) => m.Obj(prop) is not { } p ? null
        : NameTag.Make(p.Int("color") ?? 0, DisplayName(l, p.Int("id") ?? -1, p.Str("display") ?? p.Str("name") ?? p.Str("colorName") ?? "?"));

    private void Event(LobbyLive l, JsonElement m, DateTime now)
    {
        string? Name(string prop) => Tag(l, m, prop);
        string Id(string prop) => m.Obj(prop) is { } p ? (p.Int("id") ?? -1).ToString() : "?";
        // A play that just happened (again: the same one, counted).
        void Add(string key, string rule, string text)
        {
            var source = m.Clone();
            if (l.Plays.TryGetValue(key, out var p) && !p.IsState) p.Repeats++;
            else l.Plays[key] = p = new Play { Key = key, Rule = rule, At = now };
            p.Updated = now;
            p.Text = text;
            p.Source = source;
            Changed(l, p);
        }
        // What a state that's on already is about, now that its event is here.
        void Tell(string state, string text)
        {
            if (l.Plays.GetValueOrDefault(state) is not { Ended: null } p) return;
            p.Text = text;
            p.Updated = now;
            p.Source = m.Clone();
            Changed(l, p);
        }
        long? t = m.Long("t");
        switch (m.Str("kind"))
        {
            case "kill":
                Add($"kill:{t}", m.Flag("winning") ? "winningKill" : "kill", EventWords.Kill(m, Name));
                break;
            case "eject":
                if (Name("ejected") is { } who) Add($"eject:{t}", "eject", EventWords.Ejected(m, who));
                else Add($"eject:{t}", "ejectSkipped", m.Flag("tie") ? "Tied vote: nobody ejected" : "Vote skipped");
                l.MeetingText = null;
                l.MeetingSource = null;
                break;
            case "meeting":
                l.MeetingSource = m.Clone();
                l.MeetingText = EventWords.Meeting(m.Flag("emergency"), Name);
                Tell("meeting", l.MeetingText);
                break;
            case "danger" when m.Str("state") == "start":
                l.DangerText = $"{Name("impostor") ?? "An impostor"} alone with {Name("crewmate") ?? "a crewmate"}{EventWords.In(m)}, kill ready";
                l.DangerSource = m.Clone();
                Tell("danger", l.DangerText);
                break;
            case "vent" when m.Str("action") == "enter":
                Add($"vent:{Id("player")}", "vent", $"{Name("player") ?? "Someone"} vented{EventWords.In(m)}");
                break;
            case "witnessed_kill":
                Add($"witnessed:{t}", "witnessedKill", $"{Name("witness") ?? "Someone"} SAW {Name("impostor") ?? "the impostor"} kill{EventWords.In(m)}");
                break;
            case "witnessed_vent":
                Add($"witnessedVent:{Id("witness")}:{Id("impostor")}", "witnessedVent", $"{Name("witness") ?? "Someone"} SAW {Name("impostor") ?? "the impostor"} vent{EventWords.In(m)}");
                break;
            case "gameStart":
                l.Map = m.Str("map") ?? l.Map;
                l.Players = m.Items("players").Select(x => x.Clone()).ToList();
                People(l, m.Arr("roster"));
                l.DangerText = l.MeetingText = null;
                l.MeetingSource = null;
                l.Plays.RemoveKeys(k => !l.Plays[k].IsState);
                Add("gameStart", "gameStart", $"Game started on {l.Map ?? "the map"}");
                break;
            case "gameEnd":
                Add("gameEnd", "gameEnd", EventWords.End(m));
                break;
        }
    }

    // ---- Ranking ------------------------------------------------------------------------

    /// <summary>A play's points now: full while it lasts or holds, then halving every half-life.</summary>
    private static double ValueOf(Play p, PriorityRule rule, double halfLife, DateTime now)
    {
        if (!rule.On) return 0;
        if (p.Lasting) return rule.Points;
        double age = p.IsState ? (now - p.Ended!.Value).TotalSeconds : (now - p.Updated).TotalSeconds - rule.HoldSeconds;
        return age <= 0 ? rule.Points : rule.Points * Math.Pow(0.5, age / Math.Max(0.1, halfLife));
    }

    public List<LobbyRank> Ranking()
    {
        var c = _config();
        var now = _clock();
        var list = new List<LobbyRank>();
        lock (_lock)
        {
            foreach (var l in _lobbies.Values)
            {
                bool online = (now - l.LastSeen).TotalSeconds <= c.OfflineAfterSeconds;
                foreach (var p in l.Plays.Values) p.Value = Math.Round(ValueOf(p, c.Rule(p.Rule), c.HalfLifeSeconds, now), 1);
                // Faded-out plays go (states that are still on stay).
                l.Plays.RemoveKeys(k => l.Plays[k] is { Value: < 0.5, Lasting: false });
                var plays = l.Plays.Values.Where(p => p.Value > 0).OrderByDescending(p => p.Value).ThenByDescending(p => p.Updated).ToList();
                double score = 0;
                if (online && plays.Count > 0)
                {
                    // Other plays add a little, but never lift a lobby into a higher tier than its top play's.
                    double top = plays[0].Value;
                    score = Math.Min(c.CeilingFor(top), top + c.OthersShare * plays.Skip(1).Sum(p => p.Value));
                }
                list.Add(new LobbyRank(l)
                {
                    Online = online,
                    Score = Math.Round(score, 1),
                    Tier = online ? c.TierOf(score) : "offline",
                    Line = online ? Line(l, plays) : "Offline: no data from this lobby",
                    People = l.People.Values.OrderBy(p => p.Id).ToList(),
                    Plays = plays.Select(p => p with { }).ToList(),
                });
            }
        }
        return list.OrderByDescending(r => r.Online).ThenByDescending(r => r.Score).ThenBy(r => r.Lobby).ToList();
    }

    /// <summary>The status line: the top play, plus who's left.</summary>
    private static string Line(LobbyLive l, List<Play> plays)
    {
        string top = plays.Count > 0 ? plays[0].Text : l.Phase == "lobby" ? "In the lobby" : "Quiet";
        return l.InGame && l.Crew.HasValue ? $"{top} · {l.Crew} crew v {l.Imps} imp · tasks {l.TaskPct}%" : top;
    }
}
