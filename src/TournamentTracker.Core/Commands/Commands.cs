using TournamentTracker.Discord;
using TournamentTracker.Stats;

namespace TournamentTracker;

public sealed partial class TournamentSession
{
    private bool HandleCommand(PlayerSnapshot sender, string text)
    {
        string prefix = _settings.CommandPrefix;
        text = text.Trim();
        if (prefix.Length == 0 || !text.StartsWith(prefix, StringComparison.Ordinal)) return false;

        var parts = text.Substring(prefix.Length).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        string command = parts[0].ToLowerInvariant();
        var args = parts.Skip(1).ToArray();

        if (TryRoundCommand(command, args)) return true;

        switch (command)
        {
            case "refslot":
                RefSlotCommand(sender, args);
                break;
            case "setup":
                SetupCommand(args);
                break;
            case "automute":
                AutoMuteCommand(args);
                break;
            case "unmuteall":
                UnmuteEveryone();
                Reply(AutoMute == null ? "Automute isn't set up." : "Everyone unmuted; automute is OFF. Press Automute on The Button's Home to turn it back on.", false);
                break;
            case "leaderboard":
            case "lb":
                LeaderboardCommand();
                break;
            case "refresh":
                RepostStatus();
                Reply(_settings.LiveStatus ? "Posted a fresh status message in Discord." : "The live status message is off (LiveStatus in the config).", false);
                break;
            case "ref":
                RefereeCommand(sender, args);
                break;
            case "spectators":
                SpectatorsCommand(args);
                break;
            case "servers":
                if (Shared == null || _settings.PrelimChannelIds.Count == 0)
                    Reply("Server standings need a tournament setup code with preliminary channels.", false);
                else
                {
                    Chain(PostServerStandingsAsync);
                    Reply("Posting the server standings.", false);
                }
                break;
            case "overlay":
                OverlayCommand(args);
                break;
            case "feed":
                FeedCommand(args);
                break;
            case "voicenotice":
                VoiceNoticeCommand();
                break;
            case "lead":
                LeadCommand();
                break;
            case "lock":
                LockCommand(args);
                break;
            case "void":
            case "unvoid":
                VoidCommand(command == "void", args);
                break;
            case "spec":
                SpectatorCommand(args);
                break;
            case "hostauth":
                HostAuthorityCommand(args);
                break;
            case "safemode":
                SafeModeCommand(args);
                break;
            case "link":
                LinkCommand(args);
                break;
            case "unlink":
                UnlinkCommand(args);
                break;
            case "verify":
            case "submit":
                VerifyCommand(args);
                break;
            case "voidgame":
            case "unvoidgame":
                VoidGameCommand(command == "voidgame", args);
                break;
            case "adjust":
                AdjustCommand(args);
                break;
            case "resetpoints":
                ResetPointsCommand();
                break;
            case "resetleaderboard":
                ResetLeaderboardCommand();
                break;
            default:
                return false;
        }
        return true;
    }

    /// <summary>A command's argument, lower case ("" when it isn't there).</summary>
    private static string Arg(string[] args, int index = 0) => args.ElementAtOrDefault(index)?.ToLowerInvariant() ?? "";

    private void AutoMuteCommand(string[] args)
    {
        if (AutoMute == null)
        {
            Reply("Automute isn't set up: add BotTokens and GuildId to the config and set Enabled = true.", false);
            return;
        }
        string arg = Arg(args);
        if (arg is "on" or "off")
        {
            AutoMute.Enabled = arg == "on";
            _state.AutoMuteOff = !AutoMute.Enabled;
            SaveState();
        }
        Reply(AutoMute.Enabled ? "Automute is ON." : "Automute is OFF: the bot won't touch anyone's voice (you can use AutoMuteUs instead). It stays off until you turn it on.", false);
    }

    private void RefereeCommand(PlayerSnapshot sender, string[] args)
    {
        if (AutoMute == null)
        {
            Reply("Automute isn't set up, so referee mode can't mute anyone.", false);
            return;
        }
        string arg = Arg(args);
        if (arg == "on")
        {
            if (!AutoMute.Enabled)
            {
                Reply("Automute is off: press Automute on The Button's Home first.", false);
                return;
            }
            var host = Links.Find(sender.Key)?.DiscordUserId;
            AutoMute.StartRefereeMode(host == null ? Array.Empty<string>() : new[] { host });
            Reply(host == null
                ? "Referee mode ON: everyone in voice is muted except RefereeUserIds. You aren't linked, so link yourself to talk. Press Referee on The Button's Home to end it."
                : "Referee mode ON: everyone in voice is muted except you and the referees. Press Referee on The Button's Home to end it.", false);
            if (Players.Count > 0) Reply("Referee is explaining the rules; you're muted for now.", true);
        }
        else if (arg == "off")
        {
            bool was = AutoMute.RefereeMode;
            AutoMute.StopRefereeMode();
            Reply(was ? "Referee mode OFF: everyone can talk again." : "Referee mode was already off.", false);
        }
        else
        {
            Reply($"Referee mode is {(AutoMute.RefereeMode ? "ON" : "OFF")}. Switch it with Referee in The Button.", false);
        }
    }

    private void SpectatorsCommand(string[] args)
    {
        if (AutoMute == null)
        {
            Reply("Automute isn't set up, so spectators can't be muted.", false);
            return;
        }
        string arg = Arg(args);
        if (arg is "on" or "off") AutoMute.MuteSpectators = arg == "on";
        string presence = Presence == null ? " (not connected to Discord voice yet)" : Presence.Connected ? "" : " (connecting to Discord…)";
        Reply($"Spectator muting is {(AutoMute.MuteSpectators ? "ON: people in voice who aren't playing are muted during games" : "OFF")}{presence}.", false);
    }

    private void LeaderboardCommand()
    {
        if (Shared != null)
        {
            if (_settings.Mode == TrackerMode.Tournament)
            {
                Chain(PostLobbyStandingsAsync);
                Chain(PostRoundStandingsAsync);
                Reply($"Posting round {Round} standings: this lobby, then all lobbies.", false);
            }
            else
            {
                Chain(PostCombinedAsync);
                Reply("Posting the combined leaderboard for all lobbies.", false);
            }
            return;
        }
        if (string.IsNullOrWhiteSpace(_settings.StatsWebhookUrl))
            Reply("No StatsWebhookUrl set; showing top 5 here only.", false);
        else
            Post(_settings.StatsWebhookUrl, LeaderboardMessage());

        var top = Store.Leaderboard().Take(5).Select((t, i) => $"{i + 1}. {t.Name} {ReportFormatter.Pts(t.Points)}");
        Reply(Store.GamesRecorded == 0 ? "No games recorded yet." : string.Join(" · ", top), false);
    }

    /// <summary>Starts the combined leaderboard over for every host. Past games stay in the channel.</summary>
    private void ResetLeaderboardCommand()
    {
        if (Shared == null)
        {
            Reply("There's no combined leaderboard (ResultsChannelId isn't set).", false);
            return;
        }
        string who = LobbyLabel();
        Chain(async () =>
        {
            if (await Shared.PostResetAsync(who.Length > 0 ? who : "the host").ConfigureAwait(false))
                await PostCombinedAsync().ConfigureAwait(false);
        });
        Reply("Combined leaderboard reset for every lobby. Delete the reset message in the results channel to undo.", false);
    }

    /// <summary>Finds a present player by colour, exact name or unique name prefix.</summary>
    public PlayerSnapshot? FindPlayer(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        if (Colors.Parse(text) is int color && Players.FirstOrDefault(p => p.ColorId == color) is { } byColor) return byColor;
        var exact = Players.Where(p => p.Name.Same(text)).ToList();
        if (exact.Count == 1) return exact[0];
        var prefix = Players.Where(p => p.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToList();
        return prefix.Count == 1 ? prefix[0] : null;
    }
}
