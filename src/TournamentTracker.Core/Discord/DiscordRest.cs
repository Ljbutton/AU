using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Serialization;

namespace TournamentTracker.Discord;

public sealed class DiscordResult
{
    public bool Ok { get; set; }
    public int Status { get; set; }

    /// <summary>Discord's JSON error code, e.g. 40032 "Target user is not connected to voice".</summary>
    public int ErrorCode { get; set; }
    public string Body { get; set; } = "";

    public const int NotInVoice = 40032;

    public bool IsNotInVoice => ErrorCode == NotInVoice;
    public override string ToString() => Ok ? "OK" : $"HTTP {Status} ({ErrorCode}) {Body}";
}

/// <summary>
/// The handful of Discord REST calls the mod needs. No gateway connection: server mute,
/// member lookup and webhooks are all plain HTTPS (in the mod, through The Button: see
/// <see cref="ButtonBridge"/>). Rate limits are honoured per bucket
/// from Discord's headers, and 429s are retried after the advertised delay.
/// </summary>
public sealed class DiscordRest
{
    public const string UserAgent = "DiscordBot (https://github.com/Ljbutton/AU, 1.0)";
    private const int MaxAttempts = 5;

    /// <summary>
    /// On The Button's answer to the mod: Discord was never reached (no connection), so the
    /// request can be sent again without any risk of it happening twice.
    /// </summary>
    public const string NotSentHeader = "X-TT-Not-Sent";

    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly ILog _log;
    /// <summary>Until when each bucket's requests wait.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _held = new();
    /// <summary>The bucket for Discord's global limit, which holds every route at once.</summary>
    private const string Everything = "";
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public DiscordRest(HttpClient http, ILog log, string apiBase = "https://discord.com/api/v10",
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _log = log;
        _apiBase = apiBase;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// How long one request may take before it counts as failed (null: the HttpClient's own
    /// timeout). The desktop apps share an HttpClient made for big downloads (10 minutes),
    /// which is far too long to wait on Discord.
    /// </summary>
    public TimeSpan? RequestTimeout { get; set; }

    public static HttpClient CreateHttpClient(HttpMessageHandler? handler = null, int timeoutSeconds = 15)
    {
        var http = new HttpClient(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return http;
    }

    /// <summary>
    /// Server-mutes and/or server-deafens a member, asking for the state right before each try:
    /// a rate-limit wait can last seconds, and by then the game may want something else (a
    /// meeting ended), so the stale state is never sent.
    /// </summary>
    public Task<DiscordResult> SetVoiceStateAsync(string botToken, string guildId, string userId,
        Func<(bool Mute, bool Deaf)> state, string reason, CancellationToken ct = default) =>
        BotAsync(HttpMethod.Patch, $"/guilds/{guildId}/members/{userId}", botToken, () =>
        {
            var (mute, deaf) = state();
            return Body(new { mute, deaf })();
        }, reason, ct);

    /// <summary>Members whose username or server nickname starts with <paramref name="query"/>.</summary>
    public async Task<IReadOnlyList<VoiceMember>> SearchMembersAsync(string botToken, string guildId, string query)
    {
        var result = await BotAsync(HttpMethod.Get, $"/guilds/{guildId}/members/search?limit=10&query={Uri.EscapeDataString(query)}", botToken).ConfigureAwait(false);
        if (!result.Ok) return Array.Empty<VoiceMember>();
        using var doc = JsonDocument.Parse(result.Body);
        return doc.RootElement.EnumerateArray().Where(m => m.Get("user").Str("id") != null).Select(m => VoiceMember.Parse(m.Get("user").Str("id")!, "", m)).ToList();
    }

    /// <summary>
    /// Posts through a webhook. Only sent again when the first try surely never got there: a public
    /// game report or leaderboard would otherwise show twice.
    /// </summary>
    public Task<DiscordResult> ExecuteWebhookAsync(string webhookUrl, WebhookMessage message) =>
        WebhookAsync(HttpMethod.Post, webhookUrl, Waiting(webhookUrl), Body(message), idempotent: false);

    /// <summary>
    /// A webhook post with one file attached (the game's data, for the organiser's scheduled job).
    /// Unlike a plain webhook post it is sent again after a lost answer: every reader of the
    /// channel counts a game file once by its ID, so a second copy changes nothing, while a
    /// lost one would leave the game out of the standings.
    /// </summary>
    public Task<DiscordResult> ExecuteWebhookWithFileAsync(string webhookUrl, WebhookMessage message, string fileName, byte[] file)
    {
        var payload = JsonSerializer.SerializeToNode(message, WebhookMessage.JsonOptions)!;
        payload["attachments"] = JsonSerializer.SerializeToNode(Attachment(fileName));
        return WebhookAsync(HttpMethod.Post, webhookUrl, Waiting(webhookUrl), Body(payload, fileName, file));
    }

    /// <summary>Edits a message this webhook posted earlier.</summary>
    public Task<DiscordResult> EditWebhookMessageAsync(string webhookUrl, string messageId, WebhookMessage message) =>
        WebhookAsync(HttpMethod.Patch, webhookUrl, MessageUrl(webhookUrl, messageId), Body(message));

    public Task<DiscordResult> DeleteWebhookMessageAsync(string webhookUrl, string messageId) =>
        WebhookAsync(HttpMethod.Delete, webhookUrl, MessageUrl(webhookUrl, messageId));

    /// <summary>The channel a webhook posts into (the webhook URL is enough to ask). Null if Discord doesn't say.</summary>
    public async Task<string?> WebhookChannelAsync(string webhookUrl)
    {
        string url = webhookUrl.Split('?')[0];
        var result = await WebhookAsync(HttpMethod.Get, url, url).ConfigureAwait(false);
        return result.Ok ? Read(result.Body, e => e.Str("channel_id")) : null;
    }

    public Task<DiscordResult> PostMessageAsync(string botToken, string channelId, string content) => PostAsync(botToken, channelId, content);

    /// <summary>Posts a message with one file attached, as the bot.</summary>
    public Task<DiscordResult> PostFileAsync(string botToken, string channelId, string content, string fileName, byte[] file) =>
        PostAsync(botToken, channelId, content, fileName: fileName, file: file);

    /// <summary>Posts embeds as the bot (used by the scheduled preliminary job).</summary>
    public Task<DiscordResult> PostEmbedsAsync(string botToken, string channelId, WebhookMessage message) => PostAsync(botToken, channelId, null, message);

    private Task<DiscordResult> PostAsync(string botToken, string channelId, string? content, WebhookMessage? message = null, string? fileName = null, byte[]? file = null) =>
        BotAsync(HttpMethod.Post, $"/channels/{channelId}/messages", botToken, Body(new
        {
            content,
            embeds = message?.Embeds,
            components = message?.Components,
            allowed_mentions = new AllowedMentions(),
            attachments = fileName == null ? null : Attachment(fileName),
            // A one-off tag: with enforce_nonce, Discord answers a second try with the message the first
            // one made instead of posting it again, so a post whose answer was lost (a timeout, a 5xx)
            // can safely be sent again.
            nonce = Guid.NewGuid().ToString("N").Substring(0, 25),
            enforce_nonce = true,
        }, fileName, file));

    public Task<DiscordResult> EditEmbedsAsync(string botToken, string channelId, string messageId, WebhookMessage message) =>
        BotAsync(HttpMethod.Patch, $"/channels/{channelId}/messages/{messageId}", botToken,
            Body(new { embeds = message.Embeds, components = message.Components ?? new List<object>() }));

    public Task<DiscordResult> DeleteMessageAsync(string botToken, string channelId, string messageId) =>
        BotAsync(HttpMethod.Delete, $"/channels/{channelId}/messages/{messageId}", botToken);

    public Task<DiscordResult> AddReactionAsync(string botToken, string channelId, string messageId, string emoji) =>
        BotAsync(HttpMethod.Put, $"/channels/{channelId}/messages/{messageId}/reactions/{Uri.EscapeDataString(emoji)}/@me", botToken);

    /// <summary>The bot's own emojis (usable in any server), by name.</summary>
    public async Task<Dictionary<string, string>?> AppEmojisAsync(string botToken, string applicationId)
    {
        var result = await BotAsync(HttpMethod.Get, $"/applications/{applicationId}/emojis", botToken).ConfigureAwait(false);
        if (!result.Ok) return null;
        return Read(result.Body, root =>
        {
            var emojis = new Dictionary<string, string>();
            foreach (var e in root.Items("items"))
                if (e.Str("name") is string name && e.Str("id") is string id) emojis[name] = id;
            return emojis;
        });
    }

    /// <summary>Uploads a PNG as one of the bot's own emojis. Returns its ID.</summary>
    public async Task<string?> CreateAppEmojiAsync(string botToken, string applicationId, string name, byte[] png)
    {
        var result = await BotAsync(HttpMethod.Post, $"/applications/{applicationId}/emojis", botToken,
            Body(new { name, image = "data:image/png;base64," + Convert.ToBase64String(png) })).ConfigureAwait(false);
        return result.Ok ? MessageIdOf(result) : null;
    }

    /// <summary>Up to 100 messages, newest first, older than <paramref name="before"/> when given.</summary>
    public async Task<IReadOnlyList<ChannelMessage>?> GetMessagesAsync(string botToken, string channelId, string? before = null) =>
        (await ReadMessagesAsync(botToken, channelId, before).ConfigureAwait(false)).Messages;

    /// <summary>The channel's newest messages, or null with Discord's answer saying why not.</summary>
    public async Task<(IReadOnlyList<ChannelMessage>? Messages, DiscordResult Result)> ReadMessagesAsync(string botToken, string channelId, string? before = null)
    {
        var result = await BotAsync(HttpMethod.Get, $"/channels/{channelId}/messages?limit=100" + (before == null ? "" : "&before=" + before), botToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            _log.Warn($"Could not read Discord channel {channelId}: {result}");
            return (null, result);
        }
        using var doc = JsonDocument.Parse(result.Body);
        return (doc.RootElement.EnumerateArray().Select(ChannelMessage.Parse).ToList(), result);
    }

    /// <summary>One message by its ID, or null with Discord's answer saying why not (404: it was deleted).</summary>
    public async Task<(ChannelMessage? Message, DiscordResult Result)> GetMessageAsync(string botToken, string channelId, string messageId)
    {
        var result = await BotAsync(HttpMethod.Get, $"/channels/{channelId}/messages/{messageId}", botToken).ConfigureAwait(false);
        try { return (result.Ok ? Read(result.Body, ChannelMessage.Parse) : null, result); }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException) { return (null, result); }   // not a message
    }

    /// <summary>The bot's own name (for messages), or null.</summary>
    public async Task<string?> BotNameAsync(string botToken)
    {
        var result = await BotAsync(HttpMethod.Get, "/users/@me", botToken).ConfigureAwait(false);
        return result.Ok ? Read(result.Body, e => e.Str("username")) : null;
    }

    /// <summary>Downloads an attachment from Discord's CDN (the URL carries its own signature).</summary>
    public async Task<string?> DownloadAsync(string url)
    {
        try
        {
            using var timeout = Timeout(default);
            using var response = await _http.GetAsync(url, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false) : null;
        }
        catch (Exception e)
        {
            _log.Warn("Download failed: " + e.Message);
            return null;
        }
    }

    /// <summary>Replaces the bot's slash commands in one server with <paramref name="commands"/>.</summary>
    public Task<DiscordResult> PutGuildCommandsAsync(string botToken, string applicationId, string guildId, object[] commands) =>
        BotAsync(HttpMethod.Put, $"/applications/{applicationId}/guilds/{guildId}/commands", botToken, Body(commands));

    /// <summary>Answers a slash command; only the person who used it sees the answer (flag 64).</summary>
    public Task<DiscordResult> RespondToInteractionAsync(string interactionId, string interactionToken, string content)
    {
        string url = $"{_apiBase}/interactions/{interactionId}/{interactionToken}/callback";
        return WebhookAsync(HttpMethod.Post, url, url, Body(new { type = 4, data = new { content, flags = 64, allowed_mentions = new AllowedMentions() } }));
    }

    /// <summary>The ID of the message a webhook post (sent with wait=true) created.</summary>
    public static string? MessageIdOf(DiscordResult result) => Read(result.Body, e => e.Str("id"));

    private static string MessageUrl(string webhookUrl, string messageId)
    {
        int end = webhookUrl.IndexOf('?');
        if (end < 0) end = webhookUrl.Length;
        return webhookUrl.Substring(0, end).TrimEnd('/') + "/messages/" + messageId + webhookUrl.Substring(end);
    }

    /// <summary>A webhook address that makes Discord answer with the message it posted.</summary>
    private static string Waiting(string webhookUrl) => webhookUrl + (webhookUrl.Contains('?') ? "&" : "?") + "wait=true";

    private static object[] Attachment(string fileName) => new object[] { new { id = 0, filename = fileName } };

    /// <summary>
    /// A request's JSON, with one file attached when given. Written now, not when it's sent: the
    /// message may change while the request waits.
    /// </summary>
    private static Func<HttpContent> Body(object payload, string? fileName = null, byte[]? file = null)
    {
        string text = JsonSerializer.Serialize(payload, WebhookMessage.JsonOptions);
        return () =>
        {
            var json = new StringContent(text, Encoding.UTF8, "application/json");
            if (file == null) return json;
            var part = new ByteArrayContent(file);
            part.Headers.ContentType = new("application/json");
            return new MultipartFormDataContent { { json, "payload_json" }, { part, "files[0]", fileName! } };
        };
    }

    /// <summary>What <paramref name="read"/> finds in Discord's answer (nothing when it isn't JSON).</summary>
    private static T? Read<T>(string body, Func<JsonElement, T> read)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return read(doc.RootElement);
        }
        catch (JsonException) { return default; }
    }

    /// <summary>
    /// A request to Discord's API as the bot (<paramref name="path"/> goes after the API base). A bot's
    /// requests of one kind to one channel (server, application) share a rate-limit bucket.
    /// </summary>
    private Task<DiscordResult> BotAsync(HttpMethod method, string path, string botToken, Func<HttpContent>? content = null, string? reason = null, CancellationToken ct = default) =>
        SendAsync(() =>
        {
            var req = new HttpRequestMessage(method, _apiBase + path) { Content = content?.Invoke() };
            req.Headers.TryAddWithoutValidation("Authorization", "Bot " + botToken);
            if (reason != null) req.Headers.TryAddWithoutValidation("X-Audit-Log-Reason", reason);
            return req;
        }, $"{method} {botToken.GetHashCode()} {string.Join('/', path.Split('/').Take(3))}", ct);

    /// <summary>A request that needs no bot: its address is the key. One webhook's requests of one kind share a rate-limit bucket.</summary>
    private Task<DiscordResult> WebhookAsync(HttpMethod method, string webhookUrl, string url, Func<HttpContent>? content = null, bool idempotent = true) =>
        SendAsync(() => new HttpRequestMessage(method, url) { Content = content?.Invoke() }, $"{method} {webhookUrl}", default, idempotent);

    private CancellationTokenSource Timeout(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (RequestTimeout is TimeSpan limit) cts.CancelAfter(limit);
        return cts;
    }

    /// <param name="idempotent">
    /// False for a post that would show twice if sent again after Discord got it (a plain
    /// webhook message). Such a request is only sent again
    /// when it surely never got there (no connection, a rate limit, Discord saying it was too
    /// busy to take it); after a timeout or an unclear error it is reported as failed.
    /// </param>
    private async Task<DiscordResult> SendAsync(Func<HttpRequestMessage> makeRequest, string bucket, CancellationToken ct, bool idempotent = true)
    {
        bool waited = false;
        for (int attempt = 1; ; attempt++)
        {
            if (!waited)
            {
                var wait = HoldFor(bucket);
                if (wait > TimeSpan.Zero) await _delay(wait, ct).ConfigureAwait(false);
            }
            waited = false;

            HttpResponseMessage response;
            string body;
            try
            {
                using var timeout = Timeout(ct);
                using var request = makeRequest();
                response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                try { body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false); }
                catch (Exception) { response.Dispose(); throw; }
            }
            catch (Exception e) when (!ct.IsCancellationRequested && attempt < MaxAttempts && (idempotent || NeverSent(e)))
            {
                _log.Warn($"Discord request failed ({e.GetType().Name}: {e.Message}), retrying");
                await _delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
                continue;
            }
            catch (Exception e)
            {
                if (!idempotent && !ct.IsCancellationRequested && !NeverSent(e))
                    _log.Warn($"Discord didn't answer a post ({e.GetType().Name}: {e.Message}). It isn't sent again: it may have gone through, and twice would show it twice.");
                return new DiscordResult { Body = e.Message };
            }

            using (response)
            {
                // The Button isn't open: nothing went to Discord, and trying again won't help.
                if (response.Headers.Contains(ButtonBridge.OfflineHeader))
                    return new DiscordResult { Status = 503, Body = ButtonBridge.OfflineMessage };
                if (Header(response, "X-RateLimit-Remaining") == "0" && Seconds(response, "X-RateLimit-Reset-After") is double reset)
                    Hold(bucket, TimeSpan.FromSeconds(reset));
                int status = (int)response.StatusCode;

                if (status == 429 && attempt < MaxAttempts)
                {
                    var retry = TimeSpan.FromSeconds(Read(body, e => e.Num("retry_after")) is double seconds
                        ? Math.Max(0.05, seconds)
                        : Seconds(response, "Retry-After") ?? 1);
                    bool global = Header(response, "X-RateLimit-Global").Same("true") || Read(body, e => e.Flag("global"));
                    // Every request in the bucket (or, for Discord's global limit, every request)
                    // waits it out, not only this one: the other lanes would just be turned away too.
                    Hold(global ? Everything : bucket, retry);
                    _log.Warn($"Discord rate limit hit{(global ? " (global)" : "")}, waiting {retry.TotalSeconds:0.##}s");
                    await _delay(retry, ct).ConfigureAwait(false);
                    waited = true;
                    continue;
                }

                // 503: Discord was too busy to take it in; The Button marks the answers where it
                // never reached Discord. Any other 5xx (a 502 or 504 timeout on the way, a 500)
                // may have come after the post was made.
                bool safe = idempotent || status == 503 || response.Headers.Contains(NotSentHeader);
                if (status >= 500 && attempt < MaxAttempts && safe)
                {
                    await _delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
                    continue;
                }
                if (status >= 500 && !safe)
                    _log.Warn($"Discord answered a post with HTTP {status}. It isn't sent again: it may have gone through, and twice would show it twice.");

                return new DiscordResult
                {
                    Ok = response.IsSuccessStatusCode,
                    Status = status,
                    ErrorCode = response.IsSuccessStatusCode ? 0 : Read(body, e => e.Int("code")) ?? 0,
                    Body = body,
                };
            }
        }
    }

    /// <summary>The request failed before anything reached Discord (no connection, no address).</summary>
    private static bool NeverSent(Exception e) =>
        e is HttpRequestException { InnerException: System.Net.Sockets.SocketException };

    /// <summary>How long a request in this bucket has to wait now (Discord's global limit included).</summary>
    private TimeSpan HoldFor(string bucket)
    {
        DateTime own = _held.GetValueOrDefault(bucket), all = _held.GetValueOrDefault(Everything);
        return (own > all ? own : all) - DateTime.UtcNow;
    }

    /// <summary>
    /// Holds the bucket until at least <paramref name="wait"/> from now. A hold only ever gets
    /// longer and runs out by itself: with several requests on the wire at once, an older
    /// answer that still had room must not lift the hold a newer one set.
    /// </summary>
    private void Hold(string bucket, TimeSpan wait)
    {
        var until = DateTime.UtcNow + wait;
        _held.AddOrUpdate(bucket, until, (_, old) => old > until ? old : until);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static double? Seconds(HttpResponseMessage response, string header) =>
        double.TryParse(Header(response, header), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
}

public sealed class ChannelMessage
{
    public string Id { get; set; } = "";
    public string ChannelId { get; set; } = "";
    public string Content { get; set; } = "";
    public string AuthorId { get; set; } = "";
    public bool AuthorIsBot { get; set; }
    /// <summary>Posted through a webhook (Discord marks those as bots too).</summary>
    public bool FromWebhook { get; set; }
    /// <summary>
    /// Posted by a bot account, as The Button posts organiser changes: the only messages the mods take
    /// changes from. Not a person, and not a webhook (anyone holding a webhook's link can post through it).
    /// </summary>
    public bool FromBotAccount => AuthorIsBot && !FromWebhook;
    public int Embeds { get; set; }
    public string? EmbedTitle { get; set; }
    public string? EmbedDescription { get; set; }
    public string? EmbedFooter { get; set; }
    public List<(string FileName, string Url)> Attachments { get; set; } = new();

    internal static ChannelMessage Parse(JsonElement e)
    {
        var embeds = e.Items("embeds").ToList();
        var first = embeds.FirstOrDefault();
        var author = e.Get("author");
        return new ChannelMessage
        {
            Id = e.GetProperty("id").GetString() ?? "",
            ChannelId = e.Str("channel_id") ?? "",
            Content = e.Str("content") ?? "",
            Embeds = embeds.Count,
            EmbedTitle = first.Str("title"),
            EmbedDescription = first.Str("description"),
            EmbedFooter = first.Get("footer").Str("text"),
            FromWebhook = !string.IsNullOrEmpty(e.Str("webhook_id")),
            AuthorId = author.Str("id") ?? "",
            AuthorIsBot = author.Flag("bot"),
            Attachments = e.Items("attachments").Select(f => (f.GetProperty("filename").GetString() ?? "", f.GetProperty("url").GetString() ?? "")).ToList(),
        };
    }
}

public sealed class WebhookMessage
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [JsonPropertyName("username")] public string? Username { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }
    [JsonPropertyName("embeds")] public List<Embed>? Embeds { get; set; }

    /// <summary>Buttons and menus. Only messages the bot posts itself can have them (not webhooks).</summary>
    [JsonPropertyName("components")] public List<object>? Components { get; set; }

    /// <summary>Stops a player named "@everyone" from pinging the server.</summary>
    [JsonPropertyName("allowed_mentions")] public AllowedMentions AllowedMentions { get; set; } = new();
}

public sealed class AllowedMentions
{
    [JsonPropertyName("parse")] public List<string> Parse { get; set; } = new();
    /// <summary>The only users this message may ping.</summary>
    [JsonPropertyName("users")] public List<string>? Users { get; set; }
}

public sealed class Embed
{
    public const int TitleLimit = 256;
    public const int DescriptionLimit = 4096;
    public const int FieldValueLimit = 1024;

    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("color")] public int? Color { get; set; }
    [JsonPropertyName("fields")] public List<EmbedField>? Fields { get; set; }
    [JsonPropertyName("footer")] public EmbedFooter? Footer { get; set; }
    [JsonPropertyName("timestamp")] public string? Timestamp { get; set; }
}

public sealed class EmbedField
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("value")] public string Value { get; set; } = "";
    [JsonPropertyName("inline")] public bool Inline { get; set; }
}

public sealed class EmbedFooter
{
    [JsonPropertyName("text")] public string Text { get; set; } = "";
}
