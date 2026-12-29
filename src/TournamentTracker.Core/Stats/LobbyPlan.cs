using TournamentTracker.Discord;

namespace TournamentTracker.Stats;

public sealed class PlannedPlayer
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? DiscordId { get; set; }
    /// <summary>Points in the round they qualified from.</summary>
    public double Points { get; set; }
    public string From { get; set; } = "";
}

public sealed class PlannedLobby
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public List<PlannedPlayer> Players { get; set; } = new();
}

/// <summary>
/// The next round's lobbies: everyone who moved on, snake-seeded by their points (1st,
/// 10th, 11th, 20th… into the first lobby), plus the best of the rest as alternates. The
/// organiser changes it in The Button's Organiser tab before starting the round.
/// </summary>
public sealed class LobbyPlan
{
    public int Round { get; set; }
    public List<PlannedLobby> Lobbies { get; set; } = new();
    /// <summary>Players who didn't move on, best first: the first to call on if someone can't continue.</summary>
    public List<PlannedPlayer> Alternates { get; set; } = new();

    private const int LobbySize = 10;

    public static LobbyPlan Build(IReadOnlyList<GameRecord> games, int round, int advance, int gamesPerRound)
    {
        int from = round - 1;
        // Each player's Discord account from the newest game that had them linked.
        var ids = new Dictionary<string, string>();
        foreach (var p in games.OrderBy(g => g.StartedUtc).SelectMany(g => g.Players))
            if (!string.IsNullOrEmpty(p.DiscordId)) ids[p.Key] = p.DiscordId;

        var moving = new List<PlannedPlayer>();
        var rest = new List<PlannedPlayer>();
        foreach (var host in games.Where(g => g.Counted && g.Round == from).Select(g => g.Host).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var row in Standings.Lobby(games, host, from, advance, gamesPerRound))
                (row.Advancing ? moving : rest).Add(new PlannedPlayer
                {
                    Key = row.Stats.Key, Name = row.Stats.Name, Points = row.Stats.Points, From = host,
                    DiscordId = ids.GetValueOrDefault(row.Stats.Key),
                });

        var plan = new LobbyPlan { Round = round, Alternates = rest.OrderByDescending(p => p.Points).ToList() };
        int count = Math.Max(1, (int)Math.Ceiling(moving.Count / (double)LobbySize));
        for (int i = 0; i < count; i++)
            plan.Lobbies.Add(new PlannedLobby { Name = count == 1 ? "Final" : "Lobby " + (char)('A' + i) });

        var seeded = moving.OrderByDescending(p => p.Points).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        for (int i = 0; i < seeded.Count; i++)
        {
            int pass = i / count, pos = i % count;
            plan.Lobbies[pass % 2 == 0 ? pos : count - 1 - pos].Players.Add(seeded[i]);
        }
        return plan;
    }

    // ---- Changes from The Button's Organiser tab (posted in the results channel) ------

    public PlannedLobby? FindLobby(string text)
    {
        string t = text.Trim();
        return Lobbies.FirstOrDefault(l => l.Name.Same(t))
            ?? Lobbies.FirstOrDefault(l => l.Name.EndsWith(" " + t, StringComparison.OrdinalIgnoreCase))
            ?? Lobbies.FirstOrDefault(l => l.Host.Same(t));
    }

    /// <summary>A player in a lobby (or, with <paramref name="alternates"/>, among the alternates) by name or unique start of a name.</summary>
    private PlannedPlayer? FindPlayer(string text, bool alternates = false) =>
        Lobbies.SelectMany(l => l.Players).Concat(alternates ? Alternates : new()).ToList().ByName(text, p => p.Name);

    private PlannedLobby? LobbyOf(PlannedPlayer player) => Lobbies.FirstOrDefault(l => l.Players.Contains(player));

    /// <summary>Applies one change. Returns what happened, for the channel.</summary>
    public string Apply(string command, IReadOnlyList<string> args)
    {
        switch (command)
        {
            case "move":
            case "add":
            {
                bool add = command == "add";
                if (args.Count < 2) return add ? "Adding needs a player and a lobby." : "A move needs a player and a lobby.";
                string name = string.Join(" ", args.SkipLast(1)), to = args[args.Count - 1];
                var lobby = FindLobby(to);
                if (lobby == null) return $"No lobby called {to}.";
                var found = FindPlayer(name, alternates: add);
                if (found == null && !add) return $"Couldn't find {name} in the lobbies.";
                var player = found ?? new PlannedPlayer { Key = "name:" + name.ToLowerInvariant(), Name = name, From = "added" };
                LobbyOf(player)?.Players.Remove(player);
                Alternates.Remove(player);
                lobby.Players.Add(player);
                return add ? $"Added {player.Name} to {lobby.Name}{(found == null ? " (not in any earlier round)" : "")}." : $"Moved {player.Name} to {lobby.Name}.";
            }
            case "swap":
            {
                if (args.Count != 2) return "A swap needs two players, one word each (the start of a name is enough).";
                PlannedPlayer? a = FindPlayer(args[0]), b = FindPlayer(args[1]);
                if (a == null || b == null) return $"Couldn't find {(a == null ? args[0] : args[1])} in the lobbies.";
                PlannedLobby la = LobbyOf(a)!, lb = LobbyOf(b)!;
                int ia = la.Players.IndexOf(a), ib = lb.Players.IndexOf(b);
                la.Players[ia] = b;
                lb.Players[ib] = a;
                return $"Swapped {a.Name} ({lb.Name}) and {b.Name} ({la.Name}).";
            }
            case "drop":
            {
                if (args.Count == 0) return "A drop needs a player.";
                string name = string.Join(" ", args);
                var player = FindPlayer(name);
                if (player == null) return $"Couldn't find {name} in the lobbies.";
                var lobby = LobbyOf(player)!;
                lobby.Players.Remove(player);
                var next = Alternates.Take(3).Select(p => $"{p.Name} ({ReportFormatter.Pts(p.Points)}, {p.From})");
                return $"Dropped {player.Name} from {lobby.Name}." +
                       (Alternates.Count > 0 ? $" Next up: {string.Join(", ", next)}. Add one to {lobby.Name} in The Button's Organiser tab." : "");
            }
            case "host":
            {
                if (args.Count < 2) return "A host change needs a lobby and the host's lobby label.";
                var lobby = FindLobby(args[0]);
                if (lobby == null) return $"No lobby called {args[0]}.";
                lobby.Host = string.Join(" ", args.Skip(1));
                return $"{lobby.Name} is hosted by {lobby.Host}.";
            }
            default:
                return "";
        }
    }
}
