using AmongUs.GameOptions;

namespace TournamentTracker.Plugin;

/// <summary>
/// The roles for a game, sent once per player. While the game hands out roles (RoleManager.SelectRoles)
/// its role messages are held back; then the impostor rotation and the referee ghost slot are
/// applied to them (TournamentTracker.RolePlan) and each player's role is sent once. Changing a role
/// afterwards meant a second role message for that player, and Among Us's servers kick a host for that.
/// </summary>
internal static class RoleChoice
{
    /// <summary>Holding the game's role messages back (only while it hands out roles, and only when there's something to change).</summary>
    public static bool Collecting;
    /// <summary>Sending the final roles: those go through.</summary>
    public static bool Sending;
    public static readonly Dictionary<byte, (PlayerControl Pc, RoleTypes Role, bool Override)> Chosen = new();
    private static readonly Random Random = new();

    /// <summary>From the game's role hook (so as the host, with a session: see Hook.Run).</summary>
    public static void Begin()
    {
        Chosen.Clear();
        var session = TournamentPlugin.Session;
        // Safe mode is held from here (the game's first move) until the lobby: the referee slot
        // can't switch on or off half way through a game.
        Safety.HoldForGame();
        bool wanted = session.RotationOn || session.RefSlotKey != null;
        // Safe mode: the game's own role messages go out untouched (holding them back and sending
        // them again is exactly what a newer game might not accept).
        if (wanted && Safety.GameOn)
        {
            HeldBack(session);
            TournamentPlugin.Logger.Warn("Roles: safe mode is on, so the game's own roles stand this game (no rotation, no referee slot).");
            wanted = false;
        }
        Collecting = wanted;
    }

    /// <summary>Safe mode leaves out what would have changed the roles: said once a session for each.</summary>
    public static void HeldBack(TournamentSession session)
    {
        if (session.RefSlotKey != null) Safety.HeldBack("the referee ghost slot", "The referee gets a role and plays as an ordinary player: turn the referee slot off until the mod is updated.");
        if (session.RotationOn) Safety.HeldBack("the impostor rotation");
    }

    public static void Finish()
    {
        if (!Collecting) return;
        Collecting = false;
        var session = TournamentPlugin.Session;
        if (Chosen.Count == 0)
        {
            TournamentPlugin.Logger.Warn("Roles: the game didn't hand them out as expected, so the rotation and the referee slot were left out this game.");
            return;
        }
        var plan = new Dictionary<byte, ushort>();
        try
        {
            var chosen = Chosen.ToDictionary(kv => kv.Key, kv => ((ushort)kv.Value.Role, Impostor: RoleManager.IsImpostorRole(kv.Value.Role)));
            var players = Game.Players();
            var picks = session.PickImpostors(players, chosen.Values.Count(c => c.Impostor));
            plan = RolePlan.Plan(chosen, session.RefSlotPlayerId(players), picks, Random);
        }
        catch (Exception e)
        {
            TournamentPlugin.Logger.Error("Roles: couldn't apply the rotation or referee slot (" + e.Message + "); the game's roles stand.");
        }
        // Each player's role, once.
        Sending = true;
        try
        {
            foreach (var kv in Chosen)
            {
                var role = plan.TryGetValue(kv.Key, out var r) ? (RoleTypes)r : kv.Value.Role;
                NetLog.Sent($"role for player {kv.Key}: {role}");
                try { kv.Value.Pc.RpcSetRole(role, kv.Value.Override); }
                catch (Exception e) { TournamentPlugin.Logger.Error($"Roles: couldn't set player {kv.Key}'s role: {e.Message}"); }
            }
        }
        finally { Sending = false; Chosen.Clear(); }
    }
}
