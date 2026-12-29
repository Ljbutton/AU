namespace TournamentTracker.App.Broadcast;

/// <summary>
/// Team watch: the Watch page for the production team (<see cref="WatchServer"/>, its pictures by
/// <see cref="WatchCapture"/>), what it shows, and the team's suggestions on the Live desk and the Stream
/// Deck. Settings → Team watch turns it on.
/// </summary>
public sealed partial class BroadcastServer
{
    private WatchServer _watch = null!;
    private WatchCapture? _capture;
    private readonly SharedAnswer _watchAnswer = new();
    private static readonly TimeSpan WatchFresh = TimeSpan.FromMilliseconds(250);

    // For tests.
    internal WatchServer Watch => _watch;
    internal WatchCapture? Capture => _capture;

    /// <summary>Made once with the app: listening only when Team watch was left on.</summary>
    private void StartWatch()
    {
        _watch = new WatchServer(_env.WatchPort, _settings.WatchCode, bind: _env.WatchBind)
        {
            State = () => _watchAnswer.GetAsync(WatchPayload, WatchFresh, 0),
            Frame = lobby => _capture?.Latest(lobby),
            Suggest = WatchSuggest,
            Log = m => Log.Info(m),
        };
        if (_settings.WatchCode != _watch.Code) { _settings.WatchCode = _watch.Code; TrySave(); }
        _capture = new WatchCapture(() => _watch.AnyoneWatching && _obs?.Connected == true, CaptureLobbies,
            (lobby, width) => _obs is { } obs ? obs.LobbyShotAsync(lobby, width) : Task.FromResult<byte[]?>(null), run: _env.WatchCapture);
        if (_settings.TeamWatch && !_watch.Start()) Log.Warn("Team watch didn't start: " + _watch.Problem);
        else if (_settings.TeamWatch) Log.Info($"Team watch is on (port {_watch.Port}).");
    }

    private IReadOnlyList<string> CaptureLobbies() => _desk is not { } desk ? Array.Empty<string>()
        : desk.Board.Ranking().Where(r => r.Online).Select(r => r.Lobby).OrderBy(l => desk.NumberOf(l)).ToList();

    // ---- What the Watch page shows ------------------------------------------------------------------

    /// <summary>What's on stream (or in Preview) in a few words: "SIM-1 (full screen)", "Intermission".</summary>
    private static string AirWords(string layout, IEnumerable<string?> slots)
    {
        if (layout is "intermission" or "slate" or "soon") return Capital(LayoutName(layout));
        string on = Names(slots), how = layout switch { "none" => "Nothing", "replay" => "a replay", _ => LayoutName(layout) };
        return on.Length == 0 ? how : $"{on} ({how})";
    }

    /// <summary>Everything the Watch page shows (the same for everyone signed in): impostors included.</summary>
    internal object WatchPayload()
    {
        if (_desk is not { } desk) return new { locked = true };
        var now = DateTime.UtcNow;
        var air = desk.OnAir;
        var pv = desk.Preview;
        bool obsOn = _obs?.Connected == true;
        var fresh = _capture?.Fresh() ?? new HashSet<string>();
        // Each lobby's own video, only without OBS and only when the caster turned it on: the link carries the
        // host's password, and signing out doesn't take it back. (The simulation's stand-in comes from here.)
        var video = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_caster is { } caster && !obsOn && _settings.WatchHostVideo)
            foreach (var (lobby, url) in SmallFeeds(caster, desk))
                video[lobby] = ObsDirector.IsStandIn(url) ? "/watch/sim?lobby=" + Uri.EscapeDataString(lobby) : url;
        var health = desk.Health.Lobbies.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new
        {
            locked = false,
            tournament = _organizer?.Tournament,
            round = desk.Tables.CurrentRound,
            sim = desk.Simulating,
            obs = obsOn,
            fps = _capture?.Fps ?? WatchCapture.MaxFps,
            program = new { layout = air.Layout, slots = air.Slots.Where(x => x != null).ToList(), label = AirWords(air.Layout, air.Slots), since = air.Since == default ? null : air.Since.ToString("o") },
            preview = new { layout = pv.Layout, slots = pv.Slots.ToList(), label = pv.Replay != null ? "Replay: " + NameTag.Plain(pv.Replay.Note) : pv.IsEmpty ? "Nothing" : AirWords(pv.Layout, pv.Slots) },
            lobbies = desk.Board.Ranking().OrderBy(r => desk.NumberOf(r.Lobby)).Take(24).Select(r =>
            {
                var lobbyLive = desk.Board.Lobby(r.Lobby);
                var st = health.Contains(r.Lobby) ? desk.Health.Status(r.Lobby) : null;
                var (camOn, following) = CasterDesk.CamOf(r.Spec);
                return new
                {
                    no = desk.NumberOf(r.Lobby),
                    lobby = r.Lobby,
                    online = r.Online,
                    phase = r.Phase,
                    map = r.Map,
                    crew = r.Crew,
                    imps = r.Imps,
                    tasks = r.TaskPct,
                    sabotage = r.Sabotage == null ? null : new { system = r.Sabotage, left = r.SabotageLeft is { } left ? Math.Round(left, 1) : (double?)null, critical = r.SabotageCritical, fixing = r.SabotageFixing },
                    health = st?.Level ?? "green",
                    problems = st?.Problems ?? new List<string>(),
                    tally = CasterDesk.Tally(r.Lobby, air, pv),
                    onAir = air.Label(r.Lobby),
                    tier = r.Tier,
                    score = r.Score,
                    // The plays behind its rating, as the desk ranks them (not plain "Playing" or "In the lobby").
                    reasons = r.Plays.Where(p => p.Rule is not ("inGame" or "lobby")).Take(3).Select(p => p.Text).ToList(),
                    players = r.People.OrderBy(p => p.Color).ThenBy(p => p.Id).Select(p => new
                    {
                        id = p.Id,
                        name = lobbyLive == null ? p.Name : desk.Board.DisplayName(lobbyLive, p.Id, p.Name),
                        color = p.Color,
                        dead = p.Dead == true,
                        imp = p.Imp == true,
                    }).ToList(),
                    events = desk.Events.Recent(r.Lobby, 8).Select(e => new { kind = e.Kind, text = e.Text, at = e.At.ToString("o"), ago = Math.Max(0, (int)(now - e.At).TotalSeconds) }).ToList(),
                    frame = fresh.Contains(r.Lobby),
                    video = video.GetValueOrDefault(r.Lobby),
                    cam = new { on = camOn && !_settings.CamOff, following },
                };
            }).ToList(),
            camsOff = _settings.CamOff,
            suggestions = desk.Suggestions.State(),
        };
    }

    /// <summary>A "Show this" from the Watch page.</summary>
    private Said WatchSuggest(Watcher who, Args a)
    {
        if (_desk is not { } desk) return DeckLocked;
        string asked = a["lobby"], reason = a["reason"].Trim().ToLowerInvariant();
        if (desk.Board.Ranking().FirstOrDefault(r => r.Lobby.Same(asked))?.Lobby is not { } lobby) return (404, $"No lobby {asked}.");
        if (reason != "cam") return Sent(desk.Suggestions.Add(who.Id, who.Name, lobby, reason, a["text"]));
        if (_settings.CamOff) return (409, "Player cameras are off in Red Alert.");
        if (a.Prop("player") is not { ValueKind: JsonValueKind.Number } player || !player.TryGetInt32(out int id)
            || desk.Board.Lobby(lobby) is not { } live || !live.People.TryGetValue(id, out var p)) return (404, "That player isn't in the lobby.");
        string name = desk.Board.DisplayName(live, p.Id, p.Name);
        if (p.Dead == true) return (409, $"{name} is dead: pick a living player.");
        return Sent(desk.Suggestions.Add(who.Id, who.Name, lobby, reason, a["text"], id, name, p.Color));

        static Said Sent((int Status, string Message, Suggestion? Made) r) => (r.Status, r.Message);
    }

    // ---- Suggestions on the Live desk and the Stream Deck ---------------------------------------------

    private Said SuggestionToPreview(CasterDesk desk, Suggestion s)
    {
        Said r = s.PlayerId is int id ? CamPress(s.Lobby, $"{id}", arm: false, transition: null, requireObs: false, preview: true)
            : (200, $"Preview: {Names(desk.PreviewOnly(s.Lobby).Slots)} ({s.Who}: {s.Label}). Take puts it on.");
        if (Done(r.Status)) desk.Suggestions.MarkPreviewed(s.Id);
        return r;
    }

    private Said SuggestionCut(CasterDesk desk, Suggestion s, string? transition)
    {
        if (s.PlayerId is int id) return CamPress(s.Lobby, $"{id}", arm: false, transition, requireObs: false);
        if (!desk.Board.Ranking().Any(r => r.Online && r.Lobby.Same(s.Lobby))) return (409, $"{s.Lobby} isn't sending its game: it can't go on stream.");
        desk.Show(s.Lobby, transition: transition);
        return Switched(desk, $"{s.Lobby} is on stream.");
    }

    private Reply SuggestionAction(CasterDesk desk, string id, string action, string? transition)
    {
        if (desk.Suggestions.Find(id) is not { } s || s.Cleared != null && action != "dismiss") return Say(false, "That suggestion has gone.");
        switch (action)
        {
            case "dismiss":
                desk.Suggestions.Dismiss(id);
                return Say(true, "Dismissed.");
            case "preview": return Say(SuggestionToPreview(desk, s));
            case "cut": return Say(SuggestionCut(desk, s, Transition(transition)));
            default: return Say(false, "Unknown suggestion action.");
        }
    }

    private Said DeckSuggest(CasterDesk desk, string what)
    {
        if (what is not ("next" or "")) return (404, "Suggest: next.");
        return desk.Suggestions.Next() is { } s ? SuggestionToPreview(desk, s) : (409, "No suggestions.");
    }

    /// <summary>For the Stream Deck's state: how many suggestions, and the one suggest/next would take.</summary>
    private static object DeckSuggestions(CasterDesk desk)
    {
        var next = desk.Suggestions.Next();
        return new { count = desk.Suggestions.Live().Count, next = next == null ? null : new { id = next.Id, lobby = next.Lobby, label = next.Label, who = next.Who, text = next.Text } };
    }

    // ---- Settings → Team watch ----------------------------------------------------------------------

    private object TeamWatchState()
    {
        var now = DateTime.UtcNow;
        var w = _watch;
        return new
        {
            on = _settings.TeamWatch,
            hostVideo = _settings.WatchHostVideo,
            listening = w.Listening,
            port = w.Port,
            problem = w.Problem,
            code = w.Code,
            urls = w.Listening ? WatchServer.LocalAddresses().Select(ip => $"http://{ip}:{w.Port}/").ToList() : new List<string>(),
            watchers = w.Watchers().Select(x => new
            {
                id = x.Id, name = x.Name, ip = x.Ip,
                seen = Math.Max(0, (int)(now - x.LastSeen).TotalSeconds),
                watching = now - x.LastWatched < WatchServer.WatchingFor,
            }).ToList(),
            pictures = new { running = _capture?.Running == true, obs = _obs?.Connected == true, fps = _capture?.Fps ?? WatchCapture.MaxFps },
        };
    }

    private Reply TeamWatchAction(Args a)
    {
        switch (a["action"])
        {
            case "on":
                // A new code each time it's turned on: whoever saw the last one (another day, a screen share) can't sign in with it.
                if (!_watch.Listening) _settings.WatchCode = _watch.NewCode();
                _settings.TeamWatch = true;
                TrySave();
                if (!_watch.Start()) return Say(false, _watch.Problem);
                Log.Info($"Team watch is on (port {_watch.Port}).");
                string where = WatchServer.LocalAddresses().FirstOrDefault() is { } ip ? $"http://{ip}:{_watch.Port}/" : $"port {_watch.Port}";
                return Say(true, $"Team watch on: your team opens {where} and types the code.");
            case "off":
                _settings.TeamWatch = false;
                TrySave();
                _watch.Stop();
                Log.Info("Team watch is off.");
                return Say(true, "Team watch off: nobody can watch, and everyone was signed out.");
            case "code":
                _settings.WatchCode = _watch.NewCode();
                TrySave();
                Log.Info("Team watch: a new code (everyone signed out).");
                return Say(true, "New code: everyone watching was signed out and types the new one.");
            case "hostvideo":
                _settings.WatchHostVideo = a["on"] == "true";
                TrySave();
                return Say(true, _settings.WatchHostVideo ? "Without OBS, the Watch page shows each host's own video." : "The Watch page shows no host video: without OBS, there's no picture.");
            case "signout":
                return _watch.SignOut(a["id"]) ? Say(true, "Signed out.") : Say(false, "They'd already gone.");
            default:
                return Say(false, "Unknown Team watch action.");
        }
    }

    /// <summary>For the support bundle (never the code).</summary>
    private string TeamWatchLine()
    {
        var w = _watch;
        if (w == null || !_settings.TeamWatch) return "Team watch: off.";
        return w.Listening ? $"Team watch: on, port {w.Port}, {w.Watchers().Count} signed in." : "Team watch: on, but not listening (" + (w.Problem ?? "unknown") + ").";
    }
}
