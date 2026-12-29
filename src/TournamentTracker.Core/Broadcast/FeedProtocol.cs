namespace TournamentTracker.Broadcast;

/// <summary>
/// The broadcast feed, as one versioned contract between a host (the mod in their game, and their
/// Button's "send to the caster" page) and the broadcast app (Red Alert). Every message carries
/// <see cref="V"/> = <see cref="Version"/>. Readers ignore fields they don't know, so a newer host
/// never breaks an older reader; a host older than <see cref="Version"/> still works but is shown as
/// "host needs update". Field by field: docs/broadcast-protocol.md.
/// </summary>
public static class FeedProtocol
{
    /// <summary>This version of the contract. Raise it when a field changes meaning or a reader must know something new.</summary>
    public const int Version = 1;
    /// <summary>The field every message carries its version in.</summary>
    public const string V = "v";

    /// <summary>Message types.</summary>
    public static class Types
    {
        public const string Event = "event";    // something happened
        public const string Snap = "snap";      // the lobby's state, once a second
        public const string Track = "track";    // everyone's screen position, for replays, once a second
        public const string Replay = "replay";  // the game's replay (map positions and timeline), every 2 s, for the caster to keep
        public const string Voice = "voice";    // from the host's page: lobby voice status
        public const string Health = "health";  // from the host's page: is the screen share sending pictures
        public const string Skip = "skip";      // from the host's page: a stand-in for an old snap/track it dropped while the link was down
        public const string Host = "host";      // from the host's page: who's hosting (their Twitch channel), when it opens and when it changes
    }

    /// <summary>
    /// A Twitch channel name as a host typed it (with or without @, or as a twitch.tv link), or null
    /// when it isn't one (4–25 letters, digits or _; Twitch allows 3 for old accounts).
    /// </summary>
    public static string? TwitchHandle(string? s)
    {
        s = (s ?? "").Trim().TrimStart('@');
        int at = s.LastIndexOf("twitch.tv/", StringComparison.OrdinalIgnoreCase);
        if (at >= 0) s = s.Substring(at + 10).Split('/', '?')[0];
        return System.Text.RegularExpressions.Regex.IsMatch(s, "^[A-Za-z0-9_]{3,25}$") ? s : null;
    }

    /// <summary>A message's version (0 when it has none: a host from before versions).</summary>
    public static int VersionOf(JsonElement message) => message.Int(V) ?? 0;

    /// <summary>Messages the mod sends (the ones that say how up to date the host's game is).</summary>
    public static bool FromMod(string? type) => type is Types.Event or Types.Snap or Types.Track or Types.Replay;

    /// <summary>What to tell the caster about a host on <paramref name="version"/>, or null when it's current.</summary>
    public static string? NeedsUpdate(int version) =>
        version >= Version ? null : version == 0 ? "host needs update (their mod is from before the broadcast app)" : $"host needs update (feed v{version}, this app expects v{Version})";
}
