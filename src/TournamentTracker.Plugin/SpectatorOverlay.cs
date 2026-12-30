using Il2CppInterop.Runtime.InteropTypes.Arrays;
using TournamentTracker.Broadcast;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TournamentTracker.Plugin;

/// <summary>
/// What the referee ghost's screen shows for the stream, drawn into the game world on this
/// one game only (nothing is sent to anyone, so players never see it):
/// <list type="bullet">
/// <item>the whole map lit, every player shown (vents still hide impostors);</item>
/// <item>every living crewmate's real, wall-blocked vision with the rest of the map slightly
/// dimmed (or just one crewmate's, when the caster picks one), or every living player's vision
/// outline in their colour (RINGS);</item>
/// <item>a faint eye by a crewmate's name while an impostor is in their sight, flashing when
/// they see a kill or a vent (which also tells the caster: witnessed_kill / witnessed_vent).</item>
/// </list>
/// The vision follows the players every frame, after the camera moves; where each player's
/// sight reaches (the raycasts) is worked out again at most 20 times a second, sooner when
/// they move. The other checks run 15 times a second; fades and the bounce every frame.
/// Hot loops use plain .NET maths (Unity's crosses into the game's native code on each call)
/// and reuse their buffers, so a frame makes no garbage.
/// </summary>
internal static class SpectatorOverlay
{
    private const float Interval = 1f / 15f;
    private const int VisionRays = 120, FarRays = 60, RingRays = 72;
    /// <summary>Zoomed out past this (camera half-height), fewer rays: each pixel covers more of the map.</summary>
    private const float FarZoom = 6f;
    private const float Z = -0.9f;
    /// <summary>The dim layer: a small picture of the camera's view (a little past its edges), smoothed when stretched.</summary>
    private const int DimW = 192, DimH = 108;
    /// <summary>How soft the edge of a crewmate's sight is, in world units.</summary>
    private const float Soft = 0.22f;
    /// <summary>Raycasts again: at most this often, when moved this far, and at least this often (doors).</summary>
    private const float CastEvery = 0.05f, MovedFar = 0.05f, CastAnyway = 0.25f;
    private const float TwoPi = MathF.PI * 2;

    private static float _next;
    private static bool _active;
    private static float _spectatorAt = -1;
    private static bool _spectator;
    private static GameObject? _root;
    private static Material? _material;
    private static Sprite? _eyeSprite;
    private static bool _shadowOff;

    private static readonly List<Frame.Player> Alive = new();
    private static readonly List<Frame.Player> Crew = new();

    // Where each player's sight reaches, kept between frames.
    private sealed class Sight
    {
        public float[] Reach = Array.Empty<float>();
        public float Radius, X, Y, CastAt = -1;
        public int Version;
        public float Fade;
    }
    private static readonly Dictionary<byte, Sight> Sights = new();

    // The dim layer.
    private static Texture2D? _dimTex;
    private static Il2CppStructArray<Color32>? _dimPx;
    private static byte[]? _alphaShown;
    private static float[]? _seen;
    private static SpriteRenderer? _dim;
    private static readonly List<float> DimKey = new(), DimKeyShown = new();

    // The outlines.
    private sealed class Ring { public LineRenderer Line = null!; public Il2CppStructArray<Vector3> Points = null!; public int Version = -1; public float X = float.NaN, Y = float.NaN; public bool Shown; }
    private static readonly Dictionary<byte, Ring> Rings = new();

    // The eye.
    private static readonly Dictionary<byte, Eye> Eyes = new();
    private static readonly Dictionary<byte, bool> WasInVent = new();

    private sealed class Eye
    {
        public GameObject Go = null!; public SpriteRenderer Sprite = null!;
        public float Alpha = -1, Scale = 1; public bool Sees, Shown; public float FlashUntil;
        /// <summary>Where the eye sits from the player: just right of their name (measured 15 times a second).</summary>
        public float OffX = 0.55f, OffY = 0.62f;
    }

    public static void Update()
    {
        var session = TournamentPlugin.Session;
        _active = session != null && Game.IsHost && Spectator(session) && Game.Started && ShipStatus.Instance != null && !Game.InMeeting
            && PlayerControl.LocalPlayer is var local && local != null && Frame.Get(local.PlayerId) is { Dead: true };
        if (!_active)
        {
            Clear();
            return;
        }
        var s = session!.Spectator;
        Lit(s.Lit);
        using (FrameProfiler.Time(FrameProfiler.Part.OverlayAnimate)) Animate(s);
        if (Time.unscaledTime < _next) return;
        _next = Time.unscaledTime + Interval;
        using (FrameProfiler.Time(FrameProfiler.Part.OverlayCheck)) Check(session, s);
    }

    /// <summary>The host plays as the referee ghost (asked of the session a few times a second, not every frame).</summary>
    /// <remarks>Never in safe mode: the referee slot is off then, and the host plays as an ordinary player.</remarks>
    private static bool Spectator(TournamentSession session)
    {
        float now = Time.unscaledTime;
        if (now >= _spectatorAt)
        {
            _spectatorAt = now + 0.5f;
            _spectator = session.IsSpectator && !Safety.GameOn;
        }
        return _spectator;
    }

    /// <summary>Every frame, after the camera has moved: the vision, so it moves with the players.</summary>
    public static void LateUpdate()
    {
        var session = TournamentPlugin.Session;
        if (!_active || session == null || ShipStatus.Instance == null) return;
        var s = session.Spectator;
        Root();
        Frame.RefreshPositions();
        _pass++;
        GatherAlive(session);
        if (s.Vision == "focus" && s.Dim > 0.001f)
        {
            // Just the living crewmate the caster picked, else every one.
            Crew.Clear();
            foreach (var p in Alive)
                if (!p.Impostor && p.Id == s.Focus) Crew.Add(p);
            if (Crew.Count == 0)
                foreach (var p in Alive)
                    if (!p.Impostor) Crew.Add(p);
            using (FrameProfiler.Time(FrameProfiler.Part.OverlayDim)) DrawDim(s.Dim);
        }
        else HideDim();
        if (s.Vision == "rings") using (FrameProfiler.Time(FrameProfiler.Part.OverlayRings)) DrawRings();
        else HideRings();
    }

    /// <summary>The living players in the game (not the referee), into <see cref="Alive"/>.</summary>
    private static void GatherAlive(TournamentSession session)
    {
        Alive.Clear();
        var game = session.Tracker.Current;
        foreach (var p in Frame.Players)
        {
            if (p.Dead || p.Disconnected) continue;
            if (game != null && game.ById(p.Id) == null) continue;      // the referee
            Alive.Add(p);
        }
    }

    // ---- Lit map --------------------------------------------------------------------------

    private static void Lit(bool on)
    {
        // Runs every frame from the main menu on, so it must never touch HudManager.Instance
        // when there's no HUD: that getter makes an empty HudManager, which then throws a
        // NullReferenceException every frame for the rest of the session.
        if (!on && !_shadowOff) return;
        if (!HudManager.InstanceExists) { _shadowOff = false; return; }
        var quad = HudManager.Instance.ShadowQuad;
        if (quad == null) return;
        if (on && quad.gameObject.activeSelf) { quad.gameObject.SetActive(false); _shadowOff = true; }
        else if (!on && _shadowOff) { quad.gameObject.SetActive(true); _shadowOff = false; }
    }

    // ---- The checks (15 a second) ----------------------------------------------------------

    private static void Check(TournamentSession session, SpectatorSettings s)
    {
        Root();
        _pass++;
        GatherAlive(session);

        // The eye.
        foreach (var pc in Alive)
        {
            bool sees = false;
            if (s.Eye && !pc.Impostor)
                foreach (var other in Alive)
                    if (other.Impostor && !other.InVent && Sees(pc, other)) { sees = true; break; }
            SetEye(pc, sees);
        }
        foreach (var (id, eye) in Eyes) if (!IsAlive(id)) eye.Sees = false;

        // Someone saw an impostor go into a vent.
        foreach (var pc in Alive)
        {
            WasInVent.TryGetValue(pc.Id, out bool was);
            WasInVent[pc.Id] = pc.InVent;
            if (was || !pc.InVent || !pc.Impostor) continue;
            foreach (var crew in Alive)
                if (!crew.Impostor && Sees(crew, pc))
                {
                    Flash(crew.Id);
                    session.Witnessed("vent", crew.Id, pc.Id, FeedReader.Place(pc.Pc));
                }
        }
    }

    /// <summary>A kill just happened: any crewmate with the killer in sight saw it (called from the kill hook).</summary>
    public static void OnKill(PlayerControl killer, PlayerControl victim)
    {
        var session = TournamentPlugin.Session;
        if (session == null || !session.IsSpectator || Safety.GameOn || killer == null) return;
        var k = Frame.Get(killer.PlayerId);
        if (k == null) return;
        k.Pos = killer.transform.position;
        _pass++;
        foreach (var pc in Frame.Players)
        {
            if (pc.Dead || pc.Disconnected || pc.Id == victim.PlayerId || pc.Impostor) continue;
            if (session.Tracker.Current?.ById(pc.Id) == null) continue;
            if (!Sees(pc, k)) continue;
            Flash(pc.Id);
            session.Witnessed("kill", pc.Id, killer.PlayerId, FeedReader.Place(victim));
        }
    }

    // Each player's light radius, asked of the game once per pass (a frame's drawing, a check, a
    // kill) and shared by the sight and every "sees" between players in it, not asked for each.
    private static int _pass;
    private static readonly int[] RadiusPass = new int[256];
    private static readonly float[] RadiusNow = new float[256];

    /// <summary>How far a player sees right now (their role's vision, lights sabotage included), in world units.</summary>
    private static float Radius(Frame.Player p)
    {
        if (RadiusPass[p.Id] == _pass) return RadiusNow[p.Id];
        RadiusPass[p.Id] = _pass;
        return RadiusNow[p.Id] = ShipStatus.Instance.CalculateLightRadius(p.Data);
    }

    /// <summary>The viewer has the other player in their real sight: close enough, and no wall in between.</summary>
    private static bool Sees(Frame.Player viewer, Frame.Player other)
    {
        float dx = other.Pos.x - viewer.Pos.x, dy = other.Pos.y - viewer.Pos.y;
        float r = Radius(viewer);
        if (dx * dx + dy * dy > r * r) return false;
        return Physics2D.Linecast(viewer.Pos, other.Pos, Walls.Mask).collider == null;
    }

    /// <summary>
    /// Where a player's sight reaches in each direction (walls stop it), cast again only when it
    /// may have changed: they moved, their vision changed, or it's been a while (a door).
    /// </summary>
    private static Sight SightOf(Frame.Player p, int rays)
    {
        if (!Sights.TryGetValue(p.Id, out var sight)) Sights[p.Id] = sight = new Sight();
        float now = Time.unscaledTime;
        float r = Radius(p);
        float dx = p.Pos.x - sight.X, dy = p.Pos.y - sight.Y;
        bool stale = sight.Reach.Length != rays || MathF.Abs(r - sight.Radius) > 0.01f || now - sight.CastAt >= CastAnyway
            || (dx * dx + dy * dy > MovedFar * MovedFar && now - sight.CastAt >= CastEvery);
        if (!stale) return sight;
        if (sight.Reach.Length != rays) sight.Reach = new float[rays];
        Walls.Cast(p.Pos, r, sight.Reach);
        sight.Radius = r;
        sight.X = p.Pos.x;
        sight.Y = p.Pos.y;
        sight.CastAt = now;
        sight.Version++;
        return sight;
    }

    // ---- Drawing ----------------------------------------------------------------------------

    private static void Root()
    {
        if (_root != null) return;
        _root = new GameObject("TT Spectator View");
        Object.DontDestroyOnLoad(_root);
        // One material for the whole session (a new one at every rebuild, after each meeting, is never let go).
        if (_material == null) _material = new Material(Shader.Find("Sprites/Default"));
    }

    private static void Layer(GameObject go)
    {
        Drawing.OnPlayersLayer(go);
        go.transform.SetParent(_root!.transform, false);
    }

    /// <summary>
    /// Everything outside the crewmates' sight a little darker. Drawn as a small picture of the
    /// camera's view: each pixel is lit if any of them sees it, with a soft edge, and the picture
    /// is smoothed as it's stretched over the screen, so it looks like the game's own vision.
    /// Drawn again only when something in it moved, and only the pixels that changed are sent.
    /// </summary>
    private static void DrawDim(float dim)
    {
        var camera = Camera.main;
        if (camera == null) { HideDim(); return; }
        if (_dim == null || _dimTex == null)
        {
            _dimTex = new Texture2D(DimW, DimH, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            _dimTex.hideFlags = HideFlags.HideAndDontSave;
            _dimPx = new Il2CppStructArray<Color32>(DimW * DimH);
            _alphaShown = new byte[DimW * DimH];
            _seen = new float[DimW * DimH];
            for (int i = 0; i < _alphaShown.Length; i++) _alphaShown[i] = 1;      // differs from anything drawn: all sent the first time
            var go = new GameObject("TT Dim");
            Layer(go);
            _dim = go.AddComponent<SpriteRenderer>();
            _dim.sprite = Sprite.Create(_dimTex, new Rect(0, 0, DimW, DimH), new Vector2(0.5f, 0.5f), DimW);
            _dim.sprite.hideFlags = HideFlags.HideAndDontSave;
            _dim.material = _material;
            DimKeyShown.Clear();
        }

        // The camera's view, 10% past each edge.
        float halfH = camera.orthographicSize * 1.1f, halfW = halfH * camera.aspect;
        var cp = camera.transform.position;
        float cx = cp.x, cy = cp.y;
        float x0 = cx - halfW, y0 = cy - halfH, sx = halfW * 2 / DimW, sy = halfH * 2 / DimH;
        int rays = camera.orthographicSize > FarZoom ? FarRays : VisionRays;
        float dt = Time.unscaledDeltaTime;

        // What the picture depends on; unchanged since last frame: nothing to draw.
        DimKey.Clear();
        DimKey.Add(x0); DimKey.Add(y0); DimKey.Add(sx); DimKey.Add(sy); DimKey.Add(dim);
        foreach (var (id, sight) in Sights)
        {
            bool here = false;
            foreach (var p in Crew) if (p.Id == id) { here = true; break; }      // theirs is worked out below (in a vent too)
            if (!here) sight.Fade = MathF.Max(0f, sight.Fade - dt / 0.2f);
        }
        foreach (var p in Crew)
        {
            var sight = SightOf(p, rays);
            sight.Fade = p.InVent ? MathF.Max(0f, sight.Fade - dt / 0.2f) : MathF.Min(1f, sight.Fade + dt / 0.2f);
            if (sight.Fade <= 0.001f) continue;
            DimKey.Add(p.Id); DimKey.Add(p.Pos.x); DimKey.Add(p.Pos.y); DimKey.Add(sight.Version); DimKey.Add(sight.Fade);
        }
        bool same = DimKey.Count == DimKeyShown.Count;
        for (int i = 0; same && i < DimKey.Count; i++) same = DimKey[i] == DimKeyShown[i];
        if (!same)
        {
            DimKeyShown.Clear();
            DimKeyShown.AddRange(DimKey);
            Rasterize(x0, y0, sx, sy, dim);
            Place(cx, cy, halfW, halfH);
        }
        _dim.gameObject.Show(true);
    }

    private static float _dimX = float.NaN, _dimY, _dimW, _dimH;

    private static void Place(float cx, float cy, float halfW, float halfH)
    {
        if (cx == _dimX && cy == _dimY && halfW == _dimW && halfH == _dimH) return;
        _dimX = cx; _dimY = cy; _dimW = halfW; _dimH = halfH;
        _dim!.transform.position = new Vector3(cx, cy, Z);
        _dim.transform.localScale = new Vector3(halfW * 2, halfH * 2 / ((float)DimH / DimW), 1);
    }

    private static void Rasterize(float x0, float y0, float sx, float sy, float dim)
    {
        var seen = _seen!;
        Array.Clear(seen, 0, seen.Length);
        foreach (var p in Crew)
        {
            if (!Sights.TryGetValue(p.Id, out var sight) || sight.Fade <= 0.001f) continue;
            float fade = sight.Fade;
            // Centred where they are now (the reach from the last cast, moved with them: at most a few hundredths off).
            float ox = p.Pos.x, oy = p.Pos.y;
            var reach = sight.Reach;
            int n = reach.Length;
            float outer = sight.Radius + Soft, outer2 = outer * outer;
            int ix0 = Math.Max(0, (int)MathF.Floor((ox - outer - x0) / sx)), ix1 = Math.Min(DimW - 1, (int)MathF.Ceiling((ox + outer - x0) / sx));
            int iy0 = Math.Max(0, (int)MathF.Floor((oy - outer - y0) / sy)), iy1 = Math.Min(DimH - 1, (int)MathF.Ceiling((oy + outer - y0) / sy));
            float perRad = n / TwoPi, invSoft = 1f / Soft, half = Soft * 0.5f;
            for (int iy = iy0; iy <= iy1; iy++)
            {
                float dy = y0 + (iy + 0.5f) * sy - oy;
                int row = iy * DimW;
                for (int ix = ix0; ix <= ix1; ix++)
                {
                    float dx = x0 + (ix + 0.5f) * sx - ox;
                    float d2 = dx * dx + dy * dy;
                    if (d2 > outer2) continue;
                    float d = MathF.Sqrt(d2);
                    float a = MathF.Atan2(dy, dx);
                    if (a < 0) a += TwoPi;
                    float f = a * perRad;
                    int i0 = (int)f;
                    float t = f - i0;
                    if (i0 >= n) i0 -= n;
                    int i1 = i0 + 1 == n ? 0 : i0 + 1;
                    float limit = reach[i0] + (reach[i1] - reach[i0]) * t;
                    float v = (limit + half - d) * invSoft;
                    if (v <= 0) continue;
                    if (v > 1) v = 1;
                    v *= fade;
                    if (v > seen[row + ix]) seen[row + ix] = v;
                }
            }
        }

        // Only the pixels that changed go to the picture; it's sent to the graphics card only if any did.
        var shown = _alphaShown!;
        var px = _dimPx!;
        float most = Math.Clamp(dim, 0f, 1f) * 255f;
        bool changed = false;
        for (int i = 0; i < shown.Length; i++)
        {
            byte a = (byte)(most * (1f - seen[i]));
            if (a == shown[i]) continue;
            shown[i] = a;
            Color32 c = default;
            c.a = a;
            px[i] = c;
            changed = true;
        }
        if (!changed) return;
        _dimTex!.SetPixels32(px);
        _dimTex.Apply(false);
    }

    private static void HideDim()
    {
        if (_dim != null) _dim.gameObject.Show(false);
        DimKeyShown.Clear();
        foreach (var sight in Sights.Values) sight.Fade = 0;
    }

    /// <summary>A thin, faint outline of each living player's sight, in their colour.</summary>
    private static void DrawRings()
    {
        var (cos, sin) = Walls.Directions(RingRays);
        foreach (var p in Alive)
        {
            if (!Rings.TryGetValue(p.Id, out var ring) || ring.Line == null)
            {
                var go = new GameObject("TT Ring " + p.Id);
                Layer(go);
                var line = go.AddComponent<LineRenderer>();
                line.material = _material;
                line.loop = true;
                line.widthMultiplier = 0.035f;
                line.useWorldSpace = true;
                var c = Drawing.PlayerColour(p.Data, out _);
                c.a = 0.45f;
                line.startColor = c;
                line.endColor = c;
                line.positionCount = RingRays;
                Rings[p.Id] = ring = new Ring { Line = line, Points = new Il2CppStructArray<Vector3>(RingRays), Shown = true };
            }
            if (p.InVent) { Show(ring, false); continue; }
            var sight = SightOf(p, RingRays);
            float ox = p.Pos.x, oy = p.Pos.y;
            if (sight.Version != ring.Version || ox != ring.X || oy != ring.Y)
            {
                ring.Version = sight.Version;
                ring.X = ox;
                ring.Y = oy;
                var pts = ring.Points;
                for (int i = 0; i < RingRays; i++)
                {
                    // Never right on top of the player (inside a wall's edge): keeps the line from folding over.
                    float d = MathF.Max(sight.Reach[i], 0.15f);
                    Vector3 v = default;
                    v.x = ox + cos[i] * d;
                    v.y = oy + sin[i] * d;
                    v.z = Z - 0.01f;
                    pts[i] = v;
                }
                ring.Line.SetPositions(pts);
            }
            Show(ring, true);
        }
        foreach (var (id, ring) in Rings)
            if (ring.Line != null && !IsAlive(id)) Show(ring, false);
    }

    private static bool IsAlive(byte id)
    {
        foreach (var p in Alive) if (p.Id == id) return true;
        return false;
    }

    private static void Show(Ring ring, bool on)
    {
        if (ring.Shown == on) return;
        ring.Shown = on;
        ring.Line.gameObject.SetActive(on);
    }

    private static void HideRings()
    {
        foreach (var ring in Rings.Values) if (ring.Line != null) Show(ring, false);
    }

    private static void SetEye(Frame.Player p, bool sees)
    {
        if (!Eyes.TryGetValue(p.Id, out var eye) || eye.Go == null)
        {
            if (!sees) return;
            var sr = Drawing.Picture("TT Eye " + p.Id, EyeSprite());
            Layer(sr.gameObject);
            eye = Eyes[p.Id] = new Eye { Go = sr.gameObject, Sprite = sr, Shown = true };
        }
        eye.Sees = sees;
        // Its place by the name only matters while it shows (measuring the name lays its text out).
        if (!sees && !eye.Shown) return;
        eye.OffX = 0.55f;
        eye.OffY = 0.62f;
        Drawing.BesideName(p, p.Pos, 1, 0.2f, ref eye.OffX, ref eye.OffY);
        Follow(p, eye);
    }

    private static void Follow(Frame.Player p, Eye eye) =>
        eye.Go.transform.position = new Vector3(p.Pos.x + eye.OffX, p.Pos.y + eye.OffY, Z - 0.02f);

    private static void Flash(byte id)
    {
        if ((!Eyes.TryGetValue(id, out var eye) || eye.Go == null) && Frame.Get(id) is { } p) SetEye(p, true);
        if (Eyes.TryGetValue(id, out eye)) eye.FlashUntil = Time.unscaledTime + 2f;
    }

    /// <summary>Every frame: fade the eyes (0.2 s), flash them, follow the players.</summary>
    private static void Animate(SpectatorSettings s)
    {
        float dt = Time.unscaledDeltaTime, now = Time.unscaledTime;
        foreach (var (id, eye) in Eyes)
        {
            if (eye.Go == null) continue;
            bool flashing = now < eye.FlashUntil;
            float target = flashing ? 1f : eye.Sees && s.Eye ? 0.4f : 0f;
            float alpha = Drawing.MoveTowards(Math.Max(eye.Alpha, 0f), target, dt / 0.2f * (flashing ? 1f : 0.4f));
            if (flashing) alpha = 0.75f + 0.25f * MathF.Sin(now * 14f);
            bool on = alpha > 0.01f;
            if (alpha != eye.Alpha)
            {
                eye.Alpha = alpha;
                if (on) eye.Sprite.color = new Color(1, 1, 1, alpha);
            }
            float scale = flashing ? 1.3f : 1f;
            if (scale != eye.Scale) { eye.Scale = scale; eye.Go.transform.localScale = new Vector3(scale, scale, 1); }
            if (on != eye.Shown) { eye.Shown = on; eye.Go.SetActive(on); }
            if (!on) continue;
            var p = Frame.Get(id);
            if (p != null) Follow(p, eye);
        }
    }

    /// <summary>A small eye, drawn once: white almond outline with a dark pupil.</summary>
    private static Sprite EyeSprite()
    {
        if (_eyeSprite != null) return _eyeSprite;
        const int w = 64, h = 40;
        var px = new Color32[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float nx = (x - w / 2f) / (w / 2f - 2), ny = (y - h / 2f) / (h / 2f - 2);
                // The almond: two arcs meeting at the corners.
                float edge = 1 - nx * nx;
                float inside = MathF.Abs(ny) - edge * 0.95f;
                float pupil = MathF.Sqrt(nx * nx * 2.4f + ny * ny * 2.4f);
                px[y * w + x] = (inside, pupil) switch
                {
                    (>= 0, _) => new Color32(0, 0, 0, 0),
                    (_, < 0.2f) => new Color32(255, 255, 255, 255),
                    (> -0.16f, _) or (_, < 0.55f) => new Color32(20, 20, 24, 255),
                    _ => new Color32(255, 255, 255, 235),
                };
            }
        return _eyeSprite = Drawing.MakeSprite(px, w, h, 150f);
    }

    /// <summary>Everything off and gone (the map's shadows back), e.g. in meetings, the lobby or when not the referee.</summary>
    private static void Clear()
    {
        Lit(false);
        if (_root == null) return;
        Object.Destroy(_root);
        _root = null;
        if (_dim != null && _dim.sprite != null) Object.Destroy(_dim.sprite);
        _dim = null;
        if (_dimTex != null) Object.Destroy(_dimTex);
        _dimTex = null;
        _dimPx = null;
        _alphaShown = null;
        _seen = null;
        _dimX = float.NaN;
        DimKeyShown.Clear();
        Sights.Clear();
        Rings.Clear();
        Eyes.Clear();
        WasInVent.Clear();
        _spectatorAt = -1;
    }
}

/// <summary>
/// On the referee's screen only: players' nameplates show their roster names (from the caster),
/// and impostors' names are red, in the game and in meetings. Purely local text; nobody
/// else's game changes, and only while the host plays as the referee ghost (never while they play).
/// </summary>
internal static class Nameplates
{
    private static float _next;
    private static bool _applied;
    private static readonly Dictionary<string, string> ToShow = new();
    private static readonly Dictionary<string, string> ToReal = new();
    private static readonly HashSet<string> Impostors = new();

    public static void Update()
    {
        if (Time.unscaledTime < _next) return;
        _next = Time.unscaledTime + 0.25f;
        var session = TournamentPlugin.Session;
        // Not in safe mode: the referee slot is off then, so the host may be playing (red impostor names would be a cheat).
        bool on = session != null && Game.IsHost && session.IsSpectator && !Safety.GameOn;
        if (!on && !_applied) return;                           // nothing to show, nothing to put back
        var all = PlayerControl.AllPlayerControls;
        ToShow.Clear();
        ToReal.Clear();
        Impostors.Clear();
        for (int i = 0; i < all.Count; i++)
        {
            var pc = all[i];
            if (pc == null || pc.Data == null) continue;
            string real = pc.Data.PlayerName ?? "";
            string? roster = session?.DisplayName(PlayerSnapshot.MakeKey(pc.Data.FriendCode, real));
            string? shown = on ? roster : null;
            string want = shown ?? real;
            bool impostor = on && pc.Data.Role != null && pc.Data.Role.IsImpostor;
            if (impostor) { Impostors.Add(real); Impostors.Add(want); }
            if (roster != null && roster != real) { ToShow[real] = roster; ToReal[roster] = real; }
            var name = pc.cosmetics != null ? pc.cosmetics.nameText : null;
            if (name == null) continue;
            if ((shown != null || _applied) && name.text != want) name.text = want;
            Colour(name, impostor);
        }
        // Meetings: the vote areas show names too. Matched by their text (real name ↔ roster name).
        var meeting = MeetingHud.Instance;
        if (meeting != null && meeting.playerStates != null)
        {
            foreach (var area in meeting.playerStates)
            {
                if (area == null || area.NameText == null) continue;
                string text = area.NameText.text ?? "";
                if (on && ToShow.TryGetValue(text, out var shown)) area.NameText.text = text = shown;
                else if (!on && ToReal.TryGetValue(text, out var real)) area.NameText.text = text = real;
                Colour(area.NameText, on && Impostors.Contains(text));
            }
        }
        _applied = on;
    }

    /// <summary>Red for an impostor; back to the game's white otherwise (only once it was changed).</summary>
    private static void Colour(TMPro.TMP_Text text, bool impostor)
    {
        var want = impostor ? (Color)Palette.ImpostorRed : Color.white;
        if (!impostor && !_applied) return;
        if (text.color != want) text.color = want;
    }
}
