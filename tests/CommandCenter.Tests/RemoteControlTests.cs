using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using CommandCenter.Core;

namespace CommandCenter.Tests;

public class RemoteControlTests
{
    private const string Token = "secret123";

    private static string Head(string requestLine, string? auth = "Bearer " + Token) =>
        auth == null ? $"{requestLine}\r\nHost: pc" : $"{requestLine}\r\nHost: pc\r\nAuthorization: {auth}";

    [Fact]
    public void Accepts_post_to_a_profile_with_the_right_token()
    {
        var reply = RemoteControlServer.Evaluate(Head("POST /monitors/pc HTTP/1.1"), Token);
        Assert.Equal(202, reply.Status);
        Assert.Equal("pc", reply.ProfileId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer wrong")]
    [InlineData("Basic secret123")]
    [InlineData("Bearer ")]
    public void Rejects_missing_or_wrong_token(string? auth)
    {
        var reply = RemoteControlServer.Evaluate(Head("POST /monitors/pc HTTP/1.1", auth), Token);
        Assert.Equal(401, reply.Status);
        Assert.Null(reply.ProfileId);
    }

    [Fact]
    public void Empty_configured_token_rejects_everything()
    {
        var reply = RemoteControlServer.Evaluate(Head("POST /monitors/pc HTTP/1.1", "Bearer "), "");
        Assert.Equal(401, reply.Status);
    }

    [Theory]
    [InlineData("GET /monitors/pc HTTP/1.1", 405)]
    [InlineData("POST /monitors/ HTTP/1.1", 404)]
    [InlineData("POST /other HTTP/1.1", 404)]
    [InlineData("GET /ping HTTP/1.1", 200)]
    [InlineData("GET /api/claude HTTP/1.1", 200)]
    [InlineData("POST /api/claude HTTP/1.1", 405)]
    [InlineData("garbage", 400)]
    public void Routes_other_requests(string requestLine, int status)
    {
        Assert.Equal(status, RemoteControlServer.Evaluate(Head(requestLine), Token).Status);
    }

    [Theory]
    [InlineData("GET / HTTP/1.1")]
    [InlineData("GET /hello HTTP/1.1")]
    [InlineData("OPTIONS /api/claude HTTP/1.1")]
    public void Page_hello_and_preflight_need_no_token(string requestLine)
    {
        var status = RemoteControlServer.Evaluate(Head(requestLine, auth: null), Token).Status;
        Assert.True(status is 200 or 204);
    }

    [Fact]
    public void Favicon_is_not_found_without_a_token() =>
        Assert.Equal(404, RemoteControlServer.Evaluate(Head("GET /favicon.ico HTTP/1.1", auth: null), Token).Status);

    [Fact]
    public void Session_data_needs_the_token() =>
        Assert.Equal(401, RemoteControlServer.Evaluate(Head("GET /api/claude HTTP/1.1", auth: null), Token).Status);

    [Fact]
    public async Task Server_answers_then_runs_the_profile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cc-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            await RunServerTest(new ActivityLog(Path.Combine(dir, "app.log")));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task RunServerTest(ActivityLog log)
    {
        var ran = new TaskCompletionSource<string>();
        var port = FreePort();

        using var server = RemoteControlServer.TryStart(
            port, Token, id => id == "pc", id => { ran.TrySetResult(id); return Task.CompletedTask; }, () => "{\"sessions\":[]}", log);
        Assert.NotNull(server);

        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/monitors/pc");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await http.SendAsync(request);
        Assert.Equal(202, (int)response.StatusCode);
        Assert.Equal("pc", await ran.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        using var unknown = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/monitors/nope");
        unknown.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var unknownResponse = await http.SendAsync(unknown);
        Assert.Equal(404, (int)unknownResponse.StatusCode);

        using var api = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/claude");
        api.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var apiResponse = await http.SendAsync(api);
        Assert.Equal(200, (int)apiResponse.StatusCode);
        Assert.Equal("*", apiResponse.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("\"sessions\"", await apiResponse.Content.ReadAsStringAsync());

        using var page = await http.GetAsync($"http://127.0.0.1:{port}/");
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Claude sessions", await page.Content.ReadAsStringAsync());
    }

    private static int FreePort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
