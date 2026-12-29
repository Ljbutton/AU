using System.Net;

namespace TournamentTracker.App.Broadcast;

/// <summary>Twitch's own limits (Helix), so nothing is sent that it would turn down.</summary>
public static class TwitchLimits
{
    public const int PollTitle = 60, PollMaxChoices = 5, PollMinSeconds = 15, PollMaxSeconds = 1800;
    public const int PredictionTitle = 45, MaxOutcomes = 10, PredictionMinSeconds = 30, PredictionMaxSeconds = 1800;
    /// <summary>How long a poll's choice or a prediction's outcome may be.</summary>
    private const int Choice = 25;
    public const int RewardTitle = 45, RewardPrompt = 200, ChatMessage = 500;

    public static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
    public static int Clamp(int v, int min, int max) => Math.Clamp(v, min, max);
    public static int PollSeconds(int s) => Math.Clamp(s, PollMinSeconds, PollMaxSeconds);
    public static int PredictionSeconds(int s) => Math.Clamp(s, PredictionMinSeconds, PredictionMaxSeconds);

    /// <summary>The first <paramref name="most"/> choice titles, cut to fit and kept apart (Twitch refuses two the same).</summary>
    public static List<string> Choices(IEnumerable<string> titles, int most)
    {
        var list = new List<string>();
        foreach (var t in titles.Take(most))
        {
            string c = Cut(t, Choice);
            for (int n = 2; list.Contains(c, StringComparer.OrdinalIgnoreCase); n++) c = Cut(t, Choice - 2 - n.ToString().Length) + " " + n;
            list.Add(c);
        }
        return list;
    }
}

/// <param name="BroadcasterType">"partner", "affiliate" or "" (polls, predictions and channel points need one of the first two).</param>
public sealed record TwitchUser(string Id, string Login, string Name, string BroadcasterType);

/// <summary>A poll's choice, a prediction's outcome or a reward.</summary>
public sealed record TwitchChoice(string Id, string Title);

/// <summary>What The Button asks of Twitch (Helix). The real one, and a fake for test mode.</summary>
public interface ITwitchApi
{
    Task<TwitchUser> MeAsync();
    Task<(string Id, List<TwitchChoice> Choices)> CreatePollAsync(string title, IList<string> choices, int seconds);
    Task EndPollAsync(string id);
    Task<(string Id, List<TwitchChoice> Outcomes)> CreatePredictionAsync(string title, IList<string> outcomes, int seconds);
    /// <summary>"LOCKED", "RESOLVED" (with the winner) or "CANCELED" (everyone gets their points back).</summary>
    Task EndPredictionAsync(string id, string status, string? winningOutcomeId = null);
    Task<List<TwitchChoice>> RewardsAsync();
    Task<string> CreateRewardAsync(string title, int cost, string prompt, bool inputRequired);
    /// <summary>FULFILLED, or CANCELED (the points go back).</summary>
    Task UpdateRedemptionAsync(string rewardId, string redemptionId, bool fulfilled);
    Task SendChatAsync(string text);
    /// <summary>Has an EventSub session told what happens on the channel.</summary>
    Task SubscribeAsync(string type, string sessionId);
}

public sealed class TwitchException : Exception
{
    public HttpStatusCode Status { get; }
    public TwitchException(HttpStatusCode status, string message) : base(message) => Status = status;
}

/// <summary>The broadcaster's sign-in: kept in twitch-token.json on this PC only.</summary>
public sealed class TwitchToken
{
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public string UserId { get; set; } = "";
    public string Login { get; set; } = "";
    public List<string> Scopes { get; set; } = new();

    public static TwitchToken? Load(string? path) => Files.ReadJson<TwitchToken>(path, JsonAs.CamelFile);
    public void Save(string? path)
    {
        if (path != null) Files.WriteJson(path, this, JsonAs.CamelFile);
    }
}

/// <summary>
/// Signing in with the broadcaster account: Twitch's device code flow (no web server needed). The
/// Button shows a code; you enter it at twitch.tv/activate signed in as the channel; The Button
/// waits for it, then keeps the sign-in fresh by itself.
/// </summary>
public sealed class TwitchAuth
{
    public static readonly string[] Scopes =
    {
        "channel:manage:polls", "channel:read:polls", "channel:manage:predictions", "channel:read:predictions",
        "channel:manage:redemptions", "channel:read:redemptions", "user:read:chat", "user:write:chat",
    };
    public const string IdBase = "https://id.twitch.tv/oauth2/";
    private readonly HttpClient _http;
    private readonly Func<string> _clientId;
    private readonly string? _path;
    private readonly Func<DateTime> _clock;
    public TwitchToken? Token { get; private set; }

    public TwitchAuth(HttpClient http, Func<string> clientId, string? tokenPath, Func<DateTime>? clock = null)
    {
        _http = http;
        _clientId = clientId;
        _path = tokenPath;
        _clock = clock ?? (() => DateTime.UtcNow);
        Token = TwitchToken.Load(tokenPath);
    }

    private async Task<JsonElement> PostAsync(string path, params (string Name, string Value)[] form)
    {
        var fields = form.Prepend(("client_id", _clientId())).Select(x => KeyValuePair.Create(x.Item1, x.Item2));
        using var r = await _http.PostAsync(IdBase + path, new FormUrlEncodedContent(fields)).ConfigureAwait(false);
        return await ReadAsync(r).ConfigureAwait(false);
    }

    /// <summary>Twitch's answer (nothing in it: an empty object); its own words, thrown, when it said no.</summary>
    internal static async Task<JsonElement> ReadAsync(HttpResponseMessage r)
    {
        string text = await r.Content.ReadAsStringAsync().ConfigureAwait(false);
        JsonElement json = default;
        try { json = JsonSerializer.Deserialize<JsonElement>(text.Length > 0 ? text : "{}"); } catch (JsonException) { }
        return r.IsSuccessStatusCode ? json : throw new TwitchException(r.StatusCode, (json.ValueKind == JsonValueKind.Object ? json.Str("message") : null) ?? text);
    }

    /// <summary>Starts signing in: the code to enter and where.</summary>
    public async Task<(string DeviceCode, string UserCode, string Url, int Interval, int ExpiresIn)> StartAsync()
    {
        var j = await PostAsync("device", ("scopes", string.Join(" ", Scopes))).ConfigureAwait(false);
        return (j.GetProperty("device_code").GetString()!, j.GetProperty("user_code").GetString()!, j.GetProperty("verification_uri").GetString()!, j.Int("interval") ?? 5, j.Int("expires_in") ?? 1800);
    }

    /// <summary>Once: has the code been entered? null while waiting.</summary>
    public async Task<TwitchToken?> PollAsync(string deviceCode)
    {
        try
        {
            var j = await PostAsync("token", ("scopes", string.Join(" ", Scopes)), ("device_code", deviceCode), ("grant_type", "urn:ietf:params:oauth:grant-type:device_code")).ConfigureAwait(false);
            Token = FromJson(j, new());
            await ValidateAsync().ConfigureAwait(false);
            Token.Save(_path);
            return Token;
        }
        catch (TwitchException e) when (e.Message.Contains("authorization_pending", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("slow_down", StringComparison.OrdinalIgnoreCase)) { return null; }
    }

    private TwitchToken FromJson(JsonElement j, TwitchToken was) => new()
    {
        AccessToken = j.GetProperty("access_token").GetString()!,
        RefreshToken = j.Str("refresh_token") ?? was.RefreshToken,
        ExpiresAt = _clock().AddSeconds(j.Int("expires_in") ?? 3600),
        Scopes = Strings(j, "scope") ?? was.Scopes,
        UserId = was.UserId, Login = was.Login,
    };

    private static List<string>? Strings(JsonElement j, string name) =>
        j.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : null;

    /// <summary>Who the sign-in is for (Twitch asks apps to check this every hour).</summary>
    public async Task ValidateAsync()
    {
        if (Token == null) return;
        using var req = new HttpRequestMessage(HttpMethod.Get, IdBase + "validate");
        req.Headers.TryAddWithoutValidation("Authorization", "OAuth " + Token.AccessToken);
        using var r = await _http.SendAsync(req).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.Unauthorized) { await RefreshAsync().ConfigureAwait(false); return; }
        var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement;
        Token.UserId = j.Str("user_id") ?? Token.UserId;
        Token.Login = j.Str("login") ?? Token.Login;
        Token.Scopes = Strings(j, "scopes") ?? Token.Scopes;
    }

    public async Task RefreshAsync()
    {
        if (Token is not { RefreshToken.Length: > 0 }) throw SignedOut();
        try
        {
            var j = await PostAsync("token", ("grant_type", "refresh_token"), ("refresh_token", Token.RefreshToken)).ConfigureAwait(false);
            Token = FromJson(j, Token);
            Token.Save(_path);
        }
        catch (TwitchException e) when (e.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            SignOut();
            throw SignedOut();
        }
    }

    private static TwitchException SignedOut() => new(HttpStatusCode.Unauthorized, "Signed out of Twitch: connect again.");

    public void SignOut()
    {
        Token = null;
        Files.Delete(_path);
    }

    /// <summary>Scopes this sign-in is missing (an older sign-in, before a feature was added).</summary>
    public List<string> Missing() => Scopes.Except(Token?.Scopes ?? new()).ToList();
}

/// <summary>Helix, as the broadcaster: polls, predictions, channel points, chat and EventSub subscriptions.</summary>
public sealed class HelixApi : ITwitchApi
{
    public const string Base = "https://api.twitch.tv/helix/";
    private readonly HttpClient _http;
    private readonly TwitchAuth _auth;
    private readonly Func<string> _clientId;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public HelixApi(HttpClient http, TwitchAuth auth, Func<string> clientId)
    {
        _http = http;
        _auth = auth;
        _clientId = clientId;
    }

    private TwitchToken Token => _auth.Token ?? throw new TwitchException(HttpStatusCode.Unauthorized, "Not signed in to Twitch.");
    private string Me => Token.UserId;

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body = null, bool retry = true)
    {
        using var req = new HttpRequestMessage(method, Base + path);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token.AccessToken);
        req.Headers.TryAddWithoutValidation("Client-Id", _clientId());
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
        using var r = await _http.SendAsync(req).ConfigureAwait(false);
        if (r.StatusCode != HttpStatusCode.Unauthorized || !retry) return await TwitchAuth.ReadAsync(r).ConfigureAwait(false);
        await _auth.RefreshAsync().ConfigureAwait(false);
        return await SendAsync(method, path, body, false).ConfigureAwait(false);
    }

    /// <summary>The first (or only) thing in the answer's "data".</summary>
    private async Task<JsonElement> FirstAsync(HttpMethod method, string path, object? body = null) =>
        (await SendAsync(method, path, body).ConfigureAwait(false)).GetProperty("data")[0];

    private static string Text(JsonElement e, string name) => e.GetProperty(name).GetString() ?? "";
    private static List<TwitchChoice> Items(JsonElement list) => list.EnumerateArray().Select(x => new TwitchChoice(Text(x, "id"), Text(x, "title"))).ToList();

    public async Task<TwitchUser> MeAsync()
    {
        var u = await FirstAsync(HttpMethod.Get, "users").ConfigureAwait(false);
        return new(Text(u, "id"), Text(u, "login"), Text(u, "display_name"), Text(u, "broadcaster_type"));
    }

    public async Task<(string Id, List<TwitchChoice> Choices)> CreatePollAsync(string title, IList<string> choices, int seconds)
    {
        var list = TwitchLimits.Choices(choices, TwitchLimits.PollMaxChoices);
        if (list.Count < 2) throw new ArgumentException("A poll needs at least two choices.");
        var p = await FirstAsync(HttpMethod.Post, "polls", new
        {
            BroadcasterId = Me, Title = TwitchLimits.Cut(title, TwitchLimits.PollTitle),
            Choices = list.Select(c => new { Title = c }), Duration = TwitchLimits.PollSeconds(seconds),
        }).ConfigureAwait(false);
        return (Text(p, "id"), Items(p.GetProperty("choices")));
    }

    public Task EndPollAsync(string id) => SendAsync(HttpMethod.Patch, "polls", new { BroadcasterId = Me, Id = id, Status = "TERMINATED" });

    public async Task<(string Id, List<TwitchChoice> Outcomes)> CreatePredictionAsync(string title, IList<string> outcomes, int seconds)
    {
        var list = TwitchLimits.Choices(outcomes, TwitchLimits.MaxOutcomes);
        if (list.Count < 2) throw new ArgumentException("A prediction needs at least two outcomes.");
        var p = await FirstAsync(HttpMethod.Post, "predictions", new
        {
            BroadcasterId = Me, Title = TwitchLimits.Cut(title, TwitchLimits.PredictionTitle),
            Outcomes = list.Select(c => new { Title = c }), PredictionWindow = TwitchLimits.PredictionSeconds(seconds),
        }).ConfigureAwait(false);
        return (Text(p, "id"), Items(p.GetProperty("outcomes")));
    }

    public Task EndPredictionAsync(string id, string status, string? winningOutcomeId = null) =>
        SendAsync(HttpMethod.Patch, "predictions", new { BroadcasterId = Me, Id = id, Status = status, WinningOutcomeId = winningOutcomeId });

    private string Rewards => $"channel_points/custom_rewards?broadcaster_id={Me}";

    public async Task<List<TwitchChoice>> RewardsAsync() =>
        Items((await SendAsync(HttpMethod.Get, Rewards + "&only_manageable_rewards=true").ConfigureAwait(false)).GetProperty("data"));

    public async Task<string> CreateRewardAsync(string title, int cost, string prompt, bool inputRequired)
    {
        var r = await FirstAsync(HttpMethod.Post, Rewards, new
        {
            Title = TwitchLimits.Cut(title, TwitchLimits.RewardTitle), Cost = Math.Max(1, cost),
            Prompt = TwitchLimits.Cut(prompt, TwitchLimits.RewardPrompt), IsUserInputRequired = inputRequired,
        }).ConfigureAwait(false);
        return Text(r, "id");
    }

    public Task UpdateRedemptionAsync(string rewardId, string redemptionId, bool fulfilled) =>
        SendAsync(HttpMethod.Patch, $"channel_points/custom_rewards/redemptions?broadcaster_id={Me}&reward_id={Uri.EscapeDataString(rewardId)}&id={Uri.EscapeDataString(redemptionId)}",
            new { Status = fulfilled ? "FULFILLED" : "CANCELED" });

    public Task SendChatAsync(string text) => SendAsync(HttpMethod.Post, "chat/messages", new { BroadcasterId = Me, SenderId = Me, Message = TwitchLimits.Cut(text, TwitchLimits.ChatMessage) });

    // Chat also needs who is reading it: the broadcaster again.
    public Task SubscribeAsync(string type, string sessionId) => SendAsync(HttpMethod.Post, "eventsub/subscriptions", new
    {
        Type = type, Version = "1", Condition = new { BroadcasterUserId = Me, UserId = type == "channel.chat.message" ? Me : null },
        Transport = new { Method = "websocket", SessionId = sessionId },
    });
}
