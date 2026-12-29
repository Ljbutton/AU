using AmongUs.GameOptions;
using InnerNet;
using TournamentTracker.Voice;

namespace TournamentTracker.Plugin;

/// <summary>Everything the mod reads from the game lives here, so a game update breaks one file.</summary>
internal static class Game
{
    /// <summary>True while this client hosts a real (not freeplay) lobby: the only time the mod acts.</summary>
    public static bool IsHost
    {
        get
        {
            var client = AmongUsClient.Instance;
            return client != null && client.AmHost && client.NetworkMode != NetworkModes.FreePlay;
        }
    }

    /// <summary>A game is being played (its meetings included), whoever hosts it.</summary>
    public static bool Started
    {
        get
        {
            var client = AmongUsClient.Instance;
            return client != null && client.GameState == InnerNetClient.GameStates.Started;
        }
    }

    /// <summary>A meeting, or who it sent out, is on screen.</summary>
    public static bool InMeeting => MeetingHud.Instance != null || ExileController.Instance != null;

    /// <summary>The chat is open: the keys and the wheel are for typing and reading then, not for the camera.</summary>
    public static bool ChatOpen()
    {
        try { return HudManager.InstanceExists && HudManager.Instance.Chat != null && HudManager.Instance.Chat.IsOpenOrOpening; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// When someone last called a meeting (report or button), by the game's clock. The meeting
    /// screen only appears after the report animation, a couple of seconds later; automute
    /// follows the call so voices open sooner.
    /// </summary>
    public static float MeetingCalledAt = -100f;

    /// <summary>
    /// The lobby's start countdown is running, or the game is starting: nothing is sent to the
    /// players then (a settings message as the game started is a likely way to have the server
    /// drop the room).
    /// </summary>
    public static bool Starting()
    {
        try
        {
            return GameStartManager.InstanceExists && GameStartManager.Instance.startState != GameStartManager.StartingStates.NotStarting;
        }
        catch (Exception) { return true; }
    }

    /// <summary>
    /// The role intro is up (from the black screen before it until it has faded out). The HUD's own
    /// flag: looking for the intro's object goes through the whole scene.
    /// </summary>
    public static bool IntroShowing()
    {
        try { return HudManager.InstanceExists && HudManager.Instance.IsIntroDisplayed; }
        catch (Exception) { return false; }
    }

    public static VoicePhase Phase()
    {
        if (!IsHost) return VoicePhase.Menu;
        return AmongUsClient.Instance.GameState switch
        {
            InnerNetClient.GameStates.Joined => VoicePhase.Lobby,
            InnerNetClient.GameStates.Ended => VoicePhase.GameOver,
            InnerNetClient.GameStates.Started => InMeeting || UnityEngine.Time.unscaledTime - MeetingCalledAt < 6f ? VoicePhase.Meeting : VoicePhase.Tasks,
            _ => VoicePhase.Menu,
        };
    }

    public static List<PlayerSnapshot> Players()
    {
        var list = new List<PlayerSnapshot>();
        var data = GameData.Instance;
        if (data == null) return list;
        var all = data.AllPlayers;
        for (int i = 0; i < all.Count; i++)
        {
            var p = all[i];
            if (p != null) list.Add(Snapshot(p));
        }
        return list;
    }

    /// <summary>What the session knows a player by.</summary>
    public static string Key(NetworkedPlayerInfo p) => PlayerSnapshot.MakeKey(p.FriendCode, p.PlayerName ?? "");

    private static PlayerSnapshot Snapshot(NetworkedPlayerInfo p)
    {
        var role = p.Role;
        bool impostor = role != null && role.IsImpostor;
        int done = 0, total = 0, longDone = 0, longTotal = 0;
        var tasks = p.Tasks;
        if (!impostor && tasks != null)
        {
            for (int i = 0; i < tasks.Count; i++)
            {
                bool isLong = IsLongTask(tasks[i].TypeId);
                total++;
                if (isLong) longTotal++;
                if (tasks[i].Complete)
                {
                    done++;
                    if (isLong) longDone++;
                }
            }
        }

        string name = p.PlayerName ?? "";
        var local = PlayerControl.LocalPlayer;
        return new PlayerSnapshot
        {
            IsHost = local != null && local.PlayerId == p.PlayerId,
            PlayerId = p.PlayerId,
            Key = PlayerSnapshot.MakeKey(p.FriendCode, name),
            Name = name,
            ColorId = p.DefaultOutfit != null ? p.DefaultOutfit.ColorId : 0,
            Role = role != null ? role.Role.ToString() : "Crewmate",
            IsImpostor = impostor,
            IsDead = p.IsDead,
            Disconnected = p.Disconnected,
            TasksCompleted = done,
            TasksTotal = total,
            LongTasksCompleted = longDone,
            LongTasksTotal = longTotal,
        };
    }

    // The map's long tasks, read once per map.
    private static readonly HashSet<byte> LongTasks = new();
    private static ShipStatus? _longTasksOf;

    /// <summary>A player's task, by its type ID, is one of the map's long tasks.</summary>
    private static bool IsLongTask(byte typeId)
    {
        var ship = ShipStatus.Instance;
        if (ship == null) return false;
        if (!ReferenceEquals(_longTasksOf, ship))
        {
            _longTasksOf = ship;
            LongTasks.Clear();
            var longTasks = ship.LongTasks;
            if (longTasks != null)
                for (int i = 0; i < longTasks.Length; i++)
                    if (longTasks[i] != null) LongTasks.Add((byte)longTasks[i].Index);
        }
        return LongTasks.Contains(typeId);
    }

    /// <summary>
    /// The game's current options, or null when there are none yet. The getter itself throws
    /// (a NullReferenceException inside the game) before the game has any, e.g. in the menus.
    /// </summary>
    public static IGameOptions? Options()
    {
        try
        {
            var manager = GameOptionsManager.Instance;
            return manager == null ? null : manager.CurrentGameOptions;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string LobbyCode()
    {
        var client = AmongUsClient.Instance;
        return client == null ? "" : GameCode.IntToGameName(client.GameId);
    }

    /// <summary>The server region this game is on ("North America"…), or "" if unknown.</summary>
    public static string Region()
    {
        try
        {
            var servers = ServerManager.InstanceExists ? ServerManager.Instance : null;
            return servers?.CurrentRegion?.Name ?? "";
        }
        catch (Exception) { return ""; }
    }

    /// <summary>The map's number, or -1 when there are no options yet.</summary>
    public static int MapId() => Options()?.MapId ?? -1;

    public static string MapName()
    {
        int map = MapId();
        return map < 0 ? "Unknown map" : Maps.Name(map);
    }

    /// <summary>Shows a line in the host's chat only.</summary>
    public static void LocalChat(string text)
    {
        // InstanceExists, not Instance: Instance makes an empty HudManager when there's none.
        var hud = HudManager.InstanceExists ? HudManager.Instance : null;
        var local = PlayerControl.LocalPlayer;
        if (hud == null || hud.Chat == null || local == null)
        {
            TournamentPlugin.Logger.Info("[chat] " + text);
            return;
        }
        hud.Chat.AddChat(local, "[Tracker] " + text, false);
    }

    /// <summary>Sends a line to the whole lobby, as the host. Only used in the lobby, where chat is open.</summary>
    public static bool PublicChat(string text)
    {
        var local = PlayerControl.LocalPlayer;
        if (local == null || AmongUsClient.Instance == null
            || AmongUsClient.Instance.GameState != InnerNetClient.GameStates.Joined)
            return false;
        if (text.Length > 100) text = text.Substring(0, 99) + "…";
        NetLog.Sent("chat: " + (text.Length > 40 ? text.Substring(0, 39) + "…" : text));
        local.RpcSendChat(text);
        return true;
    }
}
