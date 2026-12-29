using TMPro;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TournamentTracker.Plugin;

/// <summary>What the mod draws on the host's screen: its own text over the game, and small pictures made once.</summary>
internal static class Drawing
{
    /// <summary>The camera that draws this layer (the main one if it draws everything).</summary>
    public static Camera? CameraFor(int layer)
    {
        int bit = 1 << layer;
        Camera? best = null;
        foreach (var c in Camera.allCameras)
            if (c != null && c.orthographic && (c.cullingMask & bit) != 0 && (best == null || c.depth > best.depth)) best = c;
        return best ?? Camera.main;
    }

    /// <summary>
    /// White text with a black outline, in the game's own font, on top, carried by the camera and placed
    /// by its <paramref name="pivot"/>. Null, and <paramref name="failed"/> told why, if it couldn't be made.
    /// </summary>
    public static TextMeshPro? MakeText(string name, Camera camera, int layer, TextAlignmentOptions align, Vector2 pivot, float size, float outline, Action<Exception> failed, bool wrap = false)
    {
        try
        {
            var go = new GameObject(name);
            go.layer = layer;
            go.transform.SetParent(camera.transform, false);
            var text = go.AddComponent<TextMeshPro>();
            var font = Object.FindObjectOfType<TextMeshPro>();
            if (font != null && font != text) text.font = font.font;
            text.color = Color.white;
            text.outlineColor = new Color32(0, 0, 0, 255);
            text.sortingOrder = 500;
            text.alignment = align;
            text.enableWordWrapping = wrap;
            text.richText = true;
            text.fontSize = size;
            text.outlineWidth = outline;
            text.rectTransform.pivot = pivot;
            return text;
        }
        catch (Exception e)
        {
            failed(e);
            return null;
        }
    }

    /// <summary>The text's box, where it hangs from its camera, and its scale (so it stays the same size whatever the zoom).</summary>
    public static void Place(TextMeshPro text, float scale, Vector2 box, Vector3 at)
    {
        text.transform.localScale = new Vector3(scale, scale, 1);
        text.rectTransform.sizeDelta = box;
        text.transform.localPosition = at;
    }

    /// <summary>Switched on or off, only when it isn't already.</summary>
    public static void Show(this GameObject go, bool on)
    {
        if (go.activeSelf != on) go.SetActive(on);
    }

    /// <summary>On the layer the players are drawn on.</summary>
    public static void OnPlayersLayer(GameObject go)
    {
        var local = PlayerControl.LocalPlayer;
        if (local != null) go.layer = local.gameObject.layer;
    }

    /// <summary>A picture in the world, see-through until it's faded in.</summary>
    public static SpriteRenderer Picture(string name, Sprite sprite)
    {
        var picture = new GameObject(name).AddComponent<SpriteRenderer>();
        picture.sprite = sprite;
        picture.color = new Color(1, 1, 1, 0);
        return picture;
    }

    /// <summary>A picture from its pixels, smoothed when stretched (its <paramref name="border"/> isn't, when drawn sliced), kept for the whole session.</summary>
    public static Sprite MakeSprite(Color32[] px, int w, int h, float ppu, float border = 0)
    {
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
        tex.SetPixels32(px);
        tex.Apply();
        tex.hideFlags = HideFlags.HideAndDontSave;
        var sprite = Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), ppu, 0, SpriteMeshType.FullRect, new Vector4(border, border, border, border));
        sprite.hideFlags = HideFlags.HideAndDontSave;
        return sprite;
    }

    public static float MoveTowards(float current, float target, float most) =>
        MathF.Abs(target - current) <= most ? target : current + MathF.Sign(target - current) * most;

    // ---- Players ------------------------------------------------------------------------------

    /// <summary>The player's own colour (white if unknown), and how light it looks (0 to 1): the darkest ones are lifted to be read.</summary>
    public static Color PlayerColour(NetworkedPlayerInfo? data, out float light)
    {
        int id = data != null && data.DefaultOutfit != null ? data.DefaultOutfit.ColorId : -1;
        var colors = Palette.PlayerColors;
        Color c = id >= 0 && id < colors.Length ? (Color)colors[id] : Color.white;
        light = 0.299f * c.r + 0.587f * c.g + 0.114f * c.b;
        return c;
    }

    /// <summary>The player's roster name (from the caster), else their game name.</summary>
    public static string NameOf(NetworkedPlayerInfo? data)
    {
        string name = data?.PlayerName ?? "?";
        return Plain(TournamentPlugin.Session?.DisplayName(PlayerSnapshot.MakeKey(data?.FriendCode, name)) ?? name);
    }

    /// <summary>No rich-text tricks from players' names and messages.</summary>
    public static string Plain(string s) => s.Replace("<", "‹").Replace(">", "›");

    /// <summary>
    /// Just beside the player's name, from their body: right of it (<paramref name="side"/> 1) or left (-1).
    /// Measuring the name lays its text out, so not every frame; left as it was if there's no name.
    /// </summary>
    public static void BesideName(Frame.Player p, Vector2 body, int side, float gap, ref float x, ref float y)
    {
        try
        {
            var name = p.Pc.cosmetics != null ? p.Pc.cosmetics.nameText : null;
            if (name == null) return;
            var at = name.transform.position;
            x = at.x + side * (name.preferredWidth * name.transform.lossyScale.x / 2 + gap) - body.x;
            y = at.y - body.y;
        }
        catch (Exception) { }
    }
}

/// <summary>How far a player sees from where they are: the walls that block sight, asked of the game's physics.</summary>
internal static class Walls
{
    private static int _mask = -1;
    public static int Mask => _mask >= 0 ? _mask : _mask = 1 << LayerMask.NameToLayer("Shadow");

    // The rays' directions for each ray count, worked out once with plain .NET maths: Unity's crosses into the
    // game's native code on every call (sine, cosine, each new vector), tens of thousands of times a second.
    private static readonly Dictionary<int, (float[] Cos, float[] Sin)> Known = new();

    public static (float[] Cos, float[] Sin) Directions(int rays)
    {
        if (Known.TryGetValue(rays, out var d)) return d;
        d = (new float[rays], new float[rays]);
        for (int i = 0; i < rays; i++)
        {
            float a = MathF.PI * 2 * i / rays;
            d.Cos[i] = MathF.Cos(a);
            d.Sin[i] = MathF.Sin(a);
        }
        return Known[rays] = d;
    }

    /// <summary>How far each ray from here gets before a wall, at most <paramref name="radius"/> (one ray for each place in <paramref name="reach"/>).</summary>
    public static void Cast(Vector2 origin, float radius, float[] reach)
    {
        var (cos, sin) = Directions(reach.Length);
        int mask = Mask;
        for (int i = 0; i < reach.Length; i++)
        {
            Vector2 dir = default;
            dir.x = cos[i];
            dir.y = sin[i];
            // No wall: a zero distance (nothing hit). Players never start inside a wall's edge.
            // Read straight from the result (its "distance" getter is another call into the game).
            float d = Physics2D.Raycast(origin, dir, radius, mask).m_Distance;
            reach[i] = d > 0f ? d : radius;
        }
    }
}
