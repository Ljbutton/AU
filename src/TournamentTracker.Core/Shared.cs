namespace TournamentTracker;

public static class TextExtensions
{
    /// <summary>The same text, whatever the case.</summary>
    public static bool Same(this string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The only one with this name, else the only one whose name starts this way; null when it isn't clear who's meant.</summary>
    public static T? ByName<T>(this IReadOnlyCollection<T> all, string text, Func<T, string> name) where T : class
    {
        var exact = all.Where(x => name(x).Same(text)).ToList();
        if (exact.Count == 1) return exact[0];
        var starts = all.Where(x => name(x).StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToList();
        return starts.Count == 1 ? starts[0] : null;
    }

    /// <summary>"1 game", "3 games".</summary>
    public static string Of(this int count, string thing) => $"{count} {thing}{(count == 1 ? "" : "s")}";

    /// <summary>With a capital first letter.</summary>
    public static string Cap(this string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);
}

/// <summary>The JSON settings used all over: what the pages and apps say to each other, and files.</summary>
public static class JsonAs
{
    public static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    /// <summary>A file the app keeps.</summary>
    public static readonly JsonSerializerOptions CamelFile = new(Camel) { WriteIndented = true };
    /// <summary>A file people edit by hand: comments and trailing commas are fine.</summary>
    public static readonly JsonSerializerOptions Edited = new(CamelFile) { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
}
