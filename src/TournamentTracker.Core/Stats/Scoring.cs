using System.Globalization;

namespace TournamentTracker.Stats;

/// <summary>
/// The tournament point sheet. Impostors and crewmates score on different rules, and the
/// win or loss points depend on how the game ended.
/// </summary>
public static class Scoring
{
    /// <summary>Writes in how the game ended, who survived and who won, and scores everyone.</summary>
    public static void Finish(GameRecord game, string reason, string? winner, ScoringRules r)
    {
        game.EndReason = reason;
        game.Winner = winner;
        foreach (var p in game.Players)
        {
            p.Survived = p.DeathCause == null;
            p.Won = winner != null && p.IsImpostor == (winner == Outcome.Impostors) && p.DeathCause != "Disconnected";
        }
        ScoreGame(game, r);
    }

    /// <summary>Scores every player, then lifts or lowers the first crewmate killed to their share of the crew average.</summary>
    public static void ScoreGame(GameRecord game, ScoringRules r)
    {
        foreach (var p in game.Players)
        {
            p.PointBreakdown = game.Winner != null ? Breakdown(p, game, r) : new List<PointLine>();
            p.Points = p.PointBreakdown.Sum(l => l.Points);
        }
        if (game.Winner == null || r.DiedFirstShareOfCrewAverage <= 0) return;

        var first = game.Players.FirstOrDefault(p => !p.IsImpostor && p.DiedFirst && p.DeathCause == "Killed");
        if (first == null) return;
        var teammates = game.Players.Where(p => !p.IsImpostor && p != first && p.DeathCause != "Disconnected").ToList();
        if (teammates.Count == 0) return;

        double average = teammates.Average(p => p.Points);
        double target = r.DiedFirstShareOfCrewAverage * average;
        double change = target - first.Points;
        if (change == 0) return;
        first.PointBreakdown.Add(new PointLine(
            $"Died first: {Percent(r.DiedFirstShareOfCrewAverage)} of crew average {OneDecimal(average)}", change));
        first.Points = target;
    }

    private static List<PointLine> Breakdown(GamePlayer p, GameRecord game, ScoringRules r)
    {
        var lines = new List<PointLine>();
        void Add(string rule, double points, int times = 1)
        {
            if (times > 0 && points != 0) lines.Add(new PointLine(times > 1 ? $"{rule} x{times}" : rule, points * times));
        }

        if (p.IsImpostor)
        {
            Add("Kill", r.Kill, p.Kills);
            if (p.FirstBlood) Add("First blood", r.FirstBlood);
            Add("Voted a crewmate out", r.VotedCrewmateOut, p.EjectVotesOnCrewmate);
            if (p.ImpostorEjectOrder == 1) Add("Voted out first", r.VotedOutFirst);
            else if (p.ImpostorEjectOrder > 1) Add("Voted out last", r.VotedOutLast);
        }
        else
        {
            if (p.AllTasksDone) Add("Completed tasks", r.CompletedTasks);
            Add("Correct vote out", r.CorrectVoteOut, p.EjectVotesOnImpostor);
            Add("Caught and voted out killer", r.CaughtKiller, p.CaughtKiller);
            if (p.DeathCause == "Killed") Add("Got killed", r.GotKilled);
            if (p.DeathCause == "Ejected") Add("Voted out", r.EjectedAsCrew);
            Add("Incorrect vote out", r.IncorrectVoteOut, p.EjectVotesOnCrewmate);

            // Voting: the share of meetings (while alive) where they voted for someone, and the share of those votes on an impostor.
            int meetings = p.VotesCast + p.Skips + p.MissedVotes;
            if (meetings > 0) Add($"Voted in {p.VotesCast}/{meetings} meetings", r.VotingBonus * p.VotesCast / meetings);
            int graded = p.CorrectVotes + p.IncorrectVotes;
            if (graded > 0)
            {
                double right = (double)p.CorrectVotes / graded;
                Add($"Votes right {p.CorrectVotes}/{graded} ({Percent(right)})", Share(r.CorrectVoteBonus, right, r));
            }
            if (p.TasksTotal > 0)
            {
                double effort = TaskEffort(p, r.LongTaskWeight);
                Add($"Tasks {Percent(effort)}", Share(r.TaskPercentBonus, effort, r));
            }
        }

        string kind = Outcome.Kind(game.EndReason);
        bool won = p.IsImpostor == (game.Winner == Outcome.Impostors);
        bool left = p.DeathCause == "Disconnected", alive = p.DeathCause == null || p.LeftAlive;
        string gone = left ? " (left the game)" : "";
        var (rule, points) = (p.IsImpostor, won, kind) switch
        {
            // Leaving doesn't dodge a loss, but a player who left doesn't share the win.
            (_, true, _) when left => ("", 0.0),
            (_, true, "Disconnect") => ("Win by disconnect", r.DisconnectWin),
            (true, true, "Sabotage") => ("Sabotage win", r.ImpostorSabotageWin),
            (true, true, "Vote") => ("Vote win", r.ImpostorVoteWin),
            (true, true, "Kill") => ("Kill win", r.ImpostorKillWin),
            (true, false, "Tasks") => ("Lost to tasks" + gone, r.ImpostorTaskLoss),
            (true, false, "Vote") => ("Lost to vote" + gone, r.ImpostorVoteLoss),
            (false, true, "Tasks") => ("Task win", r.CrewTaskWin),
            (false, true, "Vote") => ("Vote win", r.CrewVoteWin),
            (false, false, "Sabotage") when alive => ("Lost to sabotage while alive", r.CrewSabotageLossAlive),
            (false, false, not "Disconnect") => ("Lost" + gone, r.CrewOtherLoss),
            _ => ("", 0.0),
        };
        Add(rule, points);

        // Alive when the crew lost: more the longer the game ran, up to the cap.
        if (!p.IsImpostor && !won && alive && kind != "Disconnect")
        {
            int rounds = game.Meetings.Count + 1;
            double penalty = r.AliveLossPerRound * rounds;
            if (r.AliveLossCap != 0 && Math.Abs(penalty) > Math.Abs(r.AliveLossCap)) penalty = r.AliveLossCap;
            Add($"Alive at the loss ({rounds.Of("round")})", penalty);
        }
        return lines;
    }

    /// <summary>
    /// A percentage bonus: <paramref name="max"/> times the share (0–1) from <see cref="ScoringRules.LowPercentBelow"/> (25%)
    /// up; below that it slides in a straight line down to <see cref="ScoringRules.LowPercentPoints"/> (−2) at 0%.
    /// </summary>
    public static double Share(double max, double share, ScoringRules r)
    {
        double below = Math.Clamp(r.LowPercentBelow, 0, 1);
        return share >= below ? max * share : r.LowPercentPoints + (max * below - r.LowPercentPoints) * share / below;
    }

    /// <summary>Share of the task work done, a long task counting <paramref name="longWeight"/> times a short one.</summary>
    public static double TaskEffort(GamePlayer p, double longWeight)
    {
        double extra = Math.Max(0, longWeight - 1), total = p.TasksTotal + extra * p.LongTasksTotal;
        return total <= 0 ? 0 : Math.Clamp((p.TasksCompleted + extra * p.LongTasksCompleted) / total, 0, 1);
    }

    /// <summary>To one decimal (+ 0.0: a tiny negative average shows as "0", not "-0").</summary>
    private static string OneDecimal(double value) =>
        (Math.Round(value, 1, MidpointRounding.AwayFromZero) + 0.0).ToString("0.#", CultureInfo.InvariantCulture);

    private static string Percent(double share) => (int)Math.Round(100 * share, MidpointRounding.AwayFromZero) + "%";
}
