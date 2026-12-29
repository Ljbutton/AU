namespace TournamentTracker.App.Broadcast;

/// <summary>One line of the OBS tab's setup check.</summary>
public sealed class SetupCheck
{
    public string Id { get; set; } = "";
    public bool Ok { get; set; }
    public string Title { get; set; } = "";
    /// <summary>What's wrong and how to put it right by hand (when Red Alert can't).</summary>
    public string Detail { get; set; } = "";
    /// <summary>A button that fixes it from here, or null.</summary>
    public string? Fix { get; set; }
}

/// <summary>
/// The setup check, run when OBS connects: names, a leftover empty scene, Desktop Audio reaching
/// the stream, what replays need, the broadcast delay against impostor tags, and the headphones
/// Hear Preview plays in.
/// </summary>
public sealed partial class ObsDirector
{
    private static readonly string[] DesktopKinds = { "wasapi_output_capture", "pulse_output_capture", "coreaudio_output_capture", "alsa_output_capture" };

    /// <summary>Whether impostor tags are on stream (set by the app: they're in the graphics settings).</summary>
    public Func<bool>? ImpostorTagsOn { get; set; }
    public List<SetupCheck> Checks { get; private set; } = new();
    public DateTime? CheckedAt { get; private set; }
    /// <summary>Desktop Audio inputs that aren't muted (Discord pings and Windows sounds can reach the stream).</summary>
    public List<string> DesktopAudioOn { get; private set; } = new();
    private HashSet<string> _desktopInputs = new();
    /// <summary>Whether OBS has the Source Record plugin (what replays are saved with); null: not known yet.</summary>
    public bool? SourceRecord { get; private set; }

    public async Task<List<SetupCheck>> CheckSetupAsync()
    {
        var obs = _obs;
        var list = new List<SetupCheck>();
        if (obs == null) { Checks = list; return list; }
        async Task<JsonElement?> Try(string req, object? data = null)
        {
            try { return await obs.RequestAsync(req, data).ConfigureAwait(false); } catch (Exception) { return null; }
        }
        Task<JsonElement?> Profile(string category, string name) => Try("GetProfileParameter", new { parameterCategory = category, parameterName = name });

        // Names: Red Alert can't rename them over the websocket.
        async Task Named(string id, string request, string field, string title, string how)
        {
            if (await Try(request).ConfigureAwait(false) is not { } answer) return;
            string name = answer.Str(field) ?? "";
            bool ok = name != "Untitled";
            list.Add(new SetupCheck { Id = id, Ok = ok, Title = $"{title}: {name}", Detail = ok ? "" : how });
        }
        await Named("collection", "GetSceneCollectionList", "currentSceneCollectionName", "Scene collection",
            "Give it a name you'll recognise: in OBS's menu, Scene Collection → Rename (for example \"Tournament\"). Red Alert can't rename it for you.").ConfigureAwait(false);
        await Named("profile", "GetProfileList", "currentProfileName", "Profile",
            "In OBS's menu, Profile → Rename (for example \"Tournament stream\"). Red Alert can't rename it for you.").ConfigureAwait(false);

        // A leftover empty "Scene" from a new OBS install.
        if (await Try("GetSceneList") is { } scenes && scenes.GetProperty("scenes").EnumerateArray().Any(x => x.Str("sceneName") == "Scene")
            && await Try("GetSceneItemList", new { sceneName = "Scene" }) is { } items && items.GetProperty("sceneItems").GetArrayLength() == 0)
            list.Add(new SetupCheck { Id = "emptyScene", Title = "A leftover empty scene called \"Scene\"", Detail = "It has nothing in it. Delete it so it can't be switched to by mistake.", Fix = "Delete it" });

        await ReadDesktopAudioAsync(obs).ConfigureAwait(false);
        list.Add(DesktopAudioCheck());

        // Replays: saved by the Source Record plugin's buffer on each lobby's source (not OBS's own Replay Buffer).
        if (await Try("GetSourceFilterKindList") is { } kinds && kinds.TryGetProperty("sourceFilterKinds", out var k))
            SourceRecord = k.EnumerateArray().Any(x => x.GetString() == SourceRecordKind);
        else if (ReplayProblem?.Contains("Source Record") == true) SourceRecord = false;
        list.Add(!Settings.Replay.On ? new SetupCheck { Id = "replays", Title = "Replays are off", Detail = "Replays are turned off in obs.json." } : new SetupCheck
        {
            Id = "replays", Ok = SourceRecord != false,
            Title = SourceRecord == false ? "Replays need the Source Record plugin" : "Replays: Source Record plugin found",
            Detail = SourceRecord == false
                ? $"Red Alert keeps the last {Settings.Replay.BufferSeconds}s of each lobby with the Source Record plugin for OBS (by Exeldro). Install it from obsproject.com (Plugins), restart OBS, then press Rebuild TT scenes. OBS's own Replay Buffer isn't used and can stay off."
                : $"Each lobby's source keeps its last {Settings.Replay.BufferSeconds}s (OBS's own Replay Buffer isn't used and can stay off).",
        });

        if (DelayAllowed)
        {
            // Impostor tags against the delay: Red Alert's broadcast delay (OBS's own stream delay counts too, if it's on).
            bool tags = ImpostorTagsOn?.Invoke() == true;
            bool delayOn = await Profile("Output", "DelayEnable") is { } de && Param(de) is "true" or "1";
            int delay = await Profile("Output", "DelaySec") is { } ds && int.TryParse(Param(ds), out var sec) ? sec : 0;
            int obsDelay = delayOn ? delay : 0;
            double ours = DelaySeconds;
            bool held = ours > 0 || obsDelay > 0;
            string also = obsDelay > 0 ? $" · OBS stream delay {obsDelay} s" : "";
            list.Add(new SetupCheck
            {
                Id = "delay", Ok = !tags || held,
                Title = $"Broadcast delay {BroadcastDelay.Say(ours)}{also}{(tags ? " · impostor tags are on" : "")}",
                Detail = tags && !held ? "Players watching the stream see the impostors as it happens. Red Alert can hold the lobbies back a few seconds (OBS card → Broadcast delay), or turn Impostor tags off in Graphics."
                    : ours > 0 ? $"Every lobby's picture, voice and camera, and the graphics, reach the stream {BroadcastDelay.Say(ours)} late; the Live desk stays live. Your mic isn't held back: to talk over the stream's picture, give it a Sync Offset of {(int)(ours * 1000)} ms in OBS (Edit → Advanced Audio Properties)."
                    : "",
                Fix = tags && !held ? $"Turn on a {BroadcastDelay.Say(BroadcastDelay.Default)} delay" : null,
            });
        }

        // Hear Preview plays in OBS's monitoring device: it should be the caster's headphones.
        // A profile setting as OBS uses it: set, else its default.
        async Task<string?> Audio(string name) => await Profile("Audio", name).ConfigureAwait(false) is { } e ? e.Str("parameterValue") ?? e.Str("defaultParameterValue") : null;
        string? monId = await Audio("MonitoringDeviceId").ConfigureAwait(false), monName = await Audio("MonitoringDeviceName").ConfigureAwait(false);
        bool monOff = monId is "disabled" || monName.Same("Disabled");
        bool monDefault = !monOff && (string.IsNullOrEmpty(monId) || monId == "default");
        bool cue = Settings.Voice.HearPreview;
        string? device = monOff ? "Disabled" : monDefault ? "Default" : string.IsNullOrEmpty(monName) ? monId : monName;
        list.Add(new SetupCheck
        {
            // Default is fine for most (the PC plays to the headphones): said, not counted as a problem.
            Id = "monitor", Ok = !cue || !monOff,
            Title = $"Headphones (OBS monitoring device): {device}{(cue ? "" : " · Hear Preview is off")}",
            Detail = !cue ? "" : monOff
                ? "Hear Preview plays in OBS's monitoring device, and it's off. In OBS: Settings → Audio → Advanced → Monitoring Device, pick your headphones."
                : monDefault
                ? "Hear Preview plays in OBS's monitoring device, now Default (whatever this PC plays to). To be sure it's your headphones: OBS → Settings → Audio → Advanced → Monitoring Device, pick them. Keep Desktop Audio muted."
                : "",
        });

        Checks = list;
        CheckedAt = DateTime.UtcNow;
        return list;
    }

    private static string Param(JsonElement e) => e.Str("parameterValue") ?? "";

    /// <summary>Desktop Audio: anything playing on this PC (Discord pings, Windows sounds, a lobby you Listen to) goes to the stream.</summary>
    private SetupCheck DesktopAudioCheck()
    {
        var on = DesktopAudioOn;
        if (on.Count > 0)
            return new()
            {
                Id = "desktopAudio", Title = $"{string.Join(", ", on)} is capturing", Fix = "Mute Desktop Audio",
                Detail = "Discord pings, Windows sounds and anything you Listen to on this PC can reach the stream. Lobby voice has its own sources, so Desktop Audio isn't needed.",
            };
        return new() { Id = "desktopAudio", Ok = true, Title = _desktopInputs.Count == 0 ? "No Desktop Audio capture" : "Desktop Audio is muted" };
    }

    private async Task ReadDesktopAudioAsync(ObsClient obs)
    {
        var inputs = (await obs.InputsAsync().ConfigureAwait(false)).Where(i => DesktopKinds.Contains(i.Kind)).Select(i => i.Name).ToHashSet();
        var on = new List<string>();
        foreach (var name in inputs)
            try { if (!(await obs.RequestAsync("GetInputMute", new { inputName = name }).ConfigureAwait(false)).GetProperty("inputMuted").GetBoolean()) on.Add(name); } catch (Exception) { }
        _desktopInputs = inputs;
        DesktopAudioOn = on;
        _desktopRead = true;
    }

    /// <summary>An input muted or unmuted in OBS (by us or by hand): the next switch sends only what's different, and the Live desk warns while Desktop Audio is on.</summary>
    private void OnMuted(JsonElement data)
    {
        if (data.Str("inputName") is not { } name || data.Bool("inputMuted") is not { } muted) return;
        if (_gameMuted.TryGetValue(name, out bool was)) _gameMuted.TryUpdate(name, muted, was);
        if (!_desktopInputs.Contains(name)) return;
        var on = DesktopAudioOn.Where(x => x != name).ToList();
        if (!muted) on.Add(name);
        DesktopAudioOn = on;
        CueSoon();       // Hear Preview waits while Desktop Audio is on
        Checks = Checks.Select(c => c.Id == "desktopAudio" ? DesktopAudioCheck() : c).ToList();
    }

    /// <summary>A setup check's Fix button. What it did.</summary>
    public async Task<string> FixAsync(string id)
    {
        var obs = Client;
        string said;
        switch (id)
        {
            case "emptyScene":
                if ((await ItemsAsync(obs, "Scene").ConfigureAwait(false)).Count > 0) said = "\"Scene\" isn't empty any more: left alone.";
                else if (await obs.ProgramSceneAsync().ConfigureAwait(false) == "Scene") said = "\"Scene\" is live right now: switch away from it first.";
                else
                {
                    await obs.RequestAsync("RemoveScene", new { sceneName = "Scene" }).ConfigureAwait(false);
                    said = "Deleted the empty scene \"Scene\".";
                }
                break;
            case "desktopAudio":
                foreach (var name in DesktopAudioOn) await obs.MuteAsync(name, true).ConfigureAwait(false);
                said = "Desktop Audio muted.";
                break;
            case "delay":
                // Red Alert's own broadcast delay (it checks again itself).
                return await SetDelayAsync(BroadcastDelay.Default).ConfigureAwait(false);
            default: return "Nothing to fix there.";
        }
        await CheckSetupAsync().ConfigureAwait(false);
        return said;
    }
}
