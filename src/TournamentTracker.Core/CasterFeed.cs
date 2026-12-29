using System.Security.Cryptography;

namespace TournamentTracker;

/// <summary>
/// "Send my game to the caster": the host shares their Among Us window through VDO.Ninja
/// (a free, private browser-to-browser video link), and the caster's copy of The Button
/// shows it. The link's name and password are random, kept for the tournament, and only
/// ever written in the "Live data" message in the private results channel, where the
/// organiser's view reads them.
/// </summary>
public sealed partial class TournamentSession
{
    public const string VdoNinja = "https://vdo.ninja/";

    /// <summary>Only hosts with a bot and the private results channel (whose live data the organiser reads) can send their game.</summary>
    public bool FeedAvailable => LivePublishOn;

    private bool FeedOn => _state.FeedOn && FeedAvailable;

    /// <summary>The page the host opens in their browser to share the game. Public for tests.</summary>
    public string FeedPushUrl
    {
        get
        {
            EnsureFeedId();
            string label = LobbyLabel();
            // Full HD at up to 60 fps, so the caster's replays can zoom in and stay sharp.
            return $"{VdoNinja}?push={_state.FeedId}&password={_state.FeedKey}&screenshare&quality=0&maxframerate=60&label={Uri.EscapeDataString(label.Length > 0 ? label : "Lobby")}";
        }
    }

    /// <summary>"id:password" for the live data while the host is sending their game.</summary>
    private string? FeedForLive => FeedOn && _state.FeedId != null ? _state.FeedId + ":" + _state.FeedKey : null;

    private void EnsureFeedId()
    {
        if (_state.FeedId != null && _state.FeedKey != null) return;
        _state.FeedId = "tt" + RandomText(14);
        _state.FeedKey = RandomText(16);
        SaveState();
    }

    private static string RandomText(int length)
    {
        const string letters = "abcdefghijkmnpqrstuvwxyz23456789";
        return new string(RandomNumberGenerator.GetBytes(length).Select(b => letters[b % letters.Length]).ToArray());
    }

    /// <summary>feed on / feed off (from The Button's "Send my game to the caster" switch).</summary>
    private void FeedCommand(string[] args)
    {
        if (!FeedAvailable)
        {
            Reply("Sending your game to the caster needs a bot and the private results channel (Red Alert channel) in the setup code.");
            return;
        }
        string arg = FirstWord(args);
        if (arg == "on") EnsureFeedId();
        if (arg is "on" or "off")
        {
            _state.FeedOn = arg == "on";
            SaveState();
        }
        Reply(_state.FeedOn
            ? "Sending your game to the caster. In the page that opened, press the share button, open the Window tab and pick Among Us. The Button sends the game sound and lobby voice itself. Leave the page open while you play."
            : "Not sending your game to the caster. Close the VDO.Ninja tab in your browser.");
    }
}
