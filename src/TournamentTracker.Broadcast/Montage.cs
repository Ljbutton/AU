using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace TournamentTracker.App.Broadcast;

/// <summary>A built montage (a video file) and how it's going.</summary>
public sealed class Montage
{
    public string Id { get; set; } = "";
    /// <summary>"game", "round" or "custom".</summary>
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string? File { get; set; }
    /// <summary>"building", "ready" or "failed" (once played, it's in the archive).</summary>
    public string State { get; set; } = "building";
    public string? Problem { get; set; }
    public DateTime Created { get; set; }
    public double Duration { get; set; }
    /// <summary>What it's cut from (a rebuilt one's can be from an earlier session, so not in today's clips).</summary>
    public List<Clip> Clips { get; set; } = new();
    public string? Lobby { get; set; }
    public int Round { get; set; }
    public string? Sponsor { get; set; }
    /// <summary>Made in simulation: gone when it stops.</summary>
    public bool Simulated { get; set; }
    /// <summary>When each moment plays (seconds in) and its key player, for player cards during the montage.</summary>
    public List<MontageMoment> Moments { get; set; } = new();
}

public sealed class MontageMoment
{
    public double At { get; set; }
    public double Length { get; set; }
    public string Lobby { get; set; } = "";
    public string Key { get; set; } = "";
}

/// <summary>One piece of a montage: a clip (cut around its moment, cropped, with a lower third) or a title card.</summary>
public sealed class Segment
{
    public Clip? Clip { get; set; }
    public string? File { get; set; }
    public double Start { get; set; }
    public double Length { get; set; }
    public View View { get; set; } = View.Whole;
    /// <summary>Lower third, with name tags ("[[colour|Name]]").</summary>
    public string? Lower { get; set; }
    /// <summary>A title card instead of a clip.</summary>
    public string? Card { get; set; }
    /// <summary>A small line above the card's title ("PRESENTED BY").</summary>
    public string? CardTop { get; set; }
    public string? CardSmall { get; set; }
    public string? CardLogo { get; set; }
}

/// <summary>
/// Builds montages with ffmpeg: each clip cut to a few seconds around its moment, cropped and
/// zoomed like replays, with a lower third ("[swatch] Jake → [swatch] Maria, Electrical"),
/// joined with quick wipes, optionally opened by a "Presented by" sponsor card. Renders to an
/// MP4 next to the clips; The Button plays it in OBS's replay scene.
/// </summary>
public sealed class MontageBuilder
{
    public const double Transition = 0.4;
    private readonly Func<ReplaySettings> _settings;
    private readonly Func<string> _folder;
    private readonly string? _toolsFolder;
    /// <summary>This ffmpeg can't draw text (built without freetype): montages go without words.</summary>
    private bool _noText;

    public MontageBuilder(Func<ReplaySettings> settings, Func<string> folder, string? toolsFolder)
    {
        _settings = settings;
        _folder = folder;
        _toolsFolder = toolsFolder;
    }

    // ---- ffmpeg ----------------------------------------------------------------------------

    /// <summary>ffmpeg: the path in the replay settings, The Button's own copy, or one on the PATH.</summary>
    public string? Ffmpeg
    {
        get
        {
            string exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
            return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(d => d.Length > 0)
                .Prepend(_toolsFolder).OfType<string>().Select(d => Path.Combine(d, exe))
                .Prepend(_settings().Ffmpeg).FirstOrDefault(File.Exists);
        }
    }

    public const string FfmpegZip = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    /// <summary>Downloads ffmpeg for Windows into The Button's tools folder.</summary>
    public async Task<string> DownloadFfmpegAsync(HttpClient http)
    {
        if (_toolsFolder == null) return "No place to put ffmpeg.";
        Directory.CreateDirectory(_toolsFolder);
        string zip = Path.Combine(_toolsFolder, "ffmpeg.zip");
        using (var resp = await http.GetAsync(FfmpegZip, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            using var file = File.Create(zip);
            await resp.Content.CopyToAsync(file).ConfigureAwait(false);
        }
        using (var archive = ZipFile.OpenRead(zip))
        {
            var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("The download had no ffmpeg.exe in it.");
            entry.ExtractToFile(Path.Combine(_toolsFolder, "ffmpeg.exe"), overwrite: true);
        }
        File.Delete(zip);
        return "ffmpeg is ready.";
    }

    /// <summary>Runs ffmpeg; answers with what it said (its error output).</summary>
    public async Task<(bool Ok, string Output)> RunAsync(IEnumerable<string> args)
    {
        string ffmpeg = Ffmpeg ?? throw new InvalidOperationException("ffmpeg isn't installed: press Get ffmpeg in the Caster tab.");
        var psi = new ProcessStartInfo(ffmpeg) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        // Both read as they come: a full pipe would stop it.
        var err = p.StandardError.ReadToEndAsync();
        var outp = p.StandardOutput.ReadToEndAsync();
        if (!await Task.Run(() => p.WaitForExit(6 * 60 * 1000)).ConfigureAwait(false))
        {
            try { p.Kill(true); } catch (Exception) { }
            return (false, "ffmpeg took too long.");
        }
        await outp.ConfigureAwait(false);
        return (p.ExitCode == 0, await err.ConfigureAwait(false));
    }

    /// <summary>Runs a command that draws words. An ffmpeg that says it has no drawtext is remembered, and the command made again without them.</summary>
    private async Task<(bool Ok, string Output)> DrawAsync(Func<List<string>> command)
    {
        var r = await RunAsync(command()).ConfigureAwait(false);
        if (r.Ok || _noText || !r.Output.Contains("No such filter: 'drawtext'", StringComparison.Ordinal)) return r;
        _noText = true;
        return await RunAsync(command()).ConfigureAwait(false);
    }

    /// <summary>A clip's length in seconds (from ffmpeg's description of the file).</summary>
    public async Task<double?> ProbeAsync(string file)
    {
        var (_, output) = await RunAsync(new[] { "-hide_banner", "-i", file }).ConfigureAwait(false);
        return TimeSpan.TryParse(Regex.Match(output, @"Duration: (\d+:\d+:\d+(\.\d+)?)").Groups[1].Value, CultureInfo.InvariantCulture, out var length) ? length.TotalSeconds : null;
    }

    /// <summary>A still from a clip (for the Moments library).</summary>
    public Task<(bool Ok, string Output)> ThumbnailAsync(string clip, double at, string jpg) =>
        RunAsync(new[] { "-hide_banner", "-y", "-ss", F(Math.Max(0, at)), "-i", clip, "-frames:v", "1", "-vf", "scale=320:-2", jpg });

    /// <summary>A stand-in clip for simulation mode (no OBS): the lobby and the play over moving colours.</summary>
    public Task<(bool Ok, string Output)> PlaceholderAsync(string file, string text, double seconds) => DrawAsync(() =>
    {
        string counter = _noText ? "" : $",drawtext={Font(30)}:text='SIMULATED %{{pts\\:hms}}':fontcolor=white:x=40:y=40";
        return new() { "-hide_banner", "-y", "-f", "lavfi", "-i", $"testsrc2=s=1280x720:r=30:d={F(seconds)}",
            "-vf", "drawbox=x=0:y=0:w=iw:h=ih:color=black@0.45:t=fill" + Centred(NameTag.Plain(text), 44, "white", "") + counter,
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-an", file };
    });

    /// <summary>An ffmpeg command being put together: its inputs, then the filter graph over them.</summary>
    private sealed class Graph
    {
        private readonly List<string> _args = new() { "-hide_banner", "-y" };
        private int _inputs;
        public readonly List<string> Filters = new();

        /// <summary>Adds an input; answers with its number, for the filters.</summary>
        public int Input(params string[] args)
        {
            _args.AddRange(args);
            return _inputs++;
        }

        public List<string> Command(params string[] output) => _args.Append("-filter_complex").Append(string.Join(";", Filters)).Concat(output).ToList();
    }

    /// <summary>The tournament's colours (and logo file, if any) for the swoosh.</summary>
    public Func<(string Primary, string Accent, string? Logo)>? SwooshTheme { get; set; }

    /// <summary>
    /// The swoosh, in the tournament's colours: a slanted band (a dark edge, the main colour with a
    /// lighter stripe, an accent edge) sweeps across a transparent picture (WebM with alpha), covering
    /// the whole screen at 0.5 s, with crewmate heads of every colour tumbling across it, the
    /// tournament logo in the middle as it covers, and a whoosh of filtered noise.
    /// </summary>
    public async Task<bool> SwooshAsync(string file)
    {
        if (Ffmpeg == null) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var theme = SwooshTheme?.Invoke() ?? ("#1fa143", "#ffc15a", null);
        var (ok, _) = await RunAsync(SwooshCommand(file, theme.Primary, theme.Accent, theme.Logo)).ConfigureAwait(false);
        return ok;
    }

    /// <summary>"#1fa143" → "1fa143"; anything else (rgba(), names) → the fallback.</summary>
    public static string Hex(string? colour, string fallback)
    {
        var m = Regex.Match(colour ?? "", "^#?([0-9a-fA-F]{6}|[0-9a-fA-F]{3})$");
        if (!m.Success) return fallback;
        string hex = m.Groups[1].Value.ToLowerInvariant();
        return hex.Length == 6 ? hex : string.Concat(hex.Select(c => new string(c, 2)));
    }

    /// <summary>A colour made darker (below 1) or lighter (above 1).</summary>
    private static string Shade(string hex, double f) => string.Concat(Convert.FromHexString(hex).Select(c => ((int)(f < 1 ? c * f : c + (255 - c) * (f - 1))).ToString("x2")));

    // Heads riding the band: colour, offset from its middle, height on screen, size.
    private static readonly (int Color, int Off, int Y, int Size)[] SwooshHeads =
    {
        (2, -980, 170, 230), (11, -520, 860, 210), (5, -60, 330, 250), (9, 420, 700, 200), (4, 860, 160, 220), (13, -260, 990, 190),
        (7, 1120, 560, 210), (3, -1250, 600, 200), (15, 600, 960, 190), (17, -720, 40, 190), (6, 250, 60, 200), (0, -1500, 920, 200),
    };

    /// <summary>The ffmpeg command for the swoosh (public for tests).</summary>
    public static List<string> SwooshCommand(string file, string primary, string accent, string? logo, int w = 1920, int h = 1080)
    {
        const string D = "1";          // length (s)
        const double A = 0.3;          // slant (radians)
        string p = Hex(primary, "1fa143"), g = Hex(accent, "ffc15a");
        int bandH = (int)(h * 2.25);
        var stripes = new[] { (Shade(p, 0.32), 170), (p, 1750), (Shade(p, 1.22), 230), (p, 900), (g, 90) };
        int bandW = stripes.Sum(x => x.Item2);
        int bw = (int)(bandW * Math.Cos(A) + bandH * Math.Sin(A)) + 2, bh = (int)(bandW * Math.Sin(A) + bandH * Math.Cos(A)) + 2;
        // Eased: slow in, fastest as it covers the screen (at half time), slow out.
        string bx = $"(-{bw}+{w + bw}*(st(0,clip(t/{D},0,1));ld(0)*ld(0)*(3-2*ld(0))))";
        var graph = new Graph();
        int Picture(string png) => graph.Input("-loop", "1", "-t", D, "-r", "60", "-i", png);
        graph.Input("-f", "lavfi", "-i", $"color=c=black@0.0:s={w}x{h}:r=60:d={D},format=rgba");
        string band = string.Concat(stripes.Select(x => $"[{graph.Input("-f", "lavfi", "-i", $"color=c=0x{x.Item1}:s={x.Item2}x{bandH}:r=60:d={D}")}]"));
        int noise = graph.Input("-f", "lavfi", "-i", $"anoisesrc=d={D}:c=pink:a=0.6");
        graph.Filters.Add($"{band}hstack={stripes.Length},format=rgba,rotate=a={F(A)}:c=none:ow={bw}:oh={bh}[band]");
        graph.Filters.Add($"[0][band]overlay=x='{bx}':y={(h - bh) / 2}:shortest=1[b0]");
        string cur = "b0";
        for (int i = 0; i < SwooshHeads.Length; i++)
        {
            var (col, off, y, size) = SwooshHeads[i];
            int box = (int)(size * 1.42);
            string spin = i % 2 == 0 ? "-1.6" : "1.6";
            graph.Filters.Add($"[{Picture(HeadFile(col))}]scale={size}:{size},format=rgba,rotate=a='{spin}*(t-0.5)':c=none:ow={box}:oh={box}[h{i}]");
            // On the band's slanted middle line at its height, drifting forward a little.
            string x = $"({bx}+{bw / 2}+{h / 2 - y}*{F(Math.Tan(A))}+{off}+(t-0.5)*420-{box / 2})";
            graph.Filters.Add($"[{cur}][h{i}]overlay=x='{x}':y={y - box / 2}:shortest=1[c{i}]");
            cur = $"c{i}";
        }
        if (logo != null && File.Exists(logo) && Regex.IsMatch(logo, @"\.(png|jpe?g|webp)$", RegexOptions.IgnoreCase))
        {
            // The tournament logo, in the middle while the band covers the screen.
            graph.Filters.Add($"[{Picture(logo)}]scale=w={w * 0.36}:h={h * 0.42}:force_original_aspect_ratio=decrease,format=rgba,fade=t=in:st=0.3:d=0.12:alpha=1,fade=t=out:st=0.6:d=0.12:alpha=1[logo]");
            graph.Filters.Add($"[{cur}][logo]overlay=x=(W-w)/2:y=(H-h)/2:shortest=1[lg]");
            cur = "lg";
        }
        graph.Filters.Add($"[{cur}]format=yuva420p[v]");
        graph.Filters.Add($"[{noise}]highpass=f=300,lowpass=f=7000,afade=t=in:d=0.45,afade=t=out:st=0.5:d=0.5,volume=0.9[au]");
        return graph.Command("-map", "[v]", "-map", "[au]",
            "-c:v", "libvpx-vp9", "-pix_fmt", "yuva420p", "-auto-alt-ref", "0", "-b:v", "2M", "-deadline", "realtime", "-c:a", "libopus", file);
    }

    // ---- Planning ---------------------------------------------------------------------------

    /// <summary>The lower third for a clip: "[swatch] Jake → [swatch] Maria, Electrical" for kills, the play's text otherwise.</summary>
    public static string LowerThird(Clip c)
    {
        var tags = Tag.Matches(c.Title);
        return c.Rule is "kill" or "winningKill" && tags.Count >= 2 ? $"{tags[0]} → {tags[1]}{(c.Room != null ? ", " + c.Room : "")}" : c.Title;
    }

    /// <summary>A name tag ("[[4|Jake]]"): its colour and name.</summary>
    private static readonly Regex Tag = new(@"\[\[(\d+)\|([^\]]*)\]\]");

    /// <summary>A clip (its length known) cut to a few seconds around its moment, with its crop (the replay's, at the moment, pushed in).</summary>
    public Segment Cut(Clip c, double? before = null, double? after = null)
    {
        var s = _settings();
        double at = c.PlayAt(s.VideoDelayMs);
        double start = Math.Max(0, at - (before ?? s.MontageBefore));
        double length = Math.Min(Math.Max(0, at - start) + (after ?? s.MontageAfter), c.Duration!.Value - start);
        return new Segment { Clip = c, File = c.File, Start = start, Length = Math.Max(0.5, length), View = Framing.At(c, s, Math.Max(0, at), 99), Lower = LowerThird(c) };
    }

    /// <summary>Keeps the montage near its target length: the best plays first, then in time order.</summary>
    public static List<Clip> Pick(IEnumerable<Clip> clips, double seconds, double each)
    {
        int max = Math.Max(1, (int)Math.Floor((seconds + Transition) / (each - Transition)));
        var list = clips.ToList();
        if (list.Count <= max) return list.OrderBy(c => c.EventAt).ToList();
        int Rank(Clip c) => c.Rule switch { "winningKill" => 0, "gameEnd" => 1, "witnessedKill" => 2, "eject" => 3, "kill" => 4, _ => 5 };
        return list.OrderBy(Rank).ThenBy(c => c.EventAt).Take(max).OrderBy(c => c.EventAt).ToList();
    }

    // ---- Rendering ----------------------------------------------------------------------------

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Text for ffmpeg's drawtext, with its special characters escaped.</summary>
    public static string Esc(string s) => s.Replace("\\", "\\\\\\\\").Replace("'", "\u2019").Replace(":", "\\:").Replace("%", "\\%").Replace(",", "\\,");

    /// <summary>A monospaced bold font (so swatches line up with the names), and its width per character.</summary>
    private static readonly (string? File, double Width) Mono = new (string?, double)[]
    {
        (@"C:\Windows\Fonts\consolab.ttf", 0.55), ("/usr/share/fonts/truetype/dejavu/DejaVuSansMono-Bold.ttf", 0.602), ("/usr/share/fonts/truetype/liberation/LiberationMono-Bold.ttf", 0.6), (null, 0.6),
    }.First(f => f.Item1 == null || File.Exists(f.Item1));

    private static string Font(int size) =>
        (Mono.File == null ? "" : $"fontfile='{Mono.File.Replace("\\", "/").Replace(":", "\\:")}':") + $"fontsize={size}";

    /// <summary>A line of text in the middle of the screen, or <paramref name="down"/> from it ("-40"): nothing when there's no text, or none can be drawn.</summary>
    private string Centred(string? text, int size, string colour, string down) =>
        text == null || _noText ? "" : $",drawtext={Font(size)}:text='{Esc(text)}':fontcolor={colour}:x=(w-text_w)/2:y=(h-text_h)/2{down}";

    public const int HeadSize = 52;

    /// <summary>
    /// The lower third's drawing: a dark band, then each player's crewmate head (placed with an
    /// overlay afterwards, see <see cref="Command"/>) with their name, and plain text, left to right.
    /// </summary>
    private (string Filter, List<(int Color, double X, double Y)> Heads) LowerThird(string lower, int w, int h)
    {
        const int size = 46;
        double charW = Mono.Width * size, x0 = 110, y = h - 175;
        // One line of text (so every piece sits on the same baseline), with two spaces where each
        // head goes; the font is monospaced, so each head's place is known exactly.
        var parts = Tag.Split(lower);          // words, then for each tag: colour, name, words
        string line = parts[0];
        var heads = new List<(int, double, double)>();
        for (int i = 1; i < parts.Length; i += 3)
        {
            int c = int.Parse(parts[i]);        // a colour with no picture (0–17): grey
            heads.Add((c < 18 ? c : 15, x0 + line.Length * charW + (2 * charW - HeadSize) / 2, y - 2));
            line += "  " + parts[i + 1] + parts[i + 2];
        }
        string filter = $"drawbox=x=80:y={F(y - 22)}:w={F(Math.Min(w - 160, line.Length * charW + 70))}:h=92:color=0x08090e@0.86:t=fill,drawbox=x=80:y={F(y - 22)}:w=10:h=92:color=0xffc15a@1:t=fill";
        // ffmpeg drops spaces at the start of a line: start the text after them instead.
        string text = line.TrimStart(' ');
        if (!_noText) filter += $",drawtext={Font(size)}:text='{Esc(text)}':fontcolor=white:x={F(x0 + (line.Length - text.Length) * charW)}:y={F(y)}";
        return (filter, heads);
    }

    /// <summary>A player's crewmate head (the same pictures as The Button's), as a file ffmpeg can read.</summary>
    public static string HeadFile(int color)
    {
        string dir = Path.Combine(Path.GetTempPath(), "tt-crew");
        string file = Path.Combine(dir, color + ".png");
        if (File.Exists(file)) return file;
        Directory.CreateDirectory(dir);
        using var res = typeof(MontageBuilder).Assembly.GetManifestResourceStream($"ui/crew/{color}.png")
            ?? throw new InvalidOperationException("No crewmate picture for colour " + color);
        using (var f = File.Create(file + ".part")) res.CopyTo(f);
        File.Move(file + ".part", file, overwrite: true);
        return file;
    }

    /// <summary>Every piece at the same rate, format and pixel shape, so they can be joined.</summary>
    private const string Alike = "fps=30,format=yuv420p,setsar=1";

    /// <summary>The ffmpeg command for a montage: inputs, the filter graph (crop, lower thirds, wipes) and the output.</summary>
    public List<string> Command(IReadOnlyList<Segment> segments, string output, int w = 1920, int h = 1080)
    {
        var graph = new Graph();
        for (int n = 0; n < segments.Count; n++)
        {
            var seg = segments[n];
            if (seg.Card != null)
            {
                bool logo = seg.CardLogo != null;
                string back = $"[{graph.Input("-f", "lavfi", "-t", F(seg.Length), "-i", $"color=c=0x0b0e13:s={w}x{h}:r=30")}:v]";
                if (logo)
                {
                    graph.Filters.Add($"[{graph.Input("-loop", "1", "-t", F(seg.Length), "-i", seg.CardLogo!)}:v]scale=520:-2,format=rgba[lg{n}]");
                    back += $"[lg{n}]overlay=(W-w)/2:(H-h)/2+40,";
                }
                string words = Centred(seg.Card, 110, "white", logo ? "-170" : "-40") + Centred(seg.CardTop, 40, "0x9aa3b2", logo ? "-300" : "-150")
                    + Centred(seg.CardSmall, 48, "0xffc15a", logo ? "+260" : "+70");
                graph.Filters.Add($"{back}null{words},{Alike}[s{n}]");
                continue;
            }
            int video = graph.Input("-ss", F(seg.Start), "-t", F(seg.Length), "-i", seg.File!);
            string zoom = F(Math.Max(1, seg.View.Zoom));
            // The crop's top left (in source pixels): the view's centre minus half the visible size.
            string crop = $"crop=w=iw/{zoom}:h=ih/{zoom}:x=iw*{F(seg.View.X)}-iw/{zoom}/2:y=ih*{F(seg.View.Y)}-ih/{zoom}/2";
            var (lower, heads) = seg.Lower != null ? LowerThird(seg.Lower, w, h) : ("", new());
            string at = heads.Count == 0 ? $"s{n}" : $"b{n}";
            graph.Filters.Add($"[{video}:v]{crop},scale={w}:{h},{Alike},setpts=PTS-STARTPTS{(lower.Length > 0 ? "," + lower : "")}[{at}]");
            // Each player's crewmate head over the band, next to their name.
            for (int k = 0; k < heads.Count; k++)
            {
                string next = k == heads.Count - 1 ? $"s{n}" : $"b{n}_{k}";
                graph.Filters.Add($"[{graph.Input("-i", HeadFile(heads[k].Color))}:v]scale={HeadSize}:{HeadSize},format=rgba[h{n}_{k}]");
                graph.Filters.Add($"[{at}][h{n}_{k}]overlay=x={F(heads[k].X)}:y={F(heads[k].Y)}:eof_action=repeat,format=yuv420p[{next}]");
                at = next;
            }
        }
        // Quick wipes between the pieces.
        string last = "s0";
        double total = segments[0].Length;
        for (int k = 1; k < segments.Count; k++)
        {
            graph.Filters.Add($"[{last}][s{k}]xfade=transition=wiperight:duration={F(Transition)}:offset={F(Math.Max(0, total - Transition))}[x{k}]");
            total = total + segments[k].Length - Transition;
            last = $"x{k}";
        }
        return graph.Command("-map", $"[{last}]", "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-r", "30", "-an", "-movflags", "+faststart", output);
    }

    /// <summary>Total length of a montage of these pieces (the wipes overlap).</summary>
    public static double Length(IReadOnlyCollection<Segment> segments) => segments.Sum(s => s.Length) - Transition * Math.Max(0, segments.Count - 1);

    /// <summary>Renders a montage (of one piece or more) to a file next to the clips.</summary>
    public async Task<Montage> BuildAsync(Montage m, IReadOnlyList<Segment> segments)
    {
        try
        {
            string dir = Path.Combine(_folder(), "Montages");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"{m.Kind} {Regex.Replace(NameTag.Plain(m.Title), @"[^\w\- ]", "")} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.mp4");
            var (ok, output) = await DrawAsync(() => Command(segments, file)).ConfigureAwait(false);
            if (!ok) throw new InvalidOperationException("ffmpeg: " + string.Join(" ", output.Split('\n').Where(l => l.Trim().Length > 0).TakeLast(3)));
            m.File = file;
            m.Duration = Math.Round(Length(segments), 1);
            double at = 0;
            foreach (var seg in segments)
            {
                if (seg.Clip?.KeyPlayer is { } key) m.Moments.Add(new MontageMoment { At = at, Length = seg.Length, Lobby = seg.Clip.Lobby, Key = key });
                at += seg.Length - Transition;
            }
            m.State = "ready";
        }
        catch (Exception e)
        {
            m.State = "failed";
            m.Problem = e.Message;
        }
        return m;
    }
}
