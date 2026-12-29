using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TournamentTracker.Control;

namespace TournamentTracker.App.Broadcast;

/// <summary>
/// What the Stream Deck shows (vMix's state document, for live keys): GET /deck/state?key=…
/// answers at once without <c>since</c>, or waits up to 25 s for something newer than that
/// revision (it goes up whenever anything in the state changes). Impostors are left out unless asked for
/// with &amp;imp=1 (the players' flags, and the replays' titles: a kill card's text names the killer):
/// Stream Deck keys sit on a desk that may be filmed.
/// </summary>
public sealed partial class BroadcastServer
{
    private readonly object _deckBuild = new();     // the state being worked out, and what it was
    private readonly object _deckLock = new();      // when it was, and who's waiting for the next one
    // Starts from the time, so a Stream Deck that remembers an old number after a restart isn't fooled.
    private int _deckRev = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 100_000) * 1000;
    private string? _deckSig;
    private DateTime _deckBuiltAt;
    private (byte[] Full, byte[] Plain) _deckJson;
    private TaskCompletionSource _deckWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static TimeSpan DeckPoll { get; set; } = TimeSpan.FromSeconds(25);
    /// <summary>The state is worked out again at most this often, for everyone waiting.</summary>
    private static readonly TimeSpan DeckRebuild = TimeSpan.FromMilliseconds(200);

    /// <summary>Something changed: the Stream Deck's waiting requests look again now.</summary>
    internal void DeckPoke()
    {
        lock (_deckLock) _deckBuiltAt = default;
        DeckWake();
    }

    private void DeckWake()
    {
        TaskCompletionSource wake;
        lock (_deckLock)
        {
            wake = _deckWake;
            _deckWake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        wake.TrySetResult();
    }

    /// <summary>Said when the port isn't the usual one (saved Stream Deck links point there); null when it is.</summary>
    private string? PortWarning => _env.Port != DefaultPort || Port == DefaultPort ? null
        : $"Port {DefaultPort} was taken, so Red Alert is on {Port}: Stream Deck links copied before point at {DefaultPort}. Copy them again ("
            + (Port > DefaultPort && Port < DefaultPort + 4 ? "the Red Alert Stream Deck plugin finds it by itself)." : $"or set port {Port} in the Stream Deck plugin).");

    private object DeckPort() => new { port = Port, warning = PortWarning };

    /// <summary>The state now (worked out again when older than a moment), with its revision.</summary>
    internal (int Rev, byte[] Json) DeckSnapshot(bool imp)
    {
        lock (_deckBuild)
        {
            DateTime builtAt;
            lock (_deckLock) builtAt = _deckBuiltAt;
            if (DateTime.UtcNow - builtAt > DeckRebuild)
            {
                var state = JsonSerializer.SerializeToNode(DeckStateObject(), JsonAs.Camel)!.AsObject();
                string withImp = state.ToJsonString();
                bool changed = withImp != _deckSig;
                if (changed) { _deckRev++; _deckSig = withImp; }
                // The same without anyone's impostor flag, and the replays by their lobby and kind of play
                // (a title is its card's text: "Jake killed Sam in Electrical" names the impostor).
                foreach (var l in state["lobbies"]!.AsArray())
                    foreach (var p in l!["players"]!.AsArray()) p!.AsObject().Remove("imp");
                foreach (var clip in new[] { state["replay"]!["last"], state["replay"]!["best"], state["preview"]!["replay"] })
                    if (clip != null) clip["title"] = clip["label"]!.GetValue<string>();
                // A team suggestion's own words could name an impostor: only its lobby and reason.
                state["suggestions"]!["next"]?.AsObject().Remove("text");
                _deckJson = (WithRev(withImp), WithRev(state.ToJsonString()));
                lock (_deckLock) _deckBuiltAt = DateTime.UtcNow;
                if (changed) DeckWake();
            }
            return (_deckRev, imp ? _deckJson.Full : _deckJson.Plain);
        }

        byte[] WithRev(string json) => Encoding.UTF8.GetBytes($"{{\"rev\":{_deckRev},{json.Substring(1)}");
    }

    private async Task<Reply> DeckStateAsync(string query)
    {
        bool imp = HttpRequest.Query(query, "imp") == "1";
        int? since = int.TryParse(HttpRequest.Query(query, "since"), out var s) ? s : null;
        var until = DateTime.UtcNow + DeckPoll;
        while (true)
        {
            Task wake;
            lock (_deckLock) wake = _deckWake.Task;
            var (rev, json) = DeckSnapshot(imp);
            // Any other revision is news (a restarted Red Alert counts again from another number).
            if (since == null || rev != since || DateTime.UtcNow >= until) return (200, "application/json", json);
            await Task.WhenAny(wake, Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp((until - DateTime.UtcNow).TotalMilliseconds, 1, 250)))).ConfigureAwait(false);
        }
    }

    /// <summary>The state, impostors included (<see cref="DeckSnapshot"/> takes them out).</summary>
    private object DeckStateObject()
    {
        var desk = _desk!;
        var obs = _obs!;
        var air = desk.OnAir;
        var preview = desk.Preview;
        var replays = _replays!;
        var newest = replays.Newest();
        var best = BestNow();
        var v = obs.Settings.Voice;
        bool connected = obs.Connected;
        string? problem = !connected ? obs.Problem ?? "OBS isn't connected."
            : obs.SwitchProblem ?? obs.OutputWarnings().FirstOrDefault(w => w.Level == "bad").Text ?? obs.Problem;
        return new
        {
            obs = new { connected, streaming = obs.Streaming, recording = obs.Recording, problem },
            program = new
            {
                layout = air.Layout,
                slots = air.Slots.Select(x => x ?? "").ToList(),
                confirmed = connected && air.Scene != null && obs.SwitchingTo == null,
                switching = connected ? obs.SwitchingTo : null,
            },
            preview = new
            {
                layout = preview.Layout,
                slots = preview.Slots.ToList(),
                replay = preview.Replay is { } pr ? new { id = pr.ClipId, lobby = pr.Lobby, tier = pr.Tier, title = pr.Note, label = pr.Label } : null,
            },
            voice = new { muteAll = v.MuteAll, heard = obs.LoudVoice(air), listen = v is { Pin.Length: > 0 } ? v.Pin : null, cue = v.HearPreview, cueLobby = obs.CueHeard },
            replay = new
            {
                onAir = air.Layout == "replay" || replays.Now != null,
                playing = replays.Playing,
                speed = replays.Speed,
                ready = replays.ReadyCount,
                last = newest == null ? null : new { id = newest.Id, lobby = newest.Lobby, title = NameTag.Plain(newest.Title), label = ReplayLabel(newest) },
                // What Best replay would put in Preview now.
                best = best == null ? null : new { id = best.Clip.Id, lobby = best.Clip.Lobby, tier = best.Tier, title = NameTag.Plain(best.Clip.Title), label = ReplayLabel(best.Clip) },
            },
            hold = desk.Held,
            panic = desk.PanicOn(),
            // intermission: auto intermission was removed; always false, for keys of older plugins.
            auto = new { grid = desk.AutoGrid, intermission = false, @switch = desk.HealthConfig.AutoSwitch },
            graphics = new
            {
                standings = Showing("standings"),
                alertsPaused = desk.Alerts.Settings.Paused,
                now = desk.Graphics.Current() is { } big ? NameTag.Plain(big.Title) : null,
                waiting = desk.Graphics.Waiting,
                prompts = Prompts(desk).Count,
            },
            lobbies = desk.Board.Ranking().OrderBy(r => desk.NumberOf(r.Lobby)).Select(r =>
            {
                var live = desk.Board.Lobby(r.Lobby);
                var (camOn, following) = CasterDesk.CamOf(live?.Spec);
                var armed = desk.Armed(r.Lobby);
                int slot = 0;
                return new
                {
                    no = desk.NumberOf(r.Lobby),
                    name = r.Lobby,
                    online = r.Online,
                    phase = r.Phase,
                    tier = r.Tier,
                    health = HealthOf(desk, r.Lobby),
                    tally = CasterDesk.Tally(r.Lobby, air, preview),
                    crew = r.Crew ?? 0,
                    imps = r.Imps ?? 0,
                    tasks = r.TaskPct ?? 0,
                    sabotage = r.Sabotage == null ? null : new { system = r.Sabotage, left = r.SabotageLeft is { } left ? Math.Round(left, 1) : (double?)null },
                    cam = new
                    {
                        on = camOn,
                        // The host's camera is on and its picture goes to OBS (a lobby sending its game sends it).
                        sending = camOn && !_settings.CamOff,
                        following,
                        pick = armed.Armed ? armed.Pick : desk.CamPick(r.Lobby),
                        armed = armed.Armed,
                    },
                    players = SlotPlayers(live).Select(p => new
                    {
                        slot = ++slot,
                        id = p.Id,
                        colour = Colours.ElementAtOrDefault(p.Color) ?? "",
                        color = p.Color,
                        name = live == null ? p.Name : desk.Board.DisplayName(live, p.Id, p.Name),
                        dead = p.Dead == true,
                        imp = p.Imp == true,
                    }).ToList(),
                };
            }).ToList(),
            suggestions = DeckSuggestions(desk),
            port = Port,
            portWarning = PortWarning,
        };
    }

    /// <summary>A lobby's health: "green" (also before it has sent anything), "yellow" or "red".</summary>
    private static string HealthOf(CasterDesk desk, string lobby) =>
        desk.Health.Lobbies.Contains(lobby, StringComparer.OrdinalIgnoreCase) ? desk.Health.Status(lobby).Level : "green";

    /// <summary>
    /// A replay as a key may name it without saying who did what: its lobby and the kind of play
    /// ("LJ: winning kill"). "Replay that" clips' own titles say only that already.
    /// </summary>
    internal static string ReplayLabel(Clip clip)
    {
        if (clip.Rule == "instant") return NameTag.Plain(clip.Title);
        string play = clip.Rule.Length == 0 ? "replay" : Regex.Replace(clip.Rule, "(?<=[a-z])(?=[A-Z])", " ").ToLowerInvariant();
        return clip.Lobby.Length == 0 ? play : $"{clip.Lobby}: {play}";
    }

    // ---- Key pictures ---------------------------------------------------------------------------------

    private static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    private static string Fit(string s, int max) => s.Length <= max ? s : s.Substring(0, Math.Max(1, max - 1)) + "…";
    private const string Red = "#e10600", Green = "#1fbf4a", Amber = "#ffc15a", Grey = "#3a3a42", Ink = "#f2f2f2", Dim = "#8a8a94", Dark = "#0b0b0d";

    private static Reply Svg(string body) =>
        Text(200, "image/svg+xml", $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"144\" height=\"144\" viewBox=\"0 0 144 144\"><rect width=\"144\" height=\"144\" fill=\"#0b0b0d\"/>{body}</svg>");

    /// <summary>A line of text on a key, from <paramref name="x"/> (its middle or its end with an <paramref name="anchor"/>).</summary>
    private static string Words(int x, int y, int size, string fill, string text, bool bold = false, string? anchor = null) =>
        $"<text x=\"{x}\" y=\"{y}\" font-family=\"Arial\" font-size=\"{size}\"{(bold ? " font-weight=\"700\"" : "")} fill=\"{fill}\"{(anchor != null ? $" text-anchor=\"{anchor}\"" : "")}>{text}</text>";

    private static string Centred(int y, int size, string fill, string text, bool bold = false) => Words(72, y, size, fill, text, bold, "middle");

    /// <summary>
    /// A 144×144 key picture: /deck/img/lobby/3.svg (number, name, phase, crew v impostors, red/green
    /// tally border, sabotage timer), /deck/img/cam/3/slot2.svg (the player's crewmate, name, dimmed
    /// when dead, a ring when the camera follows them, ARMED), /deck/img/toggle/mute.svg (on or off).
    /// </summary>
    private Reply DeckImage(CasterDesk desk, string[] parts)
    {
        string P(int i) => parts.ElementAtOrDefault(i) ?? "";
        string Name(int i) => (P(i).EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? P(i)[..^4] : P(i)).ToLowerInvariant();
        LobbyRank? Numbered(int no) => desk.Board.Ranking().FirstOrDefault(r => desk.NumberOf(r.Lobby) == no);
        return P(0).ToLowerInvariant() switch
        {
            "lobby" when int.TryParse(Name(1), out var no) => LobbyImage(desk, no, Numbered(no)),
            "cam" when int.TryParse(P(1), out var no) => CamImage(desk, no, Numbered(no)?.Lobby, Name(2)),
            "toggle" => ToggleImage(desk, Name(1)),
            _ => NotFound,
        };
    }

    private static Reply LobbyImage(CasterDesk desk, int no, LobbyRank? r)
    {
        if (r == null) return Svg($"<rect x=\"3\" y=\"3\" width=\"138\" height=\"138\" fill=\"none\" stroke=\"{Grey}\" stroke-width=\"6\"/>" + Centred(82, 48, Dim, $"{no}", bold: true) + Centred(120, 16, Dim, "NO LOBBY"));
        string border = CasterDesk.Tally(r.Lobby, desk.OnAir, desk.Preview) switch { "pgm" => Red, "pvw" => Green, _ => Grey };
        string phase = !r.Online ? "OFFLINE" : r.Phase switch { "ingame" => "IN GAME", "meeting" => "MEETING", "lobby" => "LOBBY", "ended" => "GAME OVER", _ => "MENU" };
        string dot = HealthOf(desk, r.Lobby) switch { "red" => Red, "yellow" => Amber, _ => Green };
        return Svg($"<rect x=\"4\" y=\"4\" width=\"136\" height=\"136\" fill=\"none\" stroke=\"{border}\" stroke-width=\"8\"/>"
            + $"<circle cx=\"124\" cy=\"20\" r=\"6\" fill=\"{dot}\"/>"
            + Words(16, 52, 44, Ink, $"{no}", bold: true)
            + Words(16, 76, 17, Ink, Esc(Fit(r.Lobby, 11)), bold: true)
            + Words(16, 98, 15, r.Phase == "meeting" ? Amber : Dim, phase)
            + (r.Phase is "ingame" or "meeting" && r.Crew.HasValue ? Words(16, 118, 15, Ink, $"{r.Crew}c v {r.Imps}i · {r.TaskPct ?? 0}%") : "")
            + (r.Sabotage == null ? "" : $"<rect x=\"8\" y=\"122\" width=\"128\" height=\"18\" fill=\"{Red}\"/>"
                + Centred(136, 13, "#fff", Esc(Fit(r.Sabotage.ToUpperInvariant(), 9)) + (r.SabotageLeft is { } left ? $" {Math.Ceiling(left):0}s" : ""), bold: true)));
    }

    private static Reply CamImage(CasterDesk desk, int no, string? lobby, string which)
    {
        var live = lobby == null ? null : desk.Board.Lobby(lobby);
        var players = SlotPlayers(live);
        int colour = Array.IndexOf(Colours, which);
        var p = which.StartsWith("slot", StringComparison.Ordinal) && int.TryParse(which.Substring(4), out var slot) ? players.ElementAtOrDefault(slot - 1)
            : colour < 0 ? null : players.FirstOrDefault(x => x.Color == colour);
        if (live == null || p == null) return Svg(Centred(64, 22, Dim, $"L{no}", bold: true) + Centred(96, 16, Dim, Esc(which.ToUpperInvariant())));
        var armed = desk.Armed(lobby!);
        bool onAir = desk.OnAir.IsCam && desk.OnAir.Has(lobby!), dead = p.Dead == true;
        var head = UiFiles.Bytes(Ui, $"ui/crew/{Math.Max(0, p.Color)}.png");
        return Svg($"<g opacity=\"{(dead ? "0.35" : "1")}\">"
            + (head.Length > 0 ? $"<image href=\"data:image/png;base64,{Convert.ToBase64String(head)}\" x=\"30\" y=\"14\" width=\"84\" height=\"84\"/>" : "")
            + "</g>"
            + (CasterDesk.CamOf(live.Spec).Following == p.Id ? $"<circle cx=\"72\" cy=\"56\" r=\"46\" fill=\"none\" stroke=\"{(onAir ? Red : Ink)}\" stroke-width=\"5\"/>" : "")
            + Centred(122, 18, dead ? Dim : Ink, Esc(Fit(desk.Board.DisplayName(live, p.Id, p.Name), 12)), bold: true)
            + Words(8, 20, 13, Dim, $"L{no}")
            + (dead ? Words(136, 20, 13, Dim, "DEAD", anchor: "end") : "")
            + (armed.Armed && armed.Pick == p.Id ? $"<rect x=\"22\" y=\"126\" width=\"100\" height=\"16\" fill=\"{Amber}\"/>" + Centred(139, 12, Dark, "ARMED", bold: true) : ""));
    }

    private Reply ToggleImage(CasterDesk desk, string which)
    {
        var voice = _obs!.Settings.Voice;
        (string Label, bool On) t = which switch
        {
            "mute" => ("MUTE ALL", voice.MuteAll),
            "cue" => ("HEAR PVW", voice.HearPreview),
            "hold" => ("HOLD", desk.Held),
            "autogrid" => ("AUTO GRID", desk.AutoGrid),
            "autointermission" => ("AUTO INTER", false),        // removed: always off
            "autoswitch" => ("AUTO SWITCH", desk.HealthConfig.AutoSwitch),
            "standings" => ("STANDINGS", Showing("standings")),
            "alerts" => ("ALERTS", !desk.Alerts.Settings.Paused),
            _ => ("", false),
        };
        if (t.Label.Length == 0) return NotFound;
        string fill = !t.On ? "#1a1a1f" : which == "mute" ? Red : which == "hold" ? Amber : Green;
        string ink = t.On && which == "hold" ? Dark : Ink;
        return Svg($"<rect x=\"6\" y=\"6\" width=\"132\" height=\"132\" rx=\"10\" fill=\"{fill}\"/>" + Centred(64, 18, ink, t.Label, bold: true)
            + Centred(100, 24, ink, t.On ? "ON" : "OFF", bold: true));
    }
}
