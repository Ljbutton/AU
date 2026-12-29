using TournamentTracker.Broadcast;
using TournamentTracker.Voice;
using UnityEngine;

namespace TournamentTracker.Plugin;

/// <summary>
/// Per-frame work: polls the game phase for automute, backs up the hooks by noticing
/// meetings and game starts they missed, and delivers chat replies. The Unity component
/// only forwards to this class, which keeps its state in plain managed statics.
/// </summary>
internal static class Driver
{
    private const float TickSeconds = 0.2f;
    private const float PublicChatGap = 3.1f;   // the game's own chat cooldown

    /// <summary>
    /// The tick (every 0.2 s) in three steps on three frames in a row: players and voice; the
    /// caster feed; the live status, overlay, live data and app status (their JSON is made off
    /// the main thread).
    /// </summary>
    private static readonly TickStagger Ticks = new(TickSeconds, 3);
    private static VoicePhase _tickPhase = VoicePhase.Menu, _lastPhase = VoicePhase.Menu;
    private static float _nextPublicChat, _nextLockCheck;
    private static readonly Queue<string> PublicQueue = new();
    private static bool _loggedError, _loggedFeed;

    /// <summary>Set once a game has ended, until the lobby returns, so the start fallback can't reopen it.</summary>
    private static bool _roundOver;

    /// <summary>Set when !setup changed the code; the session is rebuilt on the next frame.</summary>
    public static bool RestartRequested;

    /// <summary>One part of a frame: timed for the profiler, and on its own, so one that fails (logged once) leaves the rest running.</summary>
    private sealed record Step(FrameProfiler.Part Part, string What, Action Work)
    {
        private bool _logged;

        public void Run()
        {
            try { using (FrameProfiler.Time(Part)) Work(); }
            catch (Exception e)
            {
                if (!_logged) TournamentPlugin.Logger.Error($"{What} failed: {e}");
                _logged = true;
            }
        }
    }

    // Lambdas, not the methods themselves: one the game no longer has the types for then fails in its own step, not here.
    private static readonly Step
        Cam = new(FrameProfiler.Part.PlayerCam, "Player camera", () => PlayerCamera.Tick()),
        Theatre = new(FrameProfiler.Part.Theatre, "Replay theatre", () => ReplayTheater.Update()),
        Replay = new(FrameProfiler.Part.Replay, "Replay recording", () => ReplayCapture.Update());

    private static readonly Step[] Screen =
    {
        new(FrameProfiler.Part.Nameplates, "Nameplates", () => Nameplates.Update()),
        new(FrameProfiler.Part.OverlayUpdate, "Spectator view", () => SpectatorOverlay.Update()),
        new(FrameProfiler.Part.Zoom, "Zoom", () => GhostZoom.Update()),
        new(FrameProfiler.Part.Referee, "Referee ghost", () => { RefSlot.Update(); RefereeHider.Update(); MiniChat.Update(); MiniVitals.Update(); CamAudio.Update(); }),
        new(FrameProfiler.Part.Talking, "Who's talking", () => TalkingLights.Update()),
    };

    /// <summary>After the camera has moved this frame: the spectator view's vision follows it.</summary>
    private static readonly Step[] Late =
    {
        new(FrameProfiler.Part.OverlayLate, "Spectator view", () => SpectatorOverlay.LateUpdate()),
        new(FrameProfiler.Part.Referee, "Referee chat", () => { RefSlot.KeepChat(); RefSlot.KeepHidden(); }),
    };

    public static void LateUpdate()
    {
        if (ReplayTheater.Active) return;
        foreach (var step in Late) step.Run();
    }

    public static void Update()
    {
        FrameProfiler.BeginFrame();
        Cam.Run();
        if (RestartRequested)
        {
            RestartRequested = false;
            Restart();
        }
        Theatre.Run();
        if (ReplayTheater.Active) return;
        foreach (var step in Screen) step.Run();

        var session = TournamentPlugin.Session;
        if (session == null) return;
        try
        {
            using (FrameProfiler.Time(FrameProfiler.Part.Pump))
                foreach (var reply in session.Pump())
                {
                    if (reply.Public && Game.Phase() == VoicePhase.Lobby) PublicQueue.Enqueue(reply.Text);
                    else Game.LocalChat(reply.Text);
                }
            if (PublicQueue.Count > 0 && Time.unscaledTime >= _nextPublicChat)
            {
                if (!Game.PublicChat(PublicQueue.Peek())) Game.LocalChat(PublicQueue.Peek());
                PublicQueue.Dequeue();
                _nextPublicChat = Time.unscaledTime + PublicChatGap;
            }

            if (Input.GetKeyDown(KeyCode.F9) && session.AutoMute != null)
            {
                session.UnmuteEveryone();
                Game.LocalChat("Everyone unmuted; automute is OFF. Press Automute on The Button's Home to turn it back on.");
            }

            Replay.Run();

            switch (Ticks.Next(Time.unscaledTime))
            {
                case 0: Tick(session); break;
                case 1: FeedStep(session); break;
                case 2: using (FrameProfiler.Time(FrameProfiler.Part.Publish)) session.PublishTick(); break;
            }
        }
        catch (Exception e)
        {
            if (!_loggedError) TournamentPlugin.Logger.Error("Tracker update failed: " + e);
            _loggedError = true;
        }
    }

    private static void Tick(TournamentSession session)
    {
        var phase = Game.Phase();
        List<PlayerSnapshot> players;
        using (FrameProfiler.Time(FrameProfiler.Part.Players))
            players = phase == VoicePhase.Menu ? new List<PlayerSnapshot>() : Game.Players();
        _tickPhase = phase;

        if (phase == VoicePhase.Lobby || phase == VoicePhase.Menu) _roundOver = false;
        if (phase == VoicePhase.Lobby)
        {
            // Safe mode with the referee slot or the rotation on: said on Home in the lobby, before the
            // game starts (both need the role messages held back, which safe mode doesn't do).
            if (Safety.On) RoleChoice.HeldBack(session);
            // Not during the start countdown (or for a few seconds after it stops): putting settings
            // back sends them to every player, and none should go out as the game starts.
            if (Game.Starting()) _nextLockCheck = Time.unscaledTime + 3f;
            else if (Time.unscaledTime >= _nextLockCheck)
            {
                _nextLockCheck = Time.unscaledTime + 1f;
                var locked = session.LockedSettings;
                // Safe mode: putting settings back sends them to every player, so the lock only watches.
                if (locked != null && Safety.On) Safety.HeldBack("the settings lock");
                else if (locked != null) session.SettingsRestored(LobbyLock.Enforce(locked));
            }
        }
        if (phase == VoicePhase.Tasks && !session.Tracker.InGame && ShipStatus.Instance != null)
            StartGame();

        if (phase == VoicePhase.Meeting && _lastPhase != VoicePhase.Meeting)
            session.MeetingCalled(null, null);           // no-op when the hook already recorded it
        if (phase != VoicePhase.Meeting && _lastPhase == VoicePhase.Meeting)
            session.MeetingClosed();

        // Back in the lobby or menu with a game still open: the end-of-game hook never fired
        // (host left mid-game, or the lobby was closed). Keep the record, don't count it.
        if ((phase == VoicePhase.Lobby || phase == VoicePhase.Menu) && session.Tracker.InGame)
            session.GameAbandoned(players);

        using (FrameProfiler.Time(FrameProfiler.Part.Voice))
        {
            // For The Button: whether this lobby really has host authority (null when not hosting).
            session.HostAuthorityActive = Patches.HostAuthority.ActiveWhileHosting();
            // The status, overlay and live data follow two frames later (step 2).
            if (phase == VoicePhase.Menu) session.VoiceTick(phase, players, publish: false);
            else
            {
                session.Server = Game.Region();
                session.VoiceTick(phase, players, Game.LobbyCode(), Game.MapName(), publish: false);
            }
        }
        _lastPhase = phase;
    }

    /// <summary>The tick's second step, on the next frame: the caster feed.</summary>
    private static void FeedStep(TournamentSession session)
    {
        try
        {
            FeedFrame frame;
            using (FrameProfiler.Time(FrameProfiler.Part.FeedRead)) frame = FeedReader.Frame(_tickPhase);
            using (FrameProfiler.Time(FrameProfiler.Part.FeedTick)) session.FeedTick(frame);
        }
        catch (Exception e) { if (!_loggedFeed) TournamentPlugin.Logger.Error("Caster feed failed: " + e); _loggedFeed = true; }
    }

    /// <summary>Starts tracking a game if it isn't tracked yet. Safe to call from any hook.</summary>
    public static void StartGame()
    {
        var session = TournamentPlugin.Session;
        if (session == null || session.Tracker.InGame || _roundOver || !Game.IsHost) return;
        var players = Game.Players();
        // Before roles are handed out everyone reads as a crewmate; wait for the real teams.
        if (!players.Exists(p => p.IsImpostor)) return;
        session.GameStarted(Game.LobbyCode(), Game.MapName(), players);
        MiniChat.NewGame();
        try { session.CheckSettings(LobbyLock.Read(session.TournamentLobbySettings)); }
        catch (Exception e) { TournamentPlugin.Logger.Error("Settings check failed: " + e); }
        ReplayCapture.CaptureMap();
        try { RefSlot.MakeGhost(); }
        catch (Exception e) { TournamentPlugin.Logger.Error("Referee ghost failed: " + e); }
    }

    /// <summary>From the game's end hook (so as the host, with a session: see Hook.Run).</summary>
    public static void EndGame(string reason)
    {
        _roundOver = true;
        TournamentPlugin.Session.GameEnded(reason, Game.Players());
    }

    private static void Restart()
    {
        var old = TournamentPlugin.Session;
        try
        {
            // Hand everyone's voice back and let the old session's posts finish first.
            old?.ShutdownAsync(TimeSpan.FromSeconds(2)).Wait(TimeSpan.FromSeconds(3));
            old?.Dispose();
            TournamentPlugin.StartSession();
            foreach (var reply in old?.Pump() ?? Array.Empty<ChatReply>()) Game.LocalChat(reply.Text);
            Game.LocalChat($"Tracker restarted: {(TournamentPlugin.Session.Setup?.Describe() ?? "using the settings file")}.");
        }
        catch (Exception e)
        {
            TournamentPlugin.Logger.Error("Restart after !setup failed: " + e);
        }
    }

    public static void Shutdown()
    {
        try
        {
            TournamentPlugin.Session?.ShutdownAsync(TimeSpan.FromSeconds(3)).Wait(TimeSpan.FromSeconds(4));
        }
        catch (Exception e)
        {
            TournamentPlugin.Logger.Error("Shutdown: " + e.Message);
        }
    }
}
