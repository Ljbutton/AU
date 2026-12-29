using TMPro;
using UnityEngine;

namespace TournamentTracker.Plugin;

/// <summary>
/// The referee's screen (and so the stream's wide view): a small list down the left edge of the
/// players, in each one's colour, with who is dead or gone and a red IMP by the impostors (the
/// referee's screen already shows them). Only on the referee's own screen, during play (meetings
/// show the cards), and nothing is sent to the players.
/// </summary>
internal static class MiniVitals
{
    private const float Every = 0.25f;
    private static TextMeshPro? _text;
    private static Camera? _on;
    private static float _next;
    private static string _last = "";
    /// <summary>The camera size, shape and near plane the list was last placed for (NaN: not placed yet).</summary>
    private static float _placedSize = float.NaN, _placedAspect, _placedNear;
    private static readonly StringBuilder Text = new(1024);

    /// <summary>
    /// Kept out of the player camera's pictures (it hangs off a camera near the host's view): moved
    /// far off to the side for the picture, and back after. Not switched off and on: that made the
    /// text lay itself out again from scratch for every picture (30 times a second on stream).
    /// </summary>
    public static void Hide(bool hide)
    {
        if (_text == null || hide == _away) return;
        if (hide) _home = _text.transform.localPosition;
        var at = _home;
        if (hide) at.x += 100000f;
        _text.transform.localPosition = at;
        _away = hide;
    }
    private static bool _away;
    private static Vector3 _home;

    private static bool _intro;
    private static float _introAt;

    /// <summary>The role intro (or the black screen before it) is up: checked four times a second.</summary>
    private static bool Intro()
    {
        if (Time.unscaledTime < _introAt) return _intro;
        _introAt = Time.unscaledTime + 0.25f;
        _intro = Game.IntroShowing() || ShipStatus.Instance == null;
        return _intro;
    }

    public static void Update()
    {
        if (!RefSlot.LocalIsRefereeGhost() || Game.InMeeting || !HudManager.InstanceExists || ReplayTheater.Active || Intro())
        {
            if (_text != null) _text.gameObject.Show(false);
            return;
        }
        // The camera that draws the HUD (so the list stays put while the map camera moves and zooms):
        // usually the main camera draws it too; the list is sized to whichever does.
        if (_on == null) _on = Drawing.CameraFor(HudManager.Instance.gameObject.layer);
        var camera = _on;
        if (camera == null) return;
        if (_text == null)
        {
            _text = Drawing.MakeText("TT Mini vitals", camera, HudManager.Instance.gameObject.layer, TextAlignmentOptions.MidlineLeft, new Vector2(0, 0.5f), 1.5f, 0.1f,
                e => TournamentPlugin.Logger.Warn("Mini vitals: couldn't make the text: " + e.Message));
            if (_text == null) return;
            _text.lineSpacing = -8f;
            _last = "";
            _placedSize = float.NaN;
        }
        var text = _text;
        text.gameObject.Show(true);

        // Down the left edge, the same size whatever the zoom: placed again only when the zoom or the window changes.
        float size = camera.orthographicSize, aspect = camera.aspect, near = camera.nearClipPlane;
        if (size != _placedSize || aspect != _placedAspect || near != _placedNear)
        {
            _placedSize = size;
            _placedAspect = aspect;
            _placedNear = near;
            float scale = size / 3f;
            Drawing.Place(text, scale, new Vector2(2.4f, 5f), new Vector3(-size * aspect + 0.12f * scale, 0.1f * size, near + 1f));
        }

        if (Time.unscaledTime < _next) return;
        _next = Time.unscaledTime + Every;
        string now = Build();
        if (now != _last) { _last = now; text.text = now; FitPanel(text); }
    }

    // ---- The panel behind the list, in The Button's look: a dark see-through card with rounded
    // corners and a faint light edge (its --panel and --line colours).

    private static SpriteRenderer? _panel;
    private static Sprite? _panelSprite;
    private const float Pad = 0.12f;

    private static void FitPanel(TextMeshPro text)
    {
        try
        {
            if (_panel == null) MakePanel(text);
            if (_panel == null) return;
            text.ForceMeshUpdate();
            var b = text.textBounds;
            _panel.transform.localPosition = new Vector3(b.center.x, b.center.y, 0.01f);
            _panel.size = new Vector2(b.size.x + Pad * 2, b.size.y + Pad * 2);
        }
        catch (Exception e)
        {
            if (!_panelFailed) TournamentPlugin.Logger.Warn("Mini vitals: no panel behind the list (" + e.Message + ").");
            _panelFailed = true;
        }
    }
    private static bool _panelFailed;

    private static void MakePanel(TextMeshPro text)
    {
        if (_panelFailed) return;
        if (_panelSprite == null)
        {
            const int n = 32, r = 9;
            var px = new Color32[n * n];
            var fill = new Color(14 / 255f, 17 / 255f, 24 / 255f, 0.82f);
            var edge = new Color(1f, 1f, 1f, 0.16f);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    // Distance outside the rounded rectangle's inner corner circles (0 inside the straight parts).
                    float dx = Math.Max(Math.Max(r - x - 0.5f, x + 0.5f - (n - r)), 0), dy = Math.Max(Math.Max(r - y - 0.5f, y + 0.5f - (n - r)), 0);
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    var c = d > r ? new Color(0, 0, 0, 0) : d > r - 1.2f ? edge : fill;
                    if (d > r - 1f && d <= r) c.a *= r - d;        // soft outer edge
                    px[y * n + x] = c;
                }
            _panelSprite = Drawing.MakeSprite(px, n, n, 100f, border: r + 1);
        }
        var go = new GameObject("TT Mini vitals panel");
        go.layer = text.gameObject.layer;
        go.transform.SetParent(text.transform, false);
        _panel = go.AddComponent<SpriteRenderer>();
        _panel.sprite = _panelSprite;
        _panel.drawMode = SpriteDrawMode.Sliced;
        _panel.sortingOrder = text.sortingOrder - 1;
    }

    private static string Build()
    {
        Text.Clear();
        var referee = RefSlot.RefereeId();
        int alive = 0, total = 0;
        foreach (var p in Frame.Players)
        {
            if (p.Data == null || p.Id == referee) continue;
            total++;
            string shown = Drawing.NameOf(p.Data);
            // The darkest colours lifted, so every one reads on the dark panel (black, brown, purple, dark green).
            var colour = Drawing.PlayerColour(p.Data, out float light);
            if (light < 0.45f) colour = Color.Lerp(colour, Color.white, 0.6f - light);
            string hex = ColorUtility.ToHtmlStringRGB(colour);
            // The Button's colours: its pink-red for impostors and deaths, its grey for the gone.
            string imp = p.Impostor ? " <size=75%><color=#FF2D55><b>IMP</b></color></size>" : "";
            if (p.Disconnected) Text.Append($"<color=#9AA4B2><s>{shown}</s></color>{imp} <size=75%><color=#9AA4B2>LEFT</color></size>\n");
            else if (p.Dead) Text.Append($"<color=#{hex}><alpha=#80><s>{shown}</s></color>{imp} <size=75%><color=#FF2D55>DEAD</color></size>\n");
            else { alive++; Text.Append($"<color=#{hex}>{shown}</color>{imp}\n"); }
        }
        Text.Insert(0, $"<size=80%><color=#9AA4B2>PLAYERS</color></size>  <color=#46C28B><b>{alive}</b></color><color=#9AA4B2>/{total} alive</color>\n");
        return Text.ToString().TrimEnd('\n');
    }
}
