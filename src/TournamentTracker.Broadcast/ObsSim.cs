namespace TournamentTracker.App.Broadcast;

/// <summary>Simulation's leftovers in OBS: the fake lobbies' picture and voice sources.</summary>
public sealed partial class ObsDirector
{
    /// <summary>
    /// Removes the simulator's lobby and voice sources from OBS (and from every TT scene with
    /// them): the ones named for fake lobbies, and any still pointing at a stand-in page (left by
    /// an older version, or a crash mid-simulation). Never changes which scene is live.
    /// How many went.
    /// </summary>
    public async Task<int> ForgetSimAsync(Func<string, bool> which)
    {
        static void Drop<T>(Dictionary<string, T> from, Func<string, T, bool> gone)
        {
            foreach (var kv in from.Where(kv => gone(kv.Key, kv.Value)).ToList()) from.Remove(kv.Key);
        }
        Drop(Settings.Sources, (lobby, _) => which(lobby));
        Drop(Settings.Voice.Volume, (lobby, _) => which(lobby));
        Drop(Settings.Voice.Offset, (lobby, _) => which(lobby));
        if (which(Settings.Voice.Pin)) Settings.Voice.Pin = "";
        if (_voiceAir?.Slots.OfType<string>().Any(which) == true) _voiceAir = null;
        Save();
        var obs = _obs;
        if (obs == null) return 0;
        int removed = 0;
        await _busy.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var (name, _) in await obs.InputsAsync().ConfigureAwait(false))
            {
                string? prefix = new[] { Settings.SourcePrefix, VoicePrefix }.FirstOrDefault(p => name.StartsWith(p, StringComparison.Ordinal));
                if (prefix == null || _dead.Contains(name)) continue;
                try { if (!which(name[prefix.Length..]) && !IsStandIn(await obs.UrlAsync(name).ConfigureAwait(false))) continue; }
                catch (ObsException) { continue; }      // listed but gone (OBS keeps removed sources around): nothing to remove
                if (await TryAsync(obs.RequestAsync("RemoveInput", new { inputName = name })).ConfigureAwait(false)) removed++;
                // OBS can keep a removed source in the background and go on listing it: never use that name again this session.
                _dead.Add(name);
                lock (_voices) _voices.Remove(name);
                _filtered.Remove(name);
                // A stand-in under a real lobby's name (older versions): that lobby gets a fresh source.
                Drop(Settings.Sources, (_, source) => source == name);
                Drop(Settings.Renamed, (_, source) => source == name);
            }
        }
        finally { _busy.Release(); }
        Save();
        return removed;
    }

    /// <summary>A simulation stand-in page on the caster port (/sim or /simvoice), not a real lobby's video.</summary>
    public static bool IsStandIn(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsLoopback && u.AbsolutePath is "/sim" or "/simvoice";
}
