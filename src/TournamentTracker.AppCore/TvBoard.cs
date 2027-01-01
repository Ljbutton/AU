namespace TournamentTracker.App;

/// <summary>
/// What the TV board shows: every lobby the organiser's view knows (with an administration code) and this PC's
/// own lobby, with the round's standings. Picked field by field from what The Button has: people in the game may
/// be in the room, so only what the players already know goes out. A death shows once a meeting revealed it, and
/// roles, kills, tasks, the hosts' video links and Discord names never do.
/// </summary>
internal sealed class TvBoard
{
    /// <summary>A lobby not heard from for this long is left off.</summary>
    private const double GoneAfter = 15 * 60;
    private const int MaxEvents = 3;

    // This PC's lobby: the mod's status has who's really dead, so who was dead in a meeting is kept here.
    private HashSet<string> _known = new();
    private string _game = "";
    // Its standings as they were before the games still waiting for Submit.
    private object? _standings;
    private string _standingsOf = "";

    private sealed record Lobby(string Label, string Phase, bool Quiet, string? Hot, string Map, string Code, int Round, int Game, int PerRound, List<object> Players, List<object> Events);

    /// <param name="organiser">The organiser's view as its tab gets it (null: no administration code).</param>
    /// <param name="status">The mod's status (null: Among Us isn't running here).</param>
    public object Build(JsonElement? organiser, JsonElement? status)
    {
        var lobbies = new List<Lobby>();
        var tables = new List<object>();
        string tournament = "", problem = "";
        int round = 0;
        bool shared = false;
        if (organiser is { } o)
        {
            tournament = o.Str("tournament") ?? "";
            problem = o.Str("problem") != null ? "Can't read the results channel" : "";
            round = o.Int("round") ?? 0;
            lobbies.AddRange(o.Items("lobbies").Where(l => !(l.Num("age") > GoneAfter) && l.Get("data").Str("phase") is not (null or "Menu")).Select(Shared));
            tables = SharedTables(o);
            shared = tables.Count > 0;
        }
        if (status is { } s)
        {
            if (Own(s) is { } own)
            {
                // Straight from the game here: newer than the same lobby's message in the results channel.
                string? hot = lobbies.FirstOrDefault(l => l.Label.Same(own.Label)) is { } old && old.Phase == own.Phase ? old.Hot : null;
                var events = lobbies.FirstOrDefault(l => l.Label.Same(own.Label))?.Events ?? own.Events;
                lobbies.RemoveAll(l => l.Label.Same(own.Label));
                lobbies.Insert(0, own with { Hot = hot ?? own.Hot, Events = events });
            }
            if (tournament.Length == 0) tournament = s.Str("tournament") ?? "";
            if (round == 0) round = s.Int("round") ?? 0;
            if (!shared && OwnTable(s) is { } table) tables.Add(table);
        }
        return new { tournament, problem, round, lobbies, tables };
    }

    // ---- From the organiser's view ------------------------------------------------------------

    private static Lobby Shared(JsonElement l)
    {
        var d = l.Get("data");
        string phase = d.Str("phase") ?? "";
        return new Lobby(l.Str("label") ?? "", phase, l.Flag("quiet"), l.Str("hot"), d.Str("map") ?? "", d.Str("code") ?? "",
            d.Int("round") ?? 0, GameNumber(d.Int("played") ?? 0, d.Int("per") ?? 0, phase), d.Int("per") ?? 0,
            // name, colour, dead as players know it (what follows in the row is for staff only)
            d.Items("p").Select(p => Player(p[0].GetString(), p[1].GetInt32(), p[2].GetInt32() != 0)).ToList(),
            d.Items("f").Where(e => Organizer.PublicEvents.Contains(e[1].GetString() ?? "")).TakeLast(MaxEvents)
                .Select(e => (object)new { at = e[0].GetString(), text = e[2].GetString() }).ToList());
    }

    private static List<object> SharedTables(JsonElement o)
    {
        var tables = new List<object>();
        if (o.Obj("standings") is not { } st) return tables;
        int round = o.Int("standingsRound") ?? 0, per = o.Int("perRound") ?? 0, cut = o.Int("advance") ?? 0;
        var each = st.Items("lobbies").Where(l => l.Items("rows").Any()).ToList();
        foreach (var l in each)
            tables.Add(Table($"Round {round} · {l.Str("lobby")}", After(l.Int("played") ?? 0, per, cut), cut, l.Items("rows")));
        if (each.Count > 1)
            tables.Add(Table($"Round {round} · every lobby", "Players move on per lobby, so there's no cut line here.", 0, st.Items("all")));
        return tables;
    }

    private static string After(int played, int per, int cut) =>
        (per > 0 ? $"After game {played} of {per}" : $"After {played} game{(played == 1 ? "" : "s")}") + (cut > 0 ? $" · top {cut} move on" : "");

    // ---- From the mod on this PC ----------------------------------------------------------------

    private Lobby? Own(JsonElement s)
    {
        string phase = s.Str("phase") ?? "Menu";
        // A game ending, a void, another lobby: nobody from before is known to be dead any more.
        string game = $"{s.Str("lobbyCode")}|{s.Int("round")}|{s.Int("gamesThisRound")}|{s.Obj("lastGame")?.Str("name")}";
        if (game != _game || phase is "Menu" or "Lobby") _known = new();
        _game = game;
        if (phase == "Menu") return null;
        var players = s.Items("players").Where(p => !p.Flag("referee")).ToList();
        var dead = players.Where(p => p.Flag("dead")).Select(p => p.Str("key") ?? "").ToHashSet();
        if (phase == "Meeting") _known = dead;
        else _known.IntersectWith(dead);
        int per = s.Int("gamesPerRound") ?? 0, round = s.Int("round") ?? 0;
        bool tournament = round > 0 && s.Str("mode") == "Tournament";
        return new Lobby(s.Str("lobby") ?? "", phase, false, phase == "Meeting" ? "Meeting" : null, s.Str("map") ?? "", s.Str("lobbyCode") ?? "",
            tournament ? round : 0, tournament ? GameNumber(s.Int("gamesThisRound") ?? 0, per, phase) : 0, tournament ? per : 0,
            players.Select(p => Player(p.Str("name"), p.Int("color") ?? -1, p.Flag("disconnected") || _known.Contains(p.Str("key") ?? ""))).ToList(), new());
    }

    /// <summary>
    /// The first table of the Referee tab's points. This PC's own count has a finished game in it before the referee
    /// submits it: until then the table stays as it was, and says so.
    /// </summary>
    private object? OwnTable(JsonElement s)
    {
        string of = $"{s.Str("tournamentId")}|{s.Int("round")}|{s.Str("lobby")}";
        if (of != _standingsOf) { _standings = null; _standingsOf = of; }
        if (s.Obj("points") is not { } points) return _standings;
        bool waiting = !points.Flag("combined") && s.Get("games").Items("waiting").Any(g => !g.Flag("voided"));
        if (waiting) return _standings ?? Table("Standings", "They show once the last game's points are submitted.", 0, Array.Empty<JsonElement>());
        var first = points.Items("sections").FirstOrDefault();
        if (!first.Items("rows").Any()) return _standings = null;
        return _standings = Table(first.Str("title") ?? "Standings", first.Int("cut") > 0 ? first.Str("note") ?? "" : "", first.Int("cut") ?? 0, first.Items("rows"));
    }

    // ---- Both -----------------------------------------------------------------------------------

    /// <summary>The game being played, or the next one: 1 to the round's last.</summary>
    private static int GameNumber(int played, int per, string phase)
    {
        int n = played + (phase is "Tasks" or "Meeting" or "Lobby" ? 1 : 0);
        return per > 0 ? Math.Min(n, per) : n;
    }

    private static object Player(string? name, int color, bool dead) => new { name = name ?? "", color, dead };

    private static object Table(string title, string note, int cut, IEnumerable<JsonElement> rows) => new
    {
        title, note, cut,
        rows = rows.Select(r => new { rank = r.Int("rank") ?? 0, name = r.Str("name") ?? "", color = r.Int("color") ?? -1, points = r.Num("points") ?? 0, up = r.Flag("advancing") }).ToList(),
    };
}
