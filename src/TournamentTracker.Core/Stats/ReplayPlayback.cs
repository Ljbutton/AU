using System.IO.Compression;

namespace TournamentTracker.Stats;

public sealed class PlaybackPlayer
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public int Color { get; set; }
    public bool Impostor { get; set; }
    public ReplayOutfit Outfit { get; set; } = new();
}

/// <summary>Where a player is at a moment of the replay.</summary>
public struct PlaybackState
{
    public float X, Y;
    public bool Dead, InVent, Gone;
    /// <summary>Walking left (for flipping the sprite).</summary>
    public bool FacingLeft;
}

public sealed class PlaybackBody
{
    public int Player { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public double From { get; set; }
    public double Until { get; set; }
}

public sealed class PlaybackEvent
{
    public double T { get; set; }
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>
/// A replay file ready to play: positions at any moment (smoothed between frames but not
/// across teleports like meetings and vents), bodies, and events. Used by the in-game
/// replay; the web viewer does the same in JavaScript.
/// </summary>
public sealed class ReplayPlayback
{
    private const float Teleport = 2.5f;
    private readonly List<double[]> _frames;

    /// <summary>Which way each player faced last: kept while they stand still.</summary>
    private readonly bool?[] _facingLeft;

    public string Name { get; }
    public int Round { get; }
    public string Map { get; }
    public int MapId { get; }
    public IReadOnlyList<PlaybackPlayer> Players { get; }
    public IReadOnlyList<PlaybackEvent> Events { get; }
    /// <summary>Bodies on the map, each from its kill until the next meeting.</summary>
    public IReadOnlyList<PlaybackBody> Bodies { get; }
    public double Duration => _frames.Count == 0 ? 0 : _frames[_frames.Count - 1][0];

    /// <summary>What playing needs of the file <see cref="ReplayRecorder.Build"/> writes.</summary>
    private sealed class Saved
    {
        public string? Name { get; set; }
        public int Round { get; set; }
        public string? Map { get; set; }
        public int? MapId { get; set; }
        public List<PlaybackPlayer> Players { get; set; } = null!;
        public List<PlaybackEvent>? Events { get; set; }
        public List<double[]> Frames { get; set; } = null!;
    }

    private ReplayPlayback(Saved file)
    {
        Name = file.Name ?? "";
        Round = file.Round;
        Map = file.Map ?? "";
        MapId = file.MapId ?? Maps.IdOf(Map);
        foreach (var p in file.Players) p.Outfit ??= new();
        Players = file.Players;
        _facingLeft = new bool?[Players.Count];
        Events = file.Events ?? new();
        _frames = file.Frames.Where(f => f.Length >= Column(Players.Count)).ToList();
        Bodies = FindBodies();
    }

    /// <summary>Reads a replay file (gzipped or plain JSON).</summary>
    public static ReplayPlayback Load(byte[] file)
    {
        Stream json = new MemoryStream(file);
        if (file.Length > 2 && file[0] == 0x1f && file[1] == 0x8b) json = new GZipStream(json, CompressionMode.Decompress);
        using (json) return new ReplayPlayback(JsonSerializer.Deserialize<Saved>(json, JsonAs.Camel)!);
    }

    /// <summary>Where a player's x, y and state are in a frame (after its time).</summary>
    private static int Column(int player) => 1 + 3 * player;

    public PlaybackState[] At(double time)
    {
        var result = new PlaybackState[Players.Count];
        if (_frames.Count == 0) return result;
        int a = FrameAt(time), b = Math.Min(a + 1, _frames.Count - 1);
        var fa = _frames[a];
        var fb = _frames[b];
        var prev = _frames[Math.Max(0, a - 1)];
        double k = fb[0] > fa[0] ? Math.Clamp((time - fa[0]) / (fb[0] - fa[0]), 0, 1) : 0;
        for (int i = 0; i < Players.Count; i++)
        {
            int c = Column(i), s = (int)fa[c + 2];
            float x = (float)fa[c], y = (float)fa[c + 1], x2 = (float)fb[c], y2 = (float)fb[c + 1];
            bool nextSeen = ((int)fb[c + 2] & 8) == 0;
            if (nextSeen && Math.Sqrt((x2 - x) * (x2 - x) + (y2 - y) * (y2 - y)) < Teleport)
            {
                x += (float)((x2 - x) * k);
                y += (float)((y2 - y) * k);
            }
            bool moving = Math.Abs(fb[c] - fa[c]) + Math.Abs(fb[c + 1] - fa[c + 1]) > 0.01;
            bool left = !moving && _facingLeft[i] is bool still ? still : (float)(fb[c] - prev[c]) < -0.01f;
            _facingLeft[i] = left;
            result[i] = new PlaybackState { X = x, Y = y, Dead = (s & 1) != 0, InVent = (s & 2) != 0, Gone = (s & 12) != 0, FacingLeft = left };
        }
        return result;
    }

    public IEnumerable<PlaybackEvent> EventsUpTo(double time, int count) => Events.Where(e => e.T <= time).TakeLast(count);

    /// <summary>Between a meeting being called and its result.</summary>
    public bool InMeeting(double time) =>
        Events.LastOrDefault(e => e.T <= time && (e.Kind == "meeting" || e.Kind == "eject"))?.Kind == "meeting";

    private int FrameAt(double time)
    {
        int lo = 0, hi = _frames.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_frames[mid][0] <= time) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    private List<PlaybackBody> FindBodies()
    {
        var bodies = new List<PlaybackBody>();
        var meetings = Events.Where(e => e.Kind == "meeting").Select(e => e.T).ToList();
        var ejects = Events.Where(e => e.Kind == "eject").Select(e => e.T).ToList();
        for (int i = 0; i < Players.Count; i++)
        {
            int c = Column(i);
            for (int f = 1; f < _frames.Count; f++)
            {
                int was = (int)_frames[f - 1][c + 2], now = (int)_frames[f][c + 2];
                if ((was & 1) != 0 || (now & 1) == 0 || (now & 8) != 0) continue;
                double at = _frames[f][0];
                if (ejects.Any(e => Math.Abs(e - at) < 4)) break;       // ejected: no body
                bodies.Add(new PlaybackBody
                {
                    Player = i, From = at,
                    Until = meetings.Where(m => m > at).DefaultIfEmpty(double.PositiveInfinity).First(),
                    X = (float)_frames[f - 1][c], Y = (float)_frames[f - 1][c + 1],
                });
                break;
            }
        }
        return bodies;
    }
}

/// <summary>Replay files on this computer: the host's own games and any downloaded from Discord.</summary>
public static class ReplayLibrary
{
    public static List<FileInfo> Find(IEnumerable<string> folders, int max = 9)
    {
        var files = new List<FileInfo>();
        foreach (var folder in folders)
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                // Not a save's side file (…json.gz.tmp) or a kept broken copy: only whole replays.
                files.AddRange(new DirectoryInfo(folder).EnumerateFiles("tt-replay-*.json*", SearchOption.AllDirectories).Where(f => !SafeFile.IsSideFile(f.Name)));
            }
            catch (Exception) { /* a folder we can't read */ }
        }
        return files.GroupBy(f => f.Name).Select(g => g.OrderByDescending(f => f.LastWriteTimeUtc).First())
            .OrderByDescending(f => f.LastWriteTimeUtc).Take(max).ToList();
    }

    /// <summary>"LJ-3" from "tt-replay-LJ-3-20261003-192144.json.gz".</summary>
    public static string Label(FileInfo file)
    {
        string name = file.Name.Replace("tt-replay-", "").Replace(".json.gz", "").Replace(".json", "");
        var parts = name.Split('-');
        return parts.Length >= 4 ? string.Join("-", parts.Take(parts.Length - 2)) : name;
    }
}
