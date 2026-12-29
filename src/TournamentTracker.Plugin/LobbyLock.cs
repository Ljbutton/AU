using AmongUs.GameOptions;

namespace TournamentTracker.Plugin;

/// <summary>
/// Reads and writes the host's game settings for the tournament settings lock. Each
/// setting is read and written on its own, so one the game renames only stops that one.
/// </summary>
internal static class LobbyLock
{
    private static readonly HashSet<string> Failed = new();

    /// <summary>One setting: from the game into the settings, and back (when they say what it should be).</summary>
    private sealed record Setting(string What, Action<IGameOptions, LobbySettings> Read, Action<IGameOptions, LobbySettings> Write);

    private static Setting Int(string what, Int32OptionNames option, Func<LobbySettings, int?> get, Action<LobbySettings, int> set) =>
        new(what, (o, s) => set(s, o.GetInt(option)), (o, s) => { if (get(s) is int v) o.SetInt(option, v); });
    private static Setting Float(string what, FloatOptionNames option, Func<LobbySettings, float?> get, Action<LobbySettings, float> set) =>
        new(what, (o, s) => set(s, o.GetFloat(option)), (o, s) => { if (get(s) is float v) o.SetFloat(option, v); });
    private static Setting Bool(string what, BoolOptionNames option, Func<LobbySettings, bool?> get, Action<LobbySettings, bool> set) =>
        new(what, (o, s) => set(s, o.GetBool(option)), (o, s) => { if (get(s) is bool v) o.SetBool(option, v); });

    private static readonly Setting[] Settings =
    {
        Int("impostors", Int32OptionNames.NumImpostors, s => s.Impostors, (s, v) => s.Impostors = v),
        Bool("confirm ejects", BoolOptionNames.ConfirmImpostor, s => s.ConfirmEjects, (s, v) => s.ConfirmEjects = v),
        Int("emergency meetings", Int32OptionNames.NumEmergencyMeetings, s => s.EmergencyMeetings, (s, v) => s.EmergencyMeetings = v),
        Bool("anonymous votes", BoolOptionNames.AnonymousVotes, s => s.AnonymousVotes, (s, v) => s.AnonymousVotes = v),
        Int("emergency cooldown", Int32OptionNames.EmergencyCooldown, s => s.EmergencyCooldown, (s, v) => s.EmergencyCooldown = v),
        Int("discussion time", Int32OptionNames.DiscussionTime, s => s.DiscussionTime, (s, v) => s.DiscussionTime = v),
        Int("voting time", Int32OptionNames.VotingTime, s => s.VotingTime, (s, v) => s.VotingTime = v),
        Float("player speed", FloatOptionNames.PlayerSpeedMod, s => s.PlayerSpeed, (s, v) => s.PlayerSpeed = v),
        Float("crewmate vision", FloatOptionNames.CrewLightMod, s => s.CrewmateVision, (s, v) => s.CrewmateVision = v),
        Float("impostor vision", FloatOptionNames.ImpostorLightMod, s => s.ImpostorVision, (s, v) => s.ImpostorVision = v),
        Float("kill cooldown", FloatOptionNames.KillCooldown, s => s.KillCooldown, (s, v) => s.KillCooldown = v),
        Int("kill distance", Int32OptionNames.KillDistance, s => s.KillDistance, (s, v) => s.KillDistance = v),
        Bool("visual tasks", BoolOptionNames.VisualTasks, s => s.VisualTasks, (s, v) => s.VisualTasks = v),
        Int("common tasks", Int32OptionNames.NumCommonTasks, s => s.CommonTasks, (s, v) => s.CommonTasks = v),
        Int("long tasks", Int32OptionNames.NumLongTasks, s => s.LongTasks, (s, v) => s.LongTasks = v),
        Int("short tasks", Int32OptionNames.NumShortTasks, s => s.ShortTasks, (s, v) => s.ShortTasks = v),
        Int("task bar", Int32OptionNames.TaskBarMode, s => s.TaskBarMode, (s, v) => s.TaskBarMode = v),
        Bool("ghosts do tasks", BoolOptionNames.GhostsDoTasks, s => s.GhostsDoTasks, (s, v) => s.GhostsDoTasks = v),
    };

    /// <summary>The lobby's settings; roles and role options only for those <paramref name="want"/> names.</summary>
    public static LobbySettings Read(LobbySettings? want = null)
    {
        var o = Game.Options();
        var s = new LobbySettings();
        if (o == null) return s;
        foreach (var setting in Settings) Try("read", setting.What, () => setting.Read(o, s));
        Try("read", "roles", () =>
        {
            var roles = o.RoleOptions;
            s.RolesOff = !RolesToBeOff(want).Any(role =>
            {
                try { return roles.GetNumPerGame(role) > 0 && roles.GetChancePerGame(role) > 0; }
                catch (Exception) { return false; /* a role this version doesn't have */ }
            });
        });
        if (want?.Roles != null)
        {
            s.Roles = new();
            foreach (var name in want.Roles.Keys)
            {
                if (!Enum.TryParse(name, out RoleTypes role)) Unknown("role " + name);
                else Try("read", name, () => s.Roles[name] = new[] { o.RoleOptions.GetNumPerGame(role), o.RoleOptions.GetChancePerGame(role) });
            }
        }
        if (want?.Options != null)
        {
            s.Options = new();
            foreach (var name in want.Options.Keys)
                Try("read", name, () =>
                {
                    if (Enum.TryParse(name, out FloatOptionNames f)) s.Options[name] = o.GetFloat(f);
                    else if (Enum.TryParse(name, out BoolOptionNames b)) s.Options[name] = o.GetBool(b) ? 1 : 0;
                    else if (Enum.TryParse(name, out Int32OptionNames i)) s.Options[name] = o.GetInt(i);
                    else Unknown("option " + name);
                });
        }
        return s;
    }

    /// <summary>Puts back whatever differs from <paramref name="want"/> and sends it to everyone. Returns what changed.</summary>
    public static List<string> Enforce(LobbySettings want)
    {
        var o = Game.Options();
        if (o == null) return new List<string>();
        var changed = want.Differences(Read(want));
        if (changed.Count == 0) return changed;

        foreach (var setting in Settings) Try("set", setting.What, () => setting.Write(o, want));
        if (want.RolesOff == true)
            Try("set", "roles", () =>
            {
                var roles = o.RoleOptions;
                foreach (var role in RolesToBeOff(want))
                {
                    try { roles.SetRoleRate(role, 0, 0); }
                    catch (Exception) { /* a role this version doesn't have */ }
                }
            });
        if (want.Roles != null)
            foreach (var (name, rate) in want.Roles)
                if (rate is { Length: >= 2 } && Enum.TryParse(name, out RoleTypes role))
                    Try("set", "role " + name, () => o.RoleOptions.SetRoleRate(role, Math.Clamp(rate[0], 0, 15), Math.Clamp(rate[1], 0, 100)));
        if (want.Options != null)
            foreach (var (name, v) in want.Options)
                Try("set", name, () =>
                {
                    if (Enum.TryParse(name, out FloatOptionNames f)) o.SetFloat(f, (float)v);
                    else if (Enum.TryParse(name, out BoolOptionNames b)) o.SetBool(b, v >= 0.5);
                    else if (Enum.TryParse(name, out Int32OptionNames i)) o.SetInt(i, (int)Math.Round(v));
                });

        NetLog.Sent("settings sync (" + string.Join(", ", changed.Take(4)) + (changed.Count > 4 ? $" and {changed.Count - 4} more" : "") + ")");
        Try("set", "sync", () => GameManager.Instance.LogicOptions.SyncOptions());
        return changed;
    }

    /// <summary>Every role other than plain crewmate, impostor, their ghosts, and those meant to be on.</summary>
    private static IEnumerable<RoleTypes> RolesToBeOff(LobbySettings? want) =>
        Enum.GetValues<RoleTypes>().Where(role =>
        {
            string name = role.ToString();
            return name != "Crewmate" && name != "Impostor" && !name.EndsWith("Ghost", StringComparison.Ordinal) && want?.Roles?.ContainsKey(name) != true;
        });

    private static void Unknown(string what)
    {
        if (Failed.Add("unknown " + what)) TournamentPlugin.Logger.Warn($"Settings lock: this game version has no {what}; it's skipped.");
    }

    /// <summary>Reads or sets one thing: if it can't, that's all that's missed (logged once).</summary>
    private static void Try(string verb, string what, Action action)
    {
        try { action(); }
        catch (Exception e)
        {
            if (Failed.Add(verb + " " + what)) TournamentPlugin.Logger.Warn($"Settings lock can't {verb} {what}: {e.Message}");
        }
    }
}
