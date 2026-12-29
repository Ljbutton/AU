using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using TournamentTracker.Control;

namespace TournamentTracker.Overlay;

/// <summary>
/// A tiny web server on this computer only (127.0.0.1) for an OBS browser source:
/// "/" is the overlay page and "/state" the live data it polls. "/state?full=1" includes
/// roles, kills and tasks, for a stream on a delay. Nothing is reachable from outside.
/// </summary>
public sealed class OverlayServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ILog _log;

    /// <summary>The latest state, set by the game thread.</summary>
    public volatile string SafeJson = "{}";
    public volatile string FullJson = "{}";

    /// <summary>More pages (for the caster's copy of The Button): path → content type and body, or null.</summary>
    public Func<string, (string Type, byte[] Body)?>? Extra;

    public int Port { get; }
    public string Url => $"http://localhost:{Port}/";

    public OverlayServer(int port, ILog log)
    {
        _log = log;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Task.Run(() => LocalServer.AcceptLoop(_listener, _cts.Token, Serve));
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 2000;
                var stream = client.GetStream();
                // Only the request line matters here, so headers of any size or line ending are skipped (OBS
                // browser sources can send large cookies for localhost).
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                string? requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                if (requestLine == null) return;
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().ConfigureAwait(false))) { }
                var parts = requestLine.Split(' ');
                string path = parts.Length > 1 ? parts[1] : "/";
                var crew = Regex.Match(path, @"^/crew/(\d{1,2})\.png$");
                byte[]? head = crew.Success ? CrewHead(int.Parse(crew.Groups[1].Value)) : null;
                var (status, type, body) = head != null ? (200, "image/png", head) : Answer(path);
                await HttpRequest.WriteAsync(stream, status, type, body, head != null ? "max-age=86400" : "no-store").ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _log.Warn("Overlay request failed: " + e.Message);
            }
        }
    }

    private (int Status, string Type, byte[] Body) Answer(string path)
    {
        if (path.StartsWith("/state", StringComparison.Ordinal))
            return (200, "application/json", Encoding.UTF8.GetBytes(path.Contains("full=1") ? FullJson : SafeJson));
        if (path == "/" || path.StartsWith("/?", StringComparison.Ordinal) || path.StartsWith("/overlay", StringComparison.Ordinal))
            return (200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(OverlayPage.Html));
        return Extra?.Invoke(path) is var (type, body) ? (200, type, body) : (404, "text/plain", Encoding.UTF8.GetBytes("Not found"));
    }

    private static readonly Dictionary<int, byte[]?> Heads = new();

    /// <summary>A crewmate head in colour <paramref name="colorId"/> (0–17), built into the DLL.</summary>
    public static byte[]? CrewHead(int colorId)
    {
        if (colorId is < 0 or > 17) return null;
        lock (Heads)
        {
            if (Heads.TryGetValue(colorId, out var cached)) return cached;
            using var stream = typeof(OverlayServer).Assembly.GetManifestResourceStream($"crew/{colorId}.png");
            byte[]? bytes = null;
            if (stream != null)
            {
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                bytes = copy.ToArray();
            }
            return Heads[colorId] = bytes;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch (Exception) { }
    }
}
