using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using TournamentTracker.App;
using Xunit;
using static TournamentTracker.Tests.AppHttp;
using static TournamentTracker.Tests.ButtonApp;

namespace TournamentTracker.Tests;

/// <summary>The TV board: only what the players know goes out, only to screens the host allowed, and only while it's on.</summary>
public class TvBoardTests : IDisposable
{
    private const string Key = "0123456789abcdef0123456789abcdef";
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new();
    public void Dispose() => _dir.Dispose();

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
    private static JsonElement Built(TvBoard board, string? organiser, string? status) =>
        JsonSerializer.SerializeToElement(board.Build(organiser == null ? null : Json(organiser), status == null ? null : Json(status)), JsonAs.Camel);

    private const string Organiser = """
    {"tournament":"Cup","problem":null,"round":2,"standingsRound":2,"advance":1,"perRound":3,
     "lobbies":[
      {"label":"LJ","age":4,"quiet":false,"hot":null,"hotFull":"Kill","data":{"lobby":"LJ","phase":"Tasks","round":2,"played":1,"per":3,"map":"Polus","code":"ABCDEF","vdo":"secretid:secretpass",
        "p":[["Ann",0,0,1,0,2,5],["Bob",1,1,1,0,0,5],["Cat",2,0,0,1,0,0]],"st":[["Ann","4"]],
        "f":[["0:40","meeting","Ann called a meeting"],["1:10","kill","Cat killed Ann"],["1:20","disconnect","Zed left"]]}},
      {"label":"OLD","age":4000,"quiet":true,"data":{"phase":"Tasks","p":[],"f":[]}},
      {"label":"SHUT","age":4,"quiet":false,"data":{"phase":"Menu","p":[],"f":[]}}],
     "standings":{"games":1,"lobbies":[{"lobby":"LJ","played":1,"rows":[{"rank":1,"name":"Ann","color":0,"points":4.5,"advancing":true},{"rank":2,"name":"Bob","color":1,"points":2,"advancing":false}]}],"all":[]}}
    """;

    [Fact]
    public void Roles_kills_unrevealed_deaths_and_video_links_never_go_out()
    {
        var b = Built(new TvBoard(), Organiser, null);
        var lobby = Assert.Single(b.GetProperty("lobbies").EnumerateArray());      // the long gone and the closed one are left off
        Assert.Equal("LJ", lobby.GetProperty("label").GetString());
        Assert.Equal(2, lobby.GetProperty("game").GetInt32());
        Assert.Equal(new[] { false, true, false }, lobby.GetProperty("players").EnumerateArray().Select(p => p.GetProperty("dead").GetBoolean()));
        Assert.Equal("Ann called a meeting", Assert.Single(lobby.GetProperty("events").EnumerateArray()).GetProperty("text").GetString());
        string text = b.GetRawText();
        foreach (string secret in new[] { "secret", "killed", "Zed", "Kill", "impostor" }) Assert.DoesNotContain(secret, text);

        var table = Assert.Single(b.GetProperty("tables").EnumerateArray());
        Assert.Equal("Round 2 · LJ", table.GetProperty("title").GetString());
        Assert.Equal("After game 1 of 3 · top 1 move on", table.GetProperty("note").GetString());
        Assert.True(table.GetProperty("rows")[0].GetProperty("up").GetBoolean());
    }

    private static string Status(string phase, string dead = "", int games = 0, string waiting = "", string code = "QWERTY", string rows = """{"rank":1,"name":"Ann","color":0,"points":3,"advancing":true}""") => $$"""
    {"mode":"Tournament","tournament":"Cup","tournamentId":"cup","lobby":"LJ","phase":"{{phase}}","lobbyCode":"{{code}}","map":"Skeld","round":1,"gamesThisRound":{{games}},"gamesPerRound":3,
     "players":[{{string.Join(",", new[] { "a", "b", "ref" }.Select((k, i) => $$"""{"name":"N{{k}}","color":{{i}},"key":"{{k}}","dead":{{(dead.Contains(k) ? "true" : "false")}},"referee":{{(k == "ref" ? "true" : "false")}},"discordName":"private"}"""))}}],
     "points":{"combined":false,"sections":[{"title":"Round 1 · LJ","note":"n","cut":5,"rows":[{{rows}}]}]},"games":{"waiting":[{{waiting}}]},"notices":[{"text":"Na was killed"}]}
    """;

    private static string Dead(JsonElement b) => string.Concat(b.GetProperty("lobbies")[0].GetProperty("players").EnumerateArray().Where(p => p.GetProperty("dead").GetBoolean()).Select(p => p.GetProperty("name").GetString()));

    [Fact]
    public void This_PCs_lobby_shows_a_death_only_once_a_meeting_told_everyone()
    {
        var board = new TvBoard();
        var first = Built(board, null, Status("Tasks", dead: "a"));
        Assert.Equal("", Dead(first));
        Assert.Equal(2, first.GetProperty("lobbies")[0].GetProperty("players").GetArrayLength());     // not the referee
        Assert.DoesNotContain("private", first.GetRawText());
        Assert.DoesNotContain("killed", first.GetRawText());

        Assert.Equal("Na", Dead(Built(board, null, Status("Meeting", dead: "a"))));
        Assert.Equal("Na", Dead(Built(board, null, Status("Tasks", dead: "ab"))));                     // b died since: not yet
        // The next game, even when nobody asked in between: what was known is forgotten.
        Assert.Equal("", Dead(Built(board, null, Status("Tasks", dead: "a", games: 1))));
    }

    [Fact]
    public void A_game_waiting_for_Submit_doesnt_change_the_standings_yet()
    {
        var board = new TvBoard();
        string after = """{"rank":1,"name":"Bob","color":1,"points":9,"advancing":true}""";
        string Top(JsonElement b) => b.GetProperty("tables")[0].GetProperty("rows")[0].GetProperty("name").GetString()!;
        Assert.Equal("Ann", Top(Built(board, null, Status("Lobby"))));
        Assert.Equal("Ann", Top(Built(board, null, Status("Lobby", waiting: """{"id":"1","voided":false}""", rows: after))));
        Assert.Equal("Bob", Top(Built(board, null, Status("Lobby", rows: after))));
        // Opened while one waits: a line that says so, not the points.
        var late = Built(new TvBoard(), null, Status("Lobby", waiting: """{"id":"1","voided":false}""", rows: after));
        Assert.DoesNotContain("Bob", late.GetRawText());
        Assert.Contains("submitted", late.GetRawText());
    }

    [Fact]
    public void This_PCs_lobby_replaces_its_own_message_from_the_results_channel()
    {
        var b = Built(new TvBoard(), Organiser, Status("Meeting", dead: "b"));
        var lobby = Assert.Single(b.GetProperty("lobbies").EnumerateArray());
        Assert.Equal("Meeting", lobby.GetProperty("phase").GetString());
        Assert.Equal("Round 2 · LJ", Assert.Single(b.GetProperty("tables").EnumerateArray()).GetProperty("title").GetString());
    }

    private AppEnvironment TvEnv()
    {
        var env = Env(_dir.Path);
        env.TvPort = 0;
        env.TvBind = IPAddress.Loopback;
        return env;
    }

    private static HttpClient Screen(int port, string key = Key)
    {
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        if (key.Length > 0) http.DefaultRequestHeaders.Add("X-Tv-Key", key);
        return http;
    }

    [Fact]
    public async Task A_screen_waits_for_Allow_once_and_Remove_shuts_it_out()
    {
        var env = TvEnv();
        using (var app = new AppServer(env, new HttpClient(new FakeHttp())))
        {
            using var http = Client(app);
            Assert.Equal(0, app.Tv.Port);                                               // off until it's switched on
            Assert.True((await Post(http, "app/tv", new { on = "true" })).GetProperty("ok").GetBoolean());
            using var tv = Screen(app.Tv.Port);

            var asked = await Get(tv, "board?name=Living%20room");
            Assert.True(asked.GetProperty("waiting").GetBoolean());
            Assert.Equal(2, asked.EnumerateObject().Count());                           // the number, and nothing else
            string number = asked.GetProperty("number").GetString()!;
            Assert.Matches("^[0-9]{4}$", number);
            Assert.Equal(number, (await Get(tv, "board")).GetProperty("number").GetString());

            var waiting = Assert.Single((await Get(http, "app/state")).GetProperty("tv").GetProperty("waiting").EnumerateArray());
            Assert.Equal(("Living room", number), (waiting.GetProperty("name").GetString(), waiting.GetProperty("number").GetString()));
            Assert.Equal("Living room shows the board now.", (await Post(http, "app/tv/allow", new { id = waiting.GetProperty("id").GetString() })).GetProperty("message").GetString());
            Assert.True((await Get(tv, "board")).TryGetProperty("lobbies", out _));
            // Another screen's key still waits; no key, or one too short to be one, gets nothing.
            using var other = Screen(app.Tv.Port, Key + "x");
            Assert.True((await Get(other, "board")).GetProperty("waiting").GetBoolean());
            using var none = Screen(app.Tv.Port, "");
            Assert.Equal(HttpStatusCode.Unauthorized, (await none.GetAsync("board")).StatusCode);
        }
        Assert.DoesNotContain(Key, File.ReadAllText(env.SettingsFile));

        // Still on and still allowed after a restart.
        using var again = new AppServer(env, new HttpClient(new FakeHttp()));
        using var http2 = Client(again);
        using var tv2 = Screen(again.Tv.Port);
        Assert.True((await Get(tv2, "board")).TryGetProperty("lobbies", out _));
        var allowed = Assert.Single((await Get(http2, "app/state")).GetProperty("tv").GetProperty("allowed").EnumerateArray());
        Assert.True(allowed.GetProperty("on").GetBoolean());
        await Post(http2, "app/tv/remove", new { id = allowed.GetProperty("id").GetString() });
        Assert.True((await Get(tv2, "board")).GetProperty("waiting").GetBoolean());
        await Post(http2, "app/tv", new { on = "false" });
        await Assert.ThrowsAsync<HttpRequestException>(() => tv2.GetAsync("board"));
    }

    [Fact]
    public async Task Nothing_of_The_Button_itself_is_reachable_from_the_network()
    {
        using var app = new AppServer(TvEnv(), new HttpClient(new FakeHttp()));
        app.Tv.Start();
        using var tv = Screen(app.Tv.Port);
        tv.DefaultRequestHeaders.Add("X-App-Token", app.Token);
        foreach (string path in new[] { "app/state", "app/admin", "send", "index.html", "generator", "state" })
            Assert.Equal(HttpStatusCode.NotFound, (await tv.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tv.PostAsync("board", new StringContent("{}"))).StatusCode);
        string page = await tv.GetStringAsync("");
        Assert.DoesNotContain(app.Token, page);
        // Everything the page loads is there.
        foreach (Match m in Regex.Matches(page, @"url\((/[^)]+)\)")) Assert.Equal(HttpStatusCode.OK, (await tv.GetAsync(m.Groups[1].Value)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await tv.GetAsync("crew/15.png")).StatusCode);
    }

    [Fact]
    public async Task Only_a_few_screens_can_wait_and_a_closed_one_stops_waiting()
    {
        using var s = new TvServer(() => Task.FromResult(Array.Empty<byte>()), new List<AllowedTv>(), _ => { }, 0, IPAddress.Loopback, () => _clock.Now);
        s.Start();
        for (int i = 0; i < 4; i++) { using var tv = Screen(s.Port, Key + i); Assert.NotNull((await Get(tv, "board")).GetProperty("number").GetString()); }
        using var fifth = Screen(s.Port, Key + "5");
        Assert.Equal(JsonValueKind.Null, (await Get(fifth, "board")).GetProperty("number").ValueKind);
        _clock.Now = _clock.Now.AddMinutes(1);
        Assert.NotNull((await Get(fifth, "board")).GetProperty("number").GetString());
        // No: it isn't asked about again until the board is switched off and on.
        var waiting = JsonSerializer.SerializeToElement(Assert.Single(s.Tvs().Waiting));
        Assert.True(s.Remove(waiting.GetProperty("Id").GetString()!));
        Assert.Equal(JsonValueKind.Null, (await Get(fifth, "board")).GetProperty("number").ValueKind);
        Assert.Empty(s.Tvs().Waiting);
    }

    [Fact]
    public async Task A_TV_finds_the_PC_by_asking_the_network()
    {
        using var s = new TvServer(() => Task.FromResult(Array.Empty<byte>()), new List<AllowedTv>(), _ => { }, 0, IPAddress.Loopback);
        s.Start();
        using var tv = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var to = new IPEndPoint(IPAddress.Loopback, s.FinderPort);
        await tv.SendAsync(Encoding.ASCII.GetBytes("something else"), to);
        await tv.SendAsync(Encoding.ASCII.GetBytes(TvServer.Question), to);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(TvServer.Reply + s.Port, Encoding.ASCII.GetString((await tv.ReceiveAsync(limit.Token)).Buffer));
    }
}
