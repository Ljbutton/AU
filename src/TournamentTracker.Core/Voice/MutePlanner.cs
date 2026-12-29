namespace TournamentTracker.Voice;

public enum VoicePhase
{
    /// <summary>Not in a lobby (main menu, or not the host). Everyone talks.</summary>
    Menu,
    Lobby,
    Tasks,
    Meeting,
    GameOver,
}

public readonly record struct VoiceState(bool Mute, bool Deaf)
{
    public static readonly VoiceState Open = new(false, false);

    public override string ToString() => Mute ? (Deaf ? "muted+deafened" : "muted") : Deaf ? "deafened" : "open";
}

/// <summary>The automute rules: who may speak and hear in each phase of the game.</summary>
public static class MutePlanner
{
    public static VoiceState Plan(VoicePhase phase, bool alive, AutoMuteSettings s) => phase switch
    {
        VoicePhase.Tasks when alive => new(true, s.DeafenAliveDuringTasks),
        VoicePhase.Tasks => new(!s.DeadCanTalkDuringTasks, false),
        VoicePhase.Meeting => new(!alive && s.MuteDeadDuringMeetings, false),
        _ => VoiceState.Open,
    };
}
