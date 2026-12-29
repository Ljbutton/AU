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

/// <summary>Reading JSON (Discord, the apps, saved files): a field that's missing or of another type is null, false or nothing.</summary>
public static class JsonRead
{
    /// <summary>The text as JSON; null when it isn't (or there's none).</summary>
    public static JsonElement? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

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
    /// <summary>The field when it's of this kind, else null.</summary>
    public static JsonElement? Get(this JsonElement e, string name, JsonValueKind kind) => e.Get(name) is var v && v.ValueKind == kind ? v : null;
    public static JsonElement? Obj(this JsonElement e, string name) => e.Get(name, JsonValueKind.Object);
    /// <summary>What's in an array field.</summary>
    public static IEnumerable<JsonElement> Items(this JsonElement e, string name) =>
        e.Get(name) is { ValueKind: JsonValueKind.Array } v ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();
}
