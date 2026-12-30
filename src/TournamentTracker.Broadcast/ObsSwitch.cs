using System.Collections.Concurrent;

namespace TournamentTracker.App.Broadcast;

/// <summary>
/// The switching engine. Switches go to OBS one at a time and the newest one wins: a second Stream
/// Deck press while the first is still swooshing replaces it, so OBS can never end on an older
/// pick than the desk shows. A switch is one round trip (an obs-websocket batch: the moves, shows,
/// hides, mutes and the scene change together), runs the source upkeep only when a lobby going on
/// has no source yet, and only mutes what changed.
/// </summary>
public sealed partial class ObsDirector
{
    // ---- One switch at a time, the newest wins --------------------------------------------------

    private sealed record Want(OnAir Air, string? Transition, TaskCompletionSource Done);
    private readonly object _wantLock = new();
    private volatile Want? _want;
    private volatile bool _draining;

    /// <summary>
    /// Puts what's on stream in OBS: shows the on-air lobbies in their slots in the layout's scene,
    /// hides the rest, switches to it and sets the sound. <paramref name="transition"/>: "cut" (no
    /// swoosh), "swoosh", "fade" (a scene change fades), or null (a swoosh for lobbies, a cut for
    /// cameras). Done when this switch, or a newer one that replaced it, is in OBS.
    /// </summary>
    public Task ApplyAsync(OnAir air, string? transition = null)
    {
        lock (_wantLock)
        {
            // One still waiting is replaced: whoever asked for it waits for this one.
            var done = _want?.Done ?? new(TaskCreationOptions.RunContinuationsAsynchronously);
            _want = new(air, transition ?? air.Transition, done);
            if (!_draining) { _draining = true; _ = Task.Run(DrainAsync); }
            return done.Task;
        }
    }

    /// <summary>A newer switch is waiting: the one under way can stop.</summary>
    private bool Superseded => _want != null;

    /// <summary>A switch is waiting or under way (for tests).</summary>
    public bool Switching => _draining;

    private async Task DrainAsync()
    {
        while (true)
        {
            Want next;
            lock (_wantLock)
            {
                if (_want == null) { _draining = false; return; }
                next = _want;
                _want = null;
            }
            try { await ApplyNowAsync(next.Air, next.Transition).ConfigureAwait(false); }
            catch (Exception e) { Problem = "OBS: " + e.Message; }
            next.Done.TrySetResult();
        }
    }

    /// <summary>A lobby going on has no source in OBS yet (or its source is gone, or due another try): the upkeep runs first.</summary>
    private bool NeedsSources(OnAir air)
    {
        var feeds = _feeds();
        var cams = air.IsCam ? CamFeeds?.Invoke() : null;
        return air.Slots.OfType<string>().Any(l =>
            feeds.Any(f => f.Lobby.Same(l)) && (!Settings.Sources.TryGetValue(l, out var name) || _dead.Contains(name)
                || _sourceProblems.TryGetValue(l, out var p) && DateTime.UtcNow >= p.RetryAt)
            || cams?.Any(f => f.Lobby.Same(l)) == true && !Settings.CamSources.ContainsKey(l));
    }

    private async Task ApplyNowAsync(OnAir air, string? transition)
    {
        var obs = _obs;
        if (obs == null || !Settings.Scenes.TryGetValue(air.Layout == "cams" ? "cam" : air.Layout, out var scene)) return;
        // From here until OBS confirms, its item events are ours (arranging the scene), not a switch by hand.
        var ex = _expect = new(scene, air);
        // Neither the upkeep nor the swoosh may lose the switch: OBS being slow there is only noted.
        if (NeedsSources(air))
        {
            try { await AddSourcesAsync().ConfigureAwait(false); }
            catch (Exception e) { Problem = "OBS: " + e.Message; }
        }
        // A swoosh when what's on stream changes (a new scene, or pictures moving in this one). No
        // swoosh to, from or within the player camera (game to player to player is a straight cut),
        // unless asked for; none at all for a cut.
        string key = AirKey(air);
        bool camCut = air.IsCam || Scene == Settings.Scenes.GetValueOrDefault("cam");
        bool sceneChange = Scene != scene;
        if ((transition == "swoosh" || transition == null && !camCut) && (key != _airKey || sceneChange))
        {
            try { await SwooshAsync(sceneChange).ConfigureAwait(false); }
            catch (Exception) { }
        }
        // A newer switch came in meanwhile (a second press): it goes on instead, at this swoosh's cut.
        if (Superseded) { Settle(ex); return; }
        _airKey = key;
        bool applied = false;
        await _busy.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Superseded) { Settle(ex); return; }
            // Where the lobbies' pictures go, and their player cameras (full screen under everything, or side by side or in a quad).
            var boxes = Slots(air.Layout, Width, Height, Settings.Gap, air.Slots.Count);
            var camBoxes = CamBoxes(air);
            var batch = new List<(string Type, object? Data)>();
            var camStarts = new List<string>();
            // The live scene as it is now (read fresh: someone may have moved things by hand).
            foreach (var item in await ItemsAsync(obs, scene).ConfigureAwait(false))
            {
                string? cam = CamLobbyOf(item.Source), lobby = cam ?? LobbyOf(item.Source);
                if (lobby == null) continue;                     // not ours: leave it alone
                var places = cam != null ? camBoxes : boxes;
                int slot = air.Slots.FindIndex(s => s.Same(lobby));
                bool show = slot >= 0 && slot < places.Count;
                if (show && !There(item.At, places[slot])) batch.Add(("SetSceneItemTransform", Transform(scene, item.Id, places[slot])));
                if (item.Enabled == show) continue;
                batch.Add(("SetSceneItemEnabled", new { sceneName = scene, sceneItemId = item.Id, sceneItemEnabled = show }));
                // Hidden, a camera's Source Record buffer got no pictures (and never wrote a file):
                // started as it goes on stream, so a replay has the camera angle.
                if (show && cam != null && HasCamReplay(cam)) camStarts.Add(Settings.CamSources[cam]);
            }
            // Only one lobby's game sound at a time: the full-screen one, or slot 1. Only what changes
            // is sent (OBS says when a mute is changed by hand, so what's known stays true).
            string? loud = Settings.Audio == "slot1" ? air.Slots.FirstOrDefault(s => s != null) : null;
            var mutes = Settings.Sources.Select(s => (Source: s.Value, Muted: !s.Key.Same(loud)))
                .Where(m => !_dead.Contains(m.Source) && !(_gameMuted.TryGetValue(m.Source, out bool known) && known == m.Muted)).ToList();
            batch.AddRange(mutes.Select(m => ("SetInputMute", (object?)new { inputName = m.Source, inputMuted = m.Muted })));
            // A cut or a fade on a scene change: OBS's own transition for it, put back afterwards.
            var swap = sceneChange && transition is "cut" or "fade" ? await SwapForAsync(obs, transition).ConfigureAwait(false) : null;
            if (swap != null) batch.Add(("SetCurrentSceneTransition", new { transitionName = swap.Use }));
            batch.Add(("SetCurrentProgramScene", new { sceneName = scene }));
            var results = await obs.BatchAsync(batch).ConfigureAwait(false);
            if (results.Count < batch.Count) throw new InvalidOperationException("OBS didn't do the switch.");
            if (!results[^1].Ok) throw results[^1].Error();
            // Noted as done, a refused one too (that source was removed there: not asked again until it's back).
            foreach (var (source, muted) in mutes) _gameMuted[source] = muted;
            Problem = results.Where(r => !r.Ok && r.Type != "SetInputMute").Select(r => "OBS: " + r.Error().Message).FirstOrDefault();
            if (swap != null) _ = PutBackAsync(obs, swap, transition == "fade" ? 1500 : 400);
            foreach (var source in camStarts) await RestartBufferAsync(obs, source).ConfigureAwait(false);
            // Already on that scene (the pictures moved within it): OBS sends no scene change, so check.
            if (await obs.ProgramSceneAsync().ConfigureAwait(false) == scene) Confirm(ex);
            else _ = Task.Delay(SwitchTimeout).ContinueWith(_ => TimedOut(ex));
            applied = true;
        }
        catch (Exception e)
        {
            Problem = "OBS: " + e.Message;
            if (Settle(ex)) SwitchProblem = $"OBS didn't switch to {scene}: {e.Message}";
            ReadBackSoon();
        }
        finally { _busy.Release(); }
        // The voice follows the picture (also when OBS refused: it says what the desk asked for).
        if (applied || !Superseded) await SetVoicesAsync(air).ConfigureAwait(false);
    }

    /// <summary>Already where it should be (within half a pixel, as just read from OBS): not moved again.</summary>
    private static bool There(Box a, Box b)
    {
        static bool Near(double x, double y) => Math.Abs(x - y) < 0.5;
        return Near(a.X, b.X) && Near(a.Y, b.Y) && Near(a.W, b.W) && Near(a.H, b.H);
    }

    // ---- OBS's own scene transition for a cut or a fade ------------------------------------------

    /// <summary>A cut or fade of ours in OBS for one switch, and the caster's own transition to put back after it (null: nothing to).</summary>
    private sealed class Swap(string use, string? restore)
    {
        public readonly string Use = use;
        public readonly string? Restore = restore;
    }
    private Swap? _swap;                // the one in OBS now, until it's put back (only the newest is)

    /// <summary>
    /// The transition to use for a "cut" or "fade" scene change, or null when the caster's own is
    /// already that kind. One of ours still in from a switch just before (its put-back not yet
    /// done) isn't taken for theirs, so overlapping switches end on theirs.
    /// </summary>
    private async Task<Swap?> SwapForAsync(ObsClient obs, string kind)
    {
        try
        {
            // Noted before asking: the put-back can finish while OBS answers, and ours would be taken for theirs.
            var last = _swap;
            var (current, all) = await obs.TransitionsAsync().ConfigureAwait(false);
            var fits = all.Where(t => t.Kind == kind + "_transition").Select(t => t.Name).ToList();
            string user = last is { Restore: { } theirs } && current == last.Use ? theirs : current;
            string? use = fits.Contains(user) ? user : fits.FirstOrDefault();
            string? restore = user.Length > 0 && user != use ? user : null;
            // Theirs, and already in: nothing to do (a put-back still due sets theirs anyway).
            return use == null || restore == null && current == use ? null : new(use, restore);
        }
        catch (ObsException) { return null; }
    }

    /// <summary>
    /// After a cut or a fade went to OBS: the caster's own transition put back once it has played.
    /// Only the newest put-back runs, and only while ours is still in (one picked in OBS meanwhile stays).
    /// </summary>
    private async Task PutBackAsync(ObsClient obs, Swap swap, int ms)
    {
        _swap = swap;
        if (swap.Restore == null) return;
        try
        {
            await Task.Delay(ms).ConfigureAwait(false);
            if (_swap != swap) return;
            var (current, _) = await obs.TransitionsAsync().ConfigureAwait(false);
            if (_swap == swap && current == swap.Use)
                await obs.RequestAsync("SetCurrentSceneTransition", new { transitionName = swap.Restore }).ConfigureAwait(false);
        }
        catch (Exception) { }
        finally { Interlocked.CompareExchange(ref _swap, null, swap); }
    }

    // ---- What's known in OBS: lobby sources' mutes, and each scene's items ------------------------

    private readonly ConcurrentDictionary<string, bool> _gameMuted = new(StringComparer.Ordinal);

    private readonly object _itemsLock = new();
    private readonly Dictionary<string, List<Item>> _items = new(StringComparer.Ordinal);
    private long _itemsGen;

    /// <summary>
    /// A scene's items for the upkeep: read once and kept until OBS says something in it changed
    /// (an item added, removed or moved in the order, or a source renamed or removed). Which sources
    /// are in a scene is all the upkeep needs; a switch always reads its scene fresh.
    /// </summary>
    private async Task<List<Item>> SceneItemsAsync(ObsClient obs, string scene)
    {
        long gen;
        lock (_itemsLock)
        {
            if (_items.TryGetValue(scene, out var have)) return have;
            gen = _itemsGen;
        }
        var list = await ItemsAsync(obs, scene).ConfigureAwait(false);
        // Kept only if nothing changed while it was asked for.
        lock (_itemsLock) if (_itemsGen == gen) _items[scene] = list;
        return list;
    }

    /// <param name="scene">Null: every scene.</param>
    private void ForgetItems(string? scene = null)
    {
        lock (_itemsLock)
        {
            _itemsGen++;
            if (scene == null) _items.Clear(); else _items.Remove(scene);
        }
    }

    // ---- The upkeep's own checks: a full look now and then, a light one in between ---------------

    /// <summary>How often every source's link is checked again (in between, only what's new).</summary>
    private static readonly TimeSpan FullCheckEvery = TimeSpan.FromSeconds(30);
    private DateTime _lastFullCheck;
    /// <summary>Source → the link it had when last checked.</summary>
    private readonly ConcurrentDictionary<string, string> _verified = new(StringComparer.Ordinal);

    /// <summary>Whether this upkeep is a full one (links checked again, camera sources muted again).</summary>
    private bool FullCheckDue(bool now)
    {
        var t = DateTime.UtcNow;
        if (!now && t - _lastFullCheck < FullCheckEvery) return false;
        _lastFullCheck = t;
        return true;
    }

    /// <summary>Gives a source its link when it has another, unless it was checked with this same link since the last full look.</summary>
    private async Task CheckLinkAsync(ObsClient obs, string input, string url, bool full)
    {
        if (!full && _verified.GetValueOrDefault(input) == url) return;
        if (await obs.UrlAsync(input).ConfigureAwait(false) != url) await obs.SetInputAsync(input, new { url }).ConfigureAwait(false);
        _verified[input] = url;
    }

    /// <summary>A new connection: OBS may have restarted.</summary>
    private void ForgetKnown()
    {
        ForgetItems();
        _gameMuted.Clear();
        _verified.Clear();
        _lastFullCheck = default;
    }
}
