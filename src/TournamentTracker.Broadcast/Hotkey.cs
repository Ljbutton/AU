namespace TournamentTracker.App.Broadcast;

/// <summary>
/// A key that works from any window (Windows' RegisterHotKey), written as "Ctrl+Shift+M": modifiers, then
/// one key (A–Z, 0–9, F1–F24 or a named one). Needs a modifier, unless it's an F key or Pause.
/// </summary>
public static class Hotkey
{
    public const string DefaultMuteAll = "Ctrl+Shift+M";
    public const int Alt = 1, Ctrl = 2, Shift = 4, Win = 8, NoRepeat = 0x4000;

    private const int Pause = 0x13;
    private static readonly (string Name, int Key)[] Named =
    {
        ("Pause", Pause), ("Space", 0x20), ("PageUp", 0x21), ("PageDown", 0x22), ("End", 0x23), ("Home", 0x24), ("Insert", 0x2D), ("Delete", 0x2E),
    };

    public static bool TryParse(string? text, out int modifiers, out int key, out string normal)
    {
        modifiers = 0; key = 0; normal = "";
        var parts = (text ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
        foreach (var p in parts[..^1])
        {
            int held = p.ToLowerInvariant() switch { "ctrl" or "control" => Ctrl, "shift" => Shift, "alt" => Alt, "win" or "windows" or "meta" => Win, _ => 0 };
            if (held == 0) return false;
            modifiers |= held;
        }
        string k = parts[^1], name;
        if (k.Length == 1 && char.IsAsciiLetterOrDigit(k[0])) { key = char.ToUpperInvariant(k[0]); name = k.ToUpperInvariant(); }
        else if (k[0] is 'F' or 'f' && int.TryParse(k.Substring(1), out int f) && f is >= 1 and <= 24) { key = 0x6F + f; name = "F" + f; }
        else (name, key) = Named.FirstOrDefault(n => n.Name.Same(k));
        bool alone = key is Pause or >= 0x70 and <= 0x87;       // Pause, or F1–F24
        if (key == 0 || modifiers == 0 && !alone) return false;
        int mods = modifiers;
        normal = string.Join("+", new[] { (Ctrl, "Ctrl"), (Shift, "Shift"), (Alt, "Alt"), (Win, "Win") }.Where(m => (mods & m.Item1) != 0).Select(m => m.Item2).Append(name));
        return true;
    }
}
