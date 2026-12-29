using System.Collections.Concurrent;

namespace TournamentTracker.App.Broadcast;

/// <summary>
/// Sources OBS removed but still keeps alive in the background (something still holds them):
/// GetInputList lists them, so they look present, but OBS won't put them in a scene ("Tried to
/// add a removed source to a scene") and won't make a new one under the same name. Red Alert
/// then makes a fresh source under a new name ("TT Lobby LJ 2"), uses that from then on, and
/// carries on. Restarting OBS isn't needed.
/// </summary>
public sealed partial class ObsDirector
{
    /// <summary>Inputs known to be removed in OBS (by Red Alert, or found refusing to go in a scene) even if OBS still lists them.</summary>
    private readonly HashSet<string> _dead = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Why, DateTime RetryAt)> _sourceProblems = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>How long a lobby whose source couldn't be made waits before the next try (Rebuild tries at once).</summary>
    private static readonly TimeSpan SourceRetry = TimeSpan.FromSeconds(30);
    private const int MaxRenames = 3;

    /// <summary>Lobbies whose picture couldn't be put in OBS, and why.</summary>
    public IReadOnlyDictionary<string, string> SourceProblems =>
        _sourceProblems.ToDictionary(kv => kv.Key, kv => kv.Value.Why, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Why a lobby isn't in OBS (for the Live desk when it's on stream), or null when its picture is there.
    /// Only asked while connected.
    /// </summary>
    public string? SourceIssue(string lobby)
    {
        if (!Connected) return null;
        if (_sourceProblems.TryGetValue(lobby, out var p)) return p.Why;
        return Settings.Sources.TryGetValue(lobby, out var name) && !_dead.Contains(name) ? null : "it has no picture source (is its host sending video?)";
    }

    /// <summary>The name in use for one of Red Alert's own sources ("TT Broadcast", "TT Voice LJ"…): its own, or the fresh one it moved to.</summary>
    public string Live(string root) => Settings.Renamed.TryGetValue(root, out var n) && n.Length > 0 ? n : root;

    /// <summary>
    /// The TT scenes and the replay scene (those OBS has): where the voices, the headphones' source, the
    /// graphics and the swoosh go.
    /// </summary>
    private async Task<List<string>> ScenesAsync(ObsClient obs)
    {
        var have = await obs.SceneNamesAsync().ConfigureAwait(false);
        return Settings.Scenes.Values.Append(Settings.Replay.Scene).Where(have.Contains).ToList();
    }

    /// <summary>
    /// One of Red Alert's own layers (the graphics app, the swoosh) in every TT scene and the replay
    /// scene OBS has, on top of everything there.
    /// </summary>
    private async Task EnsureOnTopAsync(ObsClient obs, string root, string kind, object settings, Func<string, Task>? existing = null)
    {
        var inputs = await obs.InputNamesAsync().ConfigureAwait(false);
        var scenes = await ScenesAsync(obs).ConfigureAwait(false);
        var (_, items, _) = await EnsureOwnAsync(obs, root, scenes, inputs, kind, settings, existing).ConfigureAwait(false);
        foreach (var scene in scenes)
        {
            // OBS lists the bottom layer first: the top is the last index.
            int top = (await ItemsAsync(obs, scene).ConfigureAwait(false)).Count - 1;
            await obs.LayerAsync(scene, items[scene], top).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One of Red Alert's own sources (<see cref="Live"/>), always shown in these scenes; a fresh name it
    /// moved to is remembered. <paramref name="existing"/>: what to do with one that's in OBS already.
    /// </summary>
    private async Task<(string Name, Dictionary<string, int> Items, bool Added)> EnsureOwnAsync(ObsClient obs, string root, IEnumerable<string> scenes,
        HashSet<string> inputs, string kind, object settings, Func<string, Task>? existing = null)
    {
        var made = await EnsureInputAsync(obs, root, Live(root), scenes, inputs, kind, settings, enabled: true, existing).ConfigureAwait(false);
        if (made.Name != Live(root))
        {
            Settings.Renamed[root] = made.Name;
            Save();
        }
        return made;
    }

    /// <summary>The input is there to use: OBS lists it and it isn't one known to be removed.</summary>
    private bool Usable(string name, HashSet<string> inputs) => inputs.Contains(name) && !_dead.Contains(name);

    /// <summary>
    /// One of Red Alert's own inputs in each of <paramref name="scenes"/> (made where missing),
    /// moving to a fresh name if OBS holds a removed one under the current name. Answers with
    /// the name in use and its item in each scene.
    /// </summary>
    private async Task<(string Name, Dictionary<string, int> Items, bool Added)> EnsureInputAsync(ObsClient obs, string root, string name, IEnumerable<string> scenes,
        HashSet<string> inputs, string kind, object settings, bool enabled, Func<string, Task>? existing)
    {
        var list = scenes.Distinct().ToList();
        bool added = false;
        // Makes it in a scene: under its name, unless OBS still holds a removed one by that name (then "root 2", "root 3"…).
        async Task MakeAsync(string scene)
        {
            for (int n = 2; inputs.Contains(name) || _dead.Contains(name); n++) name = $"{root} {n}";
            await obs.RequestAsync("CreateInput", new { sceneName = scene, inputName = name, inputKind = kind, inputSettings = settings, sceneItemEnabled = enabled }).ConfigureAwait(false);
            inputs.Add(name);
            ForgetItems(scene);
            added = true;
        }
        if (existing != null && Usable(name, inputs))
        {
            // A listed input that won't even answer is a removed one too.
            try { await existing(name).ConfigureAwait(false); }
            catch (ObsException) { _dead.Add(name); }
        }
        if (list.Count > 0 && !Usable(name, inputs)) await MakeAsync(list[0]).ConfigureAwait(false);
        for (int renames = 0; renames < MaxRenames; renames++)
        {
            var items = new Dictionary<string, int>();
            foreach (var scene in list)
            {
                // Each scene's items are read once and kept until OBS says that scene changed (not once per lobby).
                if ((await SceneItemsAsync(obs, scene).ConfigureAwait(false)).FirstOrDefault(i => i.Source == name) is { } there) { items[scene] = there.Id; continue; }
                try
                {
                    var r = await obs.RequestAsync("CreateSceneItem", new { sceneName = scene, sourceName = name, sceneItemEnabled = enabled }).ConfigureAwait(false);
                    items[scene] = r.GetProperty("sceneItemId").GetInt32();
                    ForgetItems(scene);
                    added = true;
                }
                catch (ObsException)
                {
                    // Refused, though it's listed: a removed one OBS keeps in the background. A fresh one, which the earlier scenes need too.
                    _dead.Add(name);
                    await MakeAsync(scene).ConfigureAwait(false);
                    break;
                }
            }
            if (items.Count == list.Count) return (name, items, added);
        }
        throw new InvalidOperationException($"OBS keeps refusing {root}; restart OBS.");
    }
}
