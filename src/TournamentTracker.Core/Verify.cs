using System.Globalization;
using TournamentTracker.Stats;

namespace TournamentTracker;

/// <summary>
/// The host checks every game before Discord sees it. A finished game waits in The Button's
/// Referee tab: its points can be changed or the game voided there, and only Submit sends it
/// (the report, the standings, the round's summary). A voided game that was never sent stays
/// off Discord. The host can also void or change any game already sent (Discord is told), and
/// start the points again from nothing (Reset all points: Discord isn't touched).
/// </summary>
public sealed partial class TournamentSession
{
    private sealed class HeldGame
    {
        public string Id { get; set; } = "";
        public bool RoundDone { get; set; }
        /// <summary>Not saved: read back from the game's own file.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public GameRecord Game { get; set; } = null!;
    }

    private List<HeldGame>? _held;

    private string HeldPath => Path.Combine(_gamesDir, "waiting.json");

    /// <summary>Somewhere results go: a results webhook, or the shared results channel.</summary>
    private bool PostsResults => Shared != null || !string.IsNullOrWhiteSpace(_settings.StatsWebhookUrl);

    /// <summary>Games waiting for the host to verify them, oldest first.</summary>
    private List<HeldGame> Held
    {
        get
        {
            if (_held != null) return _held;
            _held = new List<HeldGame>();
            try
            {
                // A broken file is kept as waiting.json.corrupt-… (its games are still in their own files).
                var saved = SafeFile.ReadOrRecover(HeldPath, text => JsonSerializer.Deserialize<List<HeldGame?>>(text),
                    m => _log.Warn(m + " The games waiting to be verified start again from none.")) ?? new();
                foreach (var h in saved)
                {
                    if (h == null || LoadGameFile(h.Id) is not { } game) continue;
                    h.Game = game;
                    _held.Add(h);
                }
            }
            catch (Exception e) { _log.Warn("Couldn't read the games waiting to be verified: " + e.Message); }
            return _held;
        }
    }

    public IReadOnlyList<GameRecord> WaitingGames => Held.Select(h => h.Game).ToList();

    private void SaveHeld() => TrySave(() => SafeFile.WriteAllText(HeldPath, JsonSerializer.Serialize(Held)), "games waiting to be verified");

    private void Hold(GameRecord game, bool roundDone)
    {
        Held.Add(new HeldGame { Id = game.Id, RoundDone = roundDone, Game = game });
        SaveHeld();
        Reply($"Game {game.Name} is waiting for you: check it in The Button (Referee), then press Submit to send its points to Discord.");
    }

    /// <summary>A game by its name ("LJ-3") or number ("3"): waiting, the last one, or from its file.</summary>
    private GameRecord? FindGame(string name)
    {
        name = name.Trim();
        return WaitingGames.Append<GameRecord?>(LastGame).Concat(LocalGameFiles().Select(f => ReadGameFile(f.FullName)))
            // (A hand-edited file can have no host.)
            .FirstOrDefault(g => g?.Host != null && (g.Name.Same(name) || g.GameNumber.ToString(CultureInfo.InvariantCulture) == name || g.Id == name));
    }

    private bool IsWaiting(GameRecord game) => Held.Any(h => h.Id == game.Id);

    /// <summary>verify LJ-3 · verify all: sends the games to Discord.</summary>
    private void VerifyCommand(string[] args)
    {
        string which = args.FirstOrDefault() ?? "all";
        bool all = which.Same("all");
        string? id = all ? null : FindGame(which)?.Id;
        var list = Held.Where(h => all || h.Id == id).ToList();
        if (list.Count == 0)
        {
            Reply(Held.Count == 0 ? "No games are waiting to be submitted." : $"Game {which} isn't waiting to be submitted.");
            return;
        }
        foreach (var h in list)
        {
            Held.Remove(h);
            // One voided before it was ever sent: Discord never hears of it.
            if (!h.Game.Voided) PostResults(h.Game, h.RoundDone);
        }
        SaveHeld();
        int kept = list.Count(h => h.Game.Voided), sent = list.Count - kept;
        Reply(sent > 0
            ? $"Submitted: {(list.Count == 1 ? "game " + list[0].Game.Name : sent + " games")} sent to Discord." + (kept > 0 ? $" {kept.Of("voided game")} left off." : "")
            : "Done: the voided game stays off Discord.");
    }

    /// <summary>void LJ-3 reason · unvoid LJ-3: any game, waiting or sent.</summary>
    private void VoidGameCommand(bool makeVoid, string[] args)
    {
        if (args.Length == 0) { Reply("Which game? e.g. voidgame LJ-3 lobby restarted"); return; }
        if (FindGame(args[0]) is { } game) VoidFinished(game, makeVoid, string.Join(" ", args.Skip(1)).Trim());
        else Reply($"No game {args[0]} on this PC.");
    }

    /// <summary>A referee change can be any amount written with up to 3 significant figures (0.125, 1.25, 12.5, 125).</summary>
    public static bool ThreeSigFigs(double value) =>
        value != 0 && double.Parse(value.ToString("G3", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) == value;

    /// <summary>adjust LJ-3 &lt;player key&gt; &lt;+/-points&gt; reason: a referee's change to one player's points in one game.</summary>
    private void AdjustCommand(string[] args)
    {
        if (args.Length < 3) { Reply("adjust <game> <player> <points> [reason], e.g. adjust LJ-3 Red -2 left early"); return; }
        var game = FindGame(args[0]);
        if (game == null) { Reply($"No game {args[0]} on this PC."); return; }
        var player = game.ByKey(args[1])
                     ?? game.Players.FirstOrDefault(p => p.Name.Same(args[1]))
                     ?? game.Players.FirstOrDefault(p => Colors.Name(p.ColorId).Same(args[1]));
        if (player == null) { Reply($"No player {args[1]} in game {game.Name}."); return; }
        if (!double.TryParse(args[2].Replace("+", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double change) || change == 0 || Math.Abs(change) > 1000)
        {
            Reply($"\"{args[2]}\" isn't a number of points (e.g. 2 or -1.5).");
            return;
        }
        if (!ThreeSigFigs(change))
        {
            Reply($"\"{args[2]}\" has more than 3 significant figures. Use e.g. 0.125, 1.25, 12.5 or 125.");
            return;
        }
        string reason = string.Join(" ", args.Skip(3)).Trim();
        // An older Button's + and − on the Referee tab sent "referee" as the reason: that's no reason.
        if (reason.Same("referee")) reason = "";
        bool counted = game.Counted;
        if (counted) Store.Remove(game);
        player.PointBreakdown.Add(new PointLine(PointLine.RefereeRule(reason), change));
        player.Points += change;
        if (counted) Store.Apply(game);
        SaveStatsAndGame(game);
        _points = null;
        string what = $"{player.Name} {(change > 0 ? "+" : "")}{change.ToString("0.###", CultureInfo.InvariantCulture)} in game {game.Name}{(reason.Length > 0 ? " (" + reason + ")" : "")}";
        if (IsWaiting(game)) { Reply($"Points changed: {what}. Still waiting for Submit."); return; }
        Reply($"Points changed: {what}.");
        AnnounceChange(game, $"Referee · points changed: {what}.");
    }

    /// <summary>
    /// Starts the points again from nothing: every game on this PC is put away in a dated
    /// folder (not deleted), the totals and round counts go back to zero, and nothing waits
    /// for Verify. Discord isn't touched (what was posted there stays).
    /// </summary>
    private void ResetPointsCommand()
    {
        int games = 0;
        TrySave(() =>
        {
            var files = LocalGameFiles();
            if (files.Count == 0) return;
            string to = Path.Combine(_gamesDir, "reset " + _clock().ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(to);
            foreach (var f in files) { f.MoveTo(Path.Combine(to, f.Name)); games++; }
        }, "reset");
        Held.Clear();
        SaveHeld();
        Store = new StatsStore { Tournament = _settings.TournamentName };
        TrySave(() => Store.Save(_statsPath), "stats");
        _state.RoundGames.Clear();
        SaveState();
        LastGame = null;
        _localGames = new();
        _points = null;
        Reply($"All points reset: {games.Of("game")} put away (in the games folder, under \"reset\"). Discord wasn't changed.");
    }

    /// <summary>The games for the Referee tab: waiting first, then the newest sent ones.</summary>
    private object GamesForApp()
    {
        return new
        {
            Waiting = WaitingGames.Select(g => GameForApp(g, true)).ToList(),
            Recent = LocalGamesRead.Where(g => !IsWaiting(g)).OrderByDescending(g => g.EndedUtc ?? g.StartedUtc).Take(12)
                .Select(g => GameForApp(g, false)).ToList(),
            Holds = PostsResults && _settings.VerifyResults,
        };
    }

    private object GameForApp(GameRecord g, bool waiting) => new
    {
        g.Id,
        g.Name,
        g.Round,
        g.Map,
        g.Winner,
        g.Voided,
        g.VoidReason,
        Waiting = waiting,
        Ended = (g.EndedUtc ?? g.StartedUtc).ToString("o"),
        Minutes = Math.Round(g.DurationSeconds / 60, 1),
        g.SettingsIssues,
        Players = g.Players.OrderByDescending(p => p.Points).Select(p => new
        {
            p.Key,
            Name = DisplayName(p.Key) ?? p.Name,
            Color = p.ColorId,
            Impostor = p.IsImpostor,
            Points = Math.Round(p.Points, 2),
            Lines = p.PointBreakdown.Select(l => new { l.Rule, Points = Math.Round(l.Points, 2) }).ToList(),
        }).ToList(),
    };
}
