using TournamentTracker.Control;

namespace TournamentTracker.App.Broadcast;

/// <summary>
/// The Stream Deck: plain web links on this PC (http://127.0.0.1:8768/deck/…?key=…), one per action, that
/// a Stream Deck key opens in the background (or the Red Alert plugin presses). The key is Red Alert's own,
/// kept across restarts so the buttons keep working.
/// </summary>
/// <remarks>
/// Every answer is JSON {ok, message} with a status the key can show: 200 done, 202 accepted (queued, or
/// armed for when play resumes), 401 wrong key, 404 no such action or lobby, 409 refused (with why), 410 an
/// action that was removed, 423 locked, 500 it went wrong on the way (with what), 503 OBS isn't connected
/// (nothing was done).
/// </remarks>
public sealed partial class BroadcastServer
{
    /// <summary>The colours, by the game's colour number, as a Stream Deck link names them.</summary>
    public static readonly string[] Colours =
        { "red", "blue", "green", "pink", "orange", "yellow", "black", "white", "purple", "brown", "cyan", "lime", "maroon", "rose", "banana", "gray", "tan", "coral" };

    // ---- Commands for hosts (only the desk page's link to each host reaches them) ----------------

    private readonly List<(string Lobby, string Command)> _specOut = new List<(string, string)>();
    private DateTime _specPolledAt;
    /// <summary>The most commands kept waiting for the desk page (the oldest go first).</summary>
    private const int SpecOutMax = 200;

    /// <summary>A setting command's kind ("spec cam" of "spec cam 2"); null for a toggle ("spec lit").</summary>
    private static string? Family(string command)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? parts[0] + " " + parts[1] : null;
    }

    /// <summary>
    /// A command for a lobby's host. Only the newest of each kind per lobby waits (toggles are kept as they
    /// come), and the queue has a cap, so a desk page that isn't fetching them (minimised) can't pile up a
    /// backlog the host then works through.
    /// </summary>
    private void SpecOut(string lobby, string command)
    {
        lock (_specOut)
        {
            if (Family(command) is { } family)
                _specOut.RemoveAll(x => x.Lobby.Same(lobby) && Family(x.Command) == family);
            _specOut.Add((lobby, command));
            if (_specOut.Count > SpecOutMax) _specOut.RemoveRange(0, _specOut.Count - SpecOutMax);
        }
        if (_desk is { Simulating: true } desk) desk.SimSpec(lobby, command);
    }

    /// <summary>For the desk page: the commands waiting to go to hosts (each handed out once).</summary>
    private object TakeSpecOut()
    {
        lock (_specOut)
        {
            _specPolledAt = DateTime.UtcNow;
            var list = _specOut.Select(x => new { lobby = x.Lobby, command = x.Command }).ToList();
            _specOut.Clear();
            return list;
        }
    }

    /// <summary>The desk page hasn't fetched the hosts' commands for a few seconds (minimised or stuck). Simulated lobbies get theirs directly.</summary>
    private bool CommandsPaused(string lobby)
    {
        if (_desk == null || _desk.Simulating && CasterDesk.IsSimLobby(lobby)) return false;
        lock (_specOut) return (DateTime.UtcNow - _specPolledAt).TotalSeconds > 3;
    }

    private string DeckKey()
    {
        if (_settings.DeckKey is { Length: >= 16 } key) return key;
        key = _settings.DeckKey = LocalServer.NewToken(15);
        TrySave();
        return key;
    }

    /// <summary>The lobby a camera or "wide" action is about: the one on stream (slot 1), else the top-ranked one.</summary>
    private static string? CurrentLobby(CasterDesk desk) => FirstLobby(desk.OnAir) ?? desk.Board.Ranking().FirstOrDefault(r => r.Online)?.Lobby;

    /// <summary>A lobby's players as the Stream Deck numbers them: living and dead, in colour order (slot 1, 2…), the same all game.</summary>
    private static List<LobbyPlayer> SlotPlayers(LobbyLive? live) =>
        live == null ? new List<LobbyPlayer>() : live.People.Values.OrderBy(p => p.Color).ThenBy(p => p.Id).ToList();

    /// <summary>OBS can do it: connected, or simulation (where the desk alone shows it).</summary>
    private bool ObsLive => _obs?.Connected == true || _desk?.Simulating == true;

    private const string NoObs = "OBS isn't connected: nothing was switched. Connect it on the OBS page.";

    private const string ObsDidnt = " OBS isn't connected, so only Red Alert's own pages (/video, the overlay) switched.";

    private static readonly Said DeckLocked = (423, "Red Alert is locked.");

    /// <summary>
    /// A switch is refused for want of OBS: from the Stream Deck (<paramref name="requireObs"/>; 503, nothing
    /// done). The desk switches anyway: the caster pages (/video, the overlay) follow it, OBS or not.
    /// </summary>
    private bool NoObsFor(bool requireObs) => requireObs && !ObsLive;

    /// <summary>
    /// A switch's answer, saying when OBS didn't switch with it. A lobby switch during a sponsor break
    /// went into the break's picture (the break carries on): it says so instead.
    /// </summary>
    private Said Switched(CasterDesk desk, string said) => (200, (desk.BreakSaid(desk.OnAir) ?? said) + (ObsLive ? "" : ObsDidnt));

    /// <summary>What an old Stream Deck key or link for a removed automatic switch is told.</summary>
    internal const string AutoRemoved = "Automatic switching was removed: people switch the stream.";

    // ---- Player cameras --------------------------------------------------------------------------

    /// <summary>
    /// A camera press: who <paramref name="lobby"/>'s camera follows ("auto", a colour, "slotK", a
    /// player id, "next", "prev", or "keep" for as it is), and that camera on stream. Refused when
    /// player cameras are off or the host isn't sending one; while the lobby isn't in play (a meeting,
    /// between games) the cut is armed and happens when play resumes.
    /// <paramref name="arm"/>: only who it follows, no cut. <paramref name="preview"/>: who it follows is
    /// set and the camera goes into Preview.
    /// </summary>
    private Said CamPress(string? lobby, string who, bool arm, string? transition, bool requireObs, bool preview = false)
    {
        if (_desk is not { } desk) return DeckLocked;
        if (_settings.CamOff) return (409, "Player cameras are off (turn them on in Red Alert first).");
        lobby = string.IsNullOrEmpty(lobby) ? CurrentLobby(desk) : lobby;
        if (lobby == null) return (404, "No lobby to show.");
        if (desk.Board.Lobby(lobby) is not { } live) return (404, $"No lobby {lobby}.");
        var players = SlotPlayers(live);
        int? current = desk.Armed(lobby) is { Armed: true } a ? a.Pick : desk.CamPick(lobby);
        var (sending, following) = CasterDesk.CamOf(live.Spec);
        int? pick;
        who = who.Trim().ToLowerInvariant();
        if (who is "" or "auto") pick = null;
        else if (who == "keep") pick = current;
        else if (who is "next" or "prev")
        {
            var living = players.Where(p => p.Dead != true).ToList();
            if (living.Count == 0) return (409, $"{lobby}: nobody to follow.");
            // From who it follows now: the pick, else who the camera picked by itself.
            int at = (current ?? following) is int from ? living.FindIndex(p => p.Id == from) : -1;
            pick = who == "next" ? living[(at + 1) % living.Count].Id : living[at <= 0 ? living.Count - 1 : at - 1].Id;
        }
        else if (who.StartsWith("slot", StringComparison.Ordinal) && int.TryParse(who.Substring(4), out var slot))
        {
            if (slot < 1 || slot > players.Count) return (404, $"{lobby}: no player in slot {slot}.");
            pick = players[slot - 1].Id;
        }
        else if (int.TryParse(who, out var id))
        {
            if (players.All(p => p.Id != id)) return (404, $"{lobby}: no player {id}.");
            pick = id;
        }
        else
        {
            int colour = Array.IndexOf(Colours, who);
            if (colour < 0 || players.FirstOrDefault(p => p.Color == colour) is not { } found) return (404, $"{lobby}: no {who} player.");
            pick = found.Id;
        }
        string name = pick is int pid && live.People.TryGetValue(pid, out var lp) ? desk.Board.DisplayName(live, lp.Id, lp.Name) : "";
        string whom = pick.HasValue ? name : "whoever it picks";
        string paused = CommandsPaused(lobby) ? " (queued: Red Alert's window is paused, so it goes when the window wakes)" : "";
        if (arm)
        {
            desk.WantCam(lobby, pick);
            return (202, $"{lobby}'s camera follows {whom} (not on stream).{paused}");
        }
        if (preview)
        {
            desk.PreviewCam(lobby, pick);
            return (200, $"Preview: {lobby}'s player camera on {whom}. Take puts it on.{(sending ? "" : " Its host's game isn't sending the camera yet: asked again.")}{paused}");
        }
        // Not in play: armed, on stream as soon as play resumes. The same press again takes it back.
        if (live.Phase != "ingame")
        {
            if (desk.Armed(lobby) is { Armed: true } armed && armed.Pick == pick)
            {
                desk.Disarm(lobby);
                return (200, $"{lobby}'s armed camera taken back.");
            }
            desk.WantCam(lobby, pick);
            desk.Arm(lobby, pick, transition);
            string why = live.Phase switch { "meeting" => "is in a meeting", "lobby" => "is between games", "ended" => "has finished its game", _ => "isn't in a game" };
            return (202, $"{lobby} {why}: its camera goes on stream following {whom} when play resumes.{paused}");
        }
        if (!sending)
        {
            desk.WantCam(lobby, pick);      // asks the host to turn it on, for the next press
            return (409, $"{lobby}'s player camera isn't on yet (its host's game isn't sending it). Asked again: try in a few seconds.");
        }
        if (NoObsFor(requireObs)) return (503, NoObs);
        desk.Disarm(lobby);
        desk.WantCam(lobby, pick);
        // Several cameras up with this lobby's among them: only who it follows changes.
        var air = desk.OnAir;
        bool among = air.Layout == "cams" && air.Slots.Any(s => s.Same(lobby));
        if (!among) desk.Show(lobby, "cam", null, null, "deck", transition);
        string said = desk.BreakSaid(desk.OnAir) ?? (pick.HasValue ? $"{lobby}: player camera on {name}." : $"{lobby}: player camera (it picks who to follow).");
        return (paused.Length > 0 ? 202 : 200, said + paused + (ObsLive ? "" : ObsDidnt));
    }

    private string CamAll(CasterDesk desk, bool on)
    {
        _settings.CamOff = !on;
        TrySave();
        foreach (var r in desk.Board.Ranking()) SpecOut(r.Lobby, on ? "spec cam on" : "spec cam off");
        if (!on && desk.OnAir.IsCam) desk.Show(desk.OnAir.Slots.FirstOrDefault() ?? "");
        DeckPoke();
        return on ? "Player cameras on: each host sends one (it starts within a few seconds)." : "Player cameras off.";
    }

    // ---- Panic, and undo ---------------------------------------------------------------------------

    /// <summary>
    /// What a panic replaced, for Undo; and what the panic itself put up (that very be-right-back screen, that
    /// very mute), so the same thing set again by hand later isn't taken for it.
    /// </summary>
    private sealed class PanicState
    {
        public OnAir Air = new();
        public bool MuteAll, AlertsPaused, VoiceFailed;
        public (bool Forever, DateTime? Until, string? Why) Hold;
        public OnAir? Slate;
        /// <summary>The voice's mute count once the panic muted it: moved since, the mute isn't the panic's.</summary>
        public int MuteMark;
    }
    private PanicState? _panic;
    private const string PanicWhy = "Panic";

    /// <summary>The panic's own voice mute is still on (it wasn't muted before, and nobody has touched it since).</summary>
    private bool PanicMuted(PanicState p) =>
        _obs is { } obs && !p.MuteAll && obs.Settings.Voice.MuteAll && obs.Settings.Voice.MuteChanges == p.MuteMark;

    private bool PanicInEffect(CasterDesk desk, PanicState p) =>
        ReferenceEquals(desk.OnAir, p.Slate) && desk.Held && !p.VoiceFailed && _obs?.Settings.Voice.MuteAll == true;

    /// <summary>
    /// Something of the panic is still there to undo: its own be-right-back screen, hold or mute. All of
    /// them put right by hand, it's over and forgotten (<see cref="PanicCheck"/>): Undo undoes the last
    /// switch, the next Panic is a new one, and a BRB, hold or Mute all set later is the caster's own.
    /// </summary>
    private bool PanicLeft(CasterDesk desk, PanicState p) =>
        ReferenceEquals(desk.OnAir, p.Slate) || desk.HoldWhy == PanicWhy || PanicMuted(p);

    private void PanicCheck()
    {
        if (_panic is { } p && _desk is { } desk && !PanicLeft(desk, p)) Interlocked.CompareExchange(ref _panic, null, p);
    }

    /// <summary>Undoing this panic would switch what's on stream: its be-right-back screen is still up, and there's a lobby to go back to.</summary>
    private static bool PanicUndoSwitches(CasterDesk desk, PanicState p) =>
        ReferenceEquals(desk.OnAir, p.Slate) && p.Air.Layout is not ("none" or "slate" or "replay");

    /// <summary>
    /// One press when something must come off stream now (a slur in voice, roles leaking): a fade to
    /// the be-right-back screen, every lobby voice muted, the graphics cleared, alerts paused and
    /// automatic switching held. Undo puts it all back. The picture goes first: OBS failing to mute the
    /// voice doesn't stop it, and is said (pressed again, the mute is tried again).
    /// </summary>
    private async Task<Said> PanicAsync(CasterDesk desk, ObsDirector obs)
    {
        var voice = obs.Settings.Voice;
        var was = _panic;
        if (was != null && PanicInEffect(desk, was)) return (200, "Already on the be-right-back screen: Undo puts it back.");
        // Part of a panic undone by hand: it's put in full again, and Undo still goes back to before it (what
        // was put right by hand is taken as it is now). All of it put right: a new one.
        PanicState p;
        if (was != null && PanicLeft(desk, was))
        {
            p = was;
            if (!ReferenceEquals(desk.OnAir, p.Slate)) p.Air = desk.OnAir;
            if (desk.HoldWhy != PanicWhy) p.Hold = desk.HoldNow();
            if (!PanicMuted(p)) p.MuteAll = voice.MuteAll;
            if (!desk.Alerts.Settings.Paused) p.AlertsPaused = false;
        }
        else p = new PanicState { Air = desk.OnAir, MuteAll = voice.MuteAll, Hold = desk.HoldNow(), AlertsPaused = desk.Alerts.Settings.Paused };
        desk.SetHold(true, null, PanicWhy);
        p.Slate = desk.ShowSlate("deck", "fade", force: true);      // over a sponsor break too: safety first
        desk.Graphics.Clear();
        desk.HidePlayerCard();
        desk.Alerts.SetPaused(true);
        p.VoiceFailed = false;
        voice.MuteAll = true;
        p.MuteMark = voice.MuteChanges;
        _panic = p;
        try { await obs.VoiceChangedAsync().ConfigureAwait(false); }
        catch (Exception e)
        {
            p.VoiceFailed = true;
            Log.Warn("Panic: be right back, switching held, but OBS didn't mute the lobby voice: " + e.Message);
            return (500, $"Panic: be right back and switching held, but the lobby voice didn't mute ({e.Message}). Mute it in OBS, or press Panic again.");
        }
        Log.Warn("Panic: be right back, lobby voice muted, switching held.");
        return (200, "Panic: be right back, lobby voice muted, switching held. Undo puts it back.");
    }

    /// <summary>
    /// After Panic: what of it is still there put back as it was (the voice, the alerts, the hold with its
    /// reason and time limit, what was on); what the caster set since stays. Null when there's no panic to
    /// undo, so Undo goes on to undo the last switch instead.
    /// </summary>
    private async Task<Said?> UndoPanicAsync(CasterDesk desk)
    {
        if (_panic is not { } p) return null;
        _panic = null;
        if (!PanicLeft(desk, p)) return null;
        bool onSlate = ReferenceEquals(desk.OnAir, p.Slate), back = PanicUndoSwitches(desk, p);
        string? voice = null;
        if (_obs is { } obs && PanicMuted(p))
        {
            obs.Settings.Voice.MuteAll = p.MuteAll;
            try { await obs.VoiceChangedAsync().ConfigureAwait(false); }
            catch (Exception e) { voice = e.Message; }
        }
        if (desk.Alerts.Settings.Paused) desk.Alerts.SetPaused(p.AlertsPaused);
        if (desk.HoldWhy == PanicWhy) desk.RestoreHold(p.Hold);
        // Left by hand for a lobby (or a BRB of the caster's own): that stays on.
        if (back) desk.Restore(p.Air, "deck");
        // Undo after this doesn't go back to the panic's be-right-back screen (a switch of the caster's since stays undoable).
        desk.ForgetBack(back ? null : p.Slate);
        Log.Info("Panic undone." + (voice != null ? " OBS didn't set the lobby voice: " + voice : ""));
        string said = (!onSlate ? "Panic undone: voice, alerts and the hold as they were (what's on stays)."
            : !back ? "Panic undone: voice and alerts back (still on the be-right-back screen)." : "Panic undone: back to what was on.")
            + (desk.Held ? " Switching stays held." : "") + (back && !ObsLive ? ObsDidnt : "");
        return voice == null ? (200, said) : (500, $"{said} But OBS didn't set the lobby voice ({voice}): check it in OBS.");
    }

    // ---- The Stream Deck -----------------------------------------------------------------------------

    private readonly object _pressLock = new();
    private (string Press, DateTime At) _lastPress = ("", default);
    /// <summary>The same press again within this long counts once (a key bounced, or pressed twice by mistake).</summary>
    internal static TimeSpan DeckRepeat { get; set; } = TimeSpan.FromMilliseconds(300);

    private static Reply DeckReply(Said r) => Json(r.Status, new { ok = Done(r.Status), message = r.Message });

    /// <summary>
    /// A Stream Deck link: /deck/&lt;action&gt;[/&lt;what&gt;…]?key=…. Only /deck/hello answers without the key:
    /// the plugin asks it on 8768–8771 to find which port is Red Alert before it sends the key there.
    /// </summary>
    private async Task<Reply> Deck(string route, string query)
    {
        var parts = route.Substring("/deck/".Length).Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        string action = parts.FirstOrDefault()?.ToLowerInvariant() ?? "";
        if (action == "hello" && parts.Length == 1) return DeckReply((200, $"Red Alert {_env.Version} on port {Port}."));
        if (HttpRequest.Query(query, "key") != DeckKey()) return DeckReply((401, "Wrong key: copy the link again from Red Alert (Settings → Stream Deck)."));
        if (_desk is not { } desk) return DeckReply((423, "Red Alert is locked: open it and type the administration code."));
        if (action == "state") return await DeckStateAsync(query).ConfigureAwait(false);
        if (action == "img") return DeckImage(desk, parts.Skip(1).ToArray());
        // A value from the link: "" when it's empty, null when it isn't there.
        string? Q(string name) => query.Split('&').Any(p => p.Split('=')[0] == name) ? HttpRequest.Query(query, name) : null;
        string press = string.Join("/", parts).ToLowerInvariant() + "?" + string.Join("&", new[] { "t", "as", "arm", "to" }.Select(Q));
        var now = DateTime.UtcNow;
        lock (_pressLock)
        {
            if (_lastPress.Press == press && now - _lastPress.At < DeckRepeat) return DeckReply((200, "ignored repeat"));
            _lastPress = (press, now);
        }
        try { return DeckReply(await DeckActionAsync(parts, Q, requireObs: true).ConfigureAwait(false)); }
        finally { DeckPoke(); }
    }

    /// <summary>
    /// One Stream Deck (or desk) action. <paramref name="q"/> gives a value from the link's query (null: not
    /// there). <paramref name="requireObs"/>: see <see cref="NoObsFor"/>; panic and replays need OBS either way.
    /// </summary>
    private async Task<Said> DeckActionAsync(string[] parts, Func<string, string?> q, bool requireObs)
    {
        if (_desk is not { } desk || _obs is not { } obs || _broadcast is not { } broadcast || _replays is not { } replays) return DeckLocked;
        bool noObs = NoObsFor(requireObs);
        string P(int i) => parts.ElementAtOrDefault(i)?.ToLowerInvariant() ?? "";
        string action = P(0), what = P(1), how = P(2);
        string? t = Transition(q("t"));
        // The desk's own answers name the players; the Stream Deck's (it keeps them in its log) only when asked.
        bool named = !requireObs || q("imp") == "1";
        var online = desk.Board.Ranking().Where(r => r.Online).Select(r => r.Lobby).OrderBy(l => desk.NumberOf(l)).ToList();
        // A lobby by its number or its label (online ones).
        string? Lobby(string which) => int.TryParse(which, out var n) ? desk.LobbyNumbered(n, online) : online.FirstOrDefault(l => l.Same(which));
        // A switch: refused without OBS (nothing moves), else done, and said.
        Said Put(Action go, string said)
        {
            if (noObs) return (503, NoObs);
            go();
            return Switched(desk, said);
        }
        switch (action)
        {
            // Where the action was is now Best replay: the old links keep working and do the same.
            case "action":
            case "lobby" when what == "action":
                return BestReplayToPreview(named);
            case "lobby":
            {
                if (online.Count == 0) return (404, "No live lobbies.");
                int at = online.FindIndex(l => l.Same(FirstLobby(desk.OnAir)));
                string? pick = what switch
                {
                    "next" => online[(at + 1) % online.Count],
                    "prev" => online[at < 0 ? 0 : (at + online.Count - 1) % online.Count],
                    _ => Lobby(what),
                };
                return pick == null ? (404, $"No lobby {what}.") : Put(() => desk.Show(pick, by: "deck", transition: t), $"{pick} is on stream.");
            }
            case "pvw":
            {
                if (what == "clear") { desk.PreviewClear(); return (200, "Preview cleared."); }
                if (what is not ("lobby" or "add")) return (404, "Unknown Preview action.");
                if (Lobby(how) is not { } lobby) return (404, $"No lobby {how}.");
                var pv = what == "add" ? desk.PreviewAdd(lobby) : desk.PreviewOnly(lobby);
                return (200, pv.Slots.Count == 0 ? "Preview cleared." : $"Preview: {Names(pv.Slots)} ({LayoutName(pv.Layout)}).");
            }
            case "take":
            {
                if (desk.Preview is { Replay: not null } stagedReplay) return await TakeReplayAsync(desk, stagedReplay).ConfigureAwait(false);
                if (desk.Preview.Slots.Count == 0) return (409, "Nothing in Preview: pick a lobby first.");
                string? asLayout = CasterDesk.NormLayout(q("as"));
                if (q("as") is { Length: > 0 } && asLayout == null) return (404, "Unknown layout.");
                if (noObs) return (503, NoObs);
                return desk.Take(asLayout, t) is { } air ? Switched(desk, $"On stream ({LayoutName(air.Layout)}): {Names(air.Slots)}.") : (409, "Nothing in Preview.");
            }
            case "layout":
            {
                if (CasterDesk.NormLayout(what) is not { } layout) return (404, "Unknown layout.");
                var pv = desk.PreviewLayout(layout);
                if (pv.Slots.Count == 0) return (409, "Nothing to put in that layout: pick lobbies first.");
                return (200, $"Preview: {LayoutName(pv.Layout)} with {Names(pv.Slots)}. Take puts it on.");
            }
            case "quad": return Put(() => desk.Show("", "4up", by: "deck", transition: t), "Quad on stream.");
            case "grid": return Put(() => desk.Show("", "grid", by: "deck", transition: t), "Grid on stream.");
            case "cam":
            {
                bool arm = q("arm") is "1" or "true";
                // ?to=pvw: the camera into Preview (who it follows set now), Take puts it on.
                bool pvw = !arm && q("to") == "pvw";
                if (parts.Length <= 2)
                    return what switch
                    {
                        "on" or "off" => (200, CamAll(desk, what == "on")),
                        "cut" => CamPress(null, "keep", arm: false, t, requireObs),
                        _ => CamPress(null, what, arm, t, requireObs, pvw),            // cam/{who}: the lobby on stream
                    };
                string? lobby = what switch
                {
                    "pgm" => CurrentLobby(desk),
                    "pvw" => desk.Preview.Slots.FirstOrDefault(),
                    _ => Lobby(what),
                };
                return lobby == null ? (404, what == "pvw" ? "Nothing in Preview." : $"No lobby {what}.") : CamPress(lobby, how, arm, t, requireObs, pvw);
            }
            case "wide":
            {
                // Back to the whole map(s) of the lobbies whose cameras are up, else of the lobby on stream.
                var lobbies = (desk.OnAir.IsCam ? desk.OnAir.Slots : new List<string?> { FirstLobby(desk.OnAir) ?? online.FirstOrDefault() }).OfType<string>().ToList();
                if (lobbies.Count == 0) return (404, "No live lobbies.");
                return Put(() => desk.ShowPicked(lobbies, "deck", null, t), $"{Names(lobbies)}: the whole map.");
            }
            case "replay": return what == "best" ? BestReplayToPreview(named) : await DeckReplayAsync(desk, obs, replays, what).ConfigureAwait(false);
            case "break":
                if (noObs) return (503, NoObs);
                // A sponsor break isn't interrupted by another whole-screen break: End break first.
                if (what is "brb" or "intermission" or "soon" && desk.BreakRefusal() is { } inBreak) return (409, inBreak);
                switch (what)
                {
                    case "brb": desk.ShowSlate("deck", t); return Switched(desk, "On stream: Be right back.");
                    case "intermission": desk.ShowIntermission("deck", t); return Switched(desk, "On stream: Intermission.");
                    case "soon":
                    {
                        // Its countdown and line set from the link if it says (in=10, at=19:30, text=…).
                        var (ok, said) = desk.SetSoon(q("in"), q("at"), q("text"));
                        if (!ok) return (400, said);
                        desk.ShowStartingSoon("deck", t);
                        return Switched(desk, "On stream: Starting soon" + (desk.SoonLeft() is { } left && left > 0 ? $" ({FormatLeft(left)} to go)." : "."));
                    }
                    case "sponsor": return SponsorBreak(desk);
                    case "off": return desk.EndBreak("deck", t) is { } back ? Switched(desk, $"Back to {Names(back.Slots)}.") : (409, "No break is on.");
                    default: return (404, "Unknown break.");
                }
            case "soon":
            {
                if (what is not ("set" or "")) return (404, "Starting soon: soon/set with in=, at= or text=.");
                var (ok, said) = desk.SetSoon(q("in"), q("at"), q("text"));
                return (ok ? 200 : 400, said);
            }
            case "panic":
                if (what == "undo")
                {
                    // That panic's undo only, never the last switch: the key's state may be a moment behind.
                    if (noObs && _panic is { } on && PanicUndoSwitches(desk, on)) return (503, NoObs);
                    return await UndoPanicAsync(desk).ConfigureAwait(false) ?? (409, "No panic to undo.");
                }
                if (what.Length > 0) return (404, "Panic: panic, or panic/undo.");
                return ObsLive ? await PanicAsync(desk, obs).ConfigureAwait(false) : (503, NoObs);
            case "hold":
            {
                if (what is not ("on" or "off" or "toggle" or "")) return (404, "Hold: on, off or toggle.");
                bool on = OnOff(what, desk.Held);
                desk.SetHold(on, null, on ? "Held from the Stream Deck" : null);
                return (200, on ? "Switching held: nothing switches by itself until you release it." : "Hold released: automatic switching is back.");
            }
            case "auto":
                if (how is not ("on" or "off" or "toggle" or "")) return (404, "Auto: on, off or toggle.");
                switch (what)
                {
                    case "grid": desk.AutoGrid = OnOff(how, desk.AutoGrid); return (200, desk.AutoGrid ? "Auto grid on." : "Auto grid off.");
                    // Auto intermission is gone: an old key or link says so (nothing changes).
                    case "intermission": return (410, AutoRemoved);
                    case "switch": return (200, desk.SetAutoSwitch(OnOff(how, desk.HealthConfig.AutoSwitch)));
                    default: return (404, "Auto: grid or switch.");
                }
            case "undo":
            {
                // A panic whose undo would switch waits for OBS too, like every other switch from the Stream Deck.
                if (noObs && _panic is { } p && PanicUndoSwitches(desk, p)) return (503, NoObs);
                if (await UndoPanicAsync(desk).ConfigureAwait(false) is { } undone) return undone;
                if (noObs) return (503, NoObs);
                if (UndoAutoSwitch(desk) is { } auto) return Switched(desk, auto);
                if (desk.BackRefused() is { } refused) return (409, refused);
                return desk.Back() is { } back ? Switched(desk, $"Back to {LayoutName(back.Layout)}: {Names(back.Slots)}.") : (409, "Nothing to undo.");
            }
            case "gfx":
                switch (what)
                {
                    case "standings":
                    {
                        bool on = OnOff(how, Showing("standings"));
                        broadcast.Settings.Set("standings", on);
                        return (200, on ? "Standings on stream." : "Standings off stream.");
                    }
                    case "alerts":
                    {
                        bool on = OnOff(how, !desk.Alerts.Settings.Paused);
                        desk.Alerts.SetPaused(!on);
                        return (200, on ? "Off-screen alerts back on." : "Off-screen alerts paused.");
                    }
                    case "skip": desk.Graphics.Skip(); return (200, "Skipped: the next graphic comes up.");
                    case "clear":
                        // The queue emptied, and the standings taken off with it.
                        desk.Graphics.Clear();
                        if (Showing("standings")) broadcast.Settings.Set("standings", false);
                        return (200, "Graphics queue cleared.");
                    case "card": return desk.TopCardPlayer() is { } top ? (200, PlayerCard(desk, broadcast, top.Key, top.Lobby)) : (409, "No notification with a player.");
                    default: return (404, "Graphics: standings, alerts, skip, clear or card.");
                }
            case "prompt":
                if (what is not ("show" or "skip" or "save")) return (404, "Prompt: show, skip or save.");
                return Prompts(desk) is { Count: > 0 } prompts ? (200, desk.AnswerPrompt(prompts[0].Str("id") ?? "", what)) : (409, "No after-game table is waiting.");
            case "voice":
            {
                var v = obs.Settings.Voice;
                string said;
                switch (what)
                {
                    case "mute":
                        v.MuteAll = OnOff(how, v.MuteAll);
                        said = v.MuteAll ? "Every lobby voice muted." : "Lobby voice back on: it follows the picture.";
                        break;
                    case "listen":
                        if ((how is "off" or "" ? "" : Lobby(how)) is not { } lobby) return (404, $"No lobby {how}.");
                        said = Listen(v, lobby);
                        break;
                    case "cue":
                        v.HearPreview = OnOff(how, v.HearPreview);
                        said = v.HearPreview ? "Hear Preview on: the lobby in Preview plays in your headphones." : "Hear Preview off.";
                        break;
                    default: return (404, "Voice: mute, listen or cue.");
                }
                await obs.VoiceChangedAsync().ConfigureAwait(false);
                return (200, said);
            }
            case "suggest": return DeckSuggest(desk, what);
            case "mute":
                MuteHotkeyPressed();
                return (200, "Lobby voice mute switched.");
            case "spec":
            {
                if (what is not ("lit" or "vision" or "eye")) return (404, "Host view: lit, vision or eye.");
                if (CurrentLobby(desk) is not { } lobby) return (404, "No lobby on stream.");
                SpecOut(lobby, "spec " + what);
                return CommandsPaused(lobby) ? (202, $"{lobby}: {what} (queued: Red Alert's window is paused).") : (200, $"{lobby}: host view {what}.");
            }
            default:
                return (404, "Unknown Stream Deck action.");
        }
    }

    /// <summary>The replay's own controls, as the replays know them (a link's in any case).</summary>
    private static readonly string[] ReplayControls = { "toggle", "back", "forward", "frameBack", "frameForward", "restart", "zoomIn", "zoomOut", "follow", "angle", "slow" };

    private static async Task<Said> DeckReplayAsync(CasterDesk desk, ObsDirector obs, ReplayManager replays, string what)
    {
        if (!obs.Connected) return (503, "OBS isn't connected: replays play in OBS.");
        switch (what)
        {
            case "last":
            {
                if (replays.Newest() is not { } clip) return (409, "No replay is ready yet.");
                string said = await replays.PlayAsync(clip).ConfigureAwait(false);
                return (replays.Now?.Id == clip.Id ? 200 : 409, said);
            }
            case "that":
            {
                var air = desk.OnAir;
                if (air.Layout == "replay") return (409, "A replay is on: go back to live first.");
                if (desk.BreakRefusal() is { } inBreak) return (409, inBreak);
                if (FirstLobby(air) is not { } lobby) return (409, "No lobby on stream to replay.");
                var clip = replays.SaveNow(lobby);
                return (202, $"Saving the last {clip.Pre:0} seconds of {lobby}: it plays as soon as it's saved.");
            }
            case "live": return replays.Now == null ? (409, "No replay is on.") : (200, await replays.LiveAsync().ConfigureAwait(false));
        }
        if (ReplayControls.FirstOrDefault(c => c.Same(what)) is not { } control) return (404, "Unknown replay action.");
        if (replays.Now == null) return (409, "No replay is playing.");
        string? r = await replays.ControlAsync(control).ConfigureAwait(false);
        if (control == "slow") return (200, replays.Speed == 100 ? "Normal speed." : $"Slow motion: {replays.Speed}%.");
        if (control == "angle") return (r?.EndsWith(" angle.", StringComparison.Ordinal) == true ? 200 : 409, r ?? "");
        return r == null ? (200, "Done.") : (409, r);
    }

    // ---- What the desk page and the Stream Deck both do ------------------------------------------------

    private static bool OnOff(string how, bool now) => how switch { "on" => true, "off" => false, _ => !now };

    private static string? Transition(string? t) => t is "cut" or "swoosh" or "fade" ? t : null;

    /// <summary>A sponsor break now (<paramref name="name"/> null: the sponsor whose turn it is), not over another one.</summary>
    private static Said SponsorBreak(CasterDesk desk, string? name = null)
    {
        if (desk.BreakRefusal() is { } inBreak) return (409, inBreak);
        string said = desk.StartBreak(name);
        return (desk.Break != null ? 200 : 409, said);
    }

    /// <summary>What auto switch last did, undone, and what to say; null when there's nothing to undo.</summary>
    private static string? UndoAutoSwitch(CasterDesk desk)
    {
        string? lobby = desk.AutoSwitched?.Lobby;
        return desk.UndoAutoSwitch() == null ? null : $"Back to what you had. Auto switch leaves {lobby} alone until it comes back and drops again.";
    }

    private static string Listen(VoiceSettings v, string lobby)
    {
        v.Pin = lobby;
        return lobby.Length > 0 ? $"{lobby}'s voice stays up whatever is on screen." : "Lobby voice follows the picture again.";
    }

    /// <summary>A player's card on stream (player cards are switched on for it when they're off).</summary>
    private string PlayerCard(CasterDesk desk, BroadcastApp broadcast, string key, string? lobby)
    {
        if (!Showing("playerCards")) broadcast.Settings.Set("playerCards", true);
        return desk.ShowPlayerCard(key, lobby);
    }

    /// <summary>The after-game tables waiting to be asked about.</summary>
    private static List<JsonElement> Prompts(CasterDesk desk) => JsonSerializer.SerializeToElement(desk.PromptState(), JsonAs.Camel).GetProperty("prompts").EnumerateArray().ToList();

    private static string LayoutName(string layout) => layout switch
    {
        "full" => "full screen", "2up" => "2-up", "4up" => "quad", "cam" => "player cam", "cams" => "player cams",
        "slate" => "be right back", "break" => "sponsor break", "soon" => "starting soon", _ => layout,
    };

    private static string Capital(string words) => char.ToUpperInvariant(words[0]) + words.Substring(1);

    /// <summary>"4:59", "1:02:00".</summary>
    private static string FormatLeft(int seconds) => seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}" : $"{seconds / 60}:{seconds % 60:00}";

    // ---- Settings → Stream Deck ------------------------------------------------------------------------

    /// <summary>Every kind of link, by group: what it does, and its action (what's after "&amp;" goes in its query).</summary>
    private static readonly (string Group, (string Name, string Action)[] Links)[] DeckLinkList =
    {
        ("Lobbies", new[]
        {
            ("Lobby 1 full screen (2, 3… the same way)", "lobby/1"),
            ("Next lobby", "lobby/next"),
            ("Previous lobby", "lobby/prev"),
            ("Lobby 1 with a straight cut (no swoosh)", "lobby/1&t=cut"),
            ("Quad now", "quad"),
            ("Grid now", "grid"),
        }),
        ("Preview and Take", new[]
        {
            ("Lobby 1 into Preview", "pvw/lobby/1"),
            ("Add lobby 2 to Preview (again: take it out)", "pvw/add/2"),
            ("Clear Preview", "pvw/clear"),
            ("Take: Preview on stream", "take"),
            ("Preview as a quad (full, 2up, quad, grid, cams the same way)", "layout/quad"),
        }),
        ("Player camera", new[]
        {
            ("Player camera (picks who to follow)", "cam"),
            ("Next player", "cam/next"),
            ("Previous player", "cam/prev"),
            ("A colour's player (red, blue, … in the link)", "cam/red"),
            ("Lobby 1's camera on player slot 1 (slot1…slot15, pgm or pvw for the lobby)", "cam/1/slot1"),
            ("Lobby 1's camera follows slot 1, no cut", "cam/1/slot1&arm=1"),
            ("Lobby 1's camera on slot 1 into Preview (Take puts it on)", "cam/1/slot1&to=pvw"),
            ("Cut to the camera of the lobby on stream", "cam/cut"),
            ("Back to the whole map", "wide"),
            ("Player cameras on for every lobby (off the same way)", "cam/on"),
        }),
        ("Preview and Take", new[] { ("The newest team suggestion into Preview (Team watch)", "suggest/next") }),
        ("Replays", new[]
        {
            ("Best replay into Preview (Take plays it)", "replay/best"),
            ("Play the newest replay", "replay/last"),
            ("Replay that: the last seconds of the lobby on stream", "replay/that"),
            ("Back to live", "replay/live"),
            ("Play / pause", "replay/toggle"),
            ("Slow motion (100%, 50%, 25%)", "replay/slow"),
        }),
        ("Breaks", new[]
        {
            ("Be right back", "break/brb"),
            ("Intermission", "break/intermission"),
            ("Starting soon (counting down 10 minutes; at=19:30 for a time, text= for a line)", "break/soon&in=10"),
            ("Starting soon's countdown and line, without switching", "soon/set&in=10"),
            ("Sponsor break", "break/sponsor"),
            ("End the break", "break/off"),
            ("Panic: fade to be right back, mute, hold", "panic"),
            ("Undo the panic only (nothing else)", "panic/undo"),
            ("Undo (the panic, an auto switch, or the last switch)", "undo"),
        }),
        ("Automation", new[]
        {
            ("Hold switching (on, off or toggle at the end)", "hold/toggle"),
            ("Auto grid", "auto/grid/toggle"),
            ("Auto switch off a lobby that drops", "auto/switch/toggle"),
        }),
        ("Graphics", new[]
        {
            ("Standings on stream", "gfx/standings/toggle"),
            ("Off-screen alerts", "gfx/alerts/toggle"),
            ("Skip the graphic on now", "gfx/skip"),
            ("Clear the graphics queue", "gfx/clear"),
            ("Card for the top notification's player", "gfx/card"),
            ("Show the after-game table", "prompt/show"),
            ("Skip the after-game table", "prompt/skip"),
        }),
        ("Sound", new[]
        {
            ("Mute all lobby voice (on/off)", "mute"),
            ("Mute all lobby voice (on, off or toggle at the end)", "voice/mute/toggle"),
            ("Keep lobby 1's voice up whatever is on screen (off: follow the picture)", "voice/listen/1"),
        }),
        ("Host view", new[] { ("Lit map on the lobby on stream (vision and eye the same way)", "spec/lit") }),
    };

    private object DeckLinks()
    {
        string key = DeckKey();
        string Url(string action)
        {
            int more = action.IndexOf('&');
            return $"http://127.0.0.1:{Port}/deck/" + (more < 0 ? $"{action}?key={key}" : $"{action.Substring(0, more)}?key={key}{action.Substring(more)}");
        }
        return new
        {
            links = DeckLinkList.SelectMany(g => g.Links.Select(l => new { group = g.Group, name = l.Name, url = Url(l.Action) })).ToList(),
            colours = Colours, key, port = Port, warning = PortWarning, state = Url("state"), numbers = NumberList(),
        };
    }

    /// <summary>Every lobby holding a number, for Settings → Stream Deck's list.</summary>
    private object NumberList() => (_desk?.Numbers() ?? new()).Select(n => new { lobby = n.Lobby, no = n.No, online = n.Online }).ToList();
}
