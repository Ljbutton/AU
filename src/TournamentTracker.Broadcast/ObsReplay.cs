using System.Collections.Concurrent;

namespace TournamentTracker.App.Broadcast;

/// <summary>
/// The replay half of OBS: each lobby source keeps a rolling buffer (Source Record's replay
/// buffer, as a filter on the source), a clip is saved on demand, and the TT Replay scene plays
/// it in a Media Source that can be paused and scrubbed, cropped and zoomed by moving and
/// scaling the picture, with a REPLAY tag on top.
/// </summary>
public sealed partial class ObsDirector
{
    public const string SourceRecordKind = "source_record_filter";
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _saving = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _filtered = new(StringComparer.OrdinalIgnoreCase);
    private int? _clipItem;

    /// <summary>Why replays can't work right now (e.g. Source Record isn't installed), or null.</summary>
    public string? ReplayProblem { get; private set; }
    /// <summary>The page shown on top of replays (the REPLAY tag).</summary>
    public string? TagUrl { get; set; }
    /// <summary>The on-stream graphics app, on top of every TT scene.</summary>
    public string? BroadcastUrl { get; set; }
    public const string BroadcastSource = "TT Broadcast";

    /// <summary>The graphics app in every TT scene (and the replay scene), always the top layer.</summary>
    public async Task EnsureBroadcastAsync()
    {
        var obs = _obs;
        if (obs == null || BroadcastUrl == null) return;
        await _busy.WaitAsync().ConfigureAwait(false);
        try
        {
            await EnsureOnTopAsync(obs, BroadcastSource, "browser_source", SoundPage(BroadcastUrl, Width, Height)).ConfigureAwait(false);
        }
        catch (Exception e) { Problem = "OBS graphics layer: " + e.Message; }
        finally { _busy.Release(); }
    }

    public string ClipFolder => Settings.Replay.Folder.Length > 0 ? Settings.Replay.Folder
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) is { Length: > 0 } v ? v : Path.GetTempPath(), "TT Replays");

    /// <summary>The lobby's player camera keeps its last few seconds too (a replay's second angle).</summary>
    public bool HasCamReplay(string lobby) =>
        Settings.Replay.On && Settings.CamSources.TryGetValue(lobby, out var source) && _filtered.Contains(source);

    /// <summary>Saves the lobby's player camera buffer to a file now (like <see cref="SaveClipAsync"/>).</summary>
    public Task<string> SaveCamClipAsync(string lobby) =>
        Settings.CamSources.TryGetValue(lobby, out var source) ? SaveSourceAsync(source, ClipPrefix("Cam " + lobby))
            : throw new InvalidOperationException($"{lobby} has no player camera in OBS.");

    /// <summary>The start of a clip's file name for a lobby (or "Cam " + lobby), as its Source Record filter names it.</summary>
    public static string ClipPrefix(string name) => $"TT {SafeName(name)} ";

    /// <summary>The Source Record filter that keeps this lobby's last few seconds, on its source.</summary>
    private async Task EnsureReplayFilterAsync(ObsClient obs, string lobby, string source)
    {
        if (!Settings.Replay.On || _filtered.Contains(source)) return;
        try
        {
            bool has = await HasFilterAsync(obs, source, Settings.Replay.FilterName).ConfigureAwait(false);
            var settings = new
            {
                record_mode = 0,                           // no full recording, just the buffer
                replay_buffer = true,
                replay_duration = Settings.Replay.BufferSeconds,
                path = ClipFolder,
                rec_format = Settings.Replay.Format,
                replay_filename_formatting = ClipPrefix(lobby) + "%CCYY-%MM-%DD %hh-%mm-%ss",
                // Kept sharp enough to zoom into for a replay (Source Record's own default is much lower).
                rate_control = "CBR",
                bitrate = Settings.Replay.Kbps,
            };
            await SetFilterAsync(obs, has, source, Settings.Replay.FilterName, SourceRecordKind, settings).ConfigureAwait(false);
            // A new filter's buffer doesn't always start on its own: started (it's empty anyway).
            if (!has) await RestartBufferAsync(obs, source).ConfigureAwait(false);
            _filtered.Add(source);
            if (ReplayProblem?.StartsWith("Install", StringComparison.Ordinal) != true) ReplayProblem = null;
        }
        catch (ObsException e)
        {
            ReplayProblem = e.Message.Contains("kind", StringComparison.OrdinalIgnoreCase) || e.Code is 605 or 607
                ? "Install the Source Record plugin for OBS (by Exeldro) for replays, then press Rebuild TT scenes."
                : "Replays: " + e.Message;
        }
    }

    private static string SafeName(string s) => new string(s.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray());

    /// <summary>The TT Replay scene: the clip (a Media Source) and the REPLAY tag on top.</summary>
    public async Task EnsureReplaySceneAsync()
    {
        var obs = _obs;
        if (obs == null || !Settings.Replay.On) return;
        var r = Settings.Replay;
        await _busy.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!(await obs.SceneNamesAsync().ConfigureAwait(false)).Contains(r.Scene)) await obs.RequestAsync("CreateScene", new { sceneName = r.Scene }).ConfigureAwait(false);
            var inputs = await obs.InputNamesAsync().ConfigureAwait(false);
            var scene = new[] { r.Scene };
            var (_, items, _) = await EnsureOwnAsync(obs, r.ClipSource, scene, inputs, "ffmpeg_source",
                new { is_local_file = true, local_file = "", looping = false, restart_on_activate = false, close_when_inactive = false, clear_on_media_end = false, hw_decode = true }).ConfigureAwait(false);
            _clipItem = items[r.Scene];
            if (TagUrl != null)
                await EnsureOwnAsync(obs, r.TagSource, scene, inputs, "browser_source",
                    new { url = TagUrl, width = (int)Width, height = (int)Height, shutdown = false, restart_when_active = false }).ConfigureAwait(false);
        }
        catch (Exception e) { ReplayProblem = "Replays: " + e.Message; }
        finally { _busy.Release(); }
    }

    /// <summary>Saves the lobby's buffer to a file now; answers with the file once it's written.</summary>
    public Task<string> SaveClipAsync(string lobby) =>
        Settings.Sources.TryGetValue(lobby, out var source) ? SaveSourceAsync(source, ClipPrefix(lobby))
            : throw new InvalidOperationException($"{lobby} has no source in OBS yet.");

    /// <summary>How long a save may take before it's reported as failed.</summary>
    private static readonly TimeSpan ClipWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Asks Source Record to write the source's buffer, then answers with the file: from its
    /// "replay_buffer_saved" event, or (Source Record 0.4.8 and earlier never send that event) the
    /// new file in the clip folder named for this source, once its size stops changing.
    /// </summary>
    private async Task<string> SaveSourceAsync(string source, string prefix)
    {
        var asked = DateTime.UtcNow;
        var obs = Client;
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _saving[source] = tcs;
        try
        {
            if (Refusal(await SourceRecordAsync(obs, "replay_buffer_save", new { source, filter = Settings.Replay.FilterName }).ConfigureAwait(false)) is { } why)
            {
                // Source Record's buffer isn't running on this source (it sometimes doesn't start
                // with OBS, or after the source was off): started again, so the next save works.
                await RestartBufferAsync(obs, source).ConfigureAwait(false);
                throw new InvalidOperationException($"The lobby's replay buffer wasn't running ({why}), so it's been started again: it has the next {Settings.Replay.BufferSeconds}s from now. Try again in a few seconds.");
            }
            using var stop = new CancellationTokenSource();
            var file = ClipFiles.WaitForNewAsync(ClipFolder, prefix, asked, ClipWait, stop.Token);
            var done = await Task.WhenAny(tcs.Task, file, Task.Delay(ClipWait)).ConfigureAwait(false);
            stop.Cancel();
            if (done == tcs.Task) return await tcs.Task.ConfigureAwait(false);
            if (done == file && await file.ConfigureAwait(false) is string path) return path;
            throw new TimeoutException($"No clip was written within {ClipWait.TotalSeconds:0} s (nothing new starting \"{prefix.Trim()}\" in {ClipFolder}). Check the TT Replay filter on the source in OBS (Source Record), or press Rebuild TT scenes.");
        }
        catch (ObsException e) when (e.Message.Contains("vendor", StringComparison.OrdinalIgnoreCase) && e.Message.Contains("found", StringComparison.OrdinalIgnoreCase))
        {
            ReplayProblem = "Install the Source Record plugin for OBS (by Exeldro) for replays.";
            throw new InvalidOperationException(ReplayProblem);
        }
        finally { _saving.TryRemove(source, out _); }
    }

    private static Task<JsonElement> SourceRecordAsync(ObsClient obs, string request, object data) =>
        obs.RequestAsync("CallVendorRequest", new { vendorName = "source-record", requestType = request, requestData = data });

    /// <summary>Why Source Record didn't (its own answer inside the vendor reply: { success, error }), or null when it did.</summary>
    private static string? Refusal(JsonElement answer)
    {
        var data = answer.TryGetProperty("responseData", out var r) ? r : answer;
        return data.ValueKind == JsonValueKind.Object && data.Bool("success") == false ? data.Str("error") ?? "its buffer isn't running" : null;
    }

    /// <summary>
    /// Stops and starts Source Record's buffer on the source (what makes a stuck one run). A refusal
    /// is reported by the save.
    /// </summary>
    private Task RestartBufferAsync(ObsClient obs, string source) =>
        TryAsync(SourceRecordAsync(obs, "replay_buffer_start", new { source, filter = Settings.Replay.FilterName, stop_existing = true }));

    private void OnVendorEvent(JsonElement data)
    {
        if (data.Str("vendorName") != "source-record" || data.Str("eventType") != "replay_buffer_saved" || !data.TryGetProperty("eventData", out var d)) return;
        if (_saving.TryGetValue(d.Str("source") ?? "", out var tcs)) tcs.TrySetResult(d.Str("path") ?? "");
    }

    // ---- Playing a clip ---------------------------------------------------------------------

    /// <summary>The replay's speed (percent of normal: 100, 50 or 25), as the Media Source plays it.</summary>
    public int ReplaySpeed { get; private set; } = 100;
    /// <summary>The Media Source a clip plays in.</summary>
    private string ClipSource => Live(Settings.Replay.ClipSource);

    /// <summary>Loads a clip into the replay Media Source (paused at its start), at <see cref="ReplaySpeed"/>; answers with its length in seconds.</summary>
    public async Task<double> LoadClipAsync(string file)
    {
        var obs = Client;
        if (_clipItem == null) await EnsureReplaySceneAsync().ConfigureAwait(false);
        await obs.SetInputAsync(ClipSource, new { local_file = file, is_local_file = true, speed_percent = ReplaySpeed }).ConfigureAwait(false);
        for (int i = 0; i < 40; i++)
        {
            double length = (await MediaStatusAsync().ConfigureAwait(false)).Duration;
            if (length > 0) return length;
            await Task.Delay(100).ConfigureAwait(false);
        }
        throw new InvalidOperationException("OBS couldn't open the clip: " + file);
    }

    /// <summary>The clip's state ("OBS_MEDIA_STATE_PLAYING", …), length and position, in seconds.</summary>
    public async Task<(string State, double Duration, double Cursor)> MediaStatusAsync()
    {
        var st = await Client.RequestAsync("GetMediaInputStatus", new { inputName = ClipSource }).ConfigureAwait(false);
        double Seconds(string p) => (st.Num(p) ?? 0) / 1000;
        return (st.Str("mediaState") ?? "", Seconds("mediaDuration"), Seconds("mediaCursor"));
    }

    /// <summary>
    /// Slow motion: the Media Source's speed (OBS's "speed_percent", 1–200). OBS starts the clip
    /// again when it changes, so the caller seeks back to where it was. Below 100% the clip's own
    /// sound is muted (slowed down, it only drones).
    /// </summary>
    public async Task SetReplaySpeedAsync(int percent)
    {
        var obs = Client;
        percent = Math.Clamp(percent, 1, 200);
        await obs.SetInputAsync(ClipSource, new { speed_percent = percent }).ConfigureAwait(false);
        ReplaySpeed = percent;
        await TryAsync(obs.MuteAsync(ClipSource, percent < 100)).ConfigureAwait(false);
    }

    /// <summary>A new replay starts at normal speed (its sound back on).</summary>
    public async Task NormalSpeedAsync()
    {
        if (ReplaySpeed == 100) return;
        ReplaySpeed = 100;
        if (_obs is { } obs) await TryAsync(obs.MuteAsync(ClipSource, false)).ConfigureAwait(false);
    }

    public Task MediaAsync(string action) => Client.MediaAsync(ClipSource, action);

    public Task SeekAsync(double seconds) =>
        Client.RequestAsync("SetMediaInputCursor",
            new { inputName = ClipSource, mediaCursor = Math.Max(0, Math.Round(seconds * 1000)) });

    /// <summary>Puts the replay scene on stream (our own switch, not mistaken for a manual one).</summary>
    public async Task ShowReplaySceneAsync()
    {
        var obs = Client;
        string scene = Settings.Replay.Scene;
        if (Scene != scene) await SwooshAsync(true).ConfigureAwait(false);
        _airKey = null;
        bool already = Scene == scene;
        var ex = _expect = new(scene, null);
        await obs.RequestAsync("SetCurrentProgramScene", new { sceneName = scene }).ConfigureAwait(false);
        if (already) Settle(ex);
        else _ = Task.Delay(SwitchTimeout).ContinueWith(_ => Settle(ex));
        Scene = scene;
        // Live voice doesn't belong over a replay.
        await SetVoicesAsync(new OnAir { Layout = "replay" }).ConfigureAwait(false);
    }

    /// <summary>Crops and zooms the replay: moves and scales the clip so the view's centre is in the middle of the canvas.</summary>
    public async Task FrameAsync(View view)
    {
        if (_obs is not { } obs || _clipItem is not { } item) return;
        var (x, y, w, h) = Framing.Place(view, Width, Height);
        await obs.RequestAsync("SetSceneItemTransform", Transform(Settings.Replay.Scene, item, new(x, y, w, h))).ConfigureAwait(false);
    }
}
