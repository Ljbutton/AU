using System.Net.Sockets;

namespace TournamentTracker.Control;

/// <summary>Just enough HTTP/1.1 for the local API: one request per connection.</summary>
public static class HttpRequest
{
    /// <summary>The longest header taken (request line, headers and the blank line).</summary>
    private const int MaxHeader = 16 * 1024;
    private static readonly byte[] BlankLine = Encoding.ASCII.GetBytes("\r\n\r\n");

    public static async Task<(string Method, string Path, Dictionary<string, string> Headers, string Body)> ReadAsync(NetworkStream stream)
    {
        var (method, path, headers, body) = await ReadRawAsync(stream, 1_000_000).ConfigureAwait(false);
        return (method, path, headers, Encoding.UTF8.GetString(body));
    }

    /// <summary>The same, with the body as bytes (files, up to <paramref name="limit"/>).</summary>
    /// <remarks>
    /// The header is read in chunks (a browser's usually arrives in one), not a byte at a time:
    /// read byte by byte, with the whole header turned back into text after every byte to look
    /// for its end, a 700-byte browser header took 700 reads and half a megabyte of garbage, on
    /// every request to the mod, The Button and Red Alert. Whatever arrived after the blank line
    /// is the start of the body; the rest of Content-Length is read after it.
    /// </remarks>
    public static async Task<(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)> ReadRawAsync(Stream stream, int limit)
    {
        var buffer = new byte[4096];
        int filled = 0, end = -1;
        while (true)
        {
            if (filled == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
            int n = await stream.ReadAsync(buffer, filled, buffer.Length - filled).ConfigureAwait(false);
            if (n == 0) break;                                  // closed before the blank line: what came is the header
            int from = Math.Max(0, filled - 3);                 // the blank line can straddle two reads
            filled += n;
            int blank = buffer.AsSpan(from, filled - from).IndexOf(BlankLine);
            if (blank >= 0) end = from + blank + BlankLine.Length;
            if (end >= 0 || filled > MaxHeader) break;
        }
        if (end > MaxHeader || (end < 0 && filled > MaxHeader)) throw new IOException("header too long");
        int headLength = end >= 0 ? end : filled;

        var lines = Encoding.Latin1.GetString(buffer, 0, headLength).Split("\r\n");
        var first = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
        }
        byte[] body = Array.Empty<byte>();
        if (headers.TryGetValue("content-length", out var len) && int.TryParse(len, out int length) && length > 0 && length < limit)
        {
            var data = new byte[length];
            // The body's first bytes may have come with the header.
            int read = Math.Min(filled - headLength, length);
            if (read > 0) Buffer.BlockCopy(buffer, headLength, data, 0, read);
            while (read < length)
            {
                int n = await stream.ReadAsync(data, read, length - read).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }
            body = read == length ? data : data.AsSpan(0, read).ToArray();
        }
        return (first[0], first.Length > 1 ? first[1] : "/", headers, body);
    }

    public static async Task WriteAsync(NetworkStream stream, int status, string type, byte[] body, string cache = "no-store")
    {
        string reason = status switch { 200 => "OK", 204 => "No Content", 401 => "Unauthorized", 404 => "Not Found", _ => "Error" };
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: {cache}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
        await stream.WriteAsync(body).ConfigureAwait(false);
    }

    public static string Query(string query, string name)
    {
        foreach (var pair in query.Split('&'))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0 && pair.Substring(0, eq) == name) return Uri.UnescapeDataString(pair.Substring(eq + 1));
        }
        return "";
    }
}
