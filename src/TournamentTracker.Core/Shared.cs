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

/// <summary>Reading JSON (Discord, the apps, saved files): a field that's missing or of another type is null, false or nothing.</summary>
public static class JsonRead
{
    /// <summary>The field, or an undefined element (every field of which is missing).</summary>
    public static JsonElement Get(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
    public static string? Str(this JsonElement e, string name) =>
        e.Get(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    public static double? Num(this JsonElement e, string name) =>
        e.Get(name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;
    public static int? Int(this JsonElement e, string name) =>
        e.Get(name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out int n) ? n : null;
    /// <summary>True only when the field is JSON true.</summary>
    public static bool Flag(this JsonElement e, string name) => e.Get(name).ValueKind == JsonValueKind.True;
    /// <summary>What's in an array field.</summary>
    public static IEnumerable<JsonElement> Items(this JsonElement e, string name) =>
        e.Get(name) is { ValueKind: JsonValueKind.Array } v ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();
}
