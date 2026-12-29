using System.Text.Json.Serialization;
using TournamentTracker.Voice;

namespace TournamentTracker.Broadcast;

/// <summary>One player as the host's game sees them this frame.</summary>
public sealed class FeedPlayer
{
    public byte Id { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public bool Dead { get; set; }
    public bool InVent { get; set; }
    public bool Disconnected { get; set; }
    /// <summary>The room they're standing in (the game's room name), or null in a corridor.</summary>
    public string? Room { get; set; }
}

/// <summary>A sabotage that's on right now. <see cref="TimeLeft"/> is set for reactor, O2 and the like.</summary>
public sealed class FeedSabotage
{
    public string System { get; set; } = "";
    public float? TimeLeft { get; set; }
    /// <summary>How far the fix is (0–1): hands on the reactor panels, O2 codes entered. Null when the game doesn't say.</summary>
    public float? Fixing { get; set; }
}

/// <summary>What the host's camera shows, in world units: its centre and half its width and height.</summary>
public sealed class FeedCamera
{
    public float X { get; set; }
    public float Y { get; set; }
    public float HalfWidth { get; set; }
    public float HalfHeight { get; set; }
}

/// <summary>Where something happened: world position, room, and the camera at that moment.</summary>
public sealed class FeedPlace
{
    public float X { get; set; }
    public float Y { get; set; }
    public string? Room { get; set; }
    public FeedCamera? Camera { get; set; }
}

/// <summary>Everything the plugin reads from the game each tick (5 times a second).</summary>
public sealed class FeedFrame
{
    public VoicePhase Phase { get; set; }
    public List<FeedPlayer> Players { get; set; } = new();
    public List<FeedSabotage> Sabotages { get; set; } = new();
    public FeedCamera? Camera { get; set; }
    /// <summary>The lobby's kill cooldown setting, in seconds.</summary>
    public float KillCooldown { get; set; } = 25;
    /// <summary>The lobby's kill distance setting, in world units (short 1, medium 1.8, long 2.5).</summary>
    public float KillDistance { get; set; } = 1.8f;
}

/// <summary>
/// What the referee ghost (the spectator, whose screen goes to the caster) sees drawn on the
/// map. Only ever drawn on that one game: nothing is sent to any player.
/// </summary>
public sealed class SpectatorSettings
{
    /// <summary>The whole map lit, every player shown (impostors in vents stay hidden in them).</summary>
    public bool Lit { get; set; } = true;
    /// <summary>"off", "focus" (every living crewmate's real vision, or just the picked one's, the rest dimmed) or "rings" (everyone's vision outline).</summary>
    public string Vision { get; set; } = "focus";
    /// <summary>"!" over anyone close enough to report a body.</summary>
    public bool Report { get; set; } = true;
    /// <summary>A small eye by a crewmate's name while an impostor is in their sight.</summary>
    public bool Eye { get; set; } = true;
    /// <summary>The one crewmate whose vision is shown, or null for every crewmate's (cleared when a new game starts).</summary>
    public int? Focus { get; set; }
    /// <summary>How much darker everything outside the crewmates' vision is (0–1).</summary>
    public float Dim { get; set; } = 0.22f;
    /// <summary>
    /// The player camera: a second picture, sent with the host's game, that follows one player
    /// up close (turned on from Red Alert; the host has no switch for it).
    /// </summary>
    [JsonIgnore]
    public bool Cam { get => !CamOff; set => CamOff = !value; }
    /// <summary>Saved as "off" so it's on by default, also for a game saved before it existed.</summary>
    public bool CamOff { get; set; }
    /// <summary>
    /// Who the player camera follows, or null to pick by itself (an impostor closing in, else whoever
    /// is busy). For one game only: player ids are used again in the next game, so a new game clears
    /// it (as Red Alert drops its pick then), and it isn't saved.
    /// </summary>
    [JsonIgnore]
    public int? CamPlayer { get; set; }
    /// <summary>
    /// The player camera is what's on stream for this lobby (Red Alert says so): the host's game
    /// sound is then what the followed player would hear. Otherwise it's the whole map's
    /// (alarms and kills). Not saved: it follows the stream.
    /// </summary>
    [JsonIgnore]
    public bool CamAudio { get; set; }
}
