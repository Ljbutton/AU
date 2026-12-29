using System.Text.RegularExpressions;
using TournamentTracker.Broadcast;
using TournamentTracker.Setup;
using TournamentTracker.Stats;

namespace TournamentTracker;

/// <summary>Tournament rounds and the setup code, both driven from the lobby chat.</summary>
public sealed partial class TournamentSession
{
    private static readonly Regex RoundShortcut = new(@"^r\d{1,3}$", RegexOptions.IgnoreCase);

    /// <summary>What's remembered between sessions, per tournament (state-….json). The session works straight on it: change it, then <see cref="SaveState"/>.</summary>
    private sealed class SavedState
    {
        public int Round { get; set; }
        public string? RefSlotKey { get; set; }
        /// <summary>Counted games this lobby has played per round.</summary>
        public Dictionary<int, int> RoundGames { get; set; } = new();
        /// <summary>The impostors of this lobby's last counted game (player keys), whatever the round, for the rotation.</summary>
        public List<string> LastImpostors { get; set; } = new();
        public LobbyPlan? Plan { get; set; }
        public bool OverlayOn { get; set; }
        /// <summary>The channel the host picked with /new for the live lobby message (the bot posts there); null = the status webhook's channel.</summary>
        public string? StatusChannel { get; set; }
        /// <summary>The host switched automute off (remembered, so AutoMuteUs can be used instead).</summary>
        public bool AutoMuteOff { get; set; }
        /// <summary>The private VDO.Ninja link for "Send my game to the caster", kept for the tournament.</summary>
        public string? FeedId { get; set; }
        public string? FeedKey { get; set; }
        public bool FeedOn { get; set; }
        /// <summary>What the referee ghost's screen shows (lit map, vision, "!", eye).</summary>
        public SpectatorSettings? Spectator { get; set; }
        /// <summary>The host turned host authority off (saved as "off" so it's on by default, also for a state saved before it existed).</summary>
        public bool HostAuthorityOff { get; set; }
    }

    private SavedState _state = new();

    public int GamesThisRound => _state.RoundGames.GetValueOrDefault(Round);

    /// <summary>A counted game was added to (+1) or taken out of (-1) its round.</summary>
    private void CountRoundGame(GameRecord game, int change)
    {
        if (!InTournament || game.Round <= 0) return;
        _state.RoundGames[game.Round] = Math.Max(0, _state.RoundGames.GetValueOrDefault(game.Round) + change);
        SaveState();
    }

    /// <summary>The current round (1, 2, 3…); 0 until the host sets one. Saved per tournament.</summary>
    public int Round => _state.Round;

    private string StatePath => Path.Combine(_dataDir, $"state-{_settings.EffectiveTournamentId}.json");

    private void LoadState()
    {
        try
        {
            // A broken file is kept as state-….json.corrupt-… before the next save writes over it.
            _state = SafeFile.ReadOrRecover(StatePath, text => JsonSerializer.Deserialize<SavedState>(text),
                m => _log.Warn(m + " The round and switches start again from their defaults.")) ?? _state;
        }
        catch (Exception e)
        {
            _log.Warn("Could not read the saved round: " + e.Message);
        }
        // An older or hand-edited file can have these missing or null.
        _state.RoundGames ??= new();
        _state.LastImpostors ??= new();
        Spectator = _state.Spectator ??= new();
    }

    public void SetRound(int round)
    {
        _state.Round = Math.Max(0, round);
        SaveState();
    }

    private void SaveState() => TrySave(() => SafeFile.WriteAllText(StatePath, JsonSerializer.Serialize(_state)), "state");

    /// <summary>!r3 or !round 3 sets the round; !round on its own says which it is.</summary>
    private bool TryRoundCommand(string command, string[] args)
    {
        bool shortcut = RoundShortcut.IsMatch(command);
        if (!shortcut && command != "round") return false;
        int? round = shortcut ? RoundIn(command) : RoundIn(args.FirstOrDefault());
        if (round == null)
            Reply(Round == 0 ? $"No round set. To start one, {HowTo("Next round")}." : $"This is round {Round}.");
        else if (Tracker.InGame)
            Reply("Change the round in the lobby, between games.");
        else
            StartRound(round.Value);
        return true;
    }

    /// <summary>The round in "3" or "r3" (null: neither).</summary>
    private static int? RoundIn(string? text) => int.TryParse(text?.TrimStart('r', 'R'), out int round) ? round : null;

    /// <param name="byOrganiser">Started from the results channel, not by this host.</param>
    private void StartRound(int round, bool byOrganiser = false)
    {
        int previous = Round;
        SetRound(round);
        Reply($"Round {Round} {(byOrganiser ? "was started by the organiser" : "started")}: points start from zero for this round (the running total keeps counting).");
        if (Players.Count > 0) Reply($"Round {Round} starts now!", true);
        // Not in safe mode: the mod leaves the game's roles alone then, so there's no rotation.
        if (!byOrganiser && RotationOn && !SafeModeThisGame && Players.Count > 0) Reply("Impostor rotation is on: last game's impostors are very unlikely to be impostor again straight away.", true);
        if (previous > 0 && Round > previous && Shared != null && InTournament && _settings.PrelimChannelIds.Count > 0) Chain(PostServerStandingsAsync);
    }

    // ---- Setup code -----------------------------------------------------------------

    /// <summary>Raised after the setup changed; the plugin then starts a fresh session with it.</summary>
    public event Action? RestartRequested;

    /// <summary>The Button saved a new setup (or the host's Discord) during a game: restart once it ends.</summary>
    private bool _reloadAfterGame;

    private void ReloadIfSaved()
    {
        if (!_reloadAfterGame) return;
        _reloadAfterGame = false;
        Restart("Using the setup saved during the game");
    }

    private void Restart(string why)
    {
        Reply(why + ". Restarting the tracker…");
        RestartRequested?.Invoke();
    }

    public SetupCode? Setup { get; private set; }

    private void SetupCommand(string[] args)
    {
        string arg = FirstWord(args);
        if (Tracker.InGame)
        {
            _reloadAfterGame |= arg == "reload";
            Reply(arg == "reload" ? "New setup saved: it's used as soon as this game ends." : "Change the setup in the lobby, between games.");
        }
        else if (arg == "clear")
        {
            SetupCode.Clear(_dataDir);
            Restart("Setup code removed: back to the settings file");
        }
        else if (arg == "reload")
        {
            Restart(SetupCode.Load(_dataDir, _log) is { } saved ? $"Setup applied: {saved.Describe()}" : "No setup code saved: back to the settings file");
        }
        else Reply(Setup != null ? $"Current setup: {Setup.Describe()}. Paste a new code into The Button to change it." : "No setup code in use: paste one into The Button.");
    }
}
