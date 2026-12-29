using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;

namespace TournamentTracker.App.Broadcast;

/// <summary>An answer from OBS that says no.</summary>
public sealed class ObsException : Exception
{
    public int Code { get; }
    public ObsException(string request, int code, string? comment) : base($"OBS refused {request}: {comment ?? "code " + code}") => Code = code;
}

/// <summary>One request's answer inside a batch (<see cref="ObsClient.BatchAsync"/>).</summary>
public readonly record struct ObsResult(string Type, bool Ok, int Code, string? Comment, JsonElement Data)
{
    public ObsException Error() => new(Type, Code, Comment);
}

/// <summary>
/// A connection to OBS through obs-websocket 5 (built into OBS 28 and newer): sends requests
/// and waits for their answers, and passes on the events it's subscribed to.
/// </summary>
public sealed class ObsClient : IAsyncDisposable
{
    /// <summary>
    /// Event subscriptions: General (1), Scenes (4), Inputs (8), Outputs (64, the stream and the
    /// recording starting and stopping), SceneItems (128), MediaInputs (256), Vendors (512),
    /// InputVolumeMeters (65536, the level meters).
    /// </summary>
    private const int Subscriptions = 1 | 4 | 8 | 64 | 128 | 256 | 512 | 65536;
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    private readonly ClientWebSocket _ws = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private long _next;
    private Task? _reader;

    /// <summary>Every event: its type and data.</summary>
    public event Action<string, JsonElement>? Event;
    /// <summary>The connection closed (OBS quit, or the network dropped).</summary>
    public event Action<string>? Closed;

    public string? ObsVersion { get; private set; }
    /// <summary>obs-websocket's own version, from its hello (for the support bundle).</summary>
    public string? WebSocketVersion { get; private set; }
    public bool Connected => _ws.State == WebSocketState.Open;

    /// <summary>Connects and identifies (with the password if OBS asks for one).</summary>
    public static async Task<ObsClient> ConnectAsync(string host, int port, string? password, TimeSpan timeout)
    {
        var c = new ObsClient();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await c._ws.ConnectAsync(new Uri($"ws://{host}:{port}"), cts.Token).ConfigureAwait(false);
            var hello = await c.ReceiveAsync(cts.Token).ConfigureAwait(false);
            if (hello.GetProperty("op").GetInt32() != 0) throw new InvalidOperationException("OBS didn't say hello.");
            var d = hello.GetProperty("d");
            c.WebSocketVersion = d.Str("obsWebSocketVersion");
            c.ObsVersion = d.Str("obsStudioVersion") ?? (c.WebSocketVersion is { } v ? "websocket " + v : null);
            var identify = new Dictionary<string, object> { ["rpcVersion"] = 1, ["eventSubscriptions"] = Subscriptions };
            if (d.TryGetProperty("authentication", out var auth))
            {
                if (string.IsNullOrEmpty(password)) throw new UnauthorizedAccessException("OBS wants a password: it's in OBS under Tools → WebSocket Server Settings → Show Connect Info.");
                identify["authentication"] = Auth(password, auth.GetProperty("salt").GetString()!, auth.GetProperty("challenge").GetString()!);
            }
            await c.SendRawAsync(new { op = 1, d = identify }, cts.Token).ConfigureAwait(false);
            JsonElement identified;
            try { identified = await c.ReceiveAsync(cts.Token).ConfigureAwait(false); }
            catch (WebSocketException) { throw WrongPassword(); }
            if (identified.GetProperty("op").GetInt32() != 2) throw WrongPassword();
            c._reader = Task.Run(c.ReadLoop);
            return c;
        }
        catch (WebSocketException e) when (c._ws.State != WebSocketState.Open)
        {
            throw c._ws.CloseStatus == (WebSocketCloseStatus)4009 ? WrongPassword()
                : new InvalidOperationException($"Can't reach OBS on port {port}. Is OBS open, with Tools → WebSocket Server Settings → Enable WebSocket server ticked? ({e.Message})");
        }
        catch (OperationCanceledException) { throw new InvalidOperationException($"OBS didn't answer on port {port} in time."); }
        finally { if (c._reader == null) c._ws.Dispose(); }
    }

    private static UnauthorizedAccessException WrongPassword() => new("OBS turned the password down. Check it under Tools → WebSocket Server Settings.");

    /// <summary>obs-websocket 5 authentication: base64(sha256(base64(sha256(password + salt)) + challenge)).</summary>
    public static string Auth(string password, string salt, string challenge)
    {
        static string Hash(string text) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        return Hash(Hash(password + salt) + challenge);
    }

    /// <summary>Sends one request and waits for its answer's responseData (an empty object if it has none).</summary>
    public async Task<JsonElement> RequestAsync(string type, object? data = null, TimeSpan? timeout = null)
    {
        var d = await AskAsync(6, id => new { requestType = type, requestId = id, requestData = data ?? new { } },
            timeout ?? TimeSpan.FromSeconds(5), type).ConfigureAwait(false);
        var result = Result(d);
        return result.Ok ? result.Data : throw result.Error();
    }

    /// <summary>
    /// Several requests in one message (obs-websocket's RequestBatch), done by OBS one after another
    /// as fast as it can, each answered (a failed one doesn't stop the rest). One round trip instead
    /// of one per request, so a switch's moves, shows, hides and mutes land together. Answers in the same order.
    /// </summary>
    public async Task<List<ObsResult>> BatchAsync(IReadOnlyList<(string Type, object? Data)> requests)
    {
        // executionType 0: SerialRealtime (in order, as fast as possible).
        var d = await AskAsync(8, id => new
        {
            requestId = id, haltOnFailure = false, executionType = 0,
            requests = requests.Select((r, i) => new { requestType = r.Type, requestId = id + "." + i, requestData = r.Data ?? new { } }),
        }, TimeSpan.FromSeconds(5 + requests.Count * 0.05), $"a batch of {requests.Count} ({requests[0].Type}…)").ConfigureAwait(false);
        return d.TryGetProperty("results", out var rs) && rs.ValueKind == JsonValueKind.Array ? rs.EnumerateArray().Select(Result).ToList() : new();
    }

    /// <summary>One message with an id of its own, and the answer to it.</summary>
    private async Task<JsonElement> AskAsync(int op, Func<string, object> message, TimeSpan timeout, string what)
    {
        string id = "tt" + Interlocked.Increment(ref _next);
        var answer = _pending[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await SendRawAsync(new { op, d = message(id) }, _cts.Token).ConfigureAwait(false);
            // WaitAsync cancels its own timer when the answer comes (no 5 s Task.Delay left behind per request).
            try { return await answer.Task.WaitAsync(timeout).ConfigureAwait(false); }
            catch (TimeoutException) { throw new TimeoutException($"OBS didn't answer {what}."); }
        }
        finally { _pending.TryRemove(id, out _); }
    }

    /// <summary>One answer as a result (the message is already a copy of its own: nothing to clone again).</summary>
    private static ObsResult Result(JsonElement d)
    {
        var status = d.GetProperty("requestStatus");
        return new(d.Str("requestType") ?? "?", status.GetProperty("result").GetBoolean(), status.Int("code") ?? 0, status.Str("comment"),
            d.TryGetProperty("responseData", out var r) && r.ValueKind == JsonValueKind.Object ? r : Empty);
    }

    // ---- The requests asked over and over -----------------------------------------------------------

    /// <summary>OBS's inputs and their kinds ("browser_source"…).</summary>
    public async Task<List<(string Name, string Kind)>> InputsAsync() =>
        (await RequestAsync("GetInputList").ConfigureAwait(false)).GetProperty("inputs").EnumerateArray()
            .Select(i => (i.Str("inputName") ?? "", i.Str("inputKind") ?? "")).ToList();

    public async Task<HashSet<string>> InputNamesAsync() => (await InputsAsync().ConfigureAwait(false)).Select(i => i.Name).ToHashSet();

    public async Task<HashSet<string>> SceneNamesAsync() =>
        (await RequestAsync("GetSceneList").ConfigureAwait(false)).GetProperty("scenes").EnumerateArray().Select(s => s.Str("sceneName") ?? "").ToHashSet();

    /// <summary>The scene that's live.</summary>
    public async Task<string> ProgramSceneAsync()
    {
        var r = await RequestAsync("GetCurrentProgramScene").ConfigureAwait(false);
        return r.Str("currentProgramSceneName") ?? r.Str("sceneName") ?? "";
    }

    public async Task<(string Current, List<(string Name, string Kind)> All)> TransitionsAsync()
    {
        var r = await RequestAsync("GetSceneTransitionList").ConfigureAwait(false);
        return (r.Str("currentSceneTransitionName") ?? "",
            r.GetProperty("transitions").EnumerateArray().Select(t => (t.Str("transitionName") ?? "", t.Str("transitionKind") ?? "")).ToList());
    }

    /// <summary>The page a browser source shows.</summary>
    public async Task<string?> UrlAsync(string input) =>
        (await RequestAsync("GetInputSettings", new { inputName = input }).ConfigureAwait(false)).TryGetProperty("inputSettings", out var s) ? s.Str("url") : null;

    public Task SetInputAsync(string input, object settings) => RequestAsync("SetInputSettings", new { inputName = input, inputSettings = settings });

    public Task MuteAsync(string input, bool muted) => RequestAsync("SetInputMute", new { inputName = input, inputMuted = muted });

    /// <param name="action">"play", "pause" or "restart".</param>
    public Task MediaAsync(string input, string action) =>
        RequestAsync("TriggerMediaInputAction", new { inputName = input, mediaAction = "OBS_WEBSOCKET_MEDIA_INPUT_ACTION_" + action.ToUpperInvariant() });

    /// <summary>Moves an item in its scene's layers (0: the bottom).</summary>
    public Task LayerAsync(string scene, int item, int index) =>
        RequestAsync("SetSceneItemIndex", new { sceneName = scene, sceneItemId = item, sceneItemIndex = index });

    /// <summary>How long a message may take to go out before the connection counts as stuck.</summary>
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// One message out (one at a time). A frozen OBS stops reading, and a send would then wait forever,
    /// with every switch after it queued behind: after <see cref="SendTimeout"/> it gives up instead (the
    /// connection is dropped and the director connects again).
    /// </summary>
    private async Task SendRawAsync(object message, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(SendTimeout);
        try
        {
            await _send.WaitAsync(limit.Token).ConfigureAwait(false);
            try { await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, limit.Token).ConfigureAwait(false); }
            finally { _send.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("OBS isn't taking messages (the connection is stuck).");
        }
    }

    // One reader at a time (the hello, then the read loop), so its buffers are kept and reused:
    // OBS sends level meters 20 times a second.
    private readonly byte[] _buffer = new byte[16384];
    private readonly MemoryStream _message = new();

    private async Task<JsonElement> ReceiveAsync(CancellationToken ct)
    {
        _message.SetLength(0);
        WebSocketReceiveResult r;
        do
        {
            r = await _ws.ReceiveAsync(_buffer, ct).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close) throw new WebSocketException("OBS closed the connection" + (_ws.CloseStatusDescription is { Length: > 0 } why ? ": " + why : "."));
            _message.Write(_buffer, 0, r.Count);
        }
        while (!r.EndOfMessage);
        using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(_message.GetBuffer(), 0, (int)_message.Length));
        if (_message.Capacity > 1 << 20) { _message.SetLength(0); _message.Capacity = 16384; }     // a huge one (a screenshot) isn't kept
        return doc.RootElement.Clone();
    }

    private async Task ReadLoop()
    {
        string why = "OBS closed the connection.";
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var msg = await ReceiveAsync(_cts.Token).ConfigureAwait(false);
                int op = msg.GetProperty("op").GetInt32();
                var d = msg.GetProperty("d");
                if ((op == 7 || op == 9) && _pending.TryGetValue(d.GetProperty("requestId").GetString() ?? "", out var tcs)) tcs.TrySetResult(d);
                else if (op == 5)
                {
                    try { Event?.Invoke(d.GetProperty("eventType").GetString() ?? "", d.TryGetProperty("eventData", out var ed) ? ed : default); }
                    catch (Exception) { /* a listener's problem isn't the connection's */ }
                }
            }
        }
        catch (Exception e) { why = e is OperationCanceledException ? "Disconnected." : e.Message; }
        foreach (var p in _pending.Values) p.TrySetException(new InvalidOperationException(why));
        if (!_cts.IsCancellationRequested) Closed?.Invoke(why);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", new CancellationTokenSource(1000).Token).ConfigureAwait(false);
        }
        catch (Exception) { }
        _ws.Dispose();
        if (_reader != null) try { await _reader.ConfigureAwait(false); } catch (Exception) { }
    }
}
