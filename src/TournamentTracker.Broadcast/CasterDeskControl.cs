using System.Text.RegularExpressions;

namespace TournamentTracker.App.Broadcast;

/// <summary>
/// What's staged to go on stream next (vMix's Preview): the lobbies in order and the layout picked
/// for them. Kept here rather than in the desk page, so the Live desk and the Stream Deck share one
/// Preview and it survives a page reload. Never changed in place: each change makes a new one.
/// </summary>
public sealed class PreviewState
{
    /// <summary>The layout picked for it ("full", "2up", "4up", "grid", "cams"), or null: by how many lobbies.</summary>
    public string? Chosen { get; init; }
    public IReadOnlyList<string> Slots { get; init; } = Array.Empty<string>();
    /// <summary>
    /// Auto grid's own suggestion: "grid" (no lobby is mid-game) or "back" (a game started while its grid
    /// is on). Null: the caster's own Preview, which auto grid never changes.
    /// </summary>
    public string? Auto { get; init; }
    /// <summary>What the desk says about auto grid's suggestion ("All lobbies quiet: Grid is in Preview…"), or null.</summary>
    public string? Note { get; init; }
    /// <summary>A replay staged instead of lobbies (Best replay): Take plays it. Null: none.</summary>
    public PreviewReplay? Replay { get; init; }
    /// <summary>
    /// A player camera staged while that lobby's camera is on stream: who it should follow, sent to the
    /// host only on Take (sending it at once would change the shot on stream). Null: none to send.
    /// </summary>
    public (string Lobby, int? Pick)? CamPick { get; init; }
    /// <summary>Nothing staged: no lobby and no replay.</summary>
    public bool IsEmpty => Slots.Count == 0 && Replay == null;
    /// <summary>The layout it goes on in: "replay" for a staged replay, else the one picked, else 1 full screen, 2 side by side, 3–4 the quad, more the grid.</summary>
    public string Layout => Replay != null ? "replay" : IsEmpty ? "none" : Chosen ?? CasterDesk.LayoutFor(Slots.Count);
    public bool Has(string lobby) => Slots.Contains(lobby, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// The desk's switching controls shared by the Live desk and the Stream Deck: Preview and Take, the
/// automation hold, the player cameras (who each one follows, and picks armed for when play
/// resumes), and lobby numbers that stay the same across restarts.
/// </summary>
public sealed partial class CasterDesk
{
    /// <summary>
    /// Something the Stream Deck shows changed (Preview, the hold, a camera pick, what's on stream):
    /// its waiting state requests answer at once instead of at their next look.
    /// </summary>
    public event Action? Changed;
    private void Touch()
    {
        try { Changed?.Invoke(); } catch (Exception) { }
    }

    /// <summary>A view's name as the Stream Deck and the desk page say it, as the desk's layout: quad is "4up", one or more cameras "cams".</summary>
    public static string? NormLayout(string? layout) => (layout ?? "").Trim().ToLowerInvariant() switch
    {
        ("full" or "2up" or "4up" or "grid") and var same => same,
        "2-up" => "2up",
        "quad" => "4up",
        "cam" or "cams" => "cams",
        _ => null,
    };

    // ---- Preview and Take --------------------------------------------------------------------

    private PreviewState _preview = new();

    public PreviewState Preview { get { lock (_lock) return _preview; } }

    /// <summary>Preview changed (under the desk's lock), and the Stream Deck told.</summary>
    private PreviewState Stage(Func<PreviewState, PreviewState> change)
    {
        lock (_lock) _preview = change(_preview);
        Touch();
        return Preview;
    }

    /// <summary>Preview is this lobby alone (the layout goes back to "by how many").</summary>
    public PreviewState PreviewOnly(string lobby) => Stage(_ => new PreviewState { Slots = new[] { lobby } });

    /// <summary>Adds a lobby to Preview (to build a 2-up or quad one lobby at a time), or takes it out if it's in.</summary>
    public PreviewState PreviewAdd(string lobby) => Stage(was =>
    {
        var slots = (was.Has(lobby) ? was.Slots.Where(x => !x.Same(lobby)) : was.Slots.Append(lobby)).ToList();
        return new PreviewState { Slots = slots, Chosen = slots.Count == 0 ? null : was.Chosen };
    });

    /// <summary>
    /// Preview in this layout. With nothing staged it takes the lobbies on stream now (every active
    /// lobby for the grid), so one press and Take puts what's on in another layout.
    /// </summary>
    public PreviewState PreviewLayout(string layout)
    {
        if (NormLayout(layout) is not { } norm) return Preview;
        var on = norm == "grid" ? GridLobbies() : OnAir.Lobbies.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return Stage(was => new PreviewState { Slots = was.Slots.Count > 0 ? was.Slots : on, Chosen = norm });
    }

    public void PreviewClear() => Stage(_ => new PreviewState());

    /// <summary>Preview is this replay alone: Take plays it.</summary>
    public PreviewState StageReplay(PreviewReplay replay) => Stage(_ => new PreviewState { Replay = replay });

    /// <summary>A staged replay went on (or is gone): Preview is emptied, unless something else was staged since.</summary>
    public void ReplayTaken(PreviewState staged) => Stage(now => ReferenceEquals(now, staged) ? new PreviewState() : now);

    /// <summary>
    /// Preview is this lobby's player camera following <paramref name="pick"/> (null: whoever it picks):
    /// Take puts it on stream. While that camera is on stream, the new pick waits for Take, so the shot
    /// on stream doesn't change before then; otherwise the host gets it now, so the camera is ready.
    /// An armed camera for the lobby is taken back: it's in Preview now.
    /// </summary>
    public PreviewState PreviewCam(string lobby, int? pick)
    {
        var air = OnAir;
        bool onAir = air.IsCam && air.Has(lobby);
        Disarm(lobby);
        if (!onAir) WantCam(lobby, pick);
        return Stage(_ => new PreviewState { Slots = new[] { lobby }, Chosen = "cams", CamPick = onAir ? (lobby, pick) : null });
    }

    /// <summary>
    /// Preview on stream (vMix's Take): in <paramref name="asLayout"/> when given, else the layout picked
    /// for it, else by how many lobbies. Preview is empty afterwards. Null when nothing was staged.
    /// Auto grid's suggestion goes on the same way: this is the caster's switch.
    /// </summary>
    public OnAir? Take(string? asLayout = null, string? transition = null, string by = "deck")
    {
        PreviewState staged;
        OnAir before;
        lock (_lock) { staged = _preview; before = _onAir; }
        if (staged.Slots.Count == 0) return null;
        if (staged.CamPick is { } cp) WantCam(cp.Lobby, cp.Pick);
        var air = ShowPicked(staged.Slots, by, NormLayout(asLayout) ?? staged.Chosen, transition);
        lock (_lock)
        {
            if (ReferenceEquals(_preview, staged)) _preview = new PreviewState();
            if (ReferenceEquals(_autoPick, staged))
            {
                // Auto grid's own suggestion: from its grid, a game starting suggests going back to what was on before.
                (_autoPick, _autoDeclined) = (null, null);
                _beforeGrid = air.Layout == "grid" ? before : null;
            }
        }
        Touch();
        return air;
    }

    /// <summary>A lobby's tally light: "pgm" on stream (red), "pvw" staged in Preview (green), else "none".</summary>
    public static string Tally(string lobby, OnAir air, PreviewState preview) =>
        air.Live(lobby) ? "pgm" : preview.Has(lobby) ? "pvw" : "none";

    // ---- Hold: no switch by itself ------------------------------------------------------------

    // Until released (Forever), or until a time; and why ("Panic", "Held from the Stream Deck"…).
    private (bool Forever, DateTime? Until, string? Why) _hold;

    /// <summary>An automatic switch that the hold stopped (shown on the desk as a toast), and when.</summary>
    public (string Text, DateTime At)? HeldBack { get; private set; }

    /// <summary>
    /// Automatic switching paused: the camera going back to the map, auto switch off a lobby that
    /// dropped, the grid closing up after a drop, the sponsor break's timer, a montage going back to
    /// intermission and armed cameras all wait, and auto grid puts nothing in
    /// Preview (its suggestion comes out). The caster's own switches still go through.
    /// </summary>
    public bool Held { get { lock (_lock) return HoldOn; } }

    /// <summary>Held now: until released, or until a time still to come. Under the desk's lock.</summary>
    private bool HoldOn => _hold.Forever || _hold.Until is { } u && _clock() < u;

    /// <summary>Holds automatic switching (for a while, or until released), or lets it go again.</summary>
    public void SetHold(bool on, TimeSpan? forHowLong = null, string? why = null) =>
        RestoreHold((on && forHowLong == null, on ? _clock() + forHowLong : null, why));

    /// <summary>Why switching is held; null while it isn't.</summary>
    public string? HoldWhy => HoldNow().Why;

    /// <summary>The hold as it is now (until released, until a time, or off) and why, to put back exactly with <see cref="RestoreHold"/>.</summary>
    public (bool Forever, DateTime? Until, string? Why) HoldNow() { lock (_lock) return HoldOn ? _hold : default; }

    /// <summary>Puts back a hold <see cref="HoldNow"/> saved: until released, until the same time (none if that has passed), or off.</summary>
    public void RestoreHold((bool Forever, DateTime? Until, string? Why) hold)
    {
        lock (_lock)
        {
            _hold = hold.Forever ? (true, null, hold.Why) : hold;
            if (!HoldOn) HeldBack = null;
        }
        Touch();
    }

    /// <summary>True (and noted for the desk) when the hold stops an automatic switch.</summary>
    private bool HoldBack(string what)
    {
        if (!Held) return false;
        var now = _clock();
        if (HeldBack is not { } last || last.Text != what || (now - last.At).TotalSeconds > 10) { HeldBack = (what, now); Touch(); }
        return true;
    }

    public object HoldState()
    {
        lock (_lock)
            return new { On = HoldOn, HoldNow().Why, HeldBack = HoldOn && HeldBack is { } h ? new { h.Text, At = h.At.ToString("o") } : null };
    }

    // ---- Player cameras: who each follows, and picks armed for when play resumes ----------------

    /// <summary>
    /// A panic is on in full (set by the app): its be-right-back screen, its hold and the voice muted.
    /// The desk's Panic button and hold pill undo it while it is; once any of it was put right by hand
    /// they're Panic and Hold again (the next Panic puts it all back on).
    /// </summary>
    public Func<bool> PanicOn { get; set; } = () => false;

    /// <summary>Player cameras are on for every lobby (Settings); off, no camera pick is sent again.</summary>
    public Func<bool> CamsOn { get; set; } = () => true;

    // Camera picks waiting for their lobby to be back in play (a meeting, between games), in the order they were
    // armed: they go on stream then, the last one last.
    private readonly List<(string Lobby, int? Pick, string? Game, string? Transition)> _armed = new();

    /// <summary>
    /// The game a camera pick is for: the one being played, or null for one made between games
    /// (it's for the next game, and is tied to it once it starts).
    /// </summary>
    private static string? GameOf(LobbyLive? l) => l != null && l.Phase is "ingame" or "meeting" ? l.Game : null;

    /// <summary>A pick made for <paramref name="game"/> still means the same players in the lobby now.</summary>
    private static bool StillFor(string? game, LobbyLive? l) => game == null || l == null || GameOf(l) == null || GameOf(l) == game;

    /// <summary>Who a lobby's camera should follow, as picked here (null: it picks by itself, or nothing was picked this game).</summary>
    public int? CamPick(string lobby)
    {
        var live = Board.Lobby(lobby);
        lock (_lock) return _kept.GetValueOrDefault(lobby)?.CamPick is { } w && StillFor(w.Game, live) ? w.Pick : null;
    }

    /// <summary>
    /// Who a lobby's camera follows from now: sent to its host at once, and again every 2 s until the
    /// host says it has it (the command goes over the desk page's link and can be lost).
    /// </summary>
    public void WantCam(string lobby, int? pick)
    {
        string? game = GameOf(Board.Lobby(lobby));
        lock (_lock) (Of(lobby).CamPick, Of(lobby).Cam) = ((pick, game), (CamCommand(pick), _clock()));
        HostCommand?.Invoke(lobby, CamCommand(pick));
        Touch();
    }

    private static string CamCommand(int? pick) => pick.HasValue ? $"spec cam {pick.Value}" : "spec cam auto";

    /// <summary>Arms a pick: the lobby's camera goes on stream following them as soon as its game is back in play.</summary>
    public void Arm(string lobby, int? pick, string? transition = null)
    {
        string? game = GameOf(Board.Lobby(lobby));
        lock (_lock)
        {
            _armed.RemoveAll(x => x.Lobby.Same(lobby));
            _armed.Add((lobby, pick, game, transition));
        }
        Touch();
    }

    /// <summary>Takes back an armed pick; true when there was one.</summary>
    public bool Disarm(string lobby)
    {
        bool had;
        lock (_lock) had = _armed.RemoveAll(x => x.Lobby.Same(lobby)) > 0;
        if (had) Touch();
        return had;
    }

    /// <summary>Armed cameras a switch by hand cancelled (said once on the desk), and when.</summary>
    public (string Text, DateTime At)? ArmedDropped { get; private set; }

    /// <summary>
    /// A switch by hand (the desk, the Stream Deck) is the caster's choice: cameras armed for lobbies it
    /// doesn't show are dropped, so one doesn't cut over it when its lobby's play resumes. Said on the desk.
    /// </summary>
    private void DropArmed(OnAir next)
    {
        List<string> dropped;
        lock (_lock)
        {
            dropped = _armed.Select(x => x.Lobby).Except(next.Lobbies, StringComparer.OrdinalIgnoreCase).ToList();
            _armed.RemoveAll(x => dropped.Contains(x.Lobby));
            if (dropped.Count > 0) ArmedDropped = ($"Armed camera for {string.Join(", ", dropped)} cancelled: you switched by hand", _clock());
        }
        if (dropped.Count > 0) Touch();
    }

    /// <summary>The pick armed for a lobby (Pick null: the camera picks by itself), or null when none is.</summary>
    public (int? Pick, bool Armed) Armed(string lobby)
    {
        lock (_lock) return _armed.Where(x => x.Lobby.Same(lobby)).Select(x => (x.Pick, true)).FirstOrDefault();
    }

    /// <summary>A lobby's player camera as its host last reported it: is it sending one, and who it follows.</summary>
    public static (bool On, int? Following) CamOf(JsonElement? spec) => spec is not { } s ? (false, null)
        : (s.Flag("cam"), s.Int("camOn"));

    /// <summary>A lobby's camera as the Live desk shows it.</summary>
    public object CamView(string lobby, JsonElement? spec)
    {
        var (on, following) = CamOf(spec);
        var armed = Armed(lobby);
        return new { On = on, Following = following, Pick = armed.Armed ? armed.Pick : CamPick(lobby), armed.Armed };
    }

    /// <summary>
    /// Once a second: a camera pick the host hasn't taken (its snapshot still says otherwise) is
    /// sent again, at most every 2 s; picks from a game that has ended are forgotten (player ids
    /// are used again in the next game).
    /// </summary>
    private void CamFollowTick()
    {
        foreach (var (lobby, (pick, game)) in KeptFor(k => k.CamPick))
        {
            if (Board.Lobby(lobby) is not { } live) continue;
            Kept kept;
            lock (_lock)
            {
                kept = Of(lobby);
                if (!StillFor(game, live)) kept.CamPick = null;
                // A pick made between games belongs to the game that has now started.
                else if (kept.CamPick is { Game: null } w && GameOf(live) is { } started) kept.CamPick = (w.Pick, started);
                if (kept.CamPick == null) continue;
            }
            if (!CamsOn() || live.Spec is not { } spec || !spec.TryGetProperty("camPick", out _)) continue;     // an older host doesn't say
            if (spec.Int("camPick") == pick && CamOf(spec).On) continue;
            if (Ask(ref kept.Cam, CamCommand(pick))) HostCommand?.Invoke(lobby, CamCommand(pick));
        }
    }

    /// <summary>
    /// Once a second: an armed camera whose lobby is back in play goes on stream (not over a replay,
    /// the be-right-back screen, intermission or a sponsor break, and not while switching is held). A
    /// pick from a game that has ended is dropped, and so is one for a lobby the caster switched away
    /// from by hand (<see cref="DropArmed"/>).
    /// </summary>
    private bool ArmedTick(OnAir air)
    {
        List<(string Lobby, int? Pick, string? Game, string? Transition)> armed;
        lock (_lock) armed = _armed.ToList();
        foreach (var (lobby, pick, game, transition) in armed)
        {
            if (Board.Lobby(lobby) is not { } live) continue;
            if (!StillFor(game, live)) { Disarm(lobby); continue; }      // a new game: those ids mean other players now
            if (live.Phase != "ingame" || !CamsOn()) continue;
            if (HoldBack($"{lobby}'s armed camera")) continue;
            Disarm(lobby);
            if (CamPick(lobby) != pick) WantCam(lobby, pick);
            // Among the cameras on already: only who it follows changes.
            if (air.Layout != "cams" || !air.Has(lobby)) Show(lobby, "cam", by: "armed", transition: transition);
            return true;
        }
        return false;
    }

    // ---- Lobby numbers that stay the same --------------------------------------------------------

    public const string NumbersFile = "lobby-numbers.json";
    private sealed class Numbered { public int No { get; set; } public DateTime Seen { get; set; } }
    private readonly string? _numbersPath;
    private readonly Dictionary<string, Numbered> _numbered = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A label not seen for this long gives its number up (to a new lobby that needs one).</summary>
    public static TimeSpan NumberKeep { get; set; } = TimeSpan.FromHours(18);

    private void LoadNumbers()
    {
        // A broken file is kept as lobby-numbers.json.corrupt-… before the next number saved writes over it.
        foreach (var (lobby, n) in Files.ReadJson<Dictionary<string, Numbered?>>(_numbersPath, JsonAs.CamelFile) ?? new())
            if (n?.No > 0) _numbered[lobby] = n;
    }

    private void SaveNumbers()
    {
        Dictionary<string, Numbered> copy;
        lock (_numbered) copy = _numbered.Where(kv => !IsSimLobby(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        Files.SaveJson(_numbersPath, copy, JsonAs.CamelFile);
    }

    /// <summary>
    /// A lobby's number: the same one every time (kept in lobby-numbers.json, so a Stream Deck's
    /// "Lobby 3" key still means the same lobby after a restart). A new lobby gets the number at the
    /// end of its label when that's free ("Lobby 3" is 3), else the lowest free one.
    /// </summary>
    public int NumberOf(string lobby)
    {
        bool save = false;
        int n;
        var now = _clock();
        lock (_numbered)
        {
            if (_numbered.TryGetValue(lobby, out var known))
            {
                if ((now - known.Seen).TotalHours >= 1) { known.Seen = now; save = true; }
                n = known.No;
            }
            else
            {
                bool Taken(int no) => _numbered.Any(kv => kv.Value.No == no && now - kv.Value.Seen < NumberKeep);
                var m = Regex.Match(lobby, @"(\d{1,3})\s*$");
                n = m.Success && int.TryParse(m.Groups[1].Value, out var want) && want > 0 && !Taken(want) ? want : 0;
                if (n == 0) { n = 1; while (Taken(n)) n++; }
                // A label not seen for a long time gives its number up.
                _numbered.RemoveKeys(old => _numbered[old].No == n);
                _numbered[lobby] = new Numbered { No = n, Seen = now };
                save = true;
            }
        }
        if (save && !IsSimLobby(lobby)) SaveNumbers();
        return n;
    }

    /// <summary>The lobby with this number, among those given (online ones, say), or null.</summary>
    public string? LobbyNumbered(int no, IEnumerable<string> among) => among.FirstOrDefault(l => NumberOf(l) == no);

    /// <summary>The highest number a lobby can be given by hand.</summary>
    public const int MaxNumber = 99;

    /// <summary>Every lobby holding a number (seen in the last <see cref="NumberKeep"/>), by number, and whether it's sending now: for Settings → Stream Deck.</summary>
    public List<(string Lobby, int No, bool Online)> Numbers()
    {
        var ranking = Board.Ranking();
        foreach (var r in ranking) NumberOf(r.Lobby);              // every lobby on the board has one
        var online = new HashSet<string>(ranking.Where(r => r.Online).Select(r => r.Lobby), StringComparer.OrdinalIgnoreCase);
        var now = _clock();
        lock (_numbered)
            return _numbered.Where(kv => now - kv.Value.Seen < NumberKeep).OrderBy(kv => kv.Value.No).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => (kv.Key, kv.Value.No, online.Contains(kv.Key))).ToList();
    }

    /// <summary>
    /// Numbers given by hand (Settings → Stream Deck), lobby → number (1 to <see cref="MaxNumber"/>). A
    /// number another lobby holds is swapped: that lobby takes this one's old number. Saved in
    /// lobby-numbers.json, so the Stream Deck's lobby keys mean these lobbies from now on.
    /// </summary>
    public void SetNumbers(IEnumerable<(string Lobby, int No)> want)
    {
        var now = _clock();
        foreach (var (lobby, no) in want)
        {
            if (string.IsNullOrWhiteSpace(lobby) || no < 1 || no > MaxNumber) continue;
            int old = NumberOf(lobby);
            if (old == no) continue;
            lock (_numbered)
            {
                foreach (var other in _numbered.Where(kv => kv.Value.No == no && !kv.Key.Same(lobby)).Select(kv => kv.Value).ToList())
                {
                    other.No = old;
                    other.Seen = now;
                }
                _numbered[lobby] = new Numbered { No = no, Seen = now };
            }
        }
        SaveNumbers();
        Touch();
    }

    /// <summary>
    /// The online lobbies numbered 1, 2, 3… in their order now (the start of a day or a round with new
    /// lobbies); every other lobby gives its number up, and gets the lowest free one if it comes back.
    /// The lobbies, in their new order.
    /// </summary>
    public List<string> RenumberOnline()
    {
        var online = Board.Ranking().Where(r => r.Online).Select(r => r.Lobby).OrderBy(NumberOf).ToList();
        var now = _clock();
        lock (_numbered)
        {
            _numbered.Clear();
            for (int i = 0; i < online.Count; i++) _numbered[online[i]] = new Numbered { No = i + 1, Seen = now };
        }
        SaveNumbers();
        Touch();
        return online;
    }
}
