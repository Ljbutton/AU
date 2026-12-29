namespace TournamentTracker.App.Broadcast;

/// <summary>A talking point for the caster.</summary>
public sealed record Note
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>The note, with name tags ("[[colour|Name]]").</summary>
    public string Text { get; set; } = "";
    public List<string> Players { get; set; } = new();
    public double Weight { get; set; }
    public bool Pinned { get; set; }
}

/// <summary>
/// Storyline notes from the stats database: win records, streaks, first blood, most kills, fastest
/// wins, who keeps killing whom, who keeps getting voted out, and milestones about to be hit.
/// Notes about players in the lobbies on stream come first. Pin, dismiss or mark used
/// (kept in notes-state.json).
/// </summary>
public sealed class Storylines
{
    private sealed class State
    {
        public HashSet<string> Pinned { get; set; } = new();
        public HashSet<string> Dismissed { get; set; } = new();
        public HashSet<string> Used { get; set; } = new();
    }

    private readonly GameArchive _archive;
    private readonly Tables _tables;
    private readonly string? _statePath;
    private readonly object _lock = new();
    private readonly State _state;

    public Storylines(GameArchive archive, Tables tables, string? statePath)
    {
        _archive = archive;
        _tables = tables;
        _statePath = statePath;
        _state = Files.ReadJson<State>(statePath) ?? new State();
    }

    /// <summary>pin / unpin / dismiss / used / restore.</summary>
    public void Mark(string id, string what)
    {
        lock (_lock)
        {
            switch (what)
            {
                case "pin": _state.Pinned.Add(id); _state.Dismissed.Remove(id); break;
                case "unpin": _state.Pinned.Remove(id); break;
                case "dismiss": _state.Dismissed.Add(id); _state.Pinned.Remove(id); break;
                case "used": _state.Used.Add(id); _state.Pinned.Remove(id); break;
                case "restore": _state.Dismissed.Remove(id); _state.Used.Remove(id); break;
            }
            Files.SaveJson(_statePath, _state);
        }
    }

    /// <summary>
    /// The same note about several players becomes one: "5 players are 3–0 as crewmate today: A, B, C, D
    /// and E". Its id stays the same as more players join it (pin and used keep working).
    /// </summary>
    public static List<Note> Merge(List<Note> notes, string day)
    {
        var result = new List<Note>();
        // About one player, named once: the same note but for the name (a note of any other kind stands alone).
        foreach (var g in notes.GroupBy(n => n.Players.Count == 1 && NameTag.Token.Matches(n.Text).Count == 1 ? (Kind: n.Kind, Template: NameTag.Token.Replace(n.Text, "{P}")) : (Kind: "", Template: n.Id)))
        {
            var list = g.ToList();
            if (list.Count < 2 || g.Key.Kind.Length == 0) { result.AddRange(list); continue; }
            string template = g.Key.Template;
            var names = list.Select(n => NameTag.Token.Match(n.Text).Value).ToList();
            string who = names.Count == 2 ? $"{names[0]} and {names[1]}" : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
            string text = template.StartsWith("{P} is ", StringComparison.Ordinal) ? $"{list.Count} players are {template.Substring(7)}: {who}"
                : template.StartsWith("{P} has ", StringComparison.Ordinal) ? $"{list.Count} players have {template.Substring(8)}: {who}"
                : template.Replace("{P}", who);
            result.Add(new Note
            {
                Id = $"{day}|{g.Key.Kind}|group|{Stable(template):x}", Kind = g.Key.Kind, Text = text,
                Players = list.SelectMany(n => n.Players).Distinct().ToList(),
                Weight = list.Max(n => n.Weight) + 0.3 * (list.Count - 1),
            });
        }
        return result;
    }

    /// <summary>The same number for the same text every run (string.GetHashCode changes per run, losing pins and used marks).</summary>
    private static uint Stable(string s) { uint h = 2166136261; foreach (char c in s) { h ^= c; h *= 16777619; } return h; }

    private static string Time(double s) => $"{(int)s / 60}:{(int)s % 60:00}";

    // The notes as last worked out (before pins and focus), and from which games: the desk asks on
    // every poll and the intermission screen 4 times a second, and the games change a few times an hour.
    private ((int Archive, int Tables, string Days) From, List<Note> Notes)? _made;

    /// <summary>
    /// Every note that applies now, most relevant first. <paramref name="focus"/>: players in the
    /// lobbies on stream (or about to be), whose notes go first.
    /// </summary>
    public List<Note> Notes(ISet<string> focus, int max = 40)
    {
        // Asking the tables for the round first has them notice new games (their version goes up then).
        _ = _tables.CurrentRound;
        var from = (_archive.Version, _tables.Version, $"{_archive.Day:yyyy-MM-dd}|{DateTime.Now:yyyy-MM-dd}");
        List<Note>? made;
        lock (_lock) made = _made is { } m && m.From == from ? m.Notes : null;
        if (made == null)
        {
            made = Make();
            lock (_lock) _made = (from, made);
        }
        // Copies: pins and focus are added to each caller's own.
        var notes = made.Select(n => n with { }).ToList();
        lock (_lock)
        {
            foreach (var n in notes)
            {
                n.Pinned = _state.Pinned.Contains(n.Id);
                if (n.Players.Any(focus.Contains)) n.Weight += 5;
                if (n.Pinned) n.Weight += 100;
            }
            return notes.Where(n => !_state.Dismissed.Contains(n.Id) && !_state.Used.Contains(n.Id))
                .GroupBy(n => n.Id).Select(g => g.First())
                .OrderByDescending(n => n.Weight).Take(max).ToList();
        }
    }

    /// <summary>Every note today's games make (before pins, dismissals and focus).</summary>
    private List<Note> Make()
    {
        var today = _archive.Today();
        var notes = new List<Note>();
        string day = DateTime.Now.ToString("yyyy-MM-dd");
        var names = new Dictionary<string, (string Name, int Color)>();
        foreach (var g in today) foreach (var p in g.Players) names[p.Key] = (p.Name, p.Color);
        string T(string key) => names.TryGetValue(key, out var n) ? NameTag.Make(n.Color, n.Name) : key;
        void Add(string kind, string text, double weight, params string[] players) =>
            notes.Add(new Note { Id = $"{day}|{kind}|{string.Join(",", players)}|{Stable(text):x}", Kind = kind, Text = text, Weight = weight, Players = players.ToList() });

        int Kills(string key) => today.Sum(g => g.P(key)?.Kills ?? 0);

        var finished = today.Where(g => g.Winner != null).ToList();
        // Win records and streaks.
        foreach (var key in names.Keys)
        {
            var mine = finished.Select(g => g.P(key)).OfType<ArchivedPlayer>().ToList();
            foreach (var (imp, side, least, weight, each) in new[] { (true, "impostor", 2, 1.6, 0.2), (false, "crewmate", 3, 1.2, 0.1) })
            {
                var played = mine.Where(p => p.Imp == imp).ToList();
                int won = played.Count(p => p.Won == true);
                if (played.Count >= least) Add("record", $"{T(key)} is {won}–{played.Count - won} as {side} today", weight + played.Count * each, key);
            }
            bool wins = mine.LastOrDefault()?.Won == true;
            int streak = mine.AsEnumerable().Reverse().TakeWhile(p => (p.Won == true) == wins).Count();
            if (streak >= 3) Add("streak", $"{T(key)} has {(wins ? "won" : "lost")} {streak} in a row", 3.5 + streak * 0.5, key);
            if (streak == 4 && wins) Add("milestone", $"One more win and {T(key)} makes it 5 in a row", 5, key);
            int kills = Kills(key);
            if (kills is 4 or 9 or 14 or 19 or 24) Add("milestone", $"{T(key)} is one kill from {kills + 1} today", 3.5, key);
        }
        // First blood of the day, and of the round.
        ArchivedGame? FirstBlood(IEnumerable<ArchivedGame> games) => games.Where(g => g.Kills.Count > 0).MinBy(g => g.StartedAt.AddSeconds(g.Kills[0].At));
        var first = FirstBlood(today);
        if (first?.Kills[0] is { } blood) Add("firstBlood", $"First blood of the day: {T(blood.Killer)} on {T(blood.Victim)}{(blood.Room != null ? " in " + blood.Room : "")} ({first.Game})", 1.2, blood.Killer, blood.Victim);
        int round = today.Select(g => g.Round).DefaultIfEmpty(0).Max();
        var firstRound = FirstBlood(today.Where(g => g.Round == round));
        if (firstRound != first && firstRound?.Kills[0] is { } drawn) Add("firstBlood", $"First blood of round {round}: {T(drawn.Killer)} on {T(drawn.Victim)}", 1.4, drawn.Killer, drawn.Victim);
        // Most kills today.
        if (names.Keys.Select(k => (Key: k, Kills: Kills(k))).OrderByDescending(x => x.Kills).FirstOrDefault() is { Kills: >= 3 } top) Add("mostKills", $"{T(top.Key)} leads today with {top.Kills} kills", 2, top.Key);
        // Fastest win.
        foreach (var side in new[] { "Impostors", "Crewmates" })
            if (finished.Where(g => g.Winner == side && g.Length > 0).MinBy(g => g.Length) is { } fast)
                Add("fastest", $"Fastest {side.ToLowerInvariant()} win today: {Time(fast.Length)} ({fast.Game}{(fast.How != null ? ", by " + fast.How : "")})", 1, fast.Players.Where(p => p.Imp == (side == "Impostors")).Select(p => p.Key).ToArray());
        // Who keeps killing whom.
        foreach (var pair in today.SelectMany(g => g.Kills).GroupBy(k => (k.Killer, k.Victim)).Where(x => x.Count() >= 2))
            Add("rivalry", $"{T(pair.Key.Killer)} has killed {T(pair.Key.Victim)} {pair.Count()} times today", 5 + pair.Count(), pair.Key.Killer, pair.Key.Victim);
        // Who keeps getting voted out.
        foreach (var ej in today.SelectMany(g => g.Meetings).Where(m => m.Ejected != null).GroupBy(m => m.Ejected!).Where(x => x.Count() >= 2))
            Add("votedOut", $"{T(ej.Key)} has been voted out {ej.Count()} times today", 2 + ej.Count() * 0.5, ej.Key);
        // Standings: who leads, and by how much.
        int r = _tables.CurrentRound;
        var rows = r > 0 ? _tables.Round(r) : new();
        if (rows.Count >= 2 && rows[0].Points > 0)
        {
            double gap = Math.Round(rows[0].Points - rows[1].Points, 2);
            string a = NameTag.Make(rows[0].Color, rows[0].Name), b = NameTag.Make(rows[1].Color, rows[1].Name);
            Add("standings", gap <= 5
                ? $"{a} leads round {r} by {gap} over {b}: one win could flip it"
                : $"{a} leads round {r} by {gap} points; one more win all but clinches first place", gap <= 5 ? 6 : 3, rows[0].Key, rows[1].Key);
        }

        return Merge(notes, day);
    }
}
