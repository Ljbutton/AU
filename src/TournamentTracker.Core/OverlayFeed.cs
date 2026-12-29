using TournamentTracker.Discord;
using TournamentTracker.Overlay;
using TournamentTracker.Stats;
using TournamentTracker.Voice;

namespace TournamentTracker;

/// <summary>
/// The stream overlay (!overlay on): an OBS browser source at http://localhost:8765/.
/// The normal view shows only what players in the game already know (deaths once a
/// meeting reveals them, ejections); ?full=1 adds roles, kills and tasks for delayed streams.
/// </summary>
public sealed partial class TournamentSession
{
    private static readonly HashSet<string> PublicEvents = new() { "meeting", "eject", "end" };

    private DateTime _nextOverlay;
    // This round's standings, worked out once per read of the results channel.
    private (SharedLoad? For, int Round, List<(string Name, string Points)> Rows) _overlayStandings;

    public OverlayServer? Overlay { get; private set; }

    private void OverlayCommand(string[] args)
    {
        string arg = FirstWord(args);
        if (arg == "on") StartOverlay();
        else if (arg == "off")
        {
            Overlay?.Dispose();
            Overlay = null;
            _state.OverlayOn = false;
            SaveState();
        }
        Reply(Overlay != null
            ? $"Stream overlay: add a Browser source in OBS with {Overlay.Url} (spoiler-free) or {Overlay.Url}?full=1 (roles and kills: delayed streams only). Size 360×720."
            : "Stream overlay is off. Turn on Stream overlay in The Button to start it.");
    }

    private void StartOverlay()
    {
        _state.OverlayOn = true;
        SaveState();
        if (Overlay != null) return;
        try { Overlay = new OverlayServer(_settings.OverlayPort, _log); }
        catch (Exception e)
        {
            _log.Error("Could not start the overlay: " + e.Message);
            Reply($"Couldn't start the overlay on port {_settings.OverlayPort} ({e.Message}). Change OverlayPort in the config.");
        }
    }

    private void UpdateOverlay()
    {
        if (Overlay == null) return;
        var now = _clock();
        if (now < _nextOverlay) return;
        _nextOverlay = now.AddSeconds(0.5);
        var overlay = Overlay;
        object safe = OverlayState(_phase, Players, _map, full: false), full = OverlayState(_phase, Players, _map, full: true);
        Work.Post(() =>
        {
            overlay.SafeJson = JsonSerializer.Serialize(safe, JsonAs.Camel);
            overlay.FullJson = JsonSerializer.Serialize(full, JsonAs.Camel);
        });
    }

    /// <summary>What the overlay shows. Public for tests.</summary>
    public object OverlayState(VoicePhase phase, IReadOnlyList<PlayerSnapshot> players, string map, bool full)
    {
        var game = Tracker.Current;
        bool playing = phase is VoicePhase.Tasks or VoicePhase.Meeting;
        return new
        {
            Tournament = _settings.TournamentName,
            Lobby = LobbyLabel(),
            Round,
            Played = InTournament ? GamesThisRound : (int?)null,
            PerRound = InTournament ? _settings.GamesPerRound : 0,
            Phase = phase.ToString(),
            Map = map,
            Players = WithoutReferee(players).Select(p => new
            {
                p.Name,
                Color = p.ColorId,
                Dead = p.Disconnected || (full ? p.IsDead : _knownDead.Contains(p.Key)),
                Impostor = full && playing && p.IsImpostor,
                Tasks = full && playing && !p.IsImpostor && p.TasksTotal > 0 ? new[] { p.TasksCompleted, p.TasksTotal } : null,
            }).ToList(),
            StandingsTitle = InTournament && Round > 0 ? $"Round {Round} standings" : "Leaderboard",
            Advance = InTournament ? _settings.AdvanceCount : 0,
            Standings = OverlayStandings().Select(r => new { r.Name, r.Points }).ToList(),
            Feed = (game?.Timeline ?? new())
                .Where(e => full || PublicEvents.Contains(e.Kind))
                .TakeLast(6)
                .Select(e => new { At = Clock(e.AtSeconds), e.Text })
                .ToList(),
        };
    }

    private List<(string Name, string Points)> OverlayStandings()
    {
        static List<(string, string)> TopTen(IEnumerable<PlayerTotals> players) =>
            players.Take(10).Select(t => (t.Name, ReportFormatter.Pts(t.Points))).ToList();

        if (!InTournament || Combined is not { } combined) return TopTen(Store.Leaderboard());
        if (!ReferenceEquals(combined, _overlayStandings.For) || _overlayStandings.Round != Round)
            _overlayStandings = (combined, Round, TopTen(LobbyRows(combined.GameRecords, Round).Select(r => r.Stats)));
        return _overlayStandings.Rows;
    }
}
