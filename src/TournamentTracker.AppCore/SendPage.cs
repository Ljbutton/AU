namespace TournamentTracker.App;

/// <summary>The host's side of the broadcast feed (docs/broadcast-protocol.md).</summary>
public static class SendPage
{
    /// <summary>Share the Among Us window (the default) or the entire screen.</summary>
    public const string ShareWindow = "window", ShareScreen = "screen";

    /// <summary>Lower quality: 720p at 30 fps, and never more than this (kbps) to anyone watching.</summary>
    public const int LowQualityKbps = 2500;

    // The link's options this page sets itself (anything the mod put in for them is replaced).
    private static readonly string[] OwnOptions = { "displaysurface", "selfbrowsersurface", "surfaceswitching", "systemaudio", "maxvideobitrate", "mvb", "maxbitrate" };

    /// <summary>
    /// The mod's VDO.Ninja push link with what to share. VDO.Ninja's iframe does the screen share itself
    /// (getDisplayMedia, inside its page), so this page can't look at what was picked; these documented
    /// options of VDO.Ninja's (passed on to the browser's picker) do the next best thing:
    /// <list type="bullet">
    /// <item>window: the picker opens on its Window tab (displaysurface=window); this tab can't be picked
    /// (selfbrowsersurface=exclude); no "share system audio" box (systemaudio=exclude: a window share
    /// can't carry sound in Chrome anyway, and The Button's lobby voice sends the game sound).</item>
    /// <item>screen: the picker opens on Entire screen, where "Share system audio" can be ticked (for game
    /// sound when the lobby voice is off).</item>
    /// </list>
    /// Both let the host switch what's shared from the browser's bar (surfaceswitching=include).
    /// Lower quality: 720p (quality=1), 30 fps and at most <see cref="LowQualityKbps"/> (maxvideobitrate:
    /// VDO.Ninja's own cap on what it sends, whatever a viewer asks for), for a slow upload.
    /// </summary>
    public static string ShareUrl(string pushUrl, string? mode, bool lowQuality)
    {
        int q = pushUrl.IndexOf('?');
        if (q < 0) return pushUrl;
        var keep = pushUrl[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries).Where(p =>
        {
            string name = p.Split('=')[0].ToLowerInvariant();
            return !OwnOptions.Contains(name) && !(lowQuality && name is "quality" or "q" or "maxframerate" or "mfr");
        });
        return pushUrl[..(q + 1)] + string.Join("&", keep)
            + (mode == ShareScreen ? "&displaysurface=monitor" : "&displaysurface=window")
            + "&selfbrowsersurface=exclude&surfaceswitching=include"
            + (mode == ShareScreen ? "" : "&systemaudio=exclude")
            + (lowQuality ? $"&quality=1&maxframerate=30&maxvideobitrate={LowQualityKbps}" : "");
    }

    /// <summary>
    /// What the host does on the send page, in one sentence or two, for Home and the toast when sending
    /// starts: which share to pick, and where the game sound comes from.
    /// </summary>
    public static string Instructions(string? mode, bool voiceOn) => "In the page that opened, press the share button, " + (mode == ShareScreen, voiceOn) switch
    {
        (true, true) => "pick Entire screen and leave Share system audio unticked (The Button sends the game sound and lobby voice itself). Everything on that screen is sent, so the Among Us window is the private choice.",
        (true, false) => "pick Entire screen and tick Share system audio, so the caster gets the game sound. Everything on that screen is sent.",
        (false, true) => "open the Window tab and pick Among Us. The Button sends the game sound and lobby voice itself.",
        (false, false) => "open the Window tab and pick Among Us. A window share has no sound: turn on Send lobby voice on that page for the game sound (or share Entire screen with system audio instead).",
    } + " Leave the page open while you play.";

    /// <summary>
    /// The host's "send to the caster" page (SendPage.html), opened by The Button in their browser: VDO.Ninja
    /// shares the screen inside it, and the lobby's live data (events and snapshots from the
    /// mod) rides along on the same private connection, so only the caster, who has the
    /// password, ever receives it. Needs The Button's token (in the link it opens).
    /// </summary>
    public static string Html => UiFiles.Text(typeof(SendPage).Assembly, "ui/SendPage.html");
}
