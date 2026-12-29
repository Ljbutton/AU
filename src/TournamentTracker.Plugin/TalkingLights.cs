using System.Text.RegularExpressions;
using InnerNet;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TournamentTracker.Plugin;

/// <summary>
/// On the host's screen (and so on stream): who is talking on Discord, for players linked to
/// it. In meetings their card's banner is outlined in their colour; in the lobby a speaker in
/// their colour shows by their name.
/// The bot sits muted in the host's voice channel to see it (it never records anyone).
/// Only drawn in this one game; nothing is sent to the players.
/// </summary>
internal static class TalkingLights
{
    private const float Check = 0.1f, Fade = 0.15f;

    private static float _next;
    private static Sprite? _ring, _speaker;
    private static readonly Dictionary<IntPtr, Light> Cards = new();
    private static readonly Dictionary<byte, Light> Icons = new();
    private static readonly Dictionary<string, (string Key, Color Colour)> KeyByName = new();
    private static MeetingHud? _meeting;
    private static bool _told;

    private sealed class Light
    {
        public GameObject Go = null!;
        public SpriteRenderer Sprite = null!;
        public float Alpha = -1;
        public bool On;
        public Color Colour = Color.white;
        public Transform? Follow;
        /// <summary>A lobby speaker: it follows a player around.</summary>
        public bool Wanders;
        public Vector3 Offset;
    }

    public static void Update()
    {
        var session = TournamentPlugin.Session;
        var client = AmongUsClient.Instance;
        bool hosting = session != null && Game.IsHost && client != null;
        var meeting = hosting ? MeetingHud.Instance : null;
        bool lobby = hosting && client!.GameState == InnerNetClient.GameStates.Joined;
        if (meeting != _meeting) { Clear(Cards); _meeting = meeting; _told = false; }
        if (!lobby) Clear(Icons);

        if (hosting && Time.unscaledTime >= _next && (meeting != null || lobby))
        {
            _next = Time.unscaledTime + Check;
            if (meeting != null) CheckCards(session!, meeting);
            if (lobby) CheckIcons(session!);
        }
        Animate(Cards.Values);
        Animate(Icons.Values);
    }

    // ---- Meetings: the talking player's card lights up ---------------------------------------

    private static void CheckCards(TournamentSession session, MeetingHud meeting)
    {
        if (meeting.playerStates == null) return;
        // Names on the cards → players (their game name, or the roster name the referee's nameplates show).
        KeyByName.Clear();
        foreach (var p in Frame.Players)
        {
            if (p.Data == null) continue;
            string real = p.Data.PlayerName ?? "";
            string key = PlayerSnapshot.MakeKey(p.Data.FriendCode, real);
            var colour = ColourOf(p.Data);
            KeyByName[real.Trim()] = (key, colour);
            if (session.DisplayName(key) is string roster) KeyByName[roster.Trim()] = (key, colour);
        }
        // The map open over the meeting: no outlines on top of it.
        bool mapOpen = MapBehaviour.Instance != null && MapBehaviour.Instance.IsOpen;
        int cards = 0, known = 0;
        foreach (var area in meeting.playerStates)
        {
            if (area == null || area.NameText == null) continue;
            bool matched = KeyByName.TryGetValue(Plain(area.NameText.text), out var who);
            bool shown = area.transform.localScale != Vector3.zero;     // not the referee's (RefereeHider)
            if (shown) cards++;
            if (shown && matched) known++;
            bool talking = matched && shown && !mapOpen && session.IsTalking(who.Key) && area.gameObject.activeInHierarchy;
            if (!Cards.TryGetValue(area.Pointer, out var light) || light.Go == null)
            {
                if (!talking) continue;
                light = Cards[area.Pointer] = CardLight(area);
            }
            if (talking) light.Colour = who.Colour;
            light.On = talking;
        }
        // Once a meeting, for the log.
        if (!_told) TournamentPlugin.Logger.Info($"Who's talking: meeting with {cards} cards, {known} matched to players.");
        _told = true;
    }

    /// <summary>A card's name without any colour tags, trimmed.</summary>
    private static string Plain(string? text)
    {
        if (text == null) return "";
        return (text.Contains('<') ? Regex.Replace(text, "<[^>]*>?|>", "") : text).Trim();
    }

    /// <summary>
    /// A ring in the player's colour around a meeting card's banner. It hangs off the banner
    /// picture itself, in its own space, so it fits the banner exactly and moves with it (the
    /// cards slide in when the meeting opens, so measuring them on screen goes wrong).
    /// </summary>
    private static Light CardLight(PlayerVoteArea area)
    {
        var bg = area.Background;
        var sr = Drawing.Picture("TT Talking", Ring());
        var go = sr.gameObject;
        // On the card's own layer: the meeting screen is drawn by the screen-overlay camera,
        // which leaves out the default layer.
        go.layer = area.gameObject.layer;
        // Just above the banner, below everything drawn over the meeting (the map).
        sr.sortingOrder = (bg != null ? bg.sortingOrder : 0) + 1;

        // No banner picture (shouldn't happen): the card's own position and the usual banner size.
        var on = area.transform;
        Vector3 size = new(2.7f, 0.65f, 0), centre = Vector3.zero;
        if (bg != null && bg.sprite != null)
        {
            sr.sortingLayerID = bg.sortingLayerID;
            on = bg.transform;
            if (bg.drawMode != SpriteDrawMode.Simple) size = bg.size;
            else
            {
                size = bg.sprite.bounds.size;
                centre = bg.sprite.bounds.center;
            }
        }
        go.transform.SetParent(on, false);
        go.transform.localPosition = new Vector3(centre.x, centre.y, -0.05f);
        // The ring sprite is 1 unit wide and RingHigh high, its outline inset by the glow; a touch
        // larger than the banner so its corners sit inside the outline.
        go.transform.localScale = new Vector3(size.x / (1 - 2 * RingGlow / RingW) * 1.02f, size.y / (1 - 2 * RingGlow / RingH) / RingHigh * 1.06f, 1);
        return new Light { Go = go, Sprite = sr };
    }

    // ---- The lobby: a speaker by the talking player's name -----------------------------------

    private static void CheckIcons(TournamentSession session)
    {
        foreach (var p in Frame.Players)
        {
            if (p.Data == null) continue;
            bool talking = session.IsTalking(Game.Key(p.Data)) && !p.Disconnected;
            if (!Icons.TryGetValue(p.Id, out var light) || light.Go == null)
            {
                if (!talking) continue;
                light = Icons[p.Id] = IconLight(p.Id);
            }
            if (talking) light.Colour = ColourOf(p.Data);
            light.On = talking;
            // The player's body can be swapped (back in the lobby after a game, a rejoin): always follow the current one.
            light.Follow = p.Pc.transform;
            Place(p, light);
        }
        foreach (var (id, light) in Icons)
            if (Frame.Get(id) == null) light.On = false;
    }

    private static Light IconLight(byte id)
    {
        var sr = Drawing.Picture("TT Talking " + id, Speaker());
        var go = sr.gameObject;
        Object.DontDestroyOnLoad(go);
        Drawing.OnPlayersLayer(go);
        return new Light { Go = go, Sprite = sr, Wanders = true };
    }

    /// <summary>Just left of the player's name (measured ten times a second; followed every frame).</summary>
    private static void Place(Frame.Player p, Light light)
    {
        float x = -0.75f, y = 0.62f;
        Drawing.BesideName(p, p.Pc.transform.position, -1, 0.22f, ref x, ref y);
        light.Offset = new Vector3(x, y, -0.5f);
    }

    // ---- Fading in and out ---------------------------------------------------------------------

    private static void Animate(IEnumerable<Light> lights)
    {
        float step = Time.unscaledDeltaTime / Fade;
        foreach (var light in lights)
        {
            if (light.Go == null) continue;
            float a = Drawing.MoveTowards(Math.Max(light.Alpha, 0f), light.On ? 0.95f : 0f, step);
            if (a != light.Alpha)
            {
                light.Alpha = a;
                light.Sprite.color = new Color(light.Colour.r, light.Colour.g, light.Colour.b, a);
                light.Go.Show(a > 0.01f);
            }
            if (light.Wanders && light.Follow == null && light.Alpha > 0)
            {
                // The body it followed is gone: hide it rather than leave it hanging in place.
                light.On = false;
                light.Alpha = 0;
                light.Go.SetActive(false);
                continue;
            }
            if (light.Follow != null && light.Alpha > 0.01f)
            {
                var f = light.Follow.position;
                light.Go.transform.position = new Vector3(f.x + light.Offset.x, f.y + light.Offset.y, f.z + light.Offset.z);
            }
        }
    }

    /// <summary>
    /// The player's own colour, made lighter for the darkest ones (black, brown…) so the glow still
    /// shows against the dark meeting screen.
    /// </summary>
    private static Color ColourOf(NetworkedPlayerInfo? data)
    {
        var c = Drawing.PlayerColour(data, out float light);
        return light < 0.3f ? Color.Lerp(c, Color.white, (0.3f - light) / 0.3f * 0.45f) : c;
    }

    private static void Clear<TKey>(Dictionary<TKey, Light> lights) where TKey : notnull
    {
        if (lights.Count == 0) return;
        foreach (var light in lights.Values) if (light.Go != null) Object.Destroy(light.Go);
        lights.Clear();
    }

    // ---- The pictures, drawn once ----------------------------------------------------------------

    // The ring picture: banner-shaped (about 4.3 : 1, like a meeting card), small corners.
    private const int RingW = 260, RingH = 60;
    private const float RingGlow = 6f, RingHigh = (float)RingH / RingW;

    /// <summary>A rounded outline with a soft glow, 1 unit wide and <see cref="RingHigh"/> high, empty inside.</summary>
    private static Sprite Ring()
    {
        if (_ring != null) return _ring;
        const int w = RingW, h = RingH;
        float radius = 7, edge = 3.5f, glow = RingGlow;
        var px = new Color32[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                // Distance to the rounded rectangle's outline, inset by the glow.
                float qx = Math.Abs(x + 0.5f - w / 2f) - (w / 2f - glow - radius);
                float qy = Math.Abs(y + 0.5f - h / 2f) - (h / 2f - glow - radius);
                float outside = (float)Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) + Math.Min(Math.Max(qx, qy), 0) - radius;
                float d = Math.Abs(outside);
                float a = d <= edge / 2 ? 1f : Math.Max(0, 1 - (d - edge / 2) / glow) * 0.45f;
                px[y * w + x] = new Color32(255, 255, 255, (byte)(a * 255));
            }
        _ring = Drawing.MakeSprite(px, w, h, w);
        return _ring;
    }

    /// <summary>A small speaker with two sound waves.</summary>
    private static Sprite Speaker()
    {
        if (_speaker != null) return _speaker;
        const int s = 48;
        var px = new Color32[s * s];
        for (int y = 0; y < s; y++)
            for (int x = 0; x < s; x++)
                px[y * s + x] = IsSpeaker(x + 0.5f, y + 0.5f - s / 2f) ? new Color32(255, 255, 255, 255) : new Color32(0, 0, 0, 0);
        _speaker = Drawing.MakeSprite(px, s, s, 110);
        return _speaker;
    }

    /// <summary>The speaker's shape, in a 48-wide box centred on y = 0.</summary>
    private static bool IsSpeaker(float fx, float fy)
    {
        bool box = fx >= 4 && fx <= 13 && Math.Abs(fy) <= 6;
        bool cone = fx > 13 && fx <= 24 && Math.Abs(fy) <= 6 + (fx - 13) * 0.9f;
        float r = (float)Math.Sqrt((fx - 22) * (fx - 22) + fy * fy);
        bool front = fx > 26 && Math.Abs(fy) < (fx - 22) * 1.1f;
        bool wave = front && (Math.Abs(r - 10) < 1.8f || Math.Abs(r - 17) < 1.8f);
        return box || cone || wave;
    }
}
