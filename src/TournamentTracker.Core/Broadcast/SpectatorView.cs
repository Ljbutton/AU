using TournamentTracker.Broadcast;
using TournamentTracker.PlayerCam;

namespace TournamentTracker;

public sealed partial class TournamentSession
{
    public SpectatorSettings Spectator { get; private set; } = new();
    /// <summary>The player camera's pictures on their way to The Button.</summary>
    public PlayerCamFeed Cam { get; } = new();
    private byte? _camOn;
    private DateTime _camSince;
    private readonly Dictionary<byte, DateTime> _lastActive = new();
    private readonly Dictionary<(string, byte, byte), DateTime> _witnessed = new();

    /// <summary>True when this game is the spectator: the host, playing as the referee ghost.</summary>
    /// <remarks>Never in safe mode: the referee slot is off then, and the host plays as an ordinary player.</remarks>
    public bool IsSpectator => ActiveRefSlotKey is { } key && Players.Any(p => p.IsHost && p.Key == key);

    /// <summary>Notes a crewmate doing something, for picking whose vision to show.</summary>
    private void Active(byte? playerId)
    {
        if (playerId is byte id) _lastActive[id] = _clock();
    }

    /// <summary>
    /// Whose vision to show: the one picked from the caster tab, else a crewmate in danger,
    /// else whoever did something most recently, else the first crewmate alive.
    /// </summary>
    public byte? FocusPlayer()
    {
        var game = Tracker.Current;
        if (game == null) return null;
        bool Alive(int id) => game.ById((byte)id) is { IsImpostor: false, DeathCause: null };
        if (Spectator.Focus is int chosen && Alive(chosen)) return (byte)chosen;
        var danger = _danger.Where(d => Alive(d.Key.Crew)).OrderByDescending(d => d.Value).Select(d => (byte?)d.Key.Crew).FirstOrDefault();
        if (danger != null) return danger;
        var recent = _lastActive.Where(a => Alive(a.Key)).OrderByDescending(a => a.Value).Select(a => (byte?)a.Key).FirstOrDefault();
        return recent ?? game.Players.Where(p => !p.IsImpostor && p.DeathCause == null).Select(p => (byte?)p.PlayerId).FirstOrDefault();
    }

    /// <summary>
    /// Who the player camera follows now (null: nobody, it's off or no game). The caster's pick
    /// while they're alive; otherwise an impostor closing in on a crewmate alone, else whoever
    /// is busy. A pick it made itself is kept at least 4 seconds, unless an impostor closes in.
    /// </summary>
    public byte? CamPlayer()
    {
        var game = Tracker.Current;
        if (!Spectator.Cam || game == null) { _camOn = null; return null; }
        bool Alive(int id) => game.ById((byte)id) is { DeathCause: null };
        var now = _clock();
        if (Spectator.CamPlayer is int chosen && game.ById((byte)chosen) is { } picked)
        {
            // The caster's pick, still followed for a few seconds after they die (to see the kill).
            // Timed from the death: timed from when the camera first went to them, a pick held
            // longer than that had no time left by the kill and the camera cut away at once.
            bool justDied = picked.DiedAtSeconds is double died && (now - game.StartedUtc).TotalSeconds - died < 4;
            if (Alive(chosen) || justDied) return Keep((byte)chosen);
        }
        var hunter = _danger.Where(d => Alive(d.Key.Imp) && Alive(d.Key.Crew)).OrderByDescending(d => d.Value).Select(d => (byte?)d.Key.Imp).FirstOrDefault();
        if (hunter != null) return Keep(hunter.Value);
        if (_camOn is byte current && Alive(current) && now - _camSince < TimeSpan.FromSeconds(4)) return current;
        return FocusPlayer() is byte busy ? Keep(busy) : null;

        byte Keep(byte id)
        {
            if (_camOn != id) { _camOn = id; _camSince = now; }
            return id;
        }
    }

    /// <summary>
    /// A crewmate had the impostor in sight at a kill or a vent: "witnessed_kill" / "witnessed_vent"
    /// for the caster. Each pair counts once every few seconds.
    /// </summary>
    public void Witnessed(string kind, byte witness, byte impostor, FeedPlace? at)
    {
        var game = Tracker.Current;
        if (game?.ById(witness) is not { IsImpostor: false } || game.ById(impostor) is not { IsImpostor: true }) return;
        var key = (kind, witness, impostor);
        var now = _clock();
        if (_witnessed.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(4)) return;
        _witnessed[key] = now;
        Active(witness);
        var data = new Dictionary<string, object?>
        {
            ["witness"] = Who(witness),
            ["impostor"] = Who(impostor),
            ["room"] = RoomName(at?.Room),
        };
        if (at != null) data["pos"] = Pos(at.X, at.Y);
        Event(kind == "vent" ? "witnessed_vent" : "witnessed_kill", data);
    }

    /// <summary>spec lit|report|eye on|off · spec vision off|focus|rings · spec focus auto|&lt;player id&gt; · spec dim 0.22 · spec cam on|off|auto|&lt;player id&gt; · spec audio cam|wide</summary>
    /// <remarks>
    /// These are the caster's switches (Red Alert, through the host's Button), so their answers go
    /// to the log only, never the host's chat: the referee's screen is on stream, and its mini chat
    /// showed "[Tracker] Spectator view: …" every time the caster changed the camera.
    /// </remarks>
    private void SpectatorCommand(string[] args)
    {
        string what = Arg(args), value = Arg(args, 1);
        var s = Spectator;
        bool On(bool current) => value == "on" || value != "off" && !current;
        void Say(string text) { if (_answeringApp) Log(text); else Reply(text, false); }
        switch (what)
        {
            case "lit": s.Lit = On(s.Lit); break;
            case "report": s.Report = On(s.Report); break;
            case "eye": s.Eye = On(s.Eye); break;
            case "vision":
                s.Vision = value is "off" or "focus" or "rings" ? value : s.Vision == "off" ? "focus" : s.Vision == "focus" ? "rings" : "off";
                break;
            case "focus":
                s.Focus = int.TryParse(value, out int id) ? id : null;
                break;
            case "cam":
                if (value is "on" or "off") s.Cam = value == "on";
                else if (value == "auto") { s.Cam = true; s.CamPlayer = null; }
                else if (int.TryParse(value, out int follow) && follow is >= 0 and < 256) { s.Cam = true; s.CamPlayer = follow; }
                else s.Cam = !s.Cam;
                RefreshStatus();
                break;
            case "audio":
                s.CamAudio = value == "cam";
                break;
            case "dim":
                if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float dim)) s.Dim = Math.Clamp(dim, 0, 0.8f);
                break;
            default:
                Say("Spectator view: spec lit|report|eye on|off, spec vision off|focus|rings, spec focus auto|<player>, spec cam on|off|auto|<player>, spec audio cam|wide.");
                return;
        }
        // The game sound follows the stream and isn't saved: nothing to write (Red Alert sends it at every switch).
        if (what != "audio") SaveState();
        Say($"Spectator view: map {(s.Lit ? "lit" : "normal")}, vision {s.Vision}{(s.Focus.HasValue ? $" (on player {s.Focus})" : "")}, \"!\" {(s.Report ? "on" : "off")}, eye {(s.Eye ? "on" : "off")}, player camera {(s.Cam ? s.CamPlayer.HasValue ? $"on player {s.CamPlayer}" : "on (picks by itself)" : "off")}.");
    }

    /// <summary>The spectator view's state, for the caster's snapshot.</summary>
    private object SpectatorForFeed() => new
    {
        lit = Spectator.Lit, vision = Spectator.Vision, report = Spectator.Report, eye = Spectator.Eye,
        focus = Spectator.Focus, focusing = FocusPlayer(), on = IsSpectator,
        cam = Spectator.Cam, camPick = Spectator.CamPlayer, camOn = CamPlayer(), audio = Spectator.CamAudio ? "cam" : "wide",
    };
}
