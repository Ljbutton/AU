namespace TournamentTracker.App.Broadcast;

/// <summary>What the Twitch side does, in twitch.json next to The Button's other files.</summary>
public sealed class TwitchSettings
{
    public const string FileName = "twitch.json";

    /// <summary>The master switch: nothing goes to Twitch (and nothing starts by itself).</summary>
    public bool Off { get; set; }
    /// <summary>Your Twitch application's Client ID (dev.twitch.tv → Your Console → Register, client type Public).</summary>
    public string ClientId { get; set; } = "";
    /// <summary>Fake Twitch: polls, predictions, chat votes and redemptions are made up here; nothing is sent.</summary>
    public bool TestMode { get; set; }
    /// <summary>Your stream delay: every action waits this long after what it follows (0: no delay).</summary>
    public double DelaySeconds { get; set; }
    /// <summary>The lobby predictions are about: one picked here, or empty for the one on stream (else the top one).</summary>
    public string Featured { get; set; } = "";

    /// <summary>A game's prediction stays open this long after it starts (Twitch allows 30–1800 s).</summary>
    public int PredictionSeconds { get; set; } = 90;
    /// <summary>The "who's the impostor?" poll and the !sus vote run this long into a meeting (polls: 15–1800 s).</summary>
    public int MeetingSeconds { get; set; } = 40;
    /// <summary>"auto" (a poll with up to 5 players alive, else !sus), "poll", "chat" or "both".</summary>
    public string MeetingMode { get; set; } = "auto";
    /// <summary>Say whether chat was right straight after the ejection. Only when the lobbies confirm ejects; otherwise it's said when the game ends.</summary>
    public bool RevealAtEject { get; set; }
    public int LobbyPollSeconds { get; set; } = 60;
    /// <summary>"Which lobby next?" at most this often (minutes), in a calm moment.</summary>
    public int LobbyPollEveryMinutes { get; set; } = 8;
    public int MvpPollSeconds { get; set; } = 90;
    public int ReplayCost { get; set; } = 2000;
    public int ShoutoutCost { get; set; } = 1000;
    /// <summary>More words the shoutout filter turns away (a short list is built in).</summary>
    public List<string> BannedWords { get; set; } = new();

    /// <summary>Each feature on or off.</summary>
    public Dictionary<string, bool> Features { get; set; } = new();
    /// <summary>Which start by themselves (the rest from the caster tab).</summary>
    public Dictionary<string, bool> Auto { get; set; } = new();

    /// <summary>The features (all on unless switched off), as the caster tab names them.</summary>
    public static readonly Dictionary<string, string> FeatureNames = new()
    {
        ["predictions"] = "Game predictions", ["roundPredictions"] = "Round predictions", ["meetingPolls"] = "Who's the impostor? poll",
        ["chatVote"] = "!sus chat vote", ["lobbyPoll"] = "Which lobby next?", ["mvpPoll"] = "Round MVP poll",
        ["replayReward"] = "Request a replay (points)", ["shoutoutReward"] = "Shoutout a player (points)", ["detectives"] = "Chat Detective",
    };

    public bool Feature(string name) => !Off && Features.GetValueOrDefault(name);
    public bool AutoOn(string name) => !Off && Auto.GetValueOrDefault(name);

    public static TwitchSettings Load(string? path)
    {
        var s = Files.ReadJson<TwitchSettings>(path, JsonAs.Edited) ?? new TwitchSettings();
        // What the file doesn't have (a feature added since, a hand edit) is as it comes.
        s.Features ??= new();
        s.Auto ??= new();
        s.BannedWords ??= new();
        foreach (var name in FeatureNames.Keys) s.Features.TryAdd(name, true);
        foreach (var (name, on) in new[] { ("predictions", true), ("meetings", true), ("lobbyPoll", false), ("mvpPoll", true) }) s.Auto.TryAdd(name, on);
        if (path != null && !File.Exists(path)) s.Save(path);
        return s;
    }

    public void Save(string? path) => Files.SaveJson(path, this, JsonAs.Edited);
}
