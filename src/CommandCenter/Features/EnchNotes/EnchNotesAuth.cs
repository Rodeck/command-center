using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommandCenter.Core;

namespace CommandCenter.Features.EnchNotes;

/// <summary>Saved sign-in for the EnchNotes server. Stored next to settings.json, never in the code.</summary>
public sealed class EnchNotesToken
{
    public string Server { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string? RefreshToken { get; set; }
    public DateTime ExpiresAt { get; set; }
}

/// <summary>
/// OAuth 2.1 sign-in to the EnchNotes MCP server: dynamic client registration, PKCE, and a one-time
/// loopback listener on 127.0.0.1 for the redirect. After the first sign-in in the browser, the
/// refresh token keeps the access token valid without the user.
/// </summary>
public sealed class EnchNotesAuth
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions FileOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ActivityLog _log;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private EnchNotesToken? _token;

    public EnchNotesAuth(ActivityLog log, string tokenPath)
    {
        _log = log;
        TokenPath = tokenPath;
        _token = Load(tokenPath);
    }

    public string TokenPath { get; }

    /// <summary>True when a sign-in for <paramref name="server"/> is saved.</summary>
    public bool HasToken(string server) => _token != null && SameServer(_token.Server, server);

    /// <summary>
    /// A valid access token, refreshed when it expires within a minute. Null when the user must sign in
    /// (no token, other server, or the refresh was refused).
    /// </summary>
    public async Task<string?> GetAccessTokenAsync(string server, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var token = _token;
            if (token == null || !SameServer(token.Server, server))
                return null;
            if (token.ExpiresAt > DateTime.UtcNow.AddMinutes(1))
                return token.AccessToken;
            if (string.IsNullOrEmpty(token.RefreshToken))
                return null;

            var meta = await DiscoverAsync(server, ct);
            using var response = await Http.PostAsync(meta.TokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = token.RefreshToken,
                ["client_id"] = token.ClientId,
            }), ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                // 400/401: the grant is gone. Keep the file so the cause is visible, but stop using it.
                if ((int)response.StatusCode is 400 or 401)
                {
                    _log.Warning($"EnchNotes: sign-in expired ({(int)response.StatusCode}). Use \"Connect EnchNotes\" in the tray menu.");
                    _token = null;
                    return null;
                }
                throw new HttpRequestException($"token refresh: HTTP {(int)response.StatusCode}");
            }
            _token = Store(token.Server, token.ClientId, body, token.RefreshToken);
            return _token.AccessToken;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Opens the browser to sign in and waits for the redirect. Saves the token.</summary>
    public async Task SignInAsync(string server, CancellationToken ct)
    {
        var meta = await DiscoverAsync(server, ct);

        // Random free port on loopback only; the redirect never leaves this PC.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/callback";
            var clientId = await RegisterAsync(meta.RegistrationEndpoint, redirect, ct);

            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var state = Base64Url(RandomNumberGenerator.GetBytes(16));
            var url = meta.AuthorizationEndpoint + "?" + string.Join("&", new Dictionary<string, string>
            {
                ["response_type"] = "code",
                ["client_id"] = clientId,
                ["redirect_uri"] = redirect,
                ["scope"] = "read",
                ["state"] = state,
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256",
                ["resource"] = server.TrimEnd('/') + "/mcp",
            }.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));

            _log.Info("EnchNotes: opened the sign-in page in the browser.");
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SignInTimeout);
            var query = await WaitForRedirectAsync(listener, timeout.Token);

            if (query.TryGetValue("error", out var error))
                throw new InvalidOperationException($"sign-in refused: {error}");
            if (!query.TryGetValue("state", out var gotState) || gotState != state)
                throw new InvalidOperationException("sign-in answer has a wrong state");
            if (!query.TryGetValue("code", out var code))
                throw new InvalidOperationException("sign-in answer has no code");

            using var response = await Http.PostAsync(meta.TokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirect,
                ["client_id"] = clientId,
                ["code_verifier"] = verifier,
                ["resource"] = server.TrimEnd('/') + "/mcp",
            }), ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"token: HTTP {(int)response.StatusCode} {body}");

            await _lock.WaitAsync(ct);
            try
            {
                _token = Store(server, clientId, body, null);
            }
            finally
            {
                _lock.Release();
            }
            _log.Info("EnchNotes: signed in.");
        }
        finally
        {
            listener.Stop();
        }
    }

    private EnchNotesToken Store(string server, string clientId, string tokenJson, string? oldRefreshToken)
    {
        using var doc = JsonDocument.Parse(tokenJson);
        var root = doc.RootElement;
        var expiresIn = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var seconds) ? seconds : 3600;
        var token = new EnchNotesToken
        {
            Server = server,
            ClientId = clientId,
            AccessToken = root.GetProperty("access_token").GetString() ?? throw new InvalidOperationException("no access_token"),
            // Servers may keep the old refresh token instead of sending a new one.
            RefreshToken = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : oldRefreshToken,
            ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
        var tmp = TokenPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(token, FileOptions));
        File.Move(tmp, TokenPath, overwrite: true);
        return token;
    }

    private static EnchNotesToken? Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<EnchNotesToken>(File.ReadAllText(path), FileOptions) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private sealed record Metadata(string AuthorizationEndpoint, string TokenEndpoint, string RegistrationEndpoint);

    private static async Task<Metadata> DiscoverAsync(string server, CancellationToken ct)
    {
        var json = await Http.GetStringAsync(server.TrimEnd('/') + "/.well-known/oauth-authorization-server", ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return new Metadata(
            root.GetProperty("authorization_endpoint").GetString()!,
            root.GetProperty("token_endpoint").GetString()!,
            root.GetProperty("registration_endpoint").GetString()!);
    }

    private static async Task<string> RegisterAsync(string endpoint, string redirect, CancellationToken ct)
    {
        var request = JsonSerializer.Serialize(new
        {
            client_name = "Command Center (PC)",
            redirect_uris = new[] { redirect },
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none",
            scope = "read",
        });
        using var response = await Http.PostAsync(endpoint, new StringContent(request, Encoding.UTF8, "application/json"), ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"client registration: HTTP {(int)response.StatusCode} {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("client_id").GetString()!;
    }

    /// <summary>Accepts connections until one is GET /callback, answers it with a short page, returns its query.</summary>
    private static async Task<Dictionary<string, string>> WaitForRedirectAsync(TcpListener listener, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            var buffer = new byte[8192];
            var length = 0;
            string head = "";
            while (length < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
                if (read == 0)
                    break;
                length += read;
                head = Encoding.ASCII.GetString(buffer, 0, length);
                if (head.Contains("\r\n\r\n", StringComparison.Ordinal))
                    break;
            }

            var target = head.Split("\r\n")[0].Split(' ') is [_, var t, ..] ? t : "";
            var isCallback = target.StartsWith("/callback", StringComparison.Ordinal);
            var page = isCallback
                ? "<!doctype html><meta charset=utf-8><body style=\"font-family:system-ui;padding:40px\"><h2>Command Center is connected to EnchNotes.</h2><p>You can close this tab.</p>"
                : "not found";
            var bytes = Encoding.UTF8.GetBytes(page);
            var reply = $"HTTP/1.1 {(isCallback ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\n" +
                $"Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), ct);
            await stream.WriteAsync(bytes, ct);
            if (!isCallback)
                continue;

            var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
            return query.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2))
                .GroupBy(p => Uri.UnescapeDataString(p[0]))
                .ToDictionary(g => g.Key, g => Uri.UnescapeDataString((g.First().ElementAtOrDefault(1) ?? "").Replace('+', ' ')));
        }
    }

    private static bool SameServer(string a, string b) =>
        string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
