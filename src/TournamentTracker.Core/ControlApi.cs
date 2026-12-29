using TournamentTracker.Control;
using TournamentTracker.Voice;

namespace TournamentTracker;

/// <summary>
/// What the Tournament Tracker app sees and does: the mod's state as JSON, everything the
/// mod has said (the activity log), and host commands run without typing in the chat.
/// </summary>
public sealed partial class TournamentSession
{
    private const int ActivityLimit = 300, NoticeLimit = 8;

    // What the mod has said, for a command from the app to answer with; and the warnings and news for
    // the host (a player left, extra game, settings put back…), shown on Home. Both under _activityLock.
    private readonly List<(long Seq, DateTime At, string Text)> _activity = new(), _notices = new();
    private long _activitySeq, _noticeSeq;
    private readonly object _activityLock = new();
    private volatile string _statusJson = "{}";
    private DateTime _nextStatusJson;

    /// <summary>A button in the app is being carried out: what's said is its answer, not news for Home.</summary>
    private bool _answeringApp;
    private volatile Task? _pendingForApp;
    private static readonly TimeSpan NoticeLife = TimeSpan.FromMinutes(20);

    private void Log(string text) => Add(_activity, ref _activitySeq, ActivityLimit, text);
    private void AddNotice(string text) => Add(_notices, ref _noticeSeq, NoticeLimit, text);

    private void Add(List<(long Seq, DateTime At, string Text)> lines, ref long seq, int limit, string text)
    {
        lock (_activityLock)
        {
            lines.Add((++seq, _clock(), text));
            if (lines.Count > limit) lines.RemoveAt(0);
        }
    }

    /// <summary>The notices' words, newest last (tests).</summary>
    internal List<string> NoticeTexts() { lock (_activityLock) return _notices.Select(n => n.Text).ToList(); }

    private object NoticesForApp()
    {
        var now = _clock();
        lock (_activityLock)
            return _notices.Where(n => now - n.At < NoticeLife).Select(n => new { id = n.Seq, at = n.At.ToString("o"), text = n.Text }).ToList();
    }

    private VoicePhase _phase = VoicePhase.Menu;
    private string _lobbyCode = "", _map = "";

    public ControlServer? Control { get; private set; }

    private void StartControl()
    {
        if (_settings.ControlPort < 0) return;
        try
        {
            Control = new ControlServer(_settings.ControlPort, _dataDir, () => _statusJson, RunCommandForApp, _log, FeedSince) { Names = SetDisplayNames, Cam = Cam };
            RefreshStatus();
            _log.Info($"App connection ready on port {Control.Port}");
        }
        catch (Exception e)
        {
            _log.Error("The app connection couldn't start: " + e.Message);
        }
    }

    /// <summary>Runs a host command from the app on the game thread and answers with what the mod said.</summary>
    private async Task<string> RunCommandForApp(string command)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long before;
        lock (_activityLock) before = _activitySeq;
        _mainThread.Enqueue(() =>
        {
            _answeringApp = true;
            try { RunCommand(command); }
            catch (Exception e) { Log("That didn't work: " + e.Message); }
            finally { _answeringApp = false; }
            RefreshStatus();
            done.TrySetResult();
        });
        bool ran = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) == done.Task;
        var pending = _pendingForApp;
        _pendingForApp = null;
        if (!ran) return JsonSerializer.Serialize(new { ok = false, replies = new[] { "Among Us didn't answer: is the game frozen or loading?" } });
        // A command that looks something up in Discord answers when that's done.
        if (pending != null) await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(8))).ConfigureAwait(false);
        lock (_activityLock)
            return JsonSerializer.Serialize(new { ok = true, replies = _activity.Where(a => a.Seq > before).Select(a => a.Text).ToList() });
    }

    /// <summary>A host command from the app (the same ones the chat used to take, without the "!").</summary>
    public bool RunCommand(string command)
    {
        string text = command.Trim();
        if (text.Length == 0) return false;
        if (!text.StartsWith(_settings.CommandPrefix, StringComparison.Ordinal)) text = _settings.CommandPrefix + text;
        var host = Players.FirstOrDefault(p => p.IsHost) ?? new PlayerSnapshot { Name = "Host", IsHost = true, Key = "host" };
        bool handled = HandleCommand(host, text);
        if (!handled) Log($"Unknown command: {command}");
        return handled;
    }

    /// <summary>Rebuilds the status the app reads (at most twice a second, or right away after a command).</summary>
    private void RefreshStatus(bool force = true)
    {
        var now = _clock();
        if (!force && now < _nextStatusJson) return;
        _nextStatusJson = now.AddSeconds(0.5);
        var last = LastGame;
        // The player marked as the referee: none in safe mode, where they play (the slot itself is still RefSlot below).
        string? refKey = ActiveRefSlotKey;
        // Gathered here; turned into JSON off the game's main thread.
        var status = new
        {
            Version = Version,
            Mode = _settings.Mode.ToString(),
            Tournament = _settings.TournamentName,
            TournamentId = _settings.EffectiveTournamentId,
            Setup = Setup?.Describe(),
            Lobby = LobbyLabel(),
            Phase = _phase.ToString(),
            LobbyCode = _lobbyCode,
            Server = Discord.StatusFormatter.ShortServer(Server),
            Map = _map,
            InGame = Tracker.InGame,
            Round,
            GamesThisRound,
            _settings.GamesPerRound,
            _settings.AdvanceCount,
            Players = Players.Select(p =>
            {
                string? discordId = DiscordIdOf(p.Key), discordName = Links.Find(p.Key)?.DiscordName;
                return new
                {
                    p.PlayerId, p.Name, Color = p.ColorId, ColorName = Colors.Name(p.ColorId), p.IsHost, p.Key,
                    Dead = p.IsDead, p.Disconnected,
                    DiscordId = discordId,
                    DiscordName = string.IsNullOrEmpty(discordName) ? null : discordName,
                    Referee = p.Key == refKey,
                    Voice = VoiceOf(discordId),
                };
            }).ToList(),
            AutoMute = new
            {
                Configured = AutoMute != null,
                Enabled = AutoMute?.Enabled ?? false,
                RefereeMode = AutoMute?.RefereeMode ?? false,
                MuteSpectators = AutoMute?.MuteSpectators ?? false,
                VoiceConnected = Presence?.Connected ?? false,
                VoiceProblem = PresenceState?.Problem,
                VoiceWarning = PresenceState?.Warning,
                LiveProblem = StatusProblem,
            },
            Lock = new { Available = TournamentLobbySettings != null, On = LockedSettings != null, Settings = _settings.LobbySettings },
            Rotation = RotationOn,
            RefSlot = RefSlotKey != null,
            // New in 0.1.67: the host is the referee ghost this game (not in safe mode, where they play).
            RefSlotActive = ActiveRefSlotKey != null,
            HostAuthority = new { On = HostAuthority, Active = HostAuthorityActive },
            // Both new in 0.1.63 (The Button treats them as optional, for older mods).
            SafeMode = SafeMode is { } safe ? new { safe.On, safe.Reason, safe.GameVersion, safe.BuiltFor, safe.Overridden } : null,
            LastDisconnect = Disconnects?.Status(),
            LiveData = LiveDataState(),
            Overlay = new { On = Overlay != null, Url = Overlay?.Url },
            Feed = new { Available = FeedAvailable, On = FeedOn, PushUrl = FeedOn ? FeedPushUrl : null, Cam = FeedOn && Spectator.Cam },
            Lead = IsLead,
            Shared = Shared != null,
            LastGame = last == null ? null : new { last.Name, last.Winner, last.Voided, last.Counted },
            Points = PointsForApp(),
            Games = GamesForApp(),
            Notices = NoticesForApp(),
        };
        Work.Post(() => _statusJson = JsonSerializer.Serialize(status, JsonAs.Camel));
    }

    // ---- Host authority (the "+25" modded flag) -------------------------------------------------
    // The mod tells Among Us's servers it's a host-only mod (Innersloth's documented flag, as Town of
    // Host and others do): the host then keeps every player's record, so the referee's "dead" reaches
    // players without the mod. The game sends its version as it connects, so a change applies from
    // the main menu, not to the lobby it's in.

    /// <summary>Host authority wanted (saved per tournament; on unless the host turned it off).</summary>
    public bool HostAuthority => !_state.HostAuthorityOff;

    /// <summary>What the game says while hosting: host authority really is on in this lobby. Null when not hosting (set by the mod).</summary>
    public bool? HostAuthorityActive { get; set; }

    private bool _toldNoHostAuthority;

    /// <summary>
    /// The referee became a ghost in a lobby without host authority (from the mod): players without
    /// the mod keep seeing them alive. Said on Home once a session.
    /// </summary>
    public void RefereeWithoutHostAuthority()
    {
        if (_toldNoHostAuthority) return;
        _toldNoHostAuthority = true;
        Note(HostAuthority
            ? "Host authority isn't on in this lobby yet, so players without the mod see the referee alive. Leave to the main menu and host again: it's turned on as Among Us connects."
            : "Host authority is off, so players without the mod see the referee alive. Turn it on (hostauth on), leave to the main menu and host again.");
    }

    private readonly Dictionary<(string, string), DateTime> _blockedSaid = new();

    /// <summary>
    /// The host's game turned down a message only the host may send (an exile, a kill, a meeting,
    /// a role, a name…) that came from another player's game: a cheat or a broken game. Logged and
    /// on Home at most once a minute per player and kind (a cheat can send hundreds). Nobody is
    /// kicked: the host decides.
    /// </summary>
    public void HostOnlyMessageBlocked(string player, string kind)
    {
        var now = _clock();
        var key = (player, kind);
        if (_blockedSaid.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(1)) return;
        _blockedSaid[key] = now;
        _log.Warn($"Host authority: turned down a {kind} message for {player} from another player's game (only the host sends those).");
        Note($"A {kind} message for {player} came from another player's game, and only the host sends those. Your game turned it down (other players' games may still have acted on it). If it keeps happening, someone may be cheating.");
    }

    /// <summary>!hostauth on|off: the "+25" host-only mod flag, used from the next time Among Us connects.</summary>
    private void HostAuthorityCommand(string[] args)
    {
        string arg = FirstWord(args);
        if (arg is "on" or "off")
        {
            _state.HostAuthorityOff = arg == "off";
            _toldNoHostAuthority = false;
            SaveState();
        }
        // Hosting now with the other setting: it changes once Among Us connects again.
        string lobby = HostAuthorityActive is bool active && active != HostAuthority
            ? active ? " This lobby keeps it until you leave to the main menu." : " This lobby doesn't have it yet: leave to the main menu and host again."
            : "";
        Reply(HostAuthority
            ? "Host authority is ON: your game keeps every player's record, so players without the mod see the referee as dead. It's sent as Among Us connects, so it applies from the main menu (the next lobby you host)." + lobby
            : "Host authority is OFF: the server keeps the player records, so players without the mod see the referee alive. It applies from the main menu (the next lobby you host)." + lobby);
    }

    /// <summary>"deafened", "muted", "open", or null when automute isn't handling them.</summary>
    private string? VoiceOf(string? discordId) =>
        AutoMute is not { Enabled: true } || discordId == null ? null
        : AutoMute.StateFor(discordId) switch
        {
            null => null,
            { Deaf: true } => "deafened",
            { Mute: true } => "muted",
            _ => "open",
        };

    public static string Version => typeof(TournamentSession).Assembly.GetName().Version?.ToString(3) ?? "";
}
