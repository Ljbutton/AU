using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TournamentTracker.Control;

namespace TournamentTracker.App;

/// <summary>A TV (or any screen) allowed to show the board, as kept in The Button's settings: never its key, only the key's SHA-256.</summary>
public sealed class AllowedTv
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string KeyHash { get; set; } = "";
}

/// <summary>
/// The TV board's web server: The Button's only one that listens beyond this PC, and only while the TV board is
/// on (off by default). It can show the board and nothing else: no route here changes anything in the
/// tournament, and The Button's own pages and token stay on 127.0.0.1.
/// <para>
/// A screen makes its own random key and sends it with every request. A key that isn't known waits: the
/// screen and Settings show the same 4-digit number, and the host presses Allow once. Until then it gets that
/// number and nothing else.
/// </para>
/// The TV app finds this PC by asking the network (<see cref="Question"/> by UDP on <see cref="DefaultPort"/>).
/// </summary>
internal sealed class TvServer : IDisposable
{
    public const int DefaultPort = 8790;
    public const string Question = "THE-BUTTON-TV?", Reply = "THE-BUTTON-TV ";
    public const string KeyHeader = "x-tv-key";
    private const int MaxConnections = 24, MaxWaiting = 4, MaxTvs = 12, MaxName = 30, MaxBody = 1000;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    /// <summary>A screen that stopped asking this long ago no longer waits.</summary>
    private static readonly TimeSpan WaitingFor = TimeSpan.FromSeconds(30);

    private sealed record Waiting(string Id, string Name, string KeyHash, string Number, string Ip) { public DateTime Seen { get; set; } }

    private readonly object _lock = new();
    private readonly IPAddress _bind;
    private readonly int _wantPort;
    private readonly Func<DateTime> _clock;
    private readonly Func<Task<byte[]>> _board;
    private readonly List<AllowedTv> _allowed;
    private readonly Action<List<AllowedTv>> _save;
    private readonly List<Waiting> _waiting = new();
    /// <summary>Turned down with No: not asked about again until the TV board is switched off and on.</summary>
    private readonly HashSet<string> _refused = new();
    private readonly Dictionary<string, DateTime> _seen = new();
    private TcpListener? _listener;
    private UdpClient? _finder;
    private CancellationTokenSource? _cts;
    private int _open;

    /// <param name="board">What the board shows, as JSON.</param>
    /// <param name="allowed">The TVs allowed so far; <paramref name="save"/> gets the new list when that changes.</param>
    /// <param name="port">The port to listen on (else the next free one of ten); 0: any (tests).</param>
    public TvServer(Func<Task<byte[]>> board, IEnumerable<AllowedTv> allowed, Action<List<AllowedTv>> save, int port = DefaultPort, IPAddress? bind = null, Func<DateTime>? clock = null)
    {
        _board = board;
        _allowed = allowed.ToList();
        _save = save;
        _wantPort = port;
        _bind = bind ?? IPAddress.Any;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public int Port { get; private set; }
    public int FinderPort { get; private set; }
    public string? Problem { get; private set; }

    public void Start()
    {
        lock (_lock)
        {
            if (_listener != null) return;
            Problem = null;
            foreach (int port in _wantPort == 0 ? new[] { 0 } : Enumerable.Range(_wantPort, 10))
            {
                var listener = new TcpListener(_bind, port);
                try { listener.Start(); } catch (SocketException) { continue; }
                _listener = listener;
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                break;
            }
            if (_listener == null) { Problem = $"Ports {_wantPort} to {_wantPort + 9} are all taken, so the TV board can't start."; return; }
            var cts = _cts = new CancellationTokenSource();
            var tcp = _listener;
            _ = Task.Run(() => LocalServer.AcceptLoop(tcp, cts.Token, ServeAsync));
            try
            {
                var udp = _finder = new UdpClient(new IPEndPoint(_bind, _wantPort));
                FinderPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
                _ = Task.Run(() => AnswerLoop(udp, Port, cts.Token));
            }
            catch (SocketException) { Problem = "TVs can't find this PC by themselves right now (another program uses the port). The address still works."; }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _cts?.Cancel();
            try { _listener?.Stop(); } catch (Exception) { }
            _finder?.Dispose();
            _listener = null; _finder = null; _cts = null;
            Port = FinderPort = 0;
            Problem = null;
            _waiting.Clear();
            _refused.Clear();
            _seen.Clear();
        }
    }

    public void Dispose() => Stop();

    /// <summary>A TV's "who has the board?": answered with the port, to whoever asked.</summary>
    private static async Task AnswerLoop(UdpClient udp, int port, CancellationToken stop)
    {
        var question = Encoding.ASCII.GetBytes(Question);
        var answer = Encoding.ASCII.GetBytes(Reply + port);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var got = await udp.ReceiveAsync(stop).ConfigureAwait(false);
                if (got.Buffer.AsSpan().SequenceEqual(question)) await udp.SendAsync(answer, got.RemoteEndPoint, stop).ConfigureAwait(false);
            }
            // Windows reports the last answer's "nobody's there any more" on the next read: carry on.
            catch (SocketException) { }
            catch (Exception) { return; }
        }
    }

    // ---- Who may look -------------------------------------------------------------------------

    /// <summary>For Settings: the TVs allowed (and whether one is showing the board now), and those waiting.</summary>
    public (List<object> Allowed, List<object> Waiting) Tvs()
    {
        var now = _clock();
        lock (_lock)
        {
            DropGone(now);
            return (_allowed.Select(t => (object)new { t.Id, t.Name, On = _seen.TryGetValue(t.Id, out var at) && now - at < TimeSpan.FromSeconds(15) }).ToList(),
                _waiting.Select(w => (object)new { w.Id, w.Name, w.Number, w.Ip }).ToList());
        }
    }

    /// <summary>The name of the TV now allowed; null: it isn't waiting (any more), or there are too many.</summary>
    public string? Allow(string id)
    {
        lock (_lock)
        {
            if (_allowed.Count >= MaxTvs || _waiting.Find(x => x.Id == id) is not { } w) return null;
            _waiting.Remove(w);
            _allowed.Add(new AllowedTv { Id = w.Id, Name = w.Name, KeyHash = w.KeyHash });
            _save(_allowed.ToList());
            return w.Name;
        }
    }

    /// <summary>Takes a TV off the list, or turns down one that waits. False: no such TV.</summary>
    public bool Remove(string id)
    {
        lock (_lock)
        {
            _seen.Remove(id);
            bool was = _allowed.RemoveAll(t => t.Id == id) > 0;
            if (was) _save(_allowed.ToList());
            if (_waiting.Find(w => w.Id == id) is not { } no) return was;
            _waiting.Remove(no);
            if (_refused.Count < 100) _refused.Add(no.KeyHash);
            return true;
        }
    }

    private void DropGone(DateTime now) => _waiting.RemoveAll(w => now - w.Seen > WaitingFor);

    /// <summary>Allowed (and noted as seen), or the number to show while it waits (null: turned down, or too many screens wait already).</summary>
    private (bool Ok, string? Number) Check(string key, string name, string ip)
    {
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var now = _clock();
        lock (_lock)
        {
            if (_allowed.Find(t => t.KeyHash == hash) is { } tv) { _seen[tv.Id] = now; return (true, null); }
            if (_refused.Contains(hash)) return (false, null);
            DropGone(now);
            if (_waiting.Find(w => w.KeyHash == hash) is { } have) { have.Seen = now; return (false, have.Number); }
            if (_waiting.Count >= MaxWaiting) return (false, null);
            string number;
            do number = RandomNumberGenerator.GetInt32(1000, 10000).ToString(); while (_waiting.Any(w => w.Number == number));
            _waiting.Add(new Waiting(LocalServer.NewToken(9), name, hash, number, ip) { Seen = now });
            return (false, number);
        }
    }

    // ---- Serving --------------------------------------------------------------------------------

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            if (Interlocked.Increment(ref _open) > MaxConnections) { Interlocked.Decrement(ref _open); return; }
            // A request that hangs (either way) is closed.
            using var limit = new CancellationTokenSource(RequestTimeout);
            using var close = limit.Token.Register(client.Close);
            try
            {
                string ip = client.Client.RemoteEndPoint is IPEndPoint e ? e.Address.ToString() : "?";
                var stream = client.GetStream();
                var (method, path, headers, _) = await HttpRequest.ReadRawAsync(stream, MaxBody).ConfigureAwait(false);
                var (status, type, body, keep) = await RouteAsync(method, path, headers, ip).ConfigureAwait(false);
                await HttpRequest.WriteAsync(stream, status, type, body, keep ? "max-age=86400" : "no-store").ConfigureAwait(false);
            }
            catch (Exception) { }
            finally { Interlocked.Decrement(ref _open); }
        }
    }

    private async Task<(int Status, string Type, byte[] Body, bool Keep)> RouteAsync(string method, string path, Dictionary<string, string> headers, string ip)
    {
        string route = path.Split('?')[0];
        var asm = typeof(TvServer).Assembly;
        if (method == "GET" && route == "/") return (200, "text/html; charset=utf-8", UiFiles.Bytes(asm, "ui/tv.html"), false);
        if (method == "GET" && UiFiles.Asset(asm, route) is { } file) return (200, file.Type, file.Body, true);
        if (method != "GET" || route != "/board") return (404, "text/plain", Encoding.UTF8.GetBytes("Not found"), false);

        // In a header of its own, which a page from elsewhere can't send here.
        string key = headers.GetValueOrDefault(KeyHeader) ?? "";
        if (key.Length is < 24 or > 100) return Json(new { error = "no key" }, 401);
        var (ok, number) = Check(key, NameOf(HttpRequest.Query(path[route.Length..].TrimStart('?'), "name")), ip);
        if (!ok) return Json(new { waiting = true, number });
        return (200, "application/json", await _board().ConfigureAwait(false), false);

        static (int, string, byte[], bool) Json(object value, int status = 200) => (status, "application/json", JsonSerializer.SerializeToUtf8Bytes(value, JsonAs.Camel), false);
    }

    private static string NameOf(string typed)
    {
        string name = string.Concat(typed.Where(c => !char.IsControl(c))).Trim();
        return name.Length == 0 ? "A screen" : name.Length > MaxName ? name[..MaxName] : name;
    }
}
