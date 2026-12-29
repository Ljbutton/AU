using TournamentTracker.Discord;
using TournamentTracker.Stats;

namespace TournamentTracker;

/// <summary>
/// The organiser's round changes, made in The Button's Organiser tab, which posts them in the
/// private results channel as the administration bot:
/// <list type="bullet">
/// <item>!lobbies 3: the lobbies for round 3 from round 2's results, snake-seeded.</item>
/// <item>!move, !swap, !drop, !add, !host: change them (someone can't continue, a host changes).</item>
/// <item>!start 3 [in 10]: every lobby's mod switches to round 3, and the players are pinged with their lobby.</item>
/// </list>
/// Only a bot's message is acted on: the same text typed by a person in Discord does nothing.
/// Every tournament host's mod hears them over the gateway; the lead lobby (from its setup
/// code, or whoever pressed Take over last) answers, so nothing is posted twice.
/// </summary>
public sealed partial class TournamentSession
{
    public const string LeadNotePrefix = "Lead · ";
    private static readonly string[] PlanCommands = { "move", "swap", "drop", "add", "host" };

    private bool? _isLead;
    public bool IsLead => _isLead ?? _settings.Lead;

    /// <summary>The lobbies being put together for the next round (lead only).</summary>
    public LobbyPlan? Plan => _state.Plan;

    /// <summary>A round set from the channel while a game was running: applied when it ends.</summary>
    private int? _pendingRound;

    private void OnChannelMessage(ChannelMessage m)
    {
        if (Shared == null || m.ChannelId != Shared.ChannelId) return;
        _mainThread.Enqueue(() =>
        {
            try { HandleChannelMessage(m); }
            catch (Exception e) { _log.Error("Channel command failed: " + e.Message); }
        });
    }

    /// <summary>Handles one results-channel message. Public for tests; normally fed by the gateway.</summary>
    public void HandleChannelMessage(ChannelMessage m)
    {
        // Changes are made in The Button, which posts them as the administration bot: a command
        // typed by a person in the channel is ignored.
        if (!m.FromBotAccount) return;
        string text = m.Content.Trim();
        if (text.StartsWith(LeadNotePrefix, StringComparison.Ordinal))
        {
            _isLead = text.StartsWith(LeadNotePrefix + LobbyLabel() + " ", StringComparison.OrdinalIgnoreCase);
            return;
        }
        // Other bot messages are notes and results, except the commands from The Button.
        if (!text.StartsWith("!", StringComparison.Ordinal)) return;
        var parts = text.Substring(1).Split(new[] { ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        string command = parts[0].ToLowerInvariant();
        var args = parts.Skip(1).ToList();
        int round = RoundIn(args.FirstOrDefault()) ?? 0;

        if (command == "start")
        {
            if (round <= 0)
            {
                if (IsLead) CantDo(m, "Couldn't start the round: it has no round number.");
                return;
            }
            int? minutes = args.Count >= 3 && args[1].Same("in") && int.TryParse(args[2], out var mins) ? mins : null;
            StartRoundFromChannel(round);
            if (IsLead) Chain(() => AnnounceRoundAsync(m, round, minutes));
            return;
        }
        if (!IsLead) return;

        if (command == "lobbies")
        {
            if (round < 2)
            {
                CantDo(m, "Lobbies are built for round 2 or later, from the round before.");
                return;
            }
            Chain(async () =>
            {
                await RefreshCombinedAsync().ConfigureAwait(false);
                if (Combined == null) return;
                var plan = LobbyPlan.Build(Combined.GameRecords, round, _settings.AdvanceCount, _settings.GamesPerRound);
                if (plan.Lobbies.Sum(l => l.Players.Count) == 0)
                {
                    await CantDoAsync(m, $"Nobody has moved on from round {round - 1} yet.").ConfigureAwait(false);
                    return;
                }
                _mainThread.Enqueue(() => { _state.Plan = plan; SaveState(); });
                await PostPlanAsync(m, plan, $"Round {round} lobbies, seeded from round {round - 1}.").ConfigureAwait(false);
            });
        }
        else if (PlanCommands.Contains(command))
        {
            if (Plan is not { } plan)
            {
                CantDo(m, "No lobbies to change yet: build them first in The Button's Organiser tab.");
                return;
            }
            string result = plan.Apply(command, args);
            SaveState();
            Chain(() => PostPlanAsync(m, plan, result));
        }
    }

    /// <summary>Take over (lead): this lobby carries out the Organiser tab's round changes from now on.</summary>
    private void LeadCommand()
    {
        if (Shared == null || !InTournament)
        {
            Reply("Leading the rounds needs a tournament host code with a results channel.");
            return;
        }
        _isLead = true;
        NoteForReferees($"{LeadNotePrefix}{LobbyLabel()} carries out the round changes from The Button's Organiser tab now.");
        Reply("This lobby now carries out the round changes from The Button's Organiser tab (lobbies, round starts).");
    }

    private void StartRoundFromChannel(int round)
    {
        if (round == Round) return;
        PostWhereToGo(round);
        if (Tracker.InGame)
        {
            _pendingRound = round;
            Reply($"Round {round} was started by the organiser: it begins after this game.");
        }
        else StartRound(round, byOrganiser: true);
    }

    /// <summary>
    /// With a round start (!start), each lobby says where its players go: its voice channel
    /// and lobby code. The lead lobby's message has already pinged everyone with their lobby.
    /// </summary>
    private void PostWhereToGo(int round)
    {
        string? voice = GameVoiceChannel(VoiceMembers);
        if (voice == null && _lobbyCode.Length == 0) return;          // nothing useful to say yet
        var parts = new List<string>();
        if (voice != null) parts.Add($"voice <#{voice}>");
        if (_lobbyCode.Length > 0) parts.Add($"lobby code `{_lobbyCode}`");
        if (_map.Length > 0) parts.Add(_map);
        Post(_settings.StatsWebhookUrl, new WebhookMessage
        {
            Username = ReportFormatter.BotName,
            Content = $"**Round {round} · {LobbyName("Lobby")}:** join " + string.Join(" · ", parts),
        });
    }

    /// <summary>Called after a game ends: a round the organiser started during it takes effect now.</summary>
    private void ApplyPendingRound()
    {
        if (_pendingRound is not int round) return;
        _pendingRound = null;
        StartRound(round, byOrganiser: true);
    }

    /// <summary>Pings each lobby's players (linked ones by mention) in the tournament channel.</summary>
    private async Task AnnounceRoundAsync(ChannelMessage m, int round, int? minutes)
    {
        var sb = new StringBuilder($"**Round {round} {(minutes is int left ? $"starts in {left.Of("minute")}" : "is starting now")}!**");
        var plan = Plan;
        var lobbies = plan?.Round == round ? plan.Lobbies : new();
        foreach (var lobby in lobbies)
        {
            sb.Append($"\n\n**{lobby.Name}**{(lobby.Host.Length > 0 ? $" (host {lobby.Host})" : "")}: ");
            sb.Append(string.Join(" ", lobby.Players.Select(p => p.DiscordId != null ? $"<@{p.DiscordId}>" : p.Name)));
        }
        var mentions = lobbies.SelectMany(l => l.Players).Select(p => p.DiscordId).OfType<string>().Distinct().ToList();
        if (await PingAsync(sb.ToString(), mentions).ConfigureAwait(false) is { Ok: false } result) _log.Error("Could not post the round start: " + result);
        await Shared!.ReactAsync(m.Id, "✅").ConfigureAwait(false);

        if (minutes > 0) _ = ReminderAsync(round, minutes.Value, mentions);
    }

    /// <summary>Posts to the tournament channel, pinging these people (null: no webhook to post with).</summary>
    private async Task<DiscordResult?> PingAsync(string text, List<string> mentions) =>
        string.IsNullOrWhiteSpace(_settings.StatsWebhookUrl) ? null : await _rest.ExecuteWebhookAsync(_settings.StatsWebhookUrl, new WebhookMessage
        {
            Username = ReportFormatter.BotName,
            Content = ReportFormatter.Clip(text, 2000),
            AllowedMentions = new AllowedMentions { Users = mentions.Take(100).ToList() },
        }).ConfigureAwait(false);

    /// <summary>Waits for the start time off the post queue, then pings everyone again.</summary>
    private async Task ReminderAsync(int round, int minutes, List<string> mentions)
    {
        try { await Delay(TimeSpan.FromMinutes(minutes)).ConfigureAwait(false); }
        catch (Exception) { return; }
        Chain(() => PingAsync(string.Join(" ", mentions.Select(id => $"<@{id}>").Prepend($"**Round {round} is starting now!** Head to your lobby.")), mentions));
    }

    /// <summary>How the start reminder waits; tests replace it.</summary>
    public Func<TimeSpan, Task> Delay { get; set; } = t => Task.Delay(t);

    /// <summary>The lobbies as they are now, in the results channel, and the ✅ on the message that asked.</summary>
    private async Task PostPlanAsync(ChannelMessage m, LobbyPlan plan, string headline)
    {
        var sb = new StringBuilder(headline);
        foreach (var lobby in plan.Lobbies)
        {
            sb.Append($"\n\n**{lobby.Name}** · {(lobby.Host.Length > 0 ? "host " + lobby.Host : "no host yet")} · {lobby.Players.Count.Of("player")}\n");
            sb.Append(string.Join("\n", lobby.Players.Select((p, i) =>
                $"`{i + 1,2}.` {p.Name} — {ReportFormatter.Pts(p.Points)} ({p.From}){(p.DiscordId == null ? " · not linked" : "")}")));
        }
        if (plan.Alternates.Count > 0)
            sb.Append("\n\n**Alternates:** " + string.Join(", ", plan.Alternates.Take(5).Select(p => $"{p.Name} ({ReportFormatter.Pts(p.Points)})")));
        sb.Append($"\n\nChange them in The Button's Organiser tab (Rounds), then start round {plan.Round} there.");
        await Shared!.PostNoteAsync(ReportFormatter.Clip(sb.ToString(), 2000)).ConfigureAwait(false);
        await Shared.ReactAsync(m.Id, "✅").ConfigureAwait(false);
    }

    /// <summary>Says in the results channel why this command can't be done, and marks it ❓.</summary>
    private void CantDo(ChannelMessage m, string why) => Chain(() => CantDoAsync(m, why));

    private async Task CantDoAsync(ChannelMessage m, string why)
    {
        await Shared!.PostNoteAsync(why).ConfigureAwait(false);
        await Shared.ReactAsync(m.Id, "❓").ConfigureAwait(false);
    }
}
