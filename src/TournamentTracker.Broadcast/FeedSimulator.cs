using TournamentTracker.Stats;

namespace TournamentTracker.App.Broadcast;

/// <summary>
/// Simulation mode: fake lobbies playing fake games, sending exactly what a host's mod sends
/// (events and a snapshot a second), so the caster tab, the ranking and OBS switching can be
/// tried without real games. Same seed, same games.
/// </summary>
public sealed class FeedSimulator
{
    private static readonly string[] Names = { "Soggy", "Mal", "Kai", "Ana", "Fred", "Zed", "Bo", "Cy", "Di", "Millie", "Rex", "Ivy" };
    // The simulated tournament's players: matched by Discord for most, by friend code for some, one left unmatched.
    private static readonly string[] RealNames = { "Jake Rivera", "Maria Lopez", "Sam Okafor", "Priya Shah", "Leo Brandt", "Nina Park", "Omar Haddad", "Chloe Martin", "Theo Grant", "Zoe Ito", "Ravi Kumar" };
    private static string? DiscordOf(int i) => i % 4 == 3 ? null : (900000000000000000L + i).ToString();
    private static string FriendCode(int i) => $"simfox{i}#{1000 + i}";

    /// <summary>Roster entries for the simulated players (simulation mode adds them to the roster, not to the file).</summary>
    public static List<RosterEntry> SimRoster() => RealNames.Select((name, i) => new RosterEntry
    {
        Name = name,
        DiscordId = DiscordOf(i),
        FriendCodes = new() { FriendCode(i) },
        InGameNames = new() { Names[i] },
        Pronunciation = i == 0 ? "JAKE rih-VAIR-uh" : null,
    }).ToList();

    private static readonly Dictionary<string, string[]> Rooms = new()
    {
        ["The Skeld"] = new[] { "Cafeteria", "Weapons", "O2", "Navigation", "Shields", "Communications", "Storage", "Admin", "Electrical", "Lower Engine", "Upper Engine", "Security", "Reactor", "MedBay" },
        ["Polus"] = new[] { "Office", "Laboratory", "Specimen Room", "Admin", "Communications", "Weapons", "O2", "Electrical", "Security", "Storage", "Dropship", "Boiler Room" },
        ["MIRA HQ"] = new[] { "Launchpad", "Reactor", "Laboratory", "Locker Room", "Communications", "MedBay", "Office", "Admin", "Greenhouse", "Balcony", "Cafeteria", "Storage" },
    };

    private readonly List<SimLobby> _lobbies;
    private static readonly ScoringRules Rules = new();
    private readonly List<GameRecord> _games = new();

    /// <summary>The simulated tournament's finished games, scored with the tournament's point sheet.</summary>
    public List<GameRecord> Games { get { lock (_games) return _games.ToList(); } }

    public FeedSimulator(DateTime start, int lobbies = 4, int seed = 7) =>
        _lobbies = Enumerable.Range(0, Math.Min(lobbies, 6))
            .Select(i => new SimLobby(Prefix + (i + 1), new Random(seed * 31 + i), start, i, g => { lock (_games) _games.Add(g); })).ToList();

    /// <summary>Fake lobbies are called SIM-1, SIM-2…: never mistaken for a real one, and all removed when simulation stops.</summary>
    public const string Prefix = "SIM-";
    public static bool IsSim(string? lobby) => lobby != null && lobby.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    private SimLobby? Find(string lobby) => _lobbies.FirstOrDefault(x => x.Label.Same(lobby));

    /// <summary>
    /// The test buttons: "video", "audio" or "data" drops, "all" drops, "lag" (data arrives late),
    /// "crash" (the referee's game dies mid-game and comes back in the lobby), "reconnect" (all fixed).
    /// While data is down, the referee's page holds the lobby's messages and sends them on reconnect.
    /// </summary>
    public bool Fail(string lobby, string what, DateTime now)
    {
        if (Find(lobby) is not { } l) return false;
        switch (what)
        {
            case "video": l.VideoLost = true; break;
            case "audio": l.AudioLost = true; break;
            case "data": l.DataLost = true; break;
            case "all": l.VideoLost = l.AudioLost = l.DataLost = true; break;
            case "lag": l.LagMs = l.LagMs > 0 ? 0 : 4000; break;
            case "crash": l.Crashed = true; break;
            case "reconnect": l.Reconnect(now); break;
            default: return false;
        }
        return true;
    }

    /// <summary>What's switched off for a lobby (for the buttons).</summary>
    public object? Failures(string lobby) =>
        Find(lobby) is { } l ? new { video = l.VideoLost, audio = l.AudioLost, data = l.DataLost, lag = l.LagMs > 0, crash = l.Crashed } : null;

    /// <summary>A "spec …" command, as a real host's mod would take it; the next snapshot shows it.</summary>
    public bool Spec(string lobby, string command)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (Find(lobby) is not { } l || parts.Length < 2 || parts[0] != "spec") return false;
        string value = parts.Length > 2 ? parts[2] : "";
        bool Switch(bool now) => value == "on" || value != "off" && !now;
        int? id = int.TryParse(value, out var n) ? n : null;
        switch (parts[1])
        {
            case "lit": l.SpecLit = Switch(l.SpecLit); break;
            case "report": l.SpecReport = Switch(l.SpecReport); break;
            case "eye": l.SpecEye = Switch(l.SpecEye); break;
            case "vision": l.SpecVision = value is "off" or "focus" or "rings" ? value : l.SpecVision switch { "off" => "focus", "focus" => "rings", _ => "off" }; break;
            case "focus": l.SpecFocus = id; break;
            case "audio": l.SpecAudio = value == "cam" ? "cam" : "wide"; break;
            case "cam":
                l.SpecCam = value != "off";
                if (value is not ("on" or "off")) l.SpecCamPick = id;
                break;
            default: return false;
        }
        return true;
    }

    /// <summary>Everything the lobbies sent up to <paramref name="now"/>, oldest first.</summary>
    public List<string> Advance(DateTime now) => _lobbies.SelectMany(l => l.Advance(now)).OrderBy(x => x.At).Select(x => x.Json).ToList();

    private sealed class SimPlayer
    {
        public byte Id;
        public string Name = "";
        public int Color;
        public bool Imp, Dead;
        public string Key = "";
        public string? Discord;
        public double X = 0.5, Y = 0.5, Vx, Vy;
        public object Who => new { id = Id, name = Name, color = Color, colorName = Colors.Name(Color), imp = Imp };
        public object Roster(bool game) => new { id = Id, name = Name, color = Color, key = Key, discord = Discord, imp = game ? Imp : (bool?)null, dead = game ? Dead : (bool?)null };
    }

    private sealed class SimLobby
    {
        private const double Dt = 0.5;
        public readonly string Label;
        // What's broken. A crashed game sends nothing more until it reconnects, back in the lobby.
        public bool VideoLost, AudioLost, DataLost, Crashed;
        public double LagMs;
        // What's on its way to the caster: late with lag, held by the referee's page (MaxValue) until the link is back.
        private readonly List<(DateTime Release, DateTime At, string Json)> _outbox = new();
        private string _src;
        private long _seq;
        public bool SpecLit = true, SpecReport = true, SpecEye = true, SpecCam = true;
        public string SpecVision = "focus", SpecAudio = "wide";
        public int? SpecFocus, SpecCamPick;
        private readonly Random _r;
        private DateTime _now, _gameStart, _phaseEnds, _nextSnap;
        private string _phase = "lobby";
        private string _map = "";
        private int _round = 1, _gameNo;
        private readonly List<SimPlayer> _players = new();
        private double _tasks;
        private string? _sab;
        /// <summary>Seconds until a critical sabotage (reactor, O2) ends the game; null for the others.</summary>
        private double? _sabLeft;
        private double _sabFix;
        /// <summary>An impostor alone with someone, until when.</summary>
        private (SimPlayer Imp, SimPlayer Crew, string Room, DateTime Ends)? _danger;
        /// <summary>The body lying about, and when it gets found.</summary>
        private (SimPlayer Victim, DateTime Found)? _body;

        private readonly Action<GameRecord> _finished;
        /// <summary>The game being played, until it ends. (A button pressed the moment a kill ends the game still brings its meeting: that one has no record.)</summary>
        private GameRecord? _rec;
        private object? _ifEnded;
        private DateTime _nextIfEnded;

        public SimLobby(string label, Random r, DateTime start, int index, Action<GameRecord> finished)
        {
            _finished = finished;
            Label = label;
            _r = r;
            _now = start;
            _nextSnap = start;
            _phaseEnds = start.AddSeconds(4 + index * 6);    // staggered, so the lobbies aren't in step
            _src = NewSrc();
        }

        private string NewSrc() => "sim" + _r.Next(100000, 999999);

        public void Reconnect(DateTime now)
        {
            if (Crashed)
            {
                // Among Us restarted: a new run of the mod, back in the lobby, and the game it was in never ended.
                Crashed = false;
                _src = NewSrc();
                _seq = 0;
                _rec = null;
                _phase = "lobby";
                _phaseEnds = In(12, 20);
                Calm();
                foreach (var p in _players) p.Dead = false;
            }
            VideoLost = AudioLost = DataLost = false;
            LagMs = 0;
            // Sent again with their own times, marked as sent again.
            for (int i = 0; i < _outbox.Count; i++)
                if (_outbox[i].Release == DateTime.MaxValue) _outbox[i] = (now, _outbox[i].At, "{\"re\":true," + _outbox[i].Json[1..]);
        }

        private double Rand(double a, double b) => a + _r.NextDouble() * (b - a);
        private DateTime In(double a, double b) => _now.AddSeconds(Rand(a, b));
        private bool Chance(double perSecond) => _r.NextDouble() < perSecond;
        private string Room() { var rooms = Rooms[_map]; return rooms[_r.Next(rooms.Length)]; }
        private List<SimPlayer> Alive(bool? imp = null) => _players.Where(p => !p.Dead && (imp == null || p.Imp == imp)).ToList();
        private SimPlayer Pick(List<SimPlayer> list) => list[_r.Next(list.Count)];
        private double Clock => (_now - _gameStart).TotalSeconds;

        /// <summary>No sabotage, danger or body to find: a meeting, or the game's end.</summary>
        private void Calm() { _sab = null; _sabLeft = null; _danger = null; _body = null; }

        public List<(DateTime At, string Json)> Advance(DateTime until)
        {
            while (_now < until)
            {
                _now = _now.AddSeconds(Dt);
                if (Crashed) continue;
                Step();
                Move();
                if (_now >= _nextSnap)
                {
                    _nextSnap = _now.AddSeconds(1);
                    Snap();
                    if (_samples.Count > 0) Emit("track", new { samples = _samples });
                    _samples.Clear();
                    VoiceOut();
                    // The referee's page says whether its screen share is sending.
                    Emit("health", new { video = VideoLost ? "lost" : "ok" });
                }
            }
            var ready = _outbox.Where(x => x.Release <= until).Select(x => (x.Release, x.Json)).ToList();
            _outbox.RemoveAll(x => x.Release <= until);
            return ready;
        }

        private void Emit(string type, object data, string? kind = null)
        {
            var msg = new Dictionary<string, object?>
            {
                [TournamentTracker.Broadcast.FeedProtocol.V] = TournamentTracker.Broadcast.FeedProtocol.Version,
                ["type"] = type,
                ["lobby"] = Label,
                ["round"] = _round,
                ["game"] = _gameNo > 0 ? $"{Label}-{_gameNo}" : null,
                ["t"] = new DateTimeOffset(_now).ToUnixTimeMilliseconds(),
                ["clock"] = _phase is "ingame" or "meeting" ? Math.Round(Clock, 1) : null,
                ["sim"] = true,
            };
            if (kind != null) msg["kind"] = kind;
            foreach (var p in JsonSerializer.SerializeToElement(data, JsonAs.Camel).EnumerateObject()) msg[p.Name] = p.Value;
            // The mod's messages are numbered (so repeats after a drop are dropped); the page's own aren't, and aren't held.
            bool queued = type is not ("voice" or "health" or "host");
            if (queued) { msg["src"] = _src; msg["seq"] = ++_seq; }
            if (queued || !DataLost) _outbox.Add((DataLost ? DateTime.MaxValue : _now.AddMilliseconds(LagMs), _now, JsonSerializer.Serialize(msg, JsonAs.Camel)));
        }

        private void Event(string kind, object data) => Emit("event", data, kind);

        // Everyone wanders around the host's screen, for replays.
        private readonly List<object> _samples = new();
        private void Move()
        {
            if (_phase != "ingame") return;
            void Wander(ref double at, ref double speed)
            {
                at += speed * Dt;
                if (at is >= 0.05 and <= 0.95) return;
                speed = -speed;
                at = Math.Clamp(at, 0.05, 0.95);
            }
            foreach (var p in Alive())
            {
                p.Vx = Math.Clamp(p.Vx + (_r.NextDouble() - 0.5) * 0.08, -0.12, 0.12);
                p.Vy = Math.Clamp(p.Vy + (_r.NextDouble() - 0.5) * 0.08, -0.12, 0.12);
                Wander(ref p.X, ref p.Vx);
                Wander(ref p.Y, ref p.Vy);
            }
            _samples.Add(new { t = new DateTimeOffset(_now).ToUnixTimeMilliseconds(), p = Alive().Select(p => new[] { p.Id, (int)(p.X * 1000), (int)(p.Y * 1000), 0 }).ToList() });
        }

        // The referee's lobby voice status: talking louder in meetings, the game quieter.
        private void VoiceOut()
        {
            double voice = AudioLost ? -60 : _phase == "meeting" ? Rand(-18, -6) : _r.NextDouble() < 0.3 ? Rand(-35, -15) : -60;
            double game = AudioLost ? -60 : _phase == "ingame" ? Rand(-30, -16) : -60;
            // Who's hosting, from the host's page: a made-up Twitch channel for each fake lobby.
            Emit("host", new { twitch = Label.Replace("-", "").ToLowerInvariant() + "_plays_au" });
            Emit("voice", new
            {
                on = true, sending = !AudioLost, problem = AudioLost ? "voice stream dropped" : null, discord = "capturing", game = "capturing",
                voiceDb = Math.Round(voice, 1), gameDb = Math.Round(game, 1), mic = false,
            });
        }

        private double? SabLeft => _sabLeft is { } left ? Math.Round(left, 1) : null;

        private void Snap()
        {
            bool game = _phase != "lobby";
            int? Count(bool? imp = null) => game ? Alive(imp).Count : null;
            int? First(bool imp) => Alive(imp).FirstOrDefault()?.Id;
            Emit("snap", new
            {
                phase = _phase,
                map = game ? _map : null,
                crewAlive = Count(false), impAlive = Count(true), alive = Count(),
                taskPct = game ? (int)_tasks : (int?)null,
                sabotage = _sab == null ? null : new { system = _sab, critical = _sabLeft != null, timeLeft = SabLeft, fixing = _sabLeft != null ? _sabFix : (double?)null },
                danger = _danger != null,
                video = true,
                players = _players.Select(p => p.Roster(game)),
                ifEnded = IfEnded(),
                spec = new { lit = SpecLit, vision = SpecVision, report = SpecReport, eye = SpecEye, focus = SpecFocus, focusing = SpecFocus ?? First(false), on = true,
                    cam = SpecCam, camPick = SpecCamPick, audio = SpecAudio,
                    camOn = !SpecCam || !game ? null : Alive().Any(p => p.Id == SpecCamPick) ? SpecCamPick : First(true) },
            });
        }

        private void Step()
        {
            if (_phase == "ingame") Playing();
            else if (_now < _phaseEnds) return;
            else if (_phase == "lobby") StartGame();
            else if (_phase == "meeting") Vote();
            else { _phase = "lobby"; _phaseEnds = In(10, 20); }          // ended
        }

        private void StartGame()
        {
            _gameNo++;
            if (_gameNo > 3) { _gameNo = 1; _round++; }
            _map = Rooms.Keys.ElementAt(_r.Next(Rooms.Count));
            _players.Clear();
            var colours = Enumerable.Range(0, 12).OrderBy(_ => _r.Next()).Take(10).ToList();
            for (int i = 0; i < 10; i++)
            {
                // Players 0–10 of the simulated roster; the 11th spot is someone not on it.
                int who = (i + Label.Length) % 12;
                bool known = who < RealNames.Length;
                _players.Add(new SimPlayer { Id = (byte)i, Name = Names[who], Color = colours[i], Key = known ? FriendCode(who) : "stranger#9999", Discord = known ? DiscordOf(who) : null });
            }
            foreach (var i in Enumerable.Range(0, 10).OrderBy(_ => _r.Next()).Take(2)) _players[i].Imp = true;
            foreach (var p in _players) { p.X = Rand(0.1, 0.9); p.Y = Rand(0.1, 0.9); }
            _tasks = 0;
            Calm();
            SpecCamPick = null; SpecFocus = null;          // as the mod: a pick is for one game (ids are used again)
            _phase = "ingame";
            _gameStart = _now;
            _rec = new GameRecord { Id = $"{Label}-{_gameNo}-{_now:yyyyMMdd-HHmmss}", GameNumber = _gameNo, Host = Label, Round = _round, Map = _map, StartedUtc = _now, Mode = "Tournament", Tournament = "Simulated Cup" };
            foreach (var p in _players)
                _rec.Players.Add(new GamePlayer { PlayerId = p.Id, Key = p.Key, Name = p.Name, DiscordId = p.Discord, ColorId = p.Color, Role = p.Imp ? "Impostor" : "Crewmate", IsImpostor = p.Imp, TasksTotal = p.Imp ? 0 : 10 });
            Event("gameStart", new { map = _map, players = _players.Select(p => p.Who), roster = _players.Select(p => p.Roster(true)), crewAlive = 8, impAlive = 2 });
        }

        private void Playing()
        {
            _tasks = Math.Min(100, _tasks + Dt * Rand(0.25, 0.9));

            // Reactor/O2 count down; someone usually fixes it.
            if (_sab != null)
            {
                if (_sabLeft != null)
                {
                    _sabLeft -= Dt;
                    // Someone runs to the panels: one hand on, then the other.
                    if (_sabFix < 1 && Chance(0.12)) _sabFix = Math.Min(1, _sabFix + 0.5);
                    if (_sabFix >= 1) { FixSabotage(); return; }
                    if (_sabLeft <= 0) { End("Impostors", "ImpostorsBySabotage", "sabotage"); return; }
                    if (Chance(_sabLeft < 12 ? 0.05 : 0.03)) FixSabotage();
                }
                else if (Chance(0.04)) FixSabotage();
            }
            else if (Clock > 15 && Chance(0.012))
            {
                (_sab, _sabLeft) = _r.Next(4) switch { 0 => ("Reactor", (double?)30), 1 => ("O2", 30), 2 => ("Lights", null), _ => ("Comms", null) };
                _sabFix = 0;
                Event("sabotage", new { system = _sab, state = "start", critical = _sabLeft != null, timeLeft = _sabLeft, by = Pick(Alive(true)).Who });
            }

            // Danger: an impostor alone with someone, which often ends in a kill.
            if (_danger is { } d)
            {
                if (_now >= d.Ends)
                {
                    _danger = null;
                    if (Chance(0.55) && !d.Imp.Dead && !d.Crew.Dead) Kill(d.Imp, d.Crew, d.Room);
                    else Event("danger", new { state = "end", impostor = d.Imp.Who, crewmate = d.Crew.Who });
                }
            }
            else if (Clock > 12 && _body == null && Chance(0.035))
            {
                var imp = Pick(Alive(true));
                var crew = Pick(Alive(false));
                string room = Room();
                imp.X = Math.Min(0.95, crew.X + 0.04); imp.Y = crew.Y;
                _danger = (imp, crew, room, In(2, 7));
                Event("danger", new { state = "start", impostor = imp.Who, crewmate = crew.Who, room, distance = Math.Round(Rand(0.8, 2.5), 2) });
            }

            if (Clock > 10 && Chance(0.02)) Event("vent", new { player = Pick(Alive(true)).Who, action = "enter", room = Room() });

            // A body gets found a while after a kill; sometimes someone presses the button.
            if (_body is { } body && _now >= body.Found) Meeting(body.Victim);
            else if (Clock > 40 && Chance(0.004)) Meeting(null);
            else if (_tasks >= 100) End("Crewmates", "HumansByTask", "tasks");
        }

        private void FixSabotage()
        {
            Event("sabotage", new { system = _sab, state = "fixed", critical = _sabLeft != null, timeLeft = SabLeft });
            _sab = null; _sabLeft = null;
        }

        private void Kill(SimPlayer imp, SimPlayer victim, string room)
        {
            victim.Dead = true;
            if (_rec != null)
            {
                bool first = _rec.Players.All(x => x.DeathCause != "Killed");
                var k = _rec.ById(imp.Id)!; var v = _rec.ById(victim.Id)!;
                k.Kills++; if (first) k.FirstBlood = true;
                v.DeathCause = "Killed"; v.KilledByKey = k.Key; v.DiedFirst = first; v.DiedAtSeconds = Clock;
            }
            int crew = Alive(false).Count, imps = Alive(true).Count;
            imp.X = victim.X; imp.Y = victim.Y;
            Event("kill", new
            {
                killer = imp.Who, victim = victim.Who, room, crewAlive = crew, impAlive = imps,
                winning = imps >= crew,
                pos = new { x = Math.Round(Rand(-20, 20), 2), y = Math.Round(Rand(-15, 5), 2) },
                screen = new { x = Math.Round(victim.X, 3), y = Math.Round(victim.Y, 3), onScreen = true },
            });
            if (imps >= crew) End("Impostors", "ImpostorsByKill", "kills");
            else _body = (victim, In(4, 25));
        }

        private void Meeting(SimPlayer? body)
        {
            var caller = Pick(Alive());
            Calm();
            _phase = "meeting";
            _phaseEnds = In(20, 35);
            Event("meeting", new { caller = caller.Who, body = body?.Who, emergency = body == null });
        }

        private void Vote()
        {
            double roll = _r.NextDouble();
            SimPlayer? ejected = roll < 0.35 ? Pick(Alive(true)) : roll < 0.7 ? Pick(Alive(false)) : null;
            if (ejected != null) ejected.Dead = true;
            if (ejected != null && _rec?.ById(ejected.Id) is { } e)
            {
                e.DeathCause = "Ejected";
                if (e.IsImpostor) e.ImpostorEjectOrder = 1 + _rec.Players.Count(x => x.ImpostorEjectOrder.HasValue);
                // Most of the crew voted with the room.
                foreach (var voter in _rec.Players.Where(x => x.DeathCause == null && !x.IsImpostor).Take(4))
                    if (e.IsImpostor) voter.EjectVotesOnImpostor++; else voter.EjectVotesOnCrewmate++;
            }
            int crew = Alive(false).Count, imps = Alive(true).Count;
            Event("eject", new { ejected = ejected?.Who, wasImpostor = ejected?.Imp, skipped = ejected == null, tie = false, crewAlive = crew, impAlive = imps });
            _phase = "ingame";
            if (imps == 0) End("Crewmates", "HumansByVote", "vote");
            else if (imps >= crew) End("Impostors", "ImpostorsByVote", "vote");
        }

        /// <summary>Each ending's points, as a real host's mod sends them (worked out every 5 s).</summary>
        private object? IfEnded()
        {
            if (_rec == null) return null;
            if (_now < _nextIfEnded) return _ifEnded;
            _nextIfEnded = _now.AddSeconds(5);
            SyncTasks();
            return _ifEnded = WhatIf.Points(_rec, Rules);
        }

        private void SyncTasks()
        {
            foreach (var p in _rec!.Players.Where(x => !x.IsImpostor)) p.TasksCompleted = (int)Math.Round(_tasks / 10);
        }

        private void End(string winner, string reason, string how)
        {
            if (_rec != null)
            {
                SyncTasks();
                _rec.EndedUtc = _now; _rec.EndReason = reason; _rec.Winner = winner;
                foreach (var p in _rec.Players)
                {
                    p.Survived = p.DeathCause == null;
                    p.Won = p.IsImpostor == (winner == Outcome.Impostors);
                }
                Scoring.ScoreGame(_rec, Rules);
                _finished(_rec);
                _rec = null;
            }
            _phase = "ended";
            Calm();
            _phaseEnds = _now.AddSeconds(8);
            Event("gameEnd", new
            {
                winner, reason, how, abandoned = false,
                crewAlive = Alive(false).Count, impAlive = Alive(true).Count,
                impostors = _players.Where(p => p.Imp).Select(p => p.Who),
            });
        }
    }
}
