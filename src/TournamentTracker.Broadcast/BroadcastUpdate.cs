namespace TournamentTracker.App.Broadcast;

/// <summary>
/// Settings → Updates: Red Alert looks for a new version of itself, but only installs one when the caster
/// presses Update, so nothing changes mid-broadcast. The new version runs from the next start.
/// </summary>
public sealed partial class BroadcastServer
{
    public const string ExeName = "RedAlert.exe";
    /// <summary>Its releases on GitHub are tagged broadcast-v0.1.0 and so on (The Button's are v0.1.23…).</summary>
    public const string TagPrefix = "broadcast-v";

    private (string Tag, ReleaseAsset Exe)? _latestRelease;
    private DateTime _releaseChecked = DateTime.MinValue;
    private volatile bool _checking, _updating;
    private volatile string? _updateReady, _updateError;

    private bool UpdateAvailable => _env.ExePath != null && _latestRelease is { } l && _updateReady == null && AppUpdater.Newer(l.Tag, _env.Version, TagPrefix);

    /// <summary>The newest broadcast release with a RedAlert.exe, from the repository's release list.</summary>
    public static (string Tag, ReleaseAsset Exe)? PickRelease(JsonElement releases)
    {
        foreach (var r in releases.EnumerateArray())
        {
            string tag = r.Str("tag_name") ?? "";
            if (!tag.StartsWith(TagPrefix, StringComparison.Ordinal) || r.Flag("draft") || !r.TryGetProperty("assets", out var assets)) continue;
            foreach (var a in assets.EnumerateArray())
                if (ReleaseAsset.From(a) is { Name: ExeName } exe) return (tag, exe);
        }
        return null;
    }

    private async Task CheckForUpdateAsync()
    {
        if (_checking) return;
        _checking = true;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{GitHubRepo.Name}/releases?per_page=30");
            req.Headers.TryAddWithoutValidation("User-Agent", "RedAlert");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var r = await _http.SendAsync(req).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode) { _updateError = $"Couldn't check for updates (GitHub said {(int)r.StatusCode})."; return; }
            _latestRelease = PickRelease(JsonDocument.Parse(await r.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement) ?? _latestRelease;
            _updateError = null;
        }
        catch (Exception) { _updateError = "Couldn't reach GitHub to check for updates."; }
        finally { _checking = false; _releaseChecked = DateTime.UtcNow; }
    }

    private async Task InstallUpdateAsync()
    {
        if (_updating || _latestRelease is not { } release || _env.ExePath is not { } exe) return;
        _updating = true;
        _updateError = null;
        try
        {
            string error = await AppUpdater.InstallAsync(_http, release.Exe, exe, "Red Alert", Log).ConfigureAwait(false);
            if (error.Length > 0) _updateError = error;
            else _updateReady = release.Tag;
        }
        finally { _updating = false; }
    }

    /// <summary>Update (or "Check now") pressed.</summary>
    private Reply StartUpdate(bool checkOnly)
    {
        if (_env.ExePath == null) return Say(false, "This copy of Red Alert can't update itself.");
        if (checkOnly || _latestRelease is not { } latest)
        {
            _ = Task.Run(CheckForUpdateAsync);
            return Say(true, "Checking for a new version…");
        }
        if (_updateReady != null) return Say(false, $"{Plain(_updateReady)} is ready: restart Red Alert to use it.");
        if (!UpdateAvailable) return Say(false, "Red Alert is up to date.");
        _ = Task.Run(InstallUpdateAsync);
        return Say(true, $"Downloading Red Alert {Plain(latest.Tag)}…");
    }

    private static string Plain(string tag) => tag.Replace(TagPrefix, "v");

    /// <summary>For Settings; looks for a new version every 30 minutes.</summary>
    private object UpdateState()
    {
        if (_env.ExePath != null && DateTime.UtcNow - _releaseChecked > TimeSpan.FromMinutes(30))
        {
            _releaseChecked = DateTime.UtcNow;
            _ = Task.Run(CheckForUpdateAsync);
        }
        return new
        {
            Supported = _env.ExePath != null,
            Available = UpdateAvailable ? Plain(_latestRelease!.Value.Tag) : null,
            Ready = _updateReady == null ? null : Plain(_updateReady),
            Busy = _updating,
            Checking = _checking,
            Error = _updateError,
        };
    }
}
