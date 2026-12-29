namespace TournamentTracker.App.Broadcast;

internal static class Maps
{
    /// <summary>Takes out every entry whose key this picks.</summary>
    public static void RemoveKeys<T>(this Dictionary<string, T> map, Func<string, bool> which)
    {
        foreach (var key in map.Keys.Where(which).ToList()) map.Remove(key);
    }
}
