using System.Globalization;
using System.Text.RegularExpressions;

namespace TournamentTracker.App.Broadcast;

/// <summary>
/// "Starting soon": the screen before the show (the TT Starting Soon scene). A countdown to a start time
/// the caster sets (a time, or in so many minutes), the tournament's name and logo, the break sponsors
/// taking turns and a line of the caster's own. At zero it says "Starting now" and stays: it never
/// switches by itself (nothing automatic runs while it's on); the caster Takes a lobby to start.
/// </summary>
public sealed partial class CasterDesk
{
    /// <summary>The longest line of text on the screen.</summary>
    public const int SoonTextMax = 120;

    private DateTime? _soonAt;
    private string _soonText = "";

    /// <summary>The desk's clock (the graphics' sponsor turns go by it).</summary>
    internal DateTime Now => _clock();

    /// <summary>When the show starts (UTC), for the countdown; null: no countdown.</summary>
    public DateTime? SoonAt { get { lock (_lock) return _soonAt; } }
    /// <summary>The caster's line on the screen ("" for none).</summary>
    public string SoonText { get { lock (_lock) return _soonText; } }

    /// <summary>The countdown's start time (null clears it).</summary>
    public void SetSoonAt(DateTime? at)
    {
        lock (_lock) _soonAt = at;
        Touch();
    }

    /// <summary>The line on the screen: one line, at most <see cref="SoonTextMax"/> characters ("" clears it).</summary>
    public string SetSoonText(string? text)
    {
        string t = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        if (t.Length > SoonTextMax) t = t[..SoonTextMax].TrimEnd();
        lock (_lock) _soonText = t;
        Touch();
        return t;
    }

    /// <summary>Seconds to the start (0 once it's passed: "Starting now"), or null with no start time.</summary>
    public int? SoonLeft() => SoonAt is { } at ? SecondsTo(at) : null;

    /// <summary>For the desk page: on stream or not, the start time, seconds left and the line.</summary>
    public object SoonState() => new { On = OnAir.Layout == "soon", At = SoonAt?.ToString("o"), Left = SoonLeft(), Text = SoonText };

    /// <summary>
    /// A start time as the caster types it: minutes from now ("10", "in 10", "10 min") or a time of day in
    /// <paramref name="zone"/> ("19:30", "7:30pm"; one that's passed today is tomorrow's). Null when it
    /// isn't one of those.
    /// </summary>
    public static DateTime? ParseStart(string? value, DateTime utcNow, TimeZoneInfo zone)
    {
        string v = (value ?? "").Trim().ToLowerInvariant();
        var mins = Regex.Match(v, @"^(?:in\s*)?(\d{1,4})\s*(?:m|min|mins|minute|minutes)?$");
        static int Int(Group g) => int.Parse(g.Value, CultureInfo.InvariantCulture);
        if (mins.Success) return Int(mins.Groups[1]) is <= 24 * 60 and var n ? utcNow.AddMinutes(n) : null;
        var time = Regex.Match(v, @"^(\d{1,2})(?:[:.](\d{2}))?\s*(am|pm)?$");
        Group minutes = time.Groups[2], half = time.Groups[3];
        if (!minutes.Success && !half.Success) return null;
        int h = Int(time.Groups[1]), m = minutes.Success ? Int(minutes) : 0;
        if (half.Success)
        {
            if (h is < 1 or > 12) return null;
            h = h % 12 + (half.Value == "pm" ? 12 : 0);
        }
        if (h > 23 || m > 59) return null;
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), zone);
        var start = local.Date.AddHours(h).AddMinutes(m);
        if (start <= local) start = start.AddDays(1);
        // A time the clocks skip that night (going forward an hour) isn't one.
        try { return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(start, DateTimeKind.Unspecified), zone); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>
    /// The Stream Deck's (and the desk's) Starting soon settings from a link's query: in=MINUTES or
    /// at=TIME sets the countdown (in= or at= empty clears it), text= the line. What it did, or why not.
    /// </summary>
    public (bool Ok, string Message) SetSoon(string? inMinutes, string? at, string? text, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var said = new List<string>();
        if ((inMinutes ?? at) is { } when)
        {
            DateTime? start = when.Trim().Length == 0 ? null : ParseStart(when, _clock(), zone);
            if (start == null && when.Trim().Length > 0) return (false, "Type minutes (10) or a time (19:30).");
            SetSoonAt(start);
            said.Add(start is { } s ? $"starts at {TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(s, DateTimeKind.Utc), zone):HH:mm}" : "no countdown");
        }
        if (text != null) { string t = SetSoonText(text); said.Add(t.Length == 0 ? "no text" : $"text \"{t}\""); }
        return (true, said.Count == 0 ? "Nothing to change." : "Starting soon: " + string.Join(", ", said) + ".");
    }
}
