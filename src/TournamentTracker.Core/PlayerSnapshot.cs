namespace TournamentTracker;

/// <summary>What the plugin reads off one player at a point in time.</summary>
public sealed class PlayerSnapshot
{
    public byte PlayerId { get; set; }

    /// <summary>Stable identity across games: the friend code, or the name when there is none (local games).</summary>
    public string Key { get; set; } = "";

    public string Name { get; set; } = "";
    public int ColorId { get; set; }
    public string Role { get; set; } = "Crewmate";
    public bool IsImpostor { get; set; }
    public bool IsDead { get; set; }
    public bool Disconnected { get; set; }
    public int TasksCompleted { get; set; }
    public int TasksTotal { get; set; }
    public int LongTasksCompleted { get; set; }
    public int LongTasksTotal { get; set; }

    public bool IsHost { get; set; }

    public bool IsAlive => !IsDead && !Disconnected;

    public static string MakeKey(string? friendCode, string name) =>
        string.IsNullOrWhiteSpace(friendCode) ? "name:" + name.Trim().ToLowerInvariant() : friendCode!.Trim().ToLowerInvariant();

    public override string ToString() => $"{Colors.Name(ColorId)} ({Name})";
}

public static class Colors
{
    private static readonly string[] Names =
    {
        "Red", "Blue", "Green", "Pink", "Orange", "Yellow", "Black", "White", "Purple",
        "Brown", "Cyan", "Lime", "Maroon", "Rose", "Banana", "Gray", "Tan", "Coral",
    };

    public static string Name(int colorId) =>
        colorId >= 0 && colorId < Names.Length ? Names[colorId] : "Color" + colorId;

    public static int? Parse(string text)
    {
        int i = Array.FindIndex(Names, n => n.Same(text.Same("grey") ? "gray" : text));
        return i < 0 ? null : i;
    }
}

public static class Maps
{
    private static readonly string[] Names = { "The Skeld", "MIRA HQ", "Polus", "dlekS ehT", "Airship", "The Fungle" };

    public static string Name(int mapId) => mapId >= 0 && mapId < Names.Length ? Names[mapId] : "Map " + mapId;

    /// <summary>The map's number by its name, or -1.</summary>
    public static int IdOf(string name) => Array.IndexOf(Names, name);
}
