using TournamentTracker.Discord;

namespace TournamentTracker;

/// <summary>
/// Linking is done in Discord: players type /link with their in-game name or colour, and
/// referees can add a user to link someone else. Every host's mod hears the command over
/// the gateway; the lobby it's about answers (the one whose voice channel the person is
/// in, or whose lobby has a player of that name), and the others stay quiet.
/// </summary>
public sealed partial class TournamentSession
{
    private void OnGatewayReady()
    {
        if (_gateway?.State.ApplicationId is not { } app || BotToken is not { } token) return;
        Task.Run(async () =>
        {
            try
            {
                var result = await _rest.PutGuildCommandsAsync(token, app, _settings.AutoMute.GuildId, SlashCommands.Definitions()).ConfigureAwait(false);
                if (!result.Ok) _log.Warn($"Couldn't add /link to the Discord server: {result.Status} {result.Body}");
            }
            catch (Exception e) { _log.Warn("Couldn't add /link to the Discord server: " + e.Message); }
            try { await LoadCrewEmojisAsync(token, app).ConfigureAwait(false); }
            catch (Exception e) { _log.Warn("Couldn't set up the crewmate emojis: " + e.Message); }
        });
    }

    /// <summary>How long a lobby that can't answer waits before saying so, giving the right lobby time to answer first.</summary>
    private static readonly TimeSpan FallbackDelay = TimeSpan.FromSeconds(1.6);

    /// <summary>
    /// The crewmate heads as the bot's own emojis (uploaded the first time), for the live
    /// status and its colour menu.
    /// </summary>
    private async Task LoadCrewEmojisAsync(string token, string app)
    {
        var have = await _rest.AppEmojisAsync(token, app).ConfigureAwait(false);
        if (have == null) return;
        for (int color = 0; color < 18; color++)
        {
            string name = StatusFormatter.EmojiName(color);
            if (have.TryGetValue(name, out var id)) { _crewEmojis[color] = id; continue; }
            var png = TournamentTracker.Overlay.OverlayServer.CrewHead(color);
            if (png == null) continue;
            if (await _rest.CreateAppEmojiAsync(token, app, name, png).ConfigureAwait(false) is { } made) _crewEmojis[color] = made;
        }
    }

    private void OnInteraction(Interaction i)
    {
        bool menu = i.Command == "menu";
        // A colour menu: only this lobby's own live status message.
        if (menu ? i.CustomId != LinkMenuId : i.Command is not ("link" or "unlink" or "new")) return;
        _mainThread.Enqueue(() =>
        {
            try
            {
                string? answer = menu ? HandleLinkMenu(i) : i.Command == "new" ? HandleNewCommand(i) : HandleSlashCommand(i);
                // Not this lobby's to answer: if no lobby has answered in a moment, say why, so the
                // player doesn't just see "the application did not respond". Once another lobby
                // has answered, Discord turns this one down, which is fine.
                string text = answer ?? SlashFallback(i);
                // Discord wants an answer within 3 seconds, so this doesn't wait behind other posts.
                Task.Run(async () =>
                {
                    if (answer == null) await Task.Delay(FallbackDelay).ConfigureAwait(false);
                    await _rest.RespondToInteractionAsync(i.Id, i.Token, text).ConfigureAwait(false);
                });
            }
            catch (Exception e) { _log.Error((menu ? "Colour menu" : "/" + i.Command) + " failed: " + e.Message); }
        });
    }

    /// <summary>Someone picked a colour in this lobby's live status. Public for tests; normally fed by the gateway.</summary>
    public string HandleLinkMenu(Interaction i)
    {
        if (!int.TryParse(i.Values.FirstOrDefault(), out int color)) return "That didn't work. Pick your colour again.";
        var player = WithoutReferee(Players).FirstOrDefault(p => p.ColorId == color && !p.Disconnected);
        if (player == null) return $"Nobody is {Colors.Name(color)} in the lobby now. Check your colour in Among Us and pick again.";
        if (DiscordIdOf(player.Key) == i.UserId) return $"You're already linked to {player}.";
        string was = Link(player, i.UserId, i.UserName);
        Note($"Linked {player} to @{i.UserName}{was}.");
        return $"Linked you to {player}{was}. Automute will follow you from now on.";
    }

    /// <summary>A problem with the live message the host should see in the app (e.g. the bot can't post where /new asked).</summary>
    public string? StatusProblem { get; private set; }

    /// <summary>
    /// /new: the host moves their lobby's live message (with the colour menu) to the channel
    /// they typed it in. This lobby answers when the host's Discord account is linked to the
    /// person typing, or when they give this lobby's code (which also links them as the host).
    /// Null when it's another lobby's. Public for tests; normally fed by the gateway.
    /// </summary>
    public string? HandleNewCommand(Interaction i)
    {
        if (!_settings.AutoMute.IsConfigured || Players.FirstOrDefault(p => p.IsHost) is not { } host) return null;
        var hostLink = Links.Find(host.Key);
        bool byCode = _lobbyCode.Length > 0 && _lobbyCode.Same(i.Option("code")?.Trim());
        bool isHost = hostLink != null && hostLink.DiscordUserId == i.UserId;
        if (!isHost && !byCode) return null;
        if (!isHost && hostLink != null && !i.IsStaff)
            return $"Only this lobby's host (@{hostLink.DiscordName}) or a referee can move its message.";
        if (i.ChannelId.Length == 0) return "Use /new in the text channel you want the lobby's message in.";

        string linked = "";
        if (hostLink == null)
        {
            Links.Link(host.Key, host.Name, i.UserId, i.UserName);
            linked = $" You're linked to {host} now, so next time /new on its own is enough.";
        }
        _state.StatusChannel = i.ChannelId;
        StatusProblem = null;
        SaveState();
        lock (_postLock) _statusSentJson = "";
        if (_statusDesired != null) ScheduleStatusFlush();
        RefreshStatus();
        return $"{LobbyName("Your lobby")} message is in this channel now (the old one is removed). Players pick their colour under it to link.{linked}";
    }

    /// <summary>The answer when no open lobby could handle the command.</summary>
    public static string SlashFallback(Interaction i)
    {
        string? player = i.Option("player");
        return i.Command switch
        {
            "link" => $"Couldn't find \"{player}\" in any open lobby. /link works once you're in the Among Us lobby: " +
                      (Colors.Parse(player ?? "").HasValue
                          ? "a colour only works while you're in that lobby's voice channel, so join it or use your in-game name instead."
                          : "join the lobby first, then use your in-game name exactly as it shows (or your colour, from the lobby's voice channel)."),
            "new" => "No open lobby is yours. Open your lobby in Among Us first. If you haven't linked yourself yet, use /new code: with your lobby code (it's on the lobby screen).",
            _ => "You aren't linked in any open lobby. Links are made per lobby, so /unlink while you're in the Among Us lobby.",
        };
    }

    /// <summary>
    /// Handles /link or /unlink. Returns the answer for the person who used it, or null when
    /// the command is about another lobby. Public for tests; normally fed by the gateway.
    /// </summary>
    public string? HandleSlashCommand(Interaction i)
    {
        if (Players.Count == 0) return null;
        string? other = i.Option("user");
        if (other == i.UserId) other = null;
        string userId = other ?? i.UserId;
        string userName = other != null && i.ResolvedNames.TryGetValue(other, out var n) ? n : other ?? i.UserName;

        var members = VoiceMembers;
        var channel = GameVoiceChannel(members);
        bool inMyVoice = channel != null && members!.Any(m => m.ChannelId == channel && (m.UserId == userId || m.UserId == i.UserId));
        bool maySetOthers = i.IsStaff || Players.Any(p => p.IsHost && DiscordIdOf(p.Key) == i.UserId);

        if (i.Command == "unlink")
        {
            var link = Links.FindByDiscordId(userId);
            bool here = link != null && Players.Any(p => p.Key.Same(link.PlayerKey));
            if (!here && !inMyVoice) return null;
            if (other != null && !maySetOthers) return "Only referees can unlink someone else.";
            if (link == null) return other != null ? $"@{userName} isn't linked." : "You aren't linked.";
            Unlink(link.PlayerKey);
            return other != null ? $"Unlinked @{userName} from {link.PlayerName}." : $"Unlinked you from {link.PlayerName}.";
        }

        string text = (i.Option("player") ?? "").Trim();
        bool byColour = Colors.Parse(text).HasValue;
        var player = FindPlayer(text);
        // A colour only means something in the lobby the person is in; a name is enough on its own.
        if (!inMyVoice && (player == null || byColour)) return null;
        if (other != null && !maySetOthers) return "Only referees can link someone else. Use /link with your own in-game name.";
        if (player == null)
            return $"No one in {LobbyName("this lobby")} matches \"{text}\". Use your in-game name or colour: {string.Join(", ", Players)}.";
        string was = Link(player, userId, userName);
        Note($"Linked {player} to @{userName}{was}.");
        return $"Linked {(other != null ? "@" + userName : "you")} to {player} in {LobbyName("this lobby")}{was}. Automute will follow {(other != null ? "them" : "you")} from now on.";
    }

    /// <summary>
    /// link &lt;player id&gt; &lt;Discord name&gt;: the host links a player from The Button. The name is
    /// looked up in the Discord server (username or server nickname), and the answer waits
    /// for the lookup so the app shows it.
    /// </summary>
    private void LinkCommand(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[0], out int id))
        {
            Reply("Type the player's Discord name after the @.");
            return;
        }
        var player = Players.FirstOrDefault(p => p.PlayerId == id);
        if (player == null)
        {
            Reply("That player isn't in the lobby any more.");
            return;
        }
        string guild = _settings.AutoMute.GuildId;
        if (BotToken is not { } token || guild.Length == 0)
        {
            Reply("Linking needs a bot and a Discord server (from your setup code).");
            return;
        }
        string query = string.Join(" ", args.Skip(1)).Trim().TrimStart('@').Trim();
        if (query.Length == 0)
        {
            Reply("Type the player's Discord name after the @.");
            return;
        }
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingForApp = finished.Task;
        Task.Run(async () =>
        {
            IReadOnlyList<VoiceMember> found;
            try { found = await _rest.SearchMembersAsync(token, guild, query).ConfigureAwait(false); }
            catch (Exception) { found = Array.Empty<VoiceMember>(); }
            _mainThread.Enqueue(() =>
            {
                _answeringApp = true;
                try { FinishLink(player, query, found); }
                finally { _answeringApp = false; finished.TrySetResult(); }
            });
        });
    }

    private void FinishLink(PlayerSnapshot player, string query, IReadOnlyList<VoiceMember> found)
    {
        // An exact username or nickname wins; otherwise it has to be the only match.
        var exact = found.Where(m => m.Username.Same(query) || m.Nick.Same(query) || m.GlobalName.Same(query)).ToList();
        var picks = exact.Count > 0 ? exact : found;
        if (picks.Count == 0) Reply($"Nobody called @{query} is in the Discord server.");
        else if (picks.Count > 1) Reply($"More than one person matches @{query}: {string.Join(", ", found.Take(5).Select(m => "@" + m.Username))}. Type more of the name.");
        else
        {
            string was = Link(player, picks[0].UserId, picks[0].Username);
            Reply($"Linked {player} to @{picks[0].Username}{was}.");   // the host's own button: answered to The Button
        }
    }

    /// <summary>unlink &lt;player id&gt;, from The Button.</summary>
    private void UnlinkCommand(string[] args)
    {
        var player = int.TryParse(args.FirstOrDefault(), out int id) ? Players.FirstOrDefault(p => p.PlayerId == id) : null;
        if (player == null || Links.Find(player.Key) is not { } link)
        {
            Reply("That player isn't linked.");
            return;
        }
        Unlink(player.Key);
        Reply($"Unlinked {player} from @{link.DiscordName}.");
    }

    /// <summary>
    /// Links the player to this Discord user. The newest link wins: whoever had the player before
    /// is unlinked, and the answer says so (" (replacing @name)", or "").
    /// </summary>
    private string Link(PlayerSnapshot player, string userId, string userName)
    {
        var taken = Links.Find(player.Key);
        string was = taken != null && taken.DiscordUserId != userId ? $" (replacing @{taken.DiscordName})" : "";
        Links.Link(player.Key, player.Name, userId, userName);
        RefreshStatus();
        return was;
    }

    /// <summary>Unlinks a player, and doesn't auto-link them again this session.</summary>
    private void Unlink(string playerKey)
    {
        Links.Unlink(playerKey);
        _noAutoLink.Add(playerKey);
        RefreshStatus();
    }
}
