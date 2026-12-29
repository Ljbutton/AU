namespace TournamentTracker;

public static class TextExtensions
{
    /// <summary>The same text, whatever the case.</summary>
    public static bool Same(this string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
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
