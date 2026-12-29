namespace TournamentTracker.App.Broadcast;

/// <summary>
/// Hear Preview (a headphone cue): the lobby in Preview (its first one) plays in the caster's
/// headphones, never on stream. One "TT Cue" source in every TT scene plays that lobby's voice
/// link, with OBS's audio monitoring set to Monitor Only: OBS plays it in its monitoring device
/// (Settings → Audio → Advanced → Monitoring Device) and leaves it out of the stream and the
/// recording. It's the live link, without the broadcast delay, so it matches the Live desk's
/// pictures. Muted (and its link dropped) when Preview is empty, on Mute all and on panic; held back
/// while Desktop Audio is capturing, which could carry the headphones to the stream. The lobby
/// voice sources on stream are left as they are.
/// </summary>
public sealed partial class ObsDirector
{
    public const string CueSource = "TT Cue";
    public const string MonitorOnly = "OBS_MONITORING_TYPE_MONITOR_ONLY";

    private readonly SemaphoreSlim _cueGate = new(1, 1);
    private string? _cueName;           // the source in OBS, once made on this connection
    private string? _cueUrl;            // the link it plays now; null: silent
    private string? _cueWanted = "\u0000";
    private volatile bool _desktopRead;
    private bool _cueChecked;
    private int _cueQueued;

    /// <summary>The lobby in the caster's headphones now, or null.</summary>
    public string? CueHeard { get; private set; }
    /// <summary>Why Hear Preview isn't playing the lobby in Preview, or null.</summary>
    public string? CueProblem { get; private set; }

    /// <summary>
    /// The lobby that should be in the headphones: the first in Preview, while Hear Preview is on
    /// and the lobby voice isn't all muted. Not auto grid's own suggestion (not the caster's pick).
    /// </summary>
    public string? CueWant()
    {
        var v = Settings.Voice;
        if (!v.HearPreview || v.MuteAll) return null;
        var pv = _desk.Preview;
        return pv.Auto != null ? null : pv.Slots.FirstOrDefault();
    }

    /// <summary>The lobby's own voice link (live: no broadcast delay), or null when it sends none.</summary>
    private string? CueLink(string lobby)
    {
        if (LeftOver(lobby)) return null;
        return VoiceFeeds?.Invoke().FirstOrDefault(f => f.Lobby.Same(lobby)).Url;
    }

    /// <summary>What's known of the source goes: made (or found) again when a lobby goes on.</summary>
    private void DropCue() { _cueName = null; _cueUrl = null; CueHeard = null; }

    private void ForgetCue()
    {
        DropCue();
        _desktopRead = false;
        _cueChecked = false;
        _cueWanted = "\u0000";
    }

    /// <summary>
    /// A TT Cue already in OBS when Red Alert connects (from before a restart) is muted, so it can't go on
    /// playing an old lobby in the headphones. Looked at once per connection, by the voice upkeep.
    /// </summary>
    private async Task SilenceOldCueAsync(ObsClient obs, HashSet<string> inputs)
    {
        if (_cueChecked || !_cueGate.Wait(0)) return;
        try
        {
            _cueChecked = true;
            string name = Live(CueSource);
            if (_cueName == null && inputs.Contains(name)) await TryAsync(obs.MuteAsync(name, true)).ConfigureAwait(false);
        }
        finally { _cueGate.Release(); }
    }

    /// <summary>
    /// TT Cue's monitoring changed in OBS by hand ("Monitor and Output" would put it on stream): muted at
    /// once, then Monitor Only again, and the lobby back in the headphones.
    /// </summary>
    private void OnCueMonitor(JsonElement data)
    {
        var obs = _obs;
        string? name = _cueName;
        if (obs == null || name == null || data.Str("inputName") != name || data.Str("monitorType") == MonitorOnly) return;
        _ = Task.Run(async () =>
        {
            await _cueGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await obs.MuteAsync(name, true).ConfigureAwait(false);
                await MonitorOnlyAsync(obs, name).ConfigureAwait(false);
                _cueUrl = null;         // the next look puts the lobby back the safe way (Monitor Only, link, unmuted)
            }
            catch (Exception) { DropCue(); }
            finally { _cueGate.Release(); }
            CueSoon();
        });
    }

    private static Task MonitorOnlyAsync(ObsClient obs, string cue) =>
        obs.RequestAsync("SetInputAudioMonitorType", new { inputName = cue, monitorType = MonitorOnly });

    /// <summary>The desk changed (Preview among it): the headphones follow, when what they should play changed.</summary>
    private void QueueCue() { if (!CueWant().Same(_cueWanted)) CueSoon(); }

    private void CueSoon()
    {
        if (_obs == null || Interlocked.Exchange(ref _cueQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            Volatile.Write(ref _cueQueued, 0);
            try { await CueAsync().ConfigureAwait(false); } catch (Exception) { }
        });
    }

    /// <summary>
    /// Puts the right lobby (or nothing) in the headphones. Only what changed is sent. Going on: Monitor
    /// Only first, then the link, then unmuted. Going off: muted first, then the link dropped.
    /// </summary>
    public async Task CueAsync()
    {
        var obs = _obs;
        if (obs == null) return;
        await _cueGate.WaitAsync().ConfigureAwait(false);
        try
        {
            string? want = _cueWanted = CueWant();
            string? url = want == null ? null : CueLink(want);
            string? problem = want != null && url == null ? $"{want} sends no lobby voice: there's nothing to hear." : null;
            if (url != null)
            {
                if (!_desktopRead) await ReadDesktopAudioAsync(obs).ConfigureAwait(false);
                if (DesktopAudioOn is { Count: > 0 } on)
                {
                    problem = $"Hear Preview waits while {string.Join(", ", on)} is capturing: it could carry your headphones to the stream. Mute Desktop Audio.";
                    url = null;
                }
            }
            CueProblem = problem;
            if (url == _cueUrl && (url == null || _cueName != null)) return;
            if (url == null)
            {
                if (_cueName is { } name)
                {
                    await obs.MuteAsync(name, true).ConfigureAwait(false);
                    await obs.SetInputAsync(name, new { url = "about:blank" }).ConfigureAwait(false);
                }
                _cueUrl = null;
                CueHeard = null;
                return;
            }
            string cue = _cueName ??= await MakeCueAsync(obs).ConfigureAwait(false);
            // Monitor Only, said again each time it goes on: never on stream, whatever was set by hand in OBS.
            await MonitorOnlyAsync(obs, cue).ConfigureAwait(false);
            await obs.SetInputAsync(cue, new { url }).ConfigureAwait(false);
            await obs.MuteAsync(cue, false).ConfigureAwait(false);
            _cueUrl = url;
            CueHeard = want;
        }
        catch (Exception e)
        {
            // OBS said no (or the source is gone): looked at again, and made again if need be, next time.
            CueProblem = "Hear Preview: " + e.Message;
            DropCue();
        }
        finally { _cueGate.Release(); }
    }

    /// <summary>
    /// The TT Cue source in every TT scene (and the replay scene), always shown (a hidden source goes
    /// silent), at the bottom: muted and Monitor Only before it's given a lobby.
    /// </summary>
    private async Task<string> MakeCueAsync(ObsClient obs)
    {
        await _busy.WaitAsync().ConfigureAwait(false);
        try
        {
            var inputs = await obs.InputNamesAsync().ConfigureAwait(false);
            var scenes = await ScenesAsync(obs).ConfigureAwait(false);
            var (name, items, added) = await EnsureOwnAsync(obs, CueSource, scenes, inputs, "browser_source", SoundPage("about:blank", 64, 64)).ConfigureAwait(false);
            await obs.MuteAsync(name, true).ConfigureAwait(false);
            await MonitorOnlyAsync(obs, name).ConfigureAwait(false);
            if (added)
                foreach (var (scene, item) in items)
                {
                    await obs.LayerAsync(scene, item, 0).ConfigureAwait(false);
                    ForgetItems(scene);
                }
            return name;
        }
        finally { _busy.Release(); }
    }

    /// <summary>Hear Preview for the desk and the Stream Deck.</summary>
    public object CueStatus() => new { On = Settings.Voice.HearPreview, Lobby = CueHeard, Problem = Settings.Voice.HearPreview ? CueProblem : null };
}
