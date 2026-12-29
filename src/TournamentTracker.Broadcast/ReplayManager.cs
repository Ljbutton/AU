namespace TournamentTracker.App.Broadcast;

/// <summary>
/// Replays: saves a clip for every kill, ejection, meeting and game end (and for any card on
/// demand; in simulation mode without OBS, a stand-in clip made with ffmpeg), plays it in OBS's TT Replay
/// scene cropped and zoomed so the players in it stay in frame (following them as the camera
/// moves), with a slow push-in from the wide shot, and the controls: play/pause, ±1 s, frame
/// step, scrub, restart, zoom, pan, and back to live.
/// </summary>
public sealed class ReplayManager : IDisposable
{
    private const double FrameSeconds = 1 / 30.0;
    private readonly CasterDesk _desk;
    private readonly ObsDirector _obs;
    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private readonly List<Clip> _clips = new();
    private readonly SemaphoreSlim _saveOne = new(1, 1);
    private readonly SemaphoreSlim _step = new(1, 1);
    private readonly Timer? _timer, _cleanTimer;
    private long _seq;

    /// <summary>The replay or montage that's up, or null.</summary>
    public Clip? Now { get; private set; }
    private bool _playing, _ended;
    private double _cursor, _played;
    private DateTime _cursorAt, _lastTick, _nextSync;
    // The caster's own zoom and pan, on top of the crop.
    private (double Zoom, double X, double Y) _hand = (1, 0, 0);
    private View _lastView = View.Whole;
    private OnAir? _returnTo;
    private string? _sponsorKey;
    /// <summary>The montage moment whose player card has been shown.</summary>
    private MontageMoment? _moment;

    public string? Problem { get; private set; }
    /// <summary>The REPLAY tag's text, for the tag page.</summary>
    public Action<string>? TagChanged { get; set; }
    /// <summary>ffmpeg (stand-in clips in simulation mode, thumbnails).</summary>
    public MontageBuilder? Builder { get; set; }
    /// <summary>Sponsors: "Kill Cam presented by" on kill replays.</summary>
    public SponsorBook? Sponsors { get; set; }
    /// <summary>A clip is saved (ready or failed).</summary>
    public event Action<Clip>? Saved;
    /// <summary>A replay or montage played to its end.</summary>
    public event Action<Clip>? Ended;
    /// <summary>Something went on or off in the replay scene (true: a replay or montage is up).</summary>
    public event Action<bool>? OnChanged;

    private ReplaySettings S => _obs.Settings.Replay;

    public ReplayManager(CasterDesk desk, ObsDirector obs, Func<DateTime>? clock = null, bool loop = true)
    {
        _desk = desk;
        _obs = obs;
        _clock = clock ?? (() => DateTime.UtcNow);
        desk.CardMade += card =>
        {
            if (S.On && S.OnEveryKill && S.AutoSave.Contains(card.Rule) && CanSave)
                _ = Task.Run(() => SaveAsync(card));
        };
        if (loop)
        {
            _timer = new Timer(_ => _ = TickAsync(), null, 100, 33);
            _cleanTimer = new Timer(_ => { try { CleanUp(); } catch (Exception) { } }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
        }
    }

    public Clip? Find(string id) { lock (_lock) return _clips.FirstOrDefault(c => c.Id == id); }

    /// <summary>Oldest first.</summary>
    public List<Clip> Clips { get { lock (_lock) return _clips.ToList(); } }

    /// <summary>OBS is connected, or (simulation) ffmpeg makes stand-ins.</summary>
    public bool CanSave => _obs.Connected || _desk.Simulating;

    /// <summary>
    /// Simulation stopped: its clips go, files too (stand-ins and anything OBS saved of a fake
    /// lobby), and a replay or montage of them that's up is stopped (OBS stays on its scene).
    /// The ids of the clips that went.
    /// </summary>
    public async Task<HashSet<string>> ForgetAsync(Func<string, bool> which, ISet<string>? alsoPlaying = null)
    {
        List<Clip> gone;
        bool stop;
        lock (_lock)
        {
            gone = _clips.Where(c => which(c.Lobby)).ToList();
            _clips.RemoveAll(gone.Contains);
            stop = Now != null && (which(Now.Lobby) || alsoPlaying?.Contains(Now.Id) == true);
            if (stop) { Now = null; _playing = false; _returnTo = null; }
        }
        if (stop) await OffAsync().ConfigureAwait(false);
        foreach (var c in gone) { Files.Delete(c.File); Files.Delete(c.Thumbnail); }
        return gone.Select(c => c.Id).ToHashSet();
    }

    /// <summary>Stops the replay or montage up now if it's one of these (no scene change).</summary>
    public Task StopIfAsync(ISet<string> ids) => ForgetAsync(_ => false, ids);

    // ---- Saving -------------------------------------------------------------------------------

    private Clip New(string lobby, string rule, string title, DateTime at, double post)
    {
        var live = _desk.Board.Lobby(lobby);
        return new Clip { Id = "r" + Interlocked.Increment(ref _seq), Lobby = lobby, Rule = rule, Title = title, EventAt = at, Pre = S.PreSeconds, Post = post, Round = live?.Round ?? 0, Game = live?.Game };
    }

    /// <summary>The clip for a card: who to keep in frame, and when the play was.</summary>
    public Clip Describe(Card card)
    {
        var clip = New(card.Lobby, card.Rule, card.Text, card.At, S.PostSeconds);
        clip.CardId = card.Id;
        if (card.Source is not { } src) return clip;
        clip.Room = src.Str("room");
        clip.Round = src.Int("round") ?? clip.Round;
        clip.Game = src.Str("game") ?? clip.Game;
        if (src.Long("t") is { } t) clip.EventAt = _desk.Tracks.ToCaster(card.Lobby, t);
        int? Id(string who) => src.TryGetProperty(who, out var p) && p.ValueKind == JsonValueKind.Object ? p.Int("id") : null;
        // The key player: who the play is about (their player card comes up with the replay).
        string? key = card.Rule switch { "kill" or "winningKill" => "killer", "witnessedKill" or "witnessedVent" => "impostor", "meeting" => "caller", "eject" => "ejected", "vent" => "player", _ => null };
        if (key != null && Id(key) is { } id)
        {
            clip.KeyPlayerId = id;
            clip.KeyPlayer = _desk.Board.Lobby(card.Lobby)?.People.GetValueOrDefault(id)?.Key is { Length: > 0 } known ? known : src.GetProperty(key).Str("key");
        }
        // Meetings and ejections happen in the meeting screen: no crop.
        if (card.Rule is not ("eject" or "ejectSkipped" or "meeting" or "gameEnd" or "gameStart"))
            clip.Focus = new[] { "killer", "victim", "impostor", "crewmate", "player", "witness", "caller", "body", "ejected" }.Select(Id).OfType<int>().Distinct().ToList();
        // The body stays where the kill was.
        if (src.TryGetProperty("screen", out var sc) && sc.ValueKind == JsonValueKind.Object && sc.Flag("onScreen"))
            clip.Marks.Add((clip.EventAt, sc.GetProperty("x").GetDouble(), sc.GetProperty("y").GetDouble()));
        return clip;
    }

    /// <summary>Saves a replay clip for a card.</summary>
    public async Task<Clip> SaveAsync(Card card)
    {
        var clip = Describe(card);
        Keep(clip);
        _desk.SetClip(card.Id, clip.Id, "saving");
        await SaveClipAsync(clip).ConfigureAwait(false);
        _desk.SetClip(card.Id, clip.Id, clip.State);
        Saved?.Invoke(clip);
        return clip;
    }

    internal void Keep(Clip clip)
    {
        lock (_lock)
        {
            _clips.Add(clip);
            if (_clips.Count > 400) _clips.RemoveRange(0, _clips.Count - 400);
        }
    }

    /// <summary>
    /// "Replay that" (vMix's instant replay without marking anything first): the last few seconds of
    /// a lobby, saved now with no card, played as soon as it's ready when <paramref name="play"/>.
    /// The wide shot (no crop to follow), both angles when the camera is on. Only played over what
    /// it was asked over: a panic, a hold, a break or another lobby since leaves it ready for "last".
    /// </summary>
    public Clip SaveNow(string lobby, bool play = true)
    {
        var air = _desk.OnAir;
        bool held = _desk.Held;
        var clip = New(lobby, "instant", $"{lobby}: the last {S.PreSeconds:0} seconds", _clock(), 0);
        Keep(clip);
        _ = Task.Run(async () =>
        {
            await SaveClipAsync(clip).ConfigureAwait(false);
            Saved?.Invoke(clip);
            if (play && clip.State == "ready" && StillOver(air, held, lobby)) await PlayAsync(clip).ConfigureAwait(false);
        });
        return clip;
    }

    /// <summary>
    /// What a "replay that" was asked over is still on stream: the same switch, or that lobby live
    /// in another layout (not in a break or a replay), and no hold since.
    /// </summary>
    private bool StillOver(OnAir air, bool heldThen, string lobby)
    {
        if (_desk.Held && !heldThen) return false;
        var now = _desk.OnAir;
        return ReferenceEquals(now, air) || now.Layout is not ("break" or "replay") && now.Has(lobby);
    }

    /// <summary>The newest clip ready to play (a montage isn't one), or null.</summary>
    public Clip? Newest() { lock (_lock) return NewestFirst.FirstOrDefault(); }

    /// <summary>The clips ready to play (read under the lock).</summary>
    private IEnumerable<Clip> NewestFirst => _clips.AsEnumerable().Reverse().Where(c => c.State == "ready");

    /// <summary>Has OBS write a clip's buffer once the seconds after its moment have passed; its state says how it went.</summary>
    private async Task SaveClipAsync(Clip clip)
    {
        try
        {
            // A simulated lobby's picture is a stand-in page: its clip is a stand-in too (OBS or not).
            if (_desk.Simulating && (CasterDesk.IsSimLobby(clip.Lobby) || !_obs.Connected)) await StandInAsync(clip).ConfigureAwait(false);
            else await FromObsAsync(clip).ConfigureAwait(false);
            clip.Samples = _desk.Tracks.Between(clip.Lobby, clip.EventAt.AddSeconds(-clip.Pre - 2), clip.SavedAt!.Value.AddSeconds(1));
            await ThumbnailAsync(clip).ConfigureAwait(false);
            // The camera was on someone in the play (the killer, the victim…): its close-up plays first.
            if (clip.CamFile != null && clip.CamPlayerId is int cam && clip.Focus.Contains(cam)) clip.SwapAngle();
            clip.State = "ready";
        }
        catch (Exception e)
        {
            clip.State = "failed";
            clip.Problem = e.Message;
        }
    }

    /// <summary>The lobby's replay buffer in OBS, and its player camera's.</summary>
    private async Task FromObsAsync(Clip clip)
    {
        if (!_obs.Connected) throw new InvalidOperationException("Connect OBS first: replays come from its replay buffer.");
        // With the broadcast delay, OBS's picture (and its buffer) is that far behind the live desk:
        // the save waits for the moment to reach OBS, and the clip ends that much earlier than when it's saved.
        double lag = _obs.DelaySeconds;
        var now = _clock();
        if ((now - clip.EventAt).TotalSeconds > S.BufferSeconds - clip.Pre + lag)
            throw new InvalidOperationException($"Too long ago: OBS keeps the last {S.BufferSeconds}s of each lobby.");
        var wait = clip.EventAt.AddSeconds(clip.Post + 0.3 + lag) - now;
        if (wait > TimeSpan.Zero) await Task.Delay(wait).ConfigureAwait(false);
        await _saveOne.WaitAsync().ConfigureAwait(false);
        try
        {
            clip.SavedAt = _clock().AddSeconds(-lag);
            clip.File = await _obs.SaveClipAsync(clip.Lobby).ConfigureAwait(false);
            // The player camera's view of the same moment, when it's on: a second angle.
            if (_obs.HasCamReplay(clip.Lobby))
            {
                try
                {
                    clip.CamSavedAt = _clock().AddSeconds(-lag);
                    clip.CamFile = await _obs.SaveCamClipAsync(clip.Lobby).ConfigureAwait(false);
                    // Who the camera is following now, as its host last said.
                    clip.CamPlayerId = CasterDesk.CamOf(_desk.Board.Lobby(clip.Lobby)?.Spec).Following;
                }
                catch (Exception) { clip.CamFile = null; clip.CamSavedAt = null; }
            }
        }
        finally { _saveOne.Release(); }
        // The positions for the last seconds arrive about a second late.
        await Task.Delay(1300).ConfigureAwait(false);
    }

    /// <summary>Simulation without OBS: a stand-in video (the lobby and the play over moving colours) made with ffmpeg.</summary>
    private async Task StandInAsync(Clip clip)
    {
        if (Builder?.Ffmpeg == null) throw new InvalidOperationException("ffmpeg isn't installed: simulation makes its clips with it (Montages → Get ffmpeg).");
        var end = clip.EventAt.AddSeconds(clip.Post + 0.3);
        var wait = end - _clock();
        if (wait > TimeSpan.Zero && wait < TimeSpan.FromSeconds(30)) await Task.Delay(wait).ConfigureAwait(false);
        string dir = Path.Combine(_obs.ClipFolder, "Simulated");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{clip.Id}.mp4");
        double length = Math.Round(clip.Pre + clip.Post + 0.3, 1);
        await _saveOne.WaitAsync().ConfigureAwait(false);
        try
        {
            var (ok, output) = await Builder.PlaceholderAsync(file, $"{clip.Lobby} · {clip.Title}", length).ConfigureAwait(false);
            if (!ok) throw new InvalidOperationException("ffmpeg couldn't make a stand-in clip: " + output.Split('\n').LastOrDefault(l => l.Trim().Length > 0));
        }
        finally { _saveOne.Release(); }
        clip.File = file;
        clip.SavedAt = end;
        clip.Duration = length;
    }

    /// <summary>A still at the moment of the play, for the Moments library.</summary>
    private async Task ThumbnailAsync(Clip clip)
    {
        if (Builder?.Ffmpeg == null || clip.File == null || !File.Exists(clip.File)) return;
        try
        {
            clip.Duration ??= await Builder.ProbeAsync(clip.File).ConfigureAwait(false);
            if (clip.Duration == null) return;
            string dir = Path.Combine(Path.GetDirectoryName(clip.File)!, "Thumbs");
            Directory.CreateDirectory(dir);
            string jpg = Path.Combine(dir, Path.GetFileNameWithoutExtension(clip.File) + ".jpg");
            var (ok, _) = await Builder.ThumbnailAsync(clip.File, clip.PlayAt(S.VideoDelayMs), jpg).ConfigureAwait(false);
            if (ok) clip.Thumbnail = jpg;
        }
        catch (Exception) { }
    }

    // ---- Playing ------------------------------------------------------------------------------

    public Task<string> PlayAsync(string clipId)
    {
        var clip = Find(clipId);
        return clip == null ? Task.FromResult("That replay is gone.") : PlayAsync(clip);
    }

    /// <summary>A montage (or any finished video) in the replay scene, full frame.</summary>
    public Task<string> PlayVideoAsync(string id, string file, string title, string? sponsor, List<MontageMoment> moments)
    {
        _moment = null;
        return PlayAsync(new Clip { Id = id, Title = title, Rule = "montage", File = file, State = "ready", EventAt = _clock(), Sponsor = sponsor, Moments = moments });
    }

    public async Task<string> PlayAsync(Clip clip)
    {
        // A sponsor break isn't interrupted: a replay or montage waits until it's over.
        if (_desk.BreakRefusal() is { } refused) return refused;
        if (clip.State != "ready" || clip.File == null) return clip.State == "saving" ? "The replay is still being saved." : "No replay: " + (clip.Problem ?? "it wasn't saved.");
        try
        {
            // Each replay starts at normal speed.
            await _obs.NormalSpeedAsync().ConfigureAwait(false);
            clip.Duration = await _obs.LoadClipAsync(clip.File).ConfigureAwait(false);
            double start = clip.StartAt(S.VideoDelayMs);
            await _obs.SeekAsync(start).ConfigureAwait(false);
            lock (_lock)
            {
                if (Now == null || _desk.OnAir.Layout != "replay") _returnTo = _desk.OnAir;
                Now = clip;
                clip.PlayedAt ??= _clock();
                SetCursor(start);
                _played = 0;
                _hand = (1, 0, 0);
                _playing = true;
                _ended = false;
                _nextSync = _clock().AddSeconds(0.25);
            }
            await _obs.FrameAsync(View.Whole).ConfigureAwait(false);
            await _obs.ShowReplaySceneAsync().ConfigureAwait(false);
            await _obs.MediaAsync("play").ConfigureAwait(false);
            _desk.ReplayOn(clip.Lobby);
            // Kill Cam presented by a sponsor on kill replays; any replay presented by a "replay" sponsor.
            EndSponsor();
            bool montage = clip.Rule == "montage";
            bool kill = clip.Rule is "kill" or "winningKill" or "witnessedKill";
            string placement = "killcam";
            var sponsor = kill ? Sponsors?.Next(placement) : null;
            if (sponsor == null && !montage) sponsor = Sponsors?.Next(placement = "replay");
            if (sponsor != null)
            {
                _sponsorKey = placement + ":" + clip.Id + ":" + _clock().Ticks;
                Sponsors!.Begin(_sponsorKey, sponsor, placement, clip.Lobby, clip.Title);
            }
            TagChanged?.Invoke(JsonSerializer.Serialize(new
            {
                on = true, lobby = clip.Lobby, title = clip.Title,
                kind = montage ? "montage" : kill ? "killcam" : "replay",
                sponsor = sponsor?.Name ?? clip.Sponsor,
                sponsorLogo = sponsor != null ? SponsorBook.LogoUrl(sponsor) : null,
            }));
            OnChanged?.Invoke(true);
            // The key player's card (killer, reporter, caller, ejected) comes up with the replay.
            if (clip.KeyPlayer != null) _desk.ShowPlayerCard(clip.KeyPlayer, clip.Lobby, auto: true);
            Problem = null;
            return montage ? $"Montage: {NameTag.Plain(clip.Title)}." : $"Replay: {clip.Lobby} · {NameTag.Plain(clip.Title)}.";
        }
        catch (Exception e)
        {
            Problem = e.Message;
            return (clip.Rule == "montage" ? "Montage failed: " : "Replay failed: ") + e.Message;
        }
    }

    /// <summary>One replay control: toggle, play, pause, back, forward, frameBack, frameForward, seek (seconds), restart, zoomIn, zoomOut, pan (dx, dy), follow, live.</summary>
    public async Task<string?> ControlAsync(string action, double value = 0, double value2 = 0)
    {
        var clip = Now;
        if (clip == null) return action == "live" ? null : "No replay is playing.";
        try
        {
            switch (action)
            {
                case "toggle":
                    return await ControlAsync(_playing ? "pause" : "play").ConfigureAwait(false);
                case "play":
                    if (_ended || _cursor >= (clip.Duration ?? 0) - 0.05) return await ControlAsync("restart").ConfigureAwait(false);
                    await _obs.MediaAsync("play").ConfigureAwait(false);
                    lock (_lock) { _playing = true; SetCursor(_cursor); }
                    return null;
                case "pause":
                    await _obs.MediaAsync("pause").ConfigureAwait(false);
                    lock (_lock) { SetCursor(Cursor()); _playing = false; }
                    // Where OBS actually stopped, so stepping from here is exact.
                    try { var st = await _obs.MediaStatusAsync().ConfigureAwait(false); lock (_lock) SetCursor(st.Cursor); }
                    catch (Exception) { }
                    return null;
                case "back": return await SeekToAsync(Cursor() - (value == 0 ? 1 : value)).ConfigureAwait(false);
                case "forward": return await SeekToAsync(Cursor() + (value == 0 ? 1 : value)).ConfigureAwait(false);
                case "seek": return await SeekToAsync(value).ConfigureAwait(false);
                case "frameBack":
                case "frameForward":
                    if (_playing) await ControlAsync("pause").ConfigureAwait(false);
                    return await SeekToAsync(Cursor() + (action == "frameBack" ? -FrameSeconds : FrameSeconds)).ConfigureAwait(false);
                case "restart":
                    await SeekToAsync(clip.StartAt(S.VideoDelayMs)).ConfigureAwait(false);
                    lock (_lock) _played = 0;
                    await _obs.MediaAsync("play").ConfigureAwait(false);
                    lock (_lock) { _playing = true; _ended = false; SetCursor(_cursor); }
                    return null;
                case "live": return await LiveAsync().ConfigureAwait(false);
                case "angle": return await AngleAsync(clip).ConfigureAwait(false);
                case "slow":
                    // Slow motion in turn. OBS starts the clip again when its speed changes: back to the same moment.
                    double at = Cursor();
                    bool playing = _playing;
                    await _obs.SetReplaySpeedAsync(Speed switch { 100 => 50, 50 => 25, _ => 100 }).ConfigureAwait(false);
                    return await ResumeAsync(at, playing).ConfigureAwait(false);
                case "zoomIn": lock (_lock) _hand.Zoom = Math.Min(3, _hand.Zoom * 1.25); break;
                case "zoomOut": lock (_lock) _hand.Zoom = Math.Max(0.4, _hand.Zoom / 1.25); break;
                case "pan":
                    lock (_lock)
                    {
                        double z = Math.Max(1, _lastView.Zoom);
                        _hand.X += value * 0.08 / z;
                        _hand.Y += value2 * 0.08 / z;
                    }
                    break;
                case "follow": lock (_lock) _hand = (1, 0, 0); break;
                default: return "Unknown control: " + action;
            }
            await TickAsync(true).ConfigureAwait(false);
            return null;
        }
        catch (Exception e) { Problem = e.Message; return e.Message; }
    }

    /// <summary>
    /// The other angle of the replay on screen (player camera ↔ whole map), at the same moment: the
    /// same time before the clip's end, since both were saved together. Playing or paused as before.
    /// </summary>
    private async Task<string> AngleAsync(Clip clip)
    {
        if (clip.CamFile == null) return "This replay has no player camera angle (the camera was off).";
        double fromEnd = (clip.Duration ?? 0) - Cursor();
        bool playing = _playing;
        clip.SwapAngle();
        double duration = await _obs.LoadClipAsync(clip.File!).ConfigureAwait(false);
        clip.Duration = duration;
        lock (_lock) _hand = (1, 0, 0);
        await ResumeAsync(Math.Max(0, Math.Min(duration - 0.05, duration - fromEnd)), playing).ConfigureAwait(false);
        return clip.Angle == "cam" ? "Player camera angle." : "Whole map angle.";
    }

    /// <summary>The clip was started again in OBS (another file, or speed): on from a moment of it, playing or paused as before.</summary>
    private async Task<string?> ResumeAsync(double at, bool playing)
    {
        await _obs.SeekAsync(at).ConfigureAwait(false);
        await _obs.MediaAsync(playing ? "play" : "pause").ConfigureAwait(false);
        lock (_lock) { SetCursor(at); _playing = playing; }
        await TickAsync(true).ConfigureAwait(false);
        return null;
    }

    /// <summary>Slow motion: the replay's speed (percent of normal: 100, 50 or 25).</summary>
    public int Speed => _obs.ReplaySpeed;

    private async Task<string?> SeekToAsync(double seconds)
    {
        seconds = Math.Max(0, Math.Min((Now?.Duration ?? seconds) - 0.02, seconds));
        await _obs.SeekAsync(seconds).ConfigureAwait(false);
        lock (_lock) { SetCursor(seconds); _ended = false; }
        await TickAsync(true).ConfigureAwait(false);
        return null;
    }

    /// <summary>Back to the live lobbies: whatever was on before the replay.</summary>
    public async Task<string> LiveAsync()
    {
        OnAir? back;
        lock (_lock) { back = _returnTo; Now = null; _playing = false; _returnTo = null; }
        await OffAsync().ConfigureAwait(false);
        if (back is { Layout: not ("none" or "replay") }) _desk.Show("", back.Layout, null, back.Slots.Select(x => x ?? "").ToList());
        else if (_desk.Board.Ranking().FirstOrDefault(r => r.Online) is { } top) _desk.Show(top.Lobby);
        return "Back to live.";
    }

    /// <summary>The replay scene let go: OBS's player paused, the sponsor's appearance over, the REPLAY tag off.</summary>
    private async Task OffAsync()
    {
        try { await _obs.MediaAsync("pause").ConfigureAwait(false); } catch (Exception) { }
        EndSponsor();
        TagChanged?.Invoke(JsonSerializer.Serialize(new { on = false }));
        OnChanged?.Invoke(false);
    }

    private void EndSponsor()
    {
        if (_sponsorKey != null) Sponsors?.End(_sponsorKey);
        _sponsorKey = null;
    }

    /// <summary>A replay is up and playing (not paused or ended).</summary>
    public bool Playing { get { lock (_lock) return Now != null && _playing; } }

    public int ReadyCount { get { lock (_lock) return _clips.Count(c => c.State == "ready"); } }

    private void SetCursor(double seconds) { _cursor = seconds; _cursorAt = _clock(); }

    /// <summary>Where the clip is now (media time: slow motion moves it more slowly).</summary>
    private double Cursor()
    {
        lock (_lock) return _playing ? _cursor + (_clock() - _cursorAt).TotalSeconds * Speed / 100.0 : _cursor;
    }

    /// <summary>About 30 times a second while a replay is up: keeps the crop on the players.</summary>
    public async Task TickAsync(bool force = false)
    {
        var clip = Now;
        if (clip == null) return;
        if (!await _step.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var now = _clock();
            double dt = _lastTick == default ? 0 : Math.Min(0.25, (now - _lastTick).TotalSeconds);
            _lastTick = now;
            if (_playing) _played += dt * Speed / 100.0;
            bool ended = false;
            if (now >= _nextSync)
            {
                _nextSync = now.AddSeconds(0.25);
                try
                {
                    var st = await _obs.MediaStatusAsync().ConfigureAwait(false);
                    lock (_lock)
                    {
                        SetCursor(st.Cursor);
                        if (st.Duration > 0) clip.Duration = st.Duration;
                        if (st.State.EndsWith("ENDED", StringComparison.Ordinal) || st.State.EndsWith("PAUSED", StringComparison.Ordinal) && _playing && st.Cursor >= st.Duration - 0.05)
                        {
                            ended = !_ended;
                            _playing = false; _ended = true;
                        }
                    }
                }
                catch (Exception) { }
            }
            if (ended)
            {
                EndSponsor();
                Ended?.Invoke(clip);
                // A montage played in intermission goes back to it by itself (not while switching is held).
                if (clip.Rule == "montage" && _returnTo?.Layout == "intermission" && !_desk.Held) { await LiveAsync().ConfigureAwait(false); return; }
            }
            // During a montage, each moment's key player gets their card.
            if (clip.Moments.Count > 0)
            {
                double at = Cursor();
                var m = clip.Moments.LastOrDefault(x => at >= x.At + 0.3 && at < x.At + x.Length);
                if (m != null && m != _moment) { _moment = m; _desk.ShowPlayerCard(m.Key, m.Lobby, auto: true); }
            }
            View view;
            // The player camera is already close up: shown whole (zoom and pan still work by hand).
            lock (_lock) view = clip.Angle == "cam" ? new View(Math.Clamp(0.5 + _hand.X, 0, 1), Math.Clamp(0.5 + _hand.Y, 0, 1), _hand.Zoom) : Framing.At(clip, S, Cursor(), _played, _hand.Zoom, _hand.X, _hand.Y);
            bool moved = Math.Abs(view.X - _lastView.X) > 0.0005 || Math.Abs(view.Y - _lastView.Y) > 0.0005 || Math.Abs(view.Zoom - _lastView.Zoom) > 0.001;
            if (moved || force)
            {
                _lastView = view;
                await _obs.FrameAsync(view).ConfigureAwait(false);
            }
        }
        catch (Exception e) { Problem = e.Message; }
        finally { _step.Release(); }
    }

    /// <summary>The clips ready to play, newest first (for Twitch replay requests).</summary>
    public List<(string Id, string Title, string Lobby)> ReadyClips()
    {
        lock (_lock) return NewestFirst.Take(30).Select(c => (c.Id, NameTag.Plain(c.Title), c.Lobby)).ToList();
    }

    /// <summary>The Moments library: every saved clip, newest first.</summary>
    public object Moments()
    {
        lock (_lock)
            return NewestFirst.Take(200).Select(c => new { c.Id, c.Lobby, c.Title, c.Rule, c.Used, At = c.EventAt.ToString("o"), Thumb = c.Thumbnail != null }).ToList();
    }

    /// <summary>Just the replay on stream now (for the Live desk's quick answer), or null.</summary>
    public object? NowState()
    {
        lock (_lock)
        {
            var c = Now;
            if (c == null) return null;
            return new
            {
                c.Lobby, c.Title, Playing = _playing, Ended = _ended, Speed,
                Cursor = Math.Round(Cursor(), 3),
                c.Duration,
                Start = Math.Round(c.StartAt(S.VideoDelayMs), 3),
                Event = c.Duration == null || c.SavedAt == null ? (double?)null : Math.Round(c.PlayAt(0), 3),
                View = new { _lastView.Zoom },
                Follow = _hand.X == 0 && _hand.Y == 0,
                c.Angle,
                HasCam = c.CamFile != null,
            };
        }
    }

    public object State()
    {
        lock (_lock)
            return new
            {
                S.Hotkeys,
                Clips = _clips.TakeLast(30).Select(c => new { c.Id, c.Problem }).ToList(),
                Now = NowState(),
            };
    }

    // ---- Clips on disk: the newest kept, old ones cleared away ------------------------------------

    /// <summary>Files a montage, the montage archive or anything else still needs (never cleared away).</summary>
    public Func<ISet<string>>? Protected { get; set; }
    /// <summary>A clip younger than this is never cleared away (it may be about to be played).</summary>
    private static readonly TimeSpan KeepAtLeast = TimeSpan.FromHours(2);

    /// <summary>Free space on the clip folder's disk, in GB (null when it can't be told).</summary>
    private double? DiskFreeGb()
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_obs.ClipFolder))!).AvailableFreeSpace / Gb; }
        catch (Exception) { return null; }
    }

    private const double Gb = 1073741824;

    /// <summary>
    /// Clears old clips away so a day of auto-saved replays can't fill the disk: only Red Alert's own
    /// clip files (named "TT …" in the clip folder, and simulation's stand-ins), oldest first, until
    /// they fit in <see cref="ReplaySettings.KeepGb"/> and none is older than
    /// <see cref="ReplaySettings.KeepDays"/>, and more while the disk is under
    /// <see cref="ReplaySettings.MinFreeGb"/> free. Never one used by a montage or the archive, one
    /// marked used, the one playing, or one younger than <see cref="KeepAtLeast"/>.
    /// </summary>
    public void CleanUp()
    {
        var s = S;
        string folder = _obs.ClipFolder, simulated = Path.Combine(folder, "Simulated");
        if (!Directory.Exists(folder)) return;
        var keep = new HashSet<string>(Protected?.Invoke() ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
        lock (_lock)
            foreach (var c in _clips.Where(c => c.Used || c.State == "saving").Append(Now))
                foreach (var f in new[] { c?.File, c?.CamFile }) if (f != null) keep.Add(Path.GetFullPath(f));
        var files = new DirectoryInfo(folder).EnumerateFiles("TT *").Concat(Directory.Exists(simulated) ? new DirectoryInfo(simulated).EnumerateFiles() : Enumerable.Empty<FileInfo>())
            .Where(f => f.Extension.ToLowerInvariant() is ".mp4" or ".mkv" or ".mov" or ".flv" or ".ts" or ".webm")
            .OrderBy(f => f.LastWriteTimeUtc).ToList();
        double total = files.Sum(f => f.Length) / Gb;
        double? free = DiskFreeGb();
        foreach (var f in files)
        {
            var age = DateTime.UtcNow - f.LastWriteTimeUtc;
            bool tooMuch = s.KeepGb > 0 && total > s.KeepGb;
            bool tooOld = s.KeepDays > 0 && age > TimeSpan.FromDays(s.KeepDays);
            bool diskLow = s.MinFreeGb > 0 && free < s.MinFreeGb;
            if (!tooMuch && !tooOld && !diskLow || age < KeepAtLeast || keep.Contains(f.FullName)) continue;
            try
            {
                double size = f.Length / Gb;
                f.Delete();
                Files.Delete(Path.Combine(f.DirectoryName!, "Thumbs", Path.GetFileNameWithoutExtension(f.Name) + ".jpg"));
                total -= size;
                free += size;
                lock (_lock)
                {
                    _clips.RemoveAll(c => c.File != null && Path.GetFullPath(c.File).Same(f.FullName));
                    foreach (var c in _clips.Where(c => c.CamFile != null && Path.GetFullPath(c.CamFile).Same(f.FullName))) { c.CamFile = null; c.CamSavedAt = null; }
                }
            }
            catch (Exception) { }
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _cleanTimer?.Dispose();
    }
}
