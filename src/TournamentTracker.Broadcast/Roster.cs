using System.Text.RegularExpressions;

namespace TournamentTracker.App.Broadcast;

/// <summary>One player of the tournament, as the caster calls them.</summary>
public sealed class RosterEntry
{
    public string Name { get; set; } = "";
    public string? DiscordId { get; set; }
    public List<string> InGameNames { get; set; } = new();
    public List<string> FriendCodes { get; set; } = new();
    public string? Pronunciation { get; set; }
}

/// <summary>How a player was matched to the roster.</summary>
public enum MatchHow { None, Manual, Discord, FriendCode, InGameName }

/// <summary>
/// The tournament's players (roster.csv next to The Button's settings, editable in Excel or a
/// text editor) and how lobby players are matched to them: a manual pick from the caster tab
/// first, then the Discord account the automute links them to, then the friend code, then the
/// in-game name. Manual picks are kept in roster-overrides.json.
/// </summary>
public sealed class Roster
{
    public const string FileName = "roster.csv";
    public const string OverridesName = "roster-overrides.json";
    public const string Header = "name,discord_id,in_game_names,friend_codes,pronunciation";

    private readonly WatchedFile<List<RosterEntry>> _file;
    private readonly string? _overridesPath;
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _overrides = new(StringComparer.OrdinalIgnoreCase);

    // Lines without a name: said while the rest is used.
    private string? _skipped;

    public string? Path => _file.Path;
    public string? Problem => _file.Problem ?? _skipped;
    /// <summary>
    /// Goes up whenever who's who could have changed (the file read again, a pick by hand, simulation's
    /// players added or taken away), so names worked out before are worked out again.
    /// </summary>
    public int Version => _version + Extra.Count * 7919;
    private int _version;
    /// <summary>Extra entries used in simulation mode (the fake players), never written to the file.</summary>
    public List<RosterEntry> Extra { get; } = new();

    public Roster(string? path)
    {
        _file = new(path, file => file.Write(Header + "\n" +
            "# One player per line. in_game_names and friend_codes can hold several, split with ;\n" +
            "# Example (the # makes a line a note; delete it to use the line):\n" +
            "# Jake Rivera,123456789012345678,JakeR;jakey,coolfox#1234,JAKE rivv-AIR-uh\n", Encoding.UTF8),
            text =>
            {
                (var entries, _skipped) = Parse(text);
                lock (_lock) _version++;
                return entries;
            }, "; using the last good copy");
        _overridesPath = path == null ? null : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? ".", OverridesName);
        foreach (var (key, name) in Files.ReadJson<Dictionary<string, string>>(_overridesPath) ?? new()) _overrides[key] = name;
    }

    public IReadOnlyList<RosterEntry> Entries => _file.Refresh().Concat(Extra).ToList();

    /// <summary>Reads the CSV: a header line, then one player per line; # lines are notes.</summary>
    public static (List<RosterEntry> Entries, string? Problem) Parse(string text)
    {
        var entries = new List<RosterEntry>();
        var bad = new List<int>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        int[] col = { 0, 1, 2, 3, 4 };
        bool header = false;
        static List<string> Several(string cell) => cell.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        for (int n = 0; n < lines.Length; n++)
        {
            string line = lines[n].Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            var cells = SplitCsv(line);
            if (!header)
            {
                header = true;
                var names = cells.Select(c => c.Trim().ToLowerInvariant().Replace(" ", "_")).ToList();
                if (names.Contains("name") || names.Contains("display_name"))
                {
                    int Find(params string[] keys) => names.FindIndex(x => keys.Contains(x));
                    col = new[] { Find("name", "display_name"), Find("discord_id", "discord"), Find("in_game_names", "in_game_name", "ign"), Find("friend_codes", "friend_code"), Find("pronunciation", "say") };
                    continue;
                }
            }
            string Cell(int i) => i >= 0 && i < cells.Count ? cells[i].Trim() : "";
            string name = Cell(col[0]);
            if (name.Length == 0) { bad.Add(n + 1); continue; }
            string discord = Regex.Replace(Cell(col[1]), "[^0-9]", "");
            entries.Add(new RosterEntry
            {
                Name = name,
                DiscordId = discord.Length > 0 ? discord : null,
                InGameNames = Several(Cell(col[2])),
                FriendCodes = Several(Cell(col[3]).ToLowerInvariant()),
                Pronunciation = Cell(col[4]).Length > 0 ? Cell(col[4]) : null,
            });
        }
        return (entries, bad.Count > 0 ? $"{FileName}: line {string.Join(", ", bad)} has no name and was skipped." : null);
    }

    private static List<string> SplitCsv(string line)
    {
        var cells = new List<string>();
        var cur = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cur.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { cells.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(c);
        }
        cells.Add(cur.ToString());
        return cells;
    }

    /// <summary>The roster entry for a lobby player, and how it was found.</summary>
    public (RosterEntry? Entry, MatchHow How) Match(string key, string? discordId, string inGameName)
    {
        // Simulation's extras are taken as they are now; the roster itself is replaced whole when it's read again.
        var entries = _file.Refresh();
        IEnumerable<RosterEntry> all = Extra.Count == 0 ? entries : entries.Concat(Extra.ToArray());
        string? manual;
        lock (_lock) _overrides.TryGetValue(key, out manual);
        if (manual?.Length == 0) return (null, MatchHow.Manual);          // picked "nobody"
        if (manual != null && all.FirstOrDefault(e => e.Name.Same(manual)) is { } picked) return (picked, MatchHow.Manual);
        if (!string.IsNullOrEmpty(discordId) && all.FirstOrDefault(e => e.DiscordId == discordId) is { } linked) return (linked, MatchHow.Discord);
        // Keys are the friend code (or "name:…" for players without one).
        if (!key.StartsWith("name:", StringComparison.Ordinal) && all.FirstOrDefault(e => e.FriendCodes.Contains(key.ToLowerInvariant())) is { } friend) return (friend, MatchHow.FriendCode);
        // Two with the same in-game name: can't tell which.
        var named = all.Where(e => e.InGameNames.Any(n => n.Same(inGameName.Trim()))).Take(2).ToList();
        return named.Count == 1 ? (named[0], MatchHow.InGameName) : (null, MatchHow.None);
    }

    /// <summary>Picks the roster entry for a player by hand ("" for nobody, null to go back to automatic).</summary>
    public void Override(string key, string? rosterName)
    {
        lock (_lock)
        {
            if (rosterName == null) _overrides.Remove(key);
            else _overrides[key] = rosterName;
            _version++;
            Files.SaveJson(_overridesPath, _overrides, JsonAs.Indented);
        }
    }
}

/// <summary>Names in caster texts: "[[colour|Name]]" tokens become a colour swatch and the name on screen.</summary>
public static class NameTag
{
    internal static readonly Regex Token = new(@"\[\[(\d+)\|([^\]]*)\]\]");

    public static string Make(int colour, string name) => $"[[{colour}|{name.Replace("]", ")").Replace("|", "/")}]]";

    /// <summary>The text with names only (for messages and logs).</summary>
    public static string Plain(string text) => Token.Replace(text, m => m.Groups[2].Value);
}
