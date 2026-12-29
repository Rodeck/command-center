using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CommandCenter.Features.PhoneDashboard;

namespace CommandCenter.Core;

/// <summary>
/// Small HTTP endpoint for other devices on the network. Uses a plain TCP listener, so no admin
/// rights or URL reservation are needed. Every call except the page, /hello and CORS preflight
/// needs "Authorization: Bearer &lt;token&gt;".
/// <list type="bullet">
/// <item><c>POST /monitors/&lt;profile&gt;</c>: the Mac runs a monitor profile on this PC.</item>
/// <item><c>GET /</c>: the phone dashboard page. <c>GET /api/claude</c>: its data.</item>
/// <item><c>GET /hello</c>: says "this is Command Center", so the page can find the PC after its IP changes.</item>
/// </list>
/// </summary>
public sealed class RemoteControlServer : IDisposable
{
    private const int MaxHeaderBytes = 8192;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private readonly TcpListener _listener;
    private readonly string _token;
    private readonly Func<string, bool> _profileExists;
    private readonly Func<string, Task> _runProfile;
    private readonly Func<string> _claudeJson;
    private readonly ActivityLog _log;
    private readonly CancellationTokenSource _cts = new();

    private RemoteControlServer(
        int port, string token, Func<string, bool> profileExists, Func<string, Task> runProfile, Func<string> claudeJson, ActivityLog log)
    {
        _claudeJson = claudeJson;
        _listener = new TcpListener(IPAddress.Any, port);
        _token = token;
        _profileExists = profileExists;
        _runProfile = runProfile;
        _log = log;
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Starts listening. Returns null and logs an error if the port cannot be used.</summary>
    public static RemoteControlServer? TryStart(
        int port, string token, Func<string, bool> profileExists, Func<string, Task> runProfile, Func<string> claudeJson, ActivityLog log)
    {
        var server = new RemoteControlServer(port, token, profileExists, runProfile, claudeJson, log);
        try
        {
            server._listener.Start();
        }
        catch (SocketException ex)
        {
            log.Error($"Remote control: cannot listen on port {port} ({ex.Message}).");
            return null;
        }
        _ = server.AcceptLoopAsync();
        return server;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        string? profileId = null;
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(ReadTimeout);

                var head = await ReadHeadAsync(stream, timeout.Token);
                var reply = head == null
                    ? RemoteReply.BadRequest
                    : Evaluate(head, _token);
                if (reply.ProfileId != null && !_profileExists(reply.ProfileId))
                    reply = RemoteReply.UnknownProfile(reply.ProfileId);
                if (reply == RemoteReply.ClaudeSessions)
                    reply = reply with { Body = _claudeJson() };

                var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (reply.Status == 401)
                    _log.Warning($"Remote control: rejected a request from {remote} (wrong or missing token).");

                await WriteResponseAsync(stream, reply, timeout.Token);
                profileId = reply.ProfileId;
                if (profileId != null)
                    _log.Info($"Remote control: {remote} asked for monitors.{profileId}.");
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
            {
                return;
            }
        }

        // Answer first, then run: the caller should not wait for the switch and the display wake.
        if (profileId != null)
            await _runProfile(profileId);
    }

    /// <summary>Decides the answer for one request. Pure, so it can be tested.</summary>
    internal static RemoteReply Evaluate(string head, string token)
    {
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            return RemoteReply.BadRequest;

        var method = parts[0];
        var path = parts[1].Split('?')[0].TrimEnd('/');

        // Browser CORS preflight carries no token. The answer allows only GET from other origins.
        if (method == "OPTIONS")
            return RemoteReply.Preflight;
        if (path is "" or "/dashboard")
            return method == "GET" ? RemoteReply.Dashboard : RemoteReply.MethodNotAllowed;
        if (path == "/favicon.ico")
            return RemoteReply.NotFound; // browsers ask for it; not worth a "wrong token" warning
        if (path == "/hello")
            return method == "GET" ? RemoteReply.Hello : RemoteReply.MethodNotAllowed;

        string? auth = null;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                auth = line[(colon + 1)..].Trim();
        }

        if (!IsAuthorized(auth, token))
            return RemoteReply.Unauthorized;

        if (path == "/ping")
            return method == "GET" ? RemoteReply.Ok : RemoteReply.MethodNotAllowed;
        if (path == "/api/claude")
            return method == "GET" ? RemoteReply.ClaudeSessions : RemoteReply.MethodNotAllowed;

        const string prefix = "/monitors/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.Length == prefix.Length)
            return RemoteReply.NotFound;
        if (method != "POST")
            return RemoteReply.MethodNotAllowed;

        var id = Uri.UnescapeDataString(path[prefix.Length..]);
        return RemoteReply.Accepted(id);
    }

    private static bool IsAuthorized(string? auth, string token)
    {
        const string scheme = "Bearer ";
        if (string.IsNullOrEmpty(token) || auth == null || !auth.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return false;
        var given = Encoding.UTF8.GetBytes(auth[scheme.Length..].Trim());
        return CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(token));
    }

    /// <summary>Reads up to the blank line that ends the headers. Returns null if it is too long or cut off.</summary>
    private static async Task<string?> ReadHeadAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[MaxHeaderBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), token);
            if (read == 0)
                return null;
            length += read;
            var text = Encoding.ASCII.GetString(buffer, 0, length);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0)
                return text[..end];
        }
        return null;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, RemoteReply reply, CancellationToken token)
    {
        var body = reply.Status == 204 ? "" : reply.Body + "\n";
        // Any origin may read answers: the page must reach the PC at a new IP (another origin).
        // Data calls still need the token, and preflight allows only GET.
        var response =
            $"HTTP/1.1 {reply.Status} {reply.Reason}\r\n" +
            $"Content-Type: {reply.ContentType}\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            (reply.Status == 204
                ? "Access-Control-Allow-Methods: GET\r\nAccess-Control-Allow-Headers: Authorization\r\nAccess-Control-Max-Age: 600\r\n"
                : "") +
            "Connection: close\r\n\r\n" + body;
        await stream.WriteAsync(Encoding.UTF8.GetBytes(response), token);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
    }
}

internal sealed record RemoteReply(
    int Status, string Reason, string Body, string? ProfileId = null, string ContentType = "text/plain; charset=utf-8")
{
    private const string Json = "application/json; charset=utf-8";
    public static readonly RemoteReply Ok = new(200, "OK", "ok");
    public static readonly RemoteReply BadRequest = new(400, "Bad Request", "bad request");
    public static readonly RemoteReply Unauthorized = new(401, "Unauthorized", "wrong or missing token");
    public static readonly RemoteReply NotFound = new(404, "Not Found", "use POST /monitors/<profile id>, GET /api/claude or GET /ping");
    public static readonly RemoteReply Preflight = new(204, "No Content", "");
    public static readonly RemoteReply Dashboard = new(200, "OK", DashboardPage.Html, ContentType: "text/html; charset=utf-8");
    public static readonly RemoteReply Hello = new(200, "OK",
        System.Text.Json.JsonSerializer.Serialize(new { app = "command-center", machine = Environment.MachineName }), ContentType: Json);

    /// <summary>The body is filled in by the server with the current sessions.</summary>
    public static readonly RemoteReply ClaudeSessions = new(200, "OK", "", ContentType: Json);
    public static readonly RemoteReply MethodNotAllowed = new(405, "Method Not Allowed", "method not allowed");
    public static RemoteReply UnknownProfile(string profileId) => new(404, "Not Found", $"no monitor profile '{profileId}'");
    public static RemoteReply Accepted(string profileId) => new(202, "Accepted", $"running monitors.{profileId}", profileId);
}
