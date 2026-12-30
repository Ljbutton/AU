namespace TournamentTracker.App.Broadcast;

/// <summary>The lobbies' voice on stream, in obs.json.</summary>
public sealed class VoiceSettings
{
    public bool On { get; set; } = true;
    /// <summary>Every lobby voice silenced (the caster's mute-all key).</summary>
    public bool MuteAll
    {
        get => _muteAll;
        set { if (value != _muteAll) MuteChanges++; _muteAll = value; }
    }
    private bool _muteAll;
    /// <summary>
    /// How many times <see cref="MuteAll"/> has gone on or off since Red Alert started (not saved): a
    /// panic's mute is only the panic's while this hasn't moved since, not one set again by hand.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int MuteChanges { get; private set; }
    /// <summary>A lobby whose voice stays up whatever is on screen (the caster's override), or empty: the voice follows the picture.</summary>
    public string Pin { get; set; } = "";
    /// <summary>Per lobby: volume (dB, 0 = as sent) and delay (ms, to line the voice up with the picture).</summary>
    public Dictionary<string, double> Volume { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> Offset { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The caster's microphone in OBS: lobby voice ducks under it (a compressor with that sidechain). Empty: no ducking.</summary>
    public string DuckUnder { get; set; } = "";
    /// <summary>Set once Red Alert has picked the mic for <see cref="DuckUnder"/> (or the caster chose): it's not picked again.</summary>
    public bool DuckPicked { get; set; }
    /// <summary>How hard the voice ducks (compressor ratio) and from what level of the caster's mic (dB).</summary>
    public double DuckRatio { get; set; } = 8;
    public double DuckThreshold { get; set; } = -30;
    /// <summary>
    /// Hear Preview: the lobby in Preview plays in the caster's headphones (OBS's monitoring device),
    /// live and never on stream. On by default: it's only heard by the caster, and Red Alert holds it
    /// back while Desktop Audio could carry it to the stream.
    /// </summary>
    public bool HearPreview { get; set; } = true;
}

/// <summary>
/// Each lobby's voice (its referee's Discord and game sound, sent as
/// its own VDO.Ninja stream) is a "TT Voice" source in every TT scene. The voice follows the
/// picture: the full-screen lobby, or slot 1, is heard; the rest are muted. During replays,
/// montages, intermission and when nothing is on, every voice is muted. The caster can pin one
/// lobby's voice, mute them all, set each lobby's volume and delay, and duck them under their mic.
/// It only goes to the stream: OBS's monitoring stays off, and nothing goes back to the players.
/// </summary>
public sealed partial class ObsDirector
{
    public const string VoicePrefix = "TT Voice ";
    public const string DuckFilter = "TT Duck";

    /// <summary>Each lobby's voice stream (VDO.Ninja, no picture), as OBS should load it.</summary>
    public Func<IReadOnlyList<(string Lobby, string Url)>>? VoiceFeeds { get; set; }
    public string? VoiceProblem { get; private set; }
    public List<string> InputNames { get; private set; } = new();
    private sealed record VoiceLevel(bool Muted, double Db, int Offset);
    /// <summary>A lobby's voice source in OBS.</summary>
    private sealed class Voice
    {
        public string Lobby = "", Url = "";
        /// <summary>What OBS was last told of it; null: nothing yet.</summary>
        public VoiceLevel? Set;
        /// <summary>Silent since then while its host is sending sound, and when it was last reloaded for that.</summary>
        public DateTime? SilentSince, ReloadedAt;
    }
    /// <summary>
    /// The voice sources by name (a source can have moved to a fresh one, "TT Voice LJ 2"). Locked: the
    /// upkeep, a switch, the mute-all key and the Lobby voice page reach them from different threads.
    /// </summary>
    private readonly Dictionary<string, Voice> _voices = new(StringComparer.OrdinalIgnoreCase);
    private List<KeyValuePair<string, Voice>> Voices() { lock (_voices) return _voices.ToList(); }
    private string? _duckWas;           // null: each voice source's ducking is looked at again
    private OnAir? _voiceAir;

    /// <summary>Voice sources for every lobby that sends one, in every TT scene, and the ducking filter.</summary>
    public async Task EnsureVoiceAsync()
    {
        var obs = _obs;
        var feeds = VoiceFeeds?.Invoke();
        if (obs == null || feeds == null || !Settings.Voice.On) return;
        await _busy.WaitAsync().ConfigureAwait(false);
        try
        {
            var all = await obs.InputsAsync().ConfigureAwait(false);
            var inputs = all.Select(i => i.Name).ToHashSet();
            await SilenceOldCueAsync(obs, inputs).ConfigureAwait(false);
            // For the ducking picker: OBS's own inputs (the caster's mic among them), not ours.
            InputNames = inputs.Where(n => !n.StartsWith("TT ", StringComparison.Ordinal)).OrderBy(n => n).ToList();
            // The first time: duck under the obvious mic (changeable; "No ducking" is remembered too).
            if (!Settings.Voice.DuckPicked && Settings.Voice.DuckUnder.Length == 0 && PickMic(all) is { } mic)
            {
                Settings.Voice.DuckUnder = mic;
                Settings.Voice.DuckPicked = true;
                Save();
            }
            var scenes = await ScenesAsync(obs).ConfigureAwait(false);
            string duck = Settings.Voice.DuckUnder.Trim();
            bool duckChanged = duck != _duckWas;
            var placed = new List<(string Scene, int Item)>();
            foreach (var (lobby, link) in feeds)
            {
                if (LeftOver(lobby)) continue;
                // As late as the lobby's picture (the broadcast delay).
                string url = WithDelay(link), root = VoicePrefix + lobby, current = Live(root);
                bool fresh = !Usable(current, inputs);
                string? linked;         // null: it isn't one we've looked at on this connection
                lock (_voices) linked = _voices.GetValueOrDefault(current)?.Url;
                // Tiny and see-through: only its sound matters. Stays connected when muted, so switching is instant.
                // In every scene, always active: a hidden source would go silent; muting decides who's heard.
                // Known, and with this same link (the broadcast delay changes it): not looked at again.
                var (name, items, _) = await EnsureOwnAsync(obs, root, scenes, inputs, "browser_source", SoundPage(url, 64, 64),
                    existing: linked == url ? null : n => CheckLinkAsync(obs, n, url, full: true)).ConfigureAwait(false);
                if (name != current)
                {
                    lock (_voices) _voices.Remove(current);
                    fresh = true;
                }
                if (fresh)
                {
                    await obs.MuteAsync(name, true).ConfigureAwait(false);
                    // Made again under the same name (deleted in OBS): what was set on it went too, so it's all set again.
                    lock (_voices) if (_voices.TryGetValue(name, out var again)) again.Set = null;
                }
                placed.AddRange(items.Select(i => (i.Key, i.Value)));
                if (fresh || duckChanged || linked == null) await DuckAsync(obs, name, duck).ConfigureAwait(false);
                lock (_voices)
                {
                    if (!_voices.TryGetValue(name, out var voice)) _voices[name] = voice = new();
                    voice.Lobby = lobby;
                    voice.Url = url;
                }
            }
            // At the bottom of each scene, out of the way of the pictures and graphics: every voice
            // item among the lowest ones. Each scene is looked at once (not once per lobby), and only
            // moved when one isn't there: moving each to the very bottom in turn had them push each
            // other up, so every look moved them all again.
            foreach (var scene in placed.GroupBy(p => p.Scene, p => p.Item))
            {
                var lowest = (await SceneItemsAsync(obs, scene.Key).ConfigureAwait(false)).Take(scene.Count()).Select(i => i.Id);
                if (!scene.Except(lowest).Any()) continue;
                foreach (int item in scene.Reverse()) await obs.LayerAsync(scene.Key, item, 0).ConfigureAwait(false);
                ForgetItems(scene.Key);
            }
            _duckWas = duck;
            VoiceProblem = null;
        }
        catch (Exception e) { VoiceProblem = "Lobby voice: " + e.Message; }
        finally { _busy.Release(); }
        if (_voiceAir != null) await SetVoicesAsync(_voiceAir).ConfigureAwait(false);
    }

    /// <summary>The last time a silent voice source was reloaded (shown on the Lobby voice page), or null.</summary>
    public string? VoiceNote { get; private set; }
    private static readonly TimeSpan SilentFor = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The lobby voice on stream silent in OBS while its host's page is sending sound: its VDO.Ninja
    /// source in OBS is reloaded (it can sit connected but silent, e.g. after the host's page
    /// reconnected), at most once a minute. Only the voice that's heard, and only while OBS sends meters.
    /// </summary>
    private async Task VoiceHealAsync()
    {
        var obs = _obs;
        if (obs == null || !Settings.Voice.On) return;
        var t = DateTime.UtcNow;
        string? loud = LoudVoice(_voiceAir ?? _desk.OnAir);
        foreach (var (name, voice) in Voices())
        {
            string lobby = voice.Lobby;
            bool suspect = lobby.Same(loud) && _desk.VoiceSentDb(lobby) > -50 && Level(name) <= -90;
            if (!suspect) { voice.SilentSince = null; continue; }
            voice.SilentSince ??= t;
            if (t - voice.SilentSince < SilentFor || t - voice.ReloadedAt < TimeSpan.FromSeconds(60)) continue;
            voice.SilentSince = null;
            voice.ReloadedAt = t;
            try
            {
                await obs.RequestAsync("PressInputPropertiesButton", new { inputName = name, propertyName = "refreshnocache" }).ConfigureAwait(false);
                VoiceNote = $"{lobby}'s voice was silent in OBS while their Button was sending sound: its source was reloaded at {t.ToLocalTime():HH:mm:ss}.";
            }
            catch (ObsException e) { VoiceNote = $"{lobby}'s voice is silent in OBS while their Button sends sound, and reloading it failed: {e.Message}"; }
        }
    }

    /// <summary>The caster's mic among OBS's inputs: an audio input capture, preferring one called mic.</summary>
    public static string? PickMic(IEnumerable<(string Name, string Kind)> inputs) =>
        inputs.Where(i => !i.Name.StartsWith("TT ", StringComparison.Ordinal) && i.Kind is "wasapi_input_capture" or "coreaudio_input_capture" or "pulse_input_capture" or "alsa_input_capture")
            .OrderByDescending(i => i.Name.Contains("mic", StringComparison.OrdinalIgnoreCase)).FirstOrDefault().Name;

    // ---- Level meters (OBS's InputVolumeMeters event) ------------------------------------------------
    private readonly Dictionary<string, (double Db, DateTime At)> _levels = new(StringComparer.OrdinalIgnoreCase);

    private void OnMeters(JsonElement data)
    {
        if (!data.TryGetProperty("inputs", out var list) || list.ValueKind != JsonValueKind.Array) return;
        var now = DateTime.UtcNow;
        lock (_levels)
            foreach (var i in list.EnumerateArray())
            {
                double peak = 0;
                if (i.TryGetProperty("inputLevelsMul", out var ch) && ch.ValueKind == JsonValueKind.Array)
                    foreach (var c in ch.EnumerateArray())
                        if (c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 1 && c[1].ValueKind == JsonValueKind.Number) peak = Math.Max(peak, c[1].GetDouble());
                _levels[i.Str("inputName") ?? ""] = (peak <= 0.000001 ? -100 : Math.Round(20 * Math.Log10(peak), 1), now);
            }
    }

    /// <summary>An input's level now (dB, peak), or null when OBS hasn't sent one lately.</summary>
    public double? Level(string input)
    {
        lock (_levels) return _levels.TryGetValue(input, out var l) && (DateTime.UtcNow - l.At).TotalSeconds < 2 ? l.Db : null;
    }

    /// <summary>The ducking compressor on a voice source, keyed to the caster's mic; removed when there's none.</summary>
    private async Task DuckAsync(ObsClient obs, string source, string duck)
    {
        bool has = await HasFilterAsync(obs, source, DuckFilter).ConfigureAwait(false);
        if (duck.Length > 0)
            await SetFilterAsync(obs, has, source, DuckFilter, "compressor_filter",
                new { ratio = Settings.Voice.DuckRatio, threshold = Settings.Voice.DuckThreshold, attack_time = 6, release_time = 450, output_gain = 0.0, sidechain_source = duck }).ConfigureAwait(false);
        else if (has) await obs.RequestAsync("RemoveSourceFilter", new { sourceName = source, filterName = DuckFilter }).ConfigureAwait(false);
    }

    private static async Task<bool> HasFilterAsync(ObsClient obs, string source, string filter) =>
        (await obs.RequestAsync("GetSourceFilterList", new { sourceName = source }).ConfigureAwait(false)).GetProperty("filters").EnumerateArray().Any(f => f.Str("filterName") == filter);

    /// <summary>Makes a filter on a source, or (when it <paramref name="has"/> it) gives it these settings.</summary>
    private static Task SetFilterAsync(ObsClient obs, bool has, string source, string filter, string kind, object settings) => has
        ? obs.RequestAsync("SetSourceFilterSettings", new { sourceName = source, filterName = filter, filterSettings = settings, overlay = true })
        : obs.RequestAsync("CreateSourceFilter", new { sourceName = source, filterName = filter, filterKind = kind, filterSettings = settings });

    /// <summary>A browser source's settings: a page whose sound goes through OBS, kept running when it isn't shown.</summary>
    private static object SoundPage(string url, double width, double height) =>
        new { url, width = (int)width, height = (int)height, reroute_audio = true, shutdown = false, restart_when_active = false };

    /// <summary>Whose voice is heard for what's on stream (null: nothing, e.g. a replay).</summary>
    public string? LoudVoice(OnAir? air)
    {
        var v = Settings.Voice;
        if (!v.On || v.MuteAll) return null;
        if (v.Pin.Length > 0) return v.Pin;
        return air is null or { Layout: "replay" or "intermission" or "slate" or "soon" or "none" } ? null : air.Slots.FirstOrDefault(s => s != null);
    }

    /// <summary>Mutes every lobby voice but the one heard, and sets each one's volume and delay (only what changed).</summary>
    public async Task SetVoicesAsync(OnAir? air)
    {
        _voiceAir = air;
        var obs = _obs;
        if (obs == null) return;
        string? loud = LoudVoice(air);
        foreach (var (name, voice) in Voices())
        {
            var was = voice.Set;
            var want = new VoiceLevel(!voice.Lobby.Same(loud), Settings.Voice.Volume.GetValueOrDefault(voice.Lobby), Settings.Voice.Offset.GetValueOrDefault(voice.Lobby));
            try
            {
                if (was?.Muted != want.Muted) await obs.MuteAsync(name, want.Muted).ConfigureAwait(false);
                if (was?.Db != want.Db) await obs.RequestAsync("SetInputVolume", new { inputName = name, inputVolumeDb = Math.Clamp(want.Db, -100, 26) }).ConfigureAwait(false);
                if (was?.Offset != want.Offset) await obs.RequestAsync("SetInputAudioSyncOffset", new { inputName = name, inputAudioSyncOffset = Math.Clamp(want.Offset, -950, 20000) }).ConfigureAwait(false);
                voice.Set = want;
            }
            catch (ObsException) { lock (_voices) _voices.Remove(name); }    // removed in OBS: built again next time
        }
    }

    /// <summary>
    /// A change from the caster tab (pin, mute all, volume, delay, ducking), the mute-all key or the
    /// Stream Deck: saved and applied at once. The mutes go first, straight away (not behind the
    /// upkeep): mute all is the panic button. The voice sources are only looked over again when the
    /// ducking or voice on/off changed; anything new is added by the next upkeep anyway.
    /// </summary>
    public async Task VoiceChangedAsync(bool duck = false, bool rebuild = false)
    {
        Save();
        if (duck) _duckWas = null;
        await SetVoicesAsync(_voiceAir ?? _desk.OnAir).ConfigureAwait(false);
        // Then the headphones (mute all silences them too).
        await CueAsync().ConfigureAwait(false);
        if (duck || rebuild) await EnsureVoiceAsync().ConfigureAwait(false);
    }

    /// <summary>The Mute all key that works from any window (set by the app).</summary>
    public string? MuteHotkey { get; set; }

    public object VoiceStatus()
    {
        var v = Settings.Voice;
        var lobbies = Voices().GroupBy(x => x.Value.Lobby, x => x.Key, StringComparer.OrdinalIgnoreCase).ToList();
        return new
        {
            v.On, v.MuteAll, v.Pin, v.DuckUnder, v.Volume, v.Offset,
            Heard = LoudVoice(_voiceAir ?? _desk.OnAir),
            // What each lobby's voice source in OBS is putting out (muted ones still show their level).
            Levels = lobbies.ToDictionary(g => g.Key, g => Level(g.First()), StringComparer.OrdinalIgnoreCase),
            Hotkey = MuteHotkey,
            Sources = lobbies.Select(g => g.Key).OrderBy(x => x),
            Problem = VoiceProblem,
            Note = VoiceNote,
            Inputs = InputNames,
            Cue = CueStatus(),
        };
    }
}
