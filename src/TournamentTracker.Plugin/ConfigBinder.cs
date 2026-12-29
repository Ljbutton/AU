using BepInEx.Configuration;

namespace TournamentTracker.Plugin;

/// <summary>Reads BepInEx/config/com.ljbutton.tournamenttracker.cfg into <see cref="TrackerSettings"/>.</summary>
internal static class ConfigBinder
{
    public static TrackerSettings Bind(ConfigFile config)
    {
        var s = new TrackerSettings();
        T Read<T>(string section, string key, T value, string what) => config.Bind(section, key, value, what).Value;
        List<string> Ids(string key, string what) =>
            Read("AutoMute", key, "", what).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).ToList();

        s.TournamentName = Read("General", "TournamentName", s.TournamentName,
            "Stats are kept per tournament. Change the name to start a fresh leaderboard (the old one is kept).");
        s.LobbyLabel = Read("General", "LobbyLabel", "",
            "Names this host's lobby in Discord and in game numbers (\"Game LJ-3\"). Leave empty to use the host's in-game name. All hosts can then share one TournamentName.").Trim();
        s.PublicChat = Read("General", "PublicChat", s.PublicChat,
            "Send announcements to everyone's chat. Off: only you (and the app) see them.");
        s.ControlPort = Read("General", "ControlPort", s.ControlPort,
            "Port the Tournament Tracker app connects on (this computer only). -1 turns the connection off.");
        s.PublishLive = Read("General", "PublishLive", s.PublishLive,
            "Tournaments with a results channel: keep a live data message there for the organiser's view and caster overlay.");
        s.RecordReplays = Read("General", "RecordReplays", s.RecordReplays,
            "Record a replay of every game for the replay viewer (about 0.5 MB each, saved with the game).");
        s.OverlayPort = Read("General", "OverlayPort", s.OverlayPort,
            "Port for the stream overlay (The Button: Home → Tools → Stream overlay), reachable from this computer only.");
        s.GamesPerRound = Read("General", "GamesPerRound", s.GamesPerRound,
            "Tournament rounds: games each lobby plays per round. A setup code overrides it.");

        s.StatsWebhookUrl = Read("Discord", "StatsWebhookUrl", s.StatsWebhookUrl,
            "Webhook URL for game reports and the leaderboard (Server Settings > Integrations > Webhooks).").Trim();
        s.LiveStatus = Read("Discord", "LiveStatus", s.LiveStatus,
            "Keep one live message in Discord showing the lobby code, map, phase, and each player's colour, name and Discord link. Deaths only show once the game has revealed them.");
        s.StatusWebhookUrl = Read("Discord", "StatusWebhookUrl", "",
            "Webhook for the live status message. Leave empty to use the StatsWebhookUrl channel.").Trim();
        s.ResultsChannelId = Read("Discord", "ResultsChannelId", "",
            "For several hosts: the ID of a private channel where every host's mod posts its games, so one combined leaderboard covers all lobbies. Start it over from The Button (Settings, Tournament, Reset). Needs a bot token and the Message Content Intent.").Trim();
        s.PostLeaderboardAfterEachGame = Read("Discord", "PostLeaderboardAfterEachGame", s.PostLeaderboardAfterEachGame,
            "Post the updated leaderboard after every game.");
        s.LeaderboardSize = Read("Discord", "LeaderboardSize", s.LeaderboardSize,
            "How many players the leaderboard shows.");
        s.LeaderboardMinGames = Read("Discord", "LeaderboardMinGames", s.LeaderboardMinGames,
            "Players need at least this many counted games to appear on the leaderboard.");
        s.LeaderboardMentions = Read("Discord", "LeaderboardMentions", s.LeaderboardMentions,
            "Show linked players as Discord @mentions on the leaderboard. Nobody gets pinged.");

        var m = s.AutoMute;
        m.Enabled = Read("AutoMute", "Enabled", false,
            "Server-mute players in Discord voice: alive players during tasks, dead players during meetings.");
        m.BotTokens = Ids("BotTokens",
            "Discord bot token(s), comma separated. The bot needs Mute Members and Deafen Members. " +
            "Extra bots make muting a full lobby faster.");
        m.GuildId = Read("AutoMute", "GuildId", "",
            "Your Discord server ID (enable Developer Mode, right-click the server, Copy Server ID).").Trim();
        m.DeafenAliveDuringTasks = Read("AutoMute", "DeafenAliveDuringTasks", m.DeafenAliveDuringTasks,
            "Also deafen alive players during tasks so they can't hear the dead talking.");
        m.DeadCanTalkDuringTasks = Read("AutoMute", "DeadCanTalkDuringTasks", m.DeadCanTalkDuringTasks,
            "Unmute dead players during tasks so they can talk to each other.");
        m.MuteDeadDuringMeetings = Read("AutoMute", "MuteDeadDuringMeetings", m.MuteDeadDuringMeetings,
            "Keep dead players muted during meetings.");

        m.DelayGameEnd = Read("AutoMute", "DelayGameEnd", m.DelayGameEnd,
            "Seconds between the game ending and everyone being unmuted.");
        m.DelayMeetingStart = Read("AutoMute", "DelayMeetingStart", m.DelayMeetingStart,
            "Seconds between a meeting being called and alive players being unmuted. 0 so nobody misses the start of the discussion.");

        m.MuteSpectators = Read("AutoMute", "MuteSpectators", m.MuteSpectators,
            "Server-mute people in the game's voice channel who aren't playing, while a game is running. Also the Spectators button on The Button's Home.");
        m.VoiceChannelId = Read("AutoMute", "VoiceChannelId", "",
            "The game's voice channel ID. Leave empty to use the channel most linked players are in.").Trim();
        m.SpectatorExemptUserIds = Ids("SpectatorExemptUserIds",
            "Discord user IDs never muted as spectators (casters, referees), comma separated.");
        m.RefereeUserIds = Ids("RefereeUserIds",
            "Discord user IDs who can still talk during referee mode (Referee on The Button's Home), besides the host. Comma separated.");
        m.AutoLinkByName = Read("AutoMute", "AutoLinkByName", m.AutoLinkByName,
            "In the lobby, link a player automatically when their in-game name matches exactly one person's Discord name in the voice channel.");
        m.LinkMenu = Read("AutoMute", "LinkMenu", m.LinkMenu,
            "The bot posts the live status itself, with a menu where players pick their colour to link. Off: a plain webhook message.");
        m.ShowTalking = Read("AutoMute", "ShowTalking", m.ShowTalking,
            "The bot sits muted in the host's voice channel and the host's game lights up whoever is talking (lobby and meetings).");

        // Defaults follow the "Point Sheet Template" tab of Tournament_Points.xlsx.
        // Penalties are negative numbers; halves are fine.
        var p = s.Scoring;
        double Rule(string key, double value, string what) => Read("Scoring", key, value, what);

        p.Kill = Rule("Kill", p.Kill, "Impostor: per kill.");
        p.FirstBlood = Rule("FirstBlood", p.FirstBlood, "Impostor: extra for the first kill of the game.");
        p.VotedCrewmateOut = Rule("VotedCrewmateOut", p.VotedCrewmateOut, "Impostor: per vote for a crewmate who then got ejected.");
        p.ImpostorSabotageWin = Rule("ImpostorSabotageWin", p.ImpostorSabotageWin, "Impostor: team won by sabotage.");
        p.ImpostorVoteWin = Rule("ImpostorVoteWin", p.ImpostorVoteWin, "Impostor: team won by voting crewmates out.");
        p.ImpostorKillWin = Rule("ImpostorKillWin", p.ImpostorKillWin, "Impostor: team won by kills.");
        p.ImpostorTaskLoss = Rule("ImpostorTaskLoss", p.ImpostorTaskLoss, "Impostor: team lost to crewmates finishing tasks.");
        p.ImpostorVoteLoss = Rule("ImpostorVoteLoss", p.ImpostorVoteLoss, "Impostor: team lost by being voted out.");
        p.VotedOutFirst = Rule("VotedOutFirst", p.VotedOutFirst, "Impostor: the first impostor ejected.");
        p.VotedOutLast = Rule("VotedOutLast", p.VotedOutLast, "Impostor: an impostor ejected after the first.");

        p.CompletedTasks = Rule("CompletedTasks", p.CompletedTasks, "Crewmate: finished every task.");
        p.CorrectVoteOut = Rule("CorrectVoteOut", p.CorrectVoteOut, "Crewmate: per vote for an impostor who then got ejected.");
        p.CaughtKiller = Rule("CaughtKiller", p.CaughtKiller, "Crewmate: called the meeting (report or button) where an impostor got ejected.");
        p.GotKilled = Rule("GotKilled", p.GotKilled, "Crewmate: killed.");
        p.DiedFirstShareOfCrewAverage = Rule("DiedFirstShareOfCrewAverage", p.DiedFirstShareOfCrewAverage, "Crewmate: the first player killed ends on this share of their crew teammates' average points (0.9 = 90%). 0 turns it off.");
        p.IncorrectVoteOut = Rule("IncorrectVoteOut", p.IncorrectVoteOut, "Crewmate: per vote for a crewmate who then got ejected.");
        p.EjectedAsCrew = Rule("EjectedAsCrew", p.EjectedAsCrew, "Crewmate: voted out by the crew.");
        p.VotingBonus = Rule("VotingBonus", p.VotingBonus, "Crewmate: up to this for voting for someone at every meeting they were alive for.");
        p.CorrectVoteBonus = Rule("CorrectVoteBonus", p.CorrectVoteBonus, "Crewmate: up to this for the share of their votes that were on an impostor.");
        p.TaskPercentBonus = Rule("TaskPercentBonus", p.TaskPercentBonus, "Crewmate: bonus scaled by the share of their task effort they finished (full amount at 100%).");
        p.LowPercentBelow = Rule("LowPercentBelow", p.LowPercentBelow, "Crewmate: below this share (0.25 = 25%) the correct-voting and task bonuses slide down to LowPercentPoints at 0%.");
        p.LowPercentPoints = Rule("LowPercentPoints", p.LowPercentPoints, "Crewmate: the correct-voting and task bonuses at 0%.");
        p.LongTaskWeight = Rule("LongTaskWeight", p.LongTaskWeight, "Crewmate: how many short or common tasks one long task counts as in the task bonus.");
        p.CrewTaskWin = Rule("CrewTaskWin", p.CrewTaskWin, "Crewmate: team won on tasks.");
        p.CrewVoteWin = Rule("CrewVoteWin", p.CrewVoteWin, "Crewmate: team won by voting the impostors out.");
        p.CrewSabotageLossAlive = Rule("CrewSabotageLossAlive", p.CrewSabotageLossAlive, "Crewmate: alive when the team lost to a sabotage.");
        p.CrewOtherLoss = Rule("CrewOtherLoss", p.CrewOtherLoss, "Crewmate: team lost any other way (kills, votes, or dead during a sabotage loss).");
        p.AliveLossPerRound = Rule("AliveLossPerRound", p.AliveLossPerRound, "Crewmate: on top of the loss, per round (meetings + 1) for a crewmate alive when the team lost.");
        p.AliveLossCap = Rule("AliveLossCap", p.AliveLossCap, "Crewmate: the most AliveLossPerRound can add up to.");

        p.DisconnectWin = Rule("DisconnectWin", p.DisconnectWin, "Either team: won because the other team disconnected. Not on the sheet.");

        return s;
    }
}
