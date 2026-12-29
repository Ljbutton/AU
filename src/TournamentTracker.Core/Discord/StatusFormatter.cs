using TournamentTracker.Voice;

namespace TournamentTracker.Discord;

public sealed class StatusPlayer
{
    public PlayerSnapshot Player { get; set; } = new();
    public string? DiscordUserId { get; set; }

    /// <summary>Dead as far as everyone in the game knows (a body was found or they were ejected).</summary>
    public bool KnownDead { get; set; }
}

public sealed class StatusInfo
{
    public VoicePhase Phase { get; set; }
    public string LobbyCode { get; set; } = "";
    public string Label { get; set; } = "";
    public int Round { get; set; }
    public string Map { get; set; } = "";
    /// <summary>The Among Us server region the lobby is on ("NA", "EU", "Asia" or a custom server's name).</summary>
    public string Server { get; set; } = "";
    public List<StatusPlayer> Players { get; set; } = new();
    public bool? AutoMuteOn { get; set; }
    public int Spectators { get; set; }
    public bool SpectatorsMuted { get; set; }
    public bool RefereeMode { get; set; }

    /// <summary>The referee ghost slot's player, shown apart from the players.</summary>
    public PlayerSnapshot? Referee { get; set; }

    /// <summary>The bot's crewmate-head emoji IDs by colour, when it has them.</summary>
    public IReadOnlyDictionary<int, string>? Emojis { get; set; }

    /// <summary>Adds the "pick your colour" menu with this ID (only when the bot posts the message).</summary>
    public string? LinkMenuId { get; set; }
}

/// <summary>The live lobby message: who's playing, who they are on Discord, and what phase the game is in.</summary>
public static class StatusFormatter
{
    public static WebhookMessage Build(StatusInfo s)
    {
        var sb = new StringBuilder();
        var header = new List<string>();
        if (s.LobbyCode.Length > 0) header.Add($"**Code:** `{s.LobbyCode}`");
        if (s.Server.Length > 0) header.Add($"**Server:** {s.Server}");
        if (s.Map.Length > 0) header.Add($"**Map:** {s.Map}");
        if (header.Count > 0) sb.AppendLine(string.Join(" · ", header)).AppendLine();

        if (s.RefereeMode && s.Phase != VoicePhase.Menu)
            sb.AppendLine("🎙️ **Referee speaking.** Everyone else is muted until the referee is done.").AppendLine();

        if (s.Phase == VoicePhase.Menu) sb.AppendLine("The host closed the lobby.");
        else if (s.Players.Count == 0) sb.AppendLine("Waiting for players…");
        else
        {
            foreach (var p in s.Players.OrderBy(p => p.Player.ColorId))
            {
                string who = Who(p.Player);
                if (EmojiId(s, p.Player.ColorId) is string emoji) who = $"<:{EmojiName(p.Player.ColorId)}:{emoji}> {who}";
                if (p.KnownDead) who = $"💀 ~~{who}~~";
                sb.AppendLine($"{who} · {(p.DiscordUserId != null ? $"<@{p.DiscordUserId}>" : "*not linked*")}");
            }
        }

        if (s.Referee != null && s.Phase != VoicePhase.Menu)
            sb.AppendLine().AppendLine($"🎥 Referee (ghost): {Who(s.Referee)}");

        if (s.Spectators > 0)
            sb.AppendLine().AppendLine($"Spectators in voice: {s.Spectators}{(s.SpectatorsMuted ? " (muted during games)" : "")}");

        int linked = s.Players.Count(p => p.DiscordUserId != null);
        var footer = new List<string>();
        if (s.AutoMuteOn.HasValue) footer.Add($"Automute {(s.AutoMuteOn.Value ? "on" : "OFF")}");
        if (s.Players.Count > 0) footer.Add($"{linked}/{s.Players.Count} linked");
        bool menu = s.LinkMenuId != null && s.Phase != VoicePhase.Menu && s.Players.Count > 0;
        if (s.Phase != VoicePhase.Menu && linked < s.Players.Count)
            footer.Add(menu ? "Not linked? Pick your colour below (or type /link)" : "Not linked? Type /link and your in-game name or colour");

        var message = ReportFormatter.Message(new Embed
        {
            Title = (s.Label.Length > 0 ? s.Label + " — " : "") + (s.Round > 0 && s.Phase != VoicePhase.Menu ? $"Round {s.Round} · " : "") + Title(s.Phase),
            Color = Color(s.Phase),
            Description = ReportFormatter.Clip(sb.ToString().TrimEnd(), Embed.DescriptionLimit),
            Footer = footer.Count > 0 ? new EmbedFooter { Text = string.Join(" · ", footer) } : null,
        });
        if (menu) message.Components = LinkMenu(s);
        return message;
    }

    /// <summary>A region's short name: "NA" for North America, "EU" for Europe; others as they are.</summary>
    public static string ShortServer(string? region)
    {
        string r = (region ?? "").Trim();
        return r.ToLowerInvariant() switch { "north america" => "NA", "europe" => "EU", "asia" => "Asia", _ => r };
    }

    /// <summary>The emoji name for a colour's crewmate head, e.g. "tt_red".</summary>
    public static string EmojiName(int colorId) => "tt_" + Colors.Name(colorId).ToLowerInvariant();

    private static string? EmojiId(StatusInfo s, int colorId) =>
        s.Emojis != null && s.Emojis.TryGetValue(colorId, out var id) && id.Length > 0 ? id : null;

    /// <summary>
    /// A menu of the colours in the lobby right now, like AutoMuteUs: picking one links
    /// whoever clicked to that player (replacing anyone linked to it before).
    /// </summary>
    private static List<object> LinkMenu(StatusInfo s)
    {
        // One option per colour: Discord turns down a menu with two options of the same value
        // (two players read as the same colour, e.g. while one's outfit hasn't loaded). The first
        // is kept, the same player picking that colour links to.
        var options = s.Players.OrderBy(p => p.Player.ColorId).DistinctBy(p => p.Player.ColorId).Take(24).Select(p =>
        {
            int color = p.Player.ColorId;
            string name = p.Player.Name.Length > 60 ? p.Player.Name.Substring(0, 60) : p.Player.Name;
            return new
            {
                label = Colors.Name(color),
                value = color.ToString(System.Globalization.CultureInfo.InvariantCulture),
                description = name + (p.DiscordUserId != null ? " · linked" : ""),
                emoji = EmojiId(s, color) is string emoji ? new { id = emoji, name = EmojiName(color) } : null,   // left out when null
            };
        }).ToList();
        return new List<object>
        {
            new
            {
                type = 1,
                components = new object[]
                {
                    new { type = 3, custom_id = s.LinkMenuId, placeholder = "Select your in-game colour", min_values = 1, max_values = 1, options },
                },
            },
        };
    }

    private static string Title(VoicePhase phase) => phase switch
    {
        VoicePhase.Lobby => "Lobby open",
        VoicePhase.Tasks => "Game in progress",
        VoicePhase.Meeting => "Meeting",
        VoicePhase.GameOver => "Game over",
        _ => "Lobby closed",
    };

    private static int Color(VoicePhase phase) => phase switch
    {
        VoicePhase.Lobby => 0x22C55E,
        VoicePhase.Tasks => 0x3B82F6,
        VoicePhase.Meeting => 0xF59E0B,
        _ => 0x6B7280,
    };

    private static string Who(PlayerSnapshot p) =>
        $"**{Colors.Name(p.ColorId)}** " + ReportFormatter.Escape(p.Name.Replace("\\", "\\\\")).Replace("|", "\\|");
}
