using TMPro;
using UnityEngine;

namespace TournamentTracker.Plugin;

/// <summary>
/// The referee's mini chat: in meetings, the newest chat messages along the bottom edge of the
/// host's screen, below the name plates, so the chat never has to be opened to follow the
/// vote. Not shown during play. The chat button still opens the full chat to type in.
/// </summary>
internal static class MiniChat
{
    /// <summary>Lines shown at once (the newest), so it stays below the name plates.</summary>
    private const int Shown = 3;

    private static readonly List<string> Lines = new();
    private static TextMeshPro? _text;
    private static bool _dirty = true;
    /// <summary>The camera that draws the meeting screen, and the meeting it was looked up for.</summary>
    private static Camera? _on;
    private static MeetingHud? _onFor;

    /// <summary>A message shown in this game's chat (from the AddChat hook).</summary>
    public static void Add(PlayerControl? from, string? message)
    {
        if (string.IsNullOrWhiteSpace(message) || !Game.IsHost) return;
        var data = from != null ? from.Data : null;
        // The player's own colour; only the darkest (black, brown) lifted a little to read.
        var colour = Drawing.PlayerColour(data, out float light);
        if (light < 0.2f) colour = Color.Lerp(colour, Color.white, 0.25f);
        string ghost = data != null && data.IsDead ? " <color=#9AA6B2>(dead)</color>" : "";
        Lines.Add($"<color=#{ColorUtility.ToHtmlStringRGB(colour)}><b>{Drawing.NameOf(data)}</b></color>{ghost}: {Drawing.Plain(message!)}");
        while (Lines.Count > Shown) Lines.RemoveAt(0);
        _dirty = true;
    }

    /// <summary>
    /// A game is starting (from the start hook): the lines from the lobby and the last game go, so
    /// the first meeting on stream doesn't open with old messages.
    /// </summary>
    public static void NewGame()
    {
        Lines.Clear();
        _dirty = true;
    }

    /// <summary>Kept out of the player camera's pictures (it's drawn in the world, near the host's view).</summary>
    public static void Hide(bool hide)
    {
        if (_text == null) return;
        if (hide)
        {
            _hiddenForCam = _text.gameObject.activeSelf;
            if (_hiddenForCam) _text.gameObject.SetActive(false);
        }
        else if (_hiddenForCam)
        {
            _text.gameObject.SetActive(true);
            _hiddenForCam = false;
        }
    }
    private static bool _hiddenForCam;

    public static void Update()
    {
        // Only in meetings (the vote is when the chat matters); never during play.
        var meeting = MeetingHud.Instance;
        if (meeting == null || !RefSlot.LocalIsRefereeGhost())
        {
            if (_text != null) _text.gameObject.Show(false);
            return;
        }
        // Drawn by the camera that draws the meeting screen (the HUD's; the game camera if it draws both), so it's on top of it.
        if (_on == null || _onFor != meeting)
        {
            _on = Drawing.CameraFor(meeting.gameObject.layer);
            _onFor = meeting;
        }
        var camera = _on;
        if (camera == null) return;
        if (_text == null)
        {
            // A thin outline, so the names keep their colour.
            _text = Drawing.MakeText("TT Mini chat", camera, meeting.gameObject.layer, TextAlignmentOptions.Bottom, new Vector2(0.5f, 0), 1.15f, 0.12f,
                e => TournamentPlugin.Logger.Warn("Mini chat: couldn't make the text: " + e.Message), wrap: true);
            if (_text == null) return;
            _dirty = true;
        }
        _text.gameObject.Show(true);
        if (_dirty)
        {
            _dirty = false;
            _text.text = Lines.Count == 0 ? "<color=#9AA6B2>Chat shows here.</color>" : string.Join("\n", Lines);
        }

        // On the meeting tablet, in the empty space right of the last row of name cards (10–11
        // players leave it free), the same size whatever the camera's zoom.
        float size = camera.orthographicSize, scale = size / 3f, wide = 3f * camera.aspect;
        // In front of the meeting screen, but not so close the camera cuts it off.
        float z = Math.Max(camera.nearClipPlane + 0.2f, meeting.transform.position.z - camera.transform.position.z - 3f);
        Drawing.Place(_text, scale, new Vector2(wide, 1), new Vector3(wide * 0.36f * scale, -0.64f * size, z));
    }
}
