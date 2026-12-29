using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CommandCenter.Features.EnchNotes;

/// <summary>The MCP server refused the access token (HTTP 401).</summary>
public sealed class McpUnauthorizedException() : Exception("MCP server refused the token");

/// <summary>
/// Minimal MCP client over streamable HTTP: one session per call of <see cref="CallToolAsync"/>
/// (initialize, initialized, tools/call). Enough for a read every few minutes.
/// </summary>
public static class McpHttpClient
{
    private const string ProtocolVersion = "2025-06-18";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>Calls one tool and returns its "result" object.</summary>
    public static async Task<JsonElement> CallToolAsync(
        string mcpUrl, string accessToken, string tool, JsonObject arguments, CancellationToken ct)
    {
        var (_, session) = await SendAsync(mcpUrl, accessToken, null, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "command-center", ["version"] = "0.1" },
            },
        }, ct);
        await SendAsync(mcpUrl, accessToken, session, new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, ct);
        var (result, _) = await SendAsync(mcpUrl, accessToken, session, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments },
        }, ct);

        if (result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
            throw new InvalidOperationException($"tool {tool} failed: {ToolText(result)}");
        return result;
    }

    /// <summary>All "text" parts of a tool result, joined.</summary>
    public static string ToolText(JsonElement result) =>
        result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? string.Join("\n", content.EnumerateArray()
                .Where(c => c.TryGetProperty("type", out var t) && t.GetString() == "text")
                .Select(c => c.GetProperty("text").GetString()))
            : "";

    private static async Task<(JsonElement Result, string? Session)> SendAsync(
        string url, string accessToken, string? session, JsonObject message, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        if (session != null)
            request.Headers.Add("Mcp-Session-Id", session);

        using var response = await Http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new McpUnauthorizedException();
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"MCP {message["method"]}: HTTP {(int)response.StatusCode} {body}");

        var newSession = response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.FirstOrDefault() : session;
        if (message["id"] == null)
            return (default, newSession); // notification: no answer expected

        var json = response.Content.Headers.ContentType?.MediaType == "text/event-stream" ? LastSseData(body) : body;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("error", out var error))
            throw new InvalidOperationException($"MCP {message["method"]}: {error.GetProperty("message").GetString()}");
        return (doc.RootElement.GetProperty("result").Clone(), newSession);
    }

    /// <summary>The data of the last SSE event that carries a JSON-RPC answer.</summary>
    internal static string LastSseData(string body)
    {
        string? last = null;
        var data = new StringBuilder();
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("data:", StringComparison.Ordinal))
                data.Append(line.AsSpan(5).TrimStart()).Append('\n');
            else if (line.Length == 0 && data.Length > 0)
            {
                last = data.ToString();
                data.Clear();
            }
        }
        if (data.Length > 0)
            last = data.ToString();
        return last ?? throw new InvalidOperationException("MCP answer has no data");
    }
}
