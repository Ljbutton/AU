using System.Reflection;
using System.Text.RegularExpressions;

namespace TournamentTracker.App;

/// <summary>
/// The files built into an app (its pages, and what both apps take from The Button's ui folder: the
/// fonts, crewmate heads and the pages' shared look and script), served the same way by both.
/// </summary>
public static class UiFiles
{
    private static readonly Regex Font = new(@"^/fonts/[a-z0-9-]+\.woff2$");
    private static readonly Regex Crew = new(@"^/crew/\d{1,2}\.png$");

    /// <summary>A text file built into <paramref name="assembly"/>; "" when there's none.</summary>
    public static string Text(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name);
        if (stream == null) return "";
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>A file built into <paramref name="assembly"/>; empty when there's none.</summary>
    public static byte[] Bytes(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name);
        if (stream == null) return Array.Empty<byte>();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>The font or crewmate head <paramref name="route"/> asks for; null for any other route, or one that isn't built in.</summary>
    public static (string Type, byte[] Body)? Asset(Assembly assembly, string route) =>
        Served(assembly, route, Font.IsMatch(route) ? "font/woff2" : Crew.IsMatch(route) ? "image/png" : null);

    /// <summary>/base.css and /base.js, the look and script both apps' own pages share, and The Button's logo; null for any other route, or one that isn't built in.</summary>
    public static (string Type, byte[] Body)? Base(Assembly assembly, string route) => Served(assembly, route, route switch
    {
        "/base.css" => "text/css; charset=utf-8",
        "/base.js" => "text/javascript; charset=utf-8",
        "/logo.png" => "image/png",
        _ => null,
    });

    /// <summary>These are served from the ui folder by the same path as their route.</summary>
    private static (string Type, byte[] Body)? Served(Assembly assembly, string route, string? type) =>
        type != null && Bytes(assembly, "ui" + route) is { Length: > 0 } bytes ? (type, bytes) : null;
}
