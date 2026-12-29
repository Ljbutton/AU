using System.Text.Json.Serialization;

namespace TournamentTracker.App.Broadcast;

/// <summary>One thing that makes a lobby worth showing, and how much.</summary>
public sealed class PriorityRule
{
    /// <summary>What it adds to the lobby's score (0–100).</summary>
    public double Points { get; set; }
    /// <summary>For one-off plays: how long it stays at full points before it starts to fade.</summary>
    public double HoldSeconds { get; set; }
    /// <summary>For rules with a limit (seconds left, task %, players left, gap between teams).</summary>
    public double? Threshold { get; set; }
    public bool On { get; set; } = true;
    /// <summary>What the rule is, for whoever edits the file.</summary>
    public string Note { get; set; } = "";

    public PriorityRule() { }
    public PriorityRule(double points, double hold, double? threshold, string note)
    {
        Points = points; HoldSeconds = hold; Threshold = threshold; Note = note;
    }
}

/// <summary>The score where each tier starts.</summary>
public sealed class PriorityTiers
{
    public double MustShow { get; set; } = 90;
    public double VeryHigh { get; set; } = 70;
    public double High { get; set; } = 50;
    public double Medium { get; set; } = 25;
}

/// <summary>
/// Every weight and limit the caster's lobby ranking uses, in caster-priority.json next to
/// The Button's settings. Written with these defaults the first time; edit it and The Button
/// picks the changes up within a few seconds.
/// </summary>
public sealed class PriorityConfig
{
    public const string FileName = "caster-priority.json";

    public string Note { get; set; } =
        "Lobby ranking for the caster tab. Each rule adds Points (0-100) to a lobby's score. One-off plays (kills, ejections) " +
        "stay at full points for HoldSeconds, then halve every HalfLifeSeconds. States (danger, meeting) count while they last, " +
        "then fade the same way. A lobby's score is its biggest rule plus OthersShare of the rest, but never into a higher tier than its biggest rule.";

    /// <summary>After a play's hold, its points halve every this many seconds.</summary>
    public double HalfLifeSeconds { get; set; } = 6;
    /// <summary>The share of every rule but the biggest that's added on top (so two things at once rank above one).</summary>
    public double OthersShare { get; set; } = 0.15;
    /// <summary>A lobby that hasn't sent anything for this long is offline.</summary>
    public double OfflineAfterSeconds { get; set; } = 6;
    public PriorityTiers Tiers { get; set; } = new();

    public Dictionary<string, PriorityRule> Rules { get; set; } = Defaults();

    public static Dictionary<string, PriorityRule> Defaults() => new()
    {
        // MUST SHOW
        ["eject"] = new(100, 6, null, "Must show: an ejection (the reveal). A skipped or tied vote uses ejectSkipped."),
        ["gameEnd"] = new(100, 8, null, "Must show: the game ending."),
        ["winningKill"] = new(100, 6, null, "Must show: the kill that wins the game for the impostors."),
        // VERY HIGH
        ["danger"] = new(80, 0, null, "Very high: an impostor with kill ready next to a crewmate who's alone with them."),
        ["criticalSabotage"] = new(80, 0, 15, "Very high: reactor/O2 (or the like) with fewer than Threshold seconds left."),
        ["witnessedKill"] = new(80, 10, null, "Very high: a crewmate saw a kill (a meeting is probably coming)."),
        // HIGH
        ["oneKillFromWin"] = new(60, 0, null, "High: one more kill and the impostors win."),
        ["taskBar"] = new(60, 0, 85, "High: the task bar is at Threshold % or more."),
        ["finalPlayers"] = new(60, 0, 3, "High: Threshold or fewer players left alive."),
        ["meeting"] = new(60, 0, null, "High: a meeting is on."),
        ["witnessedVent"] = new(60, 6, null, "High: a crewmate saw an impostor vent."),
        // MEDIUM
        ["sabotage"] = new(35, 0, null, "Medium: any sabotage is on."),
        ["kill"] = new(40, 5, null, "Medium: a kill just happened (replay-worthy)."),
        ["closeCounts"] = new(35, 0, 2, "Medium: the crew are only Threshold players ahead of the impostors."),
        ["ejectSkipped"] = new(35, 4, null, "Medium: a vote with nobody ejected."),
        ["vent"] = new(25, 3, null, "Medium-low: an impostor vented."),
        ["gameStart"] = new(30, 4, null, "Medium-low: a game just started (the teams are set)."),
        // LOW
        ["inGame"] = new(12, 0, null, "Low: a game is running, nothing special."),
        ["lobby"] = new(3, 0, null, "Low: in the lobby, before the game or between rounds."),
    };

    public PriorityRule Rule(string key) => Rules.GetValueOrDefault(key) ?? new PriorityRule { On = false };

    /// <summary>The highest score a lobby can reach when its top play scores <paramref name="top"/>: just under the next tier.</summary>
    public double CeilingFor(double top) => TierOf(top) switch
    {
        "must" => 100,
        "veryHigh" => Tiers.MustShow - 0.1,
        "high" => Tiers.VeryHigh - 0.1,
        "medium" => Tiers.High - 0.1,
        _ => Tiers.Medium - 0.1,
    };

    public string TierOf(double score) =>
        score >= Tiers.MustShow ? "must" : score >= Tiers.VeryHigh ? "veryHigh" : score >= Tiers.High ? "high" : score >= Tiers.Medium ? "medium" : "low";

    private static readonly JsonSerializerOptions Json = new(JsonAs.Edited) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static PriorityConfig Parse(string json)
    {
        var c = JsonSerializer.Deserialize<PriorityConfig>(json, Json) ?? new PriorityConfig();
        // Rules missing from an older file get their defaults.
        c.Rules = new Dictionary<string, PriorityRule>(c.Rules ?? new(), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, rule) in Defaults()) c.Rules.TryAdd(key, rule);
        c.Tiers ??= new PriorityTiers();
        return c;
    }
}

/// <summary>The config file: written with defaults if missing, re-read when it changes. A broken file keeps the last good one.</summary>
public sealed class PriorityConfigFile : WatchedFile<PriorityConfig>
{
    public PriorityConfigFile(string? path) : base(path, file => file.Write(new PriorityConfig().ToJson()), PriorityConfig.Parse) { }
}
