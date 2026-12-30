using System.IO.Compression;
using System.Text.Json.Nodes;

namespace TournamentTracker.App.Broadcast;

/// <summary>
/// Red Alert's own copy of every game's replay, built from the "replay" messages each host's
/// mod sends as the game goes. Saved as a replay file (the same as the host's) in the
/// "game-replays" folder, so a game can still be watched, and judged, when the host's PC drops out
/// before the game is posted. Kept for the last <see cref="Keep"/> games.
/// </summary>
/// <remarks>
/// Frames are kept as the text the mod sent (never parsed into objects and copied again), and a
/// game being played is written to disk away from the feed's request thread, one write at a time
/// per game, from a quick copy of its lists: building the whole file under the lock on every
/// message cost about a tenth of a second per lobby every 10 s and held up the other lobbies' feed
/// and the desk. Once a game's final copy is on disk its frames leave memory (the file is read
/// back when it's asked for), so a long event day doesn't grow to gigabytes.
/// </remarks>
public sealed class GameReplays
{
    public const int Keep = 200;
    private readonly string? _folder;
    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private readonly Dictionary<string, Game> _games = new();

    private sealed class Game
    {
        public string Id = "", Lobby = "", Name = "", Tournament = "", Map = "";
        public int MapId = -1, Round;
        public JsonNode? Players;
        public JsonNode? Geometry;
        /// <summary>Each frame as the mod sent it (JSON text, UTF-8), by its number; null once the final copy is on disk.</summary>
        public SortedDictionary<int, byte[]>? Frames = new();
        public List<byte[]>? Events = new();
        public readonly HashSet<string> EventSeen = new();
        public JsonNode? End;
        public DateTime First, Last;
        public DateTime Saved;
        public bool Sim;
        /// <summary>The time (game seconds) of the latest frame, and its number.</summary>
        public double LastTime;
        public int LastIndex = -1;
        /// <summary>One write at a time; at most one more waiting (it takes the newest frames).</summary>
        public readonly SemaphoreSlim Writing = new(1, 1);
        public int Queued;
        /// <summary>Forgotten (simulation stopped): a write under way doesn't bring its file back.</summary>
        public bool Gone;
        public bool OnDisk => Frames == null;
        /// <summary>A copy as it is now, to build the file from without the lock.</summary>
        public Game Copy() => (Game)MemberwiseClone();
    }

    public GameReplays(string? folder, Func<DateTime>? clock = null)
    {
        _folder = folder;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>How often a game still being played is written to disk.</summary>
    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(10);

    /// <summary>One "replay" message from a lobby.</summary>
    public void Add(string lobby, JsonElement msg, bool sim = false)
    {
        string id = msg.Str("id") ?? "";
        if (id.Length == 0 || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;
        var now = _clock();
        Game g;
        bool save, first;
        lock (_lock)
        {
            if (!_games.TryGetValue(id, out g!))
            {
                g = new Game { Id = id, Lobby = lobby, First = now, Last = now, Sim = sim };
                _games[id] = g;
                foreach (var old in _games.Values.OrderByDescending(x => x.Last).Skip(Keep)) _games.Remove(old.Id);
            }
            g.Last = now;
            if (g.OnDisk) return;         // the final copy is saved: a message sent again adds nothing
            g.Name = msg.Str("name") ?? g.Name;
            g.Tournament = msg.Str("tournament") ?? g.Tournament;
            g.Map = msg.Str("map") ?? g.Map;
            g.MapId = msg.Int("mapId") ?? g.MapId;
            g.Round = msg.Int("round") ?? g.Round;
            if (msg.Arr("players") is { } players) g.Players = JsonNode.Parse(players.GetRawText());
            if (msg.Obj("geometry") is { } geometry) g.Geometry = JsonNode.Parse(geometry.GetRawText());
            int i = msg.Int("from") ?? g.Frames!.Count;
            foreach (var frame in msg.Items("frames"))
            {
                g.Frames![i] = Encoding.UTF8.GetBytes(frame.GetRawText());
                if (i >= g.LastIndex) { g.LastIndex = i; g.LastTime = Time(frame); }
                i++;
            }
            // The same event sent again (after a drop) is kept once.
            foreach (var text in msg.Items("events").Select(e => e.GetRawText()).Where(g.EventSeen.Add)) g.Events!.Add(Encoding.UTF8.GetBytes(text));
            if (msg.Obj("end") is { } end) g.End = JsonNode.Parse(end.GetRawText());
            first = g.Saved == default;
            save = g.End != null || first || now - g.Saved >= SaveEvery;
            if (save) g.Saved = now;
        }
        // The game's end (and its first message, so a crash right after the start still leaves a
        // copy) is written before answering; the saves in between go to the background.
        if (save) Save(g, wait: g.End != null || first);
    }

    /// <summary>The games kept, newest first.</summary>
    public List<object> List()
    {
        var now = _clock();
        lock (_lock)
            return _games.Values.OrderByDescending(g => g.First).Select(g => (object)new
            {
                g.Id, g.Lobby, g.Name, g.Map, g.Round,
                Seconds = g.LastIndex < 0 ? 0 : Math.Round(g.LastTime, 0),
                Ended = g.End != null,
                Winner = g.End?["winner"]?.GetValue<string?>(),
                Voided = g.End?["voided"]?.GetValue<bool>() == true,
                // Still sending, or stopped part way (the host dropped out).
                Live = g.End == null && now - g.Last < TimeSpan.FromSeconds(15),
                Cut = g.End == null && now - g.Last >= TimeSpan.FromSeconds(15),
            }).ToList();
    }

    /// <summary>The replay file (gzipped, the viewer's format) for a kept game, or null.</summary>
    public byte[]? File(string id)
    {
        Game? g;
        lock (_lock) _games.TryGetValue(id, out g);
        if (g != null && Build(g) is { } built) return built;
        string? path = PathOf(id);
        if (path == null || !System.IO.File.Exists(path)) return null;
        // Not while it's being written.
        if (g != null) g.Writing.Wait();
        try { return System.IO.File.ReadAllBytes(path); }
        finally { g?.Writing.Release(); }
    }

    /// <summary>Waits for every write under way (for tests, and before Red Alert closes).</summary>
    public void Flush()
    {
        List<Game> all;
        lock (_lock) all = _games.Values.ToList();
        foreach (var g in all)
        {
            for (int i = 0; i < 100 && Volatile.Read(ref g.Queued) == 1; i++) Thread.Sleep(10);
            g.Writing.Wait();
            g.Writing.Release();
        }
    }

    /// <summary>Forgets Simulation's games (and their files).</summary>
    public void Forget(Func<string, bool> which)
    {
        List<Game> gone;
        lock (_lock)
        {
            gone = _games.Values.Where(g => g.Sim || which(g.Lobby)).ToList();
            foreach (var g in gone) { _games.Remove(g.Id); g.Gone = true; }
        }
        foreach (var g in gone)
        {
            g.Writing.Wait();
            Files.Delete(PathOf(g.Id));
            g.Writing.Release();
        }
    }

    public static string FileNameFor(string id) => $"tt-replay-{id}.json.gz";

    private string? PathOf(string id) =>
        _folder == null || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? null : Path.Combine(_folder, FileNameFor(id));

    /// <summary>Writes the game's file: now (waiting for one under way), or in the background (one more at most).</summary>
    private void Save(Game g, bool wait)
    {
        if (_folder == null || g.Sim) return;
        if (wait) { Write(g); return; }
        if (Interlocked.Exchange(ref g.Queued, 1) == 1) return;
        _ = Task.Run(() =>
        {
            Volatile.Write(ref g.Queued, 0);
            Write(g);
        });
    }

    private void Write(Game g)
    {
        g.Writing.Wait();
        try
        {
            bool final;
            lock (_lock) { if (g.Gone) return; final = g.End != null; }
            if (Build(g) is not { } bytes) return;
            // Whole or not at all, flushed to the disk (a side file first, then in the old one's place).
            SafeFile.WriteAllBytes(PathOf(g.Id)!, bytes);
            // The final copy is on disk: the frames leave memory (the file is read back when asked for).
            if (final) lock (_lock) { g.Frames = null; g.Events = null; g.EventSeen.Clear(); g.Players = null; g.Geometry = null; }
        }
        catch (Exception) { }
        finally { g.Writing.Release(); }
    }

    private static double Time(JsonElement frame) =>
        frame.ValueKind == JsonValueKind.Array && frame.GetArrayLength() > 0 && frame[0].ValueKind == JsonValueKind.Number ? frame[0].GetDouble() : 0;

    /// <summary>The replay in the viewer's format (as the host's mod writes it), gzipped; null once its frames have left memory.</summary>
    private byte[]? Build(Game game)
    {
        // Under the lock only the lists are copied (the frames themselves are never changed once in).
        byte[][] frames, events;
        Game g;
        lock (_lock)
        {
            if (game.Frames == null || game.Events == null) return null;
            frames = game.Frames.Values.ToArray();
            events = game.Events.ToArray();
            g = game.Copy();
        }
        var end = g.End;
        bool cut = end == null;
        var points = new Dictionary<int, double>();
        if (end?["points"] is JsonArray pts)
            foreach (var p in pts) if (p?["id"] != null) points[p["id"]!.GetValue<int>()] = p["points"]?.GetValue<double>() ?? 0;
        using var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new Utf8JsonWriter(gz))
        {
            void Node(string prop, JsonNode? node) { w.WritePropertyName(prop); if (node == null) w.WriteNullValue(); else node.WriteTo(w); }
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("id", g.Id);
            w.WriteString("name", g.Name);
            w.WriteString("tournament", g.Tournament);
            w.WriteNumber("round", g.Round);
            w.WriteString("map", g.Map);
            w.WriteNumber("mapId", g.MapId);
            Node("winner", end?["winner"]);
            Node("endReason", cut ? "Interrupted" : end!["endReason"]);
            Node("voided", end?["voided"] ?? false);
            w.WriteStartArray("players");
            foreach (var p in g.Players as JsonArray ?? new())
            {
                if (p == null) continue;
                var copy = p.DeepClone().AsObject();
                copy["points"] = points.GetValueOrDefault(copy["id"]?.GetValue<int>() ?? 0);
                copy.WriteTo(w);
            }
            w.WriteEndArray();
            Node("geometry", g.Geometry);
            w.WriteStartArray("events");
            foreach (var e in events) w.WriteRawValue(e, skipInputValidation: true);
            if (cut && frames.Length > 0)
                new JsonObject { ["t"] = g.LastTime, ["kind"] = "note", ["text"] = "The host's game stopped sending here (Red Alert's copy ends)." }.WriteTo(w);
            w.WriteEndArray();
            // Frames in order; a gap (messages that never came) is simply skipped.
            w.WriteStartArray("frames");
            foreach (var f in frames) w.WriteRawValue(f, skipInputValidation: true);
            w.WriteEndArray();
            w.WriteString("keptBy", "Red Alert");
            w.WriteEndObject();
        }
        return output.ToArray();
    }
}
