namespace TournamentTracker.App;

/// <summary>
/// Reading JSON from elsewhere: a property's value when it's there and of the right kind, else null (or
/// false). An element that isn't an object simply has none.
/// </summary>
public static class JsonRead
{
    public static JsonElement? Get(this JsonElement e, string name, JsonValueKind kind) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == kind ? v : null;

    public static JsonElement? Obj(this JsonElement e, string name) => e.Get(name, JsonValueKind.Object);
    public static string? Str(this JsonElement e, string name) => e.Get(name, JsonValueKind.String)?.GetString();
    /// <summary>True only when the property is JSON true.</summary>
    public static bool Flag(this JsonElement e, string name) => e.Get(name, JsonValueKind.True) != null;
}
