using System.Net.Http;
using System.Net.Http.Headers;
using CommandCenter.Settings;

namespace CommandCenter.Core;

/// <summary>Runs the HTTP requests configured in settings (e.g. a webhook on the Mac).</summary>
public sealed class HttpCaller
{
    private static readonly HttpClient Client = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly ActivityLog _log;

    public HttpCaller(ActivityLog log) => _log = log;

    /// <summary>Returns true on a 2xx response. Never throws; failures are logged.</summary>
    public async Task<bool> SendAsync(HttpRequestSettings request)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
        {
            _log.Error($"Invalid request URL '{request.Url}'.");
            return false;
        }

        var what = $"{request.Method.ToUpperInvariant()} {uri}";
        if (request.DelayMs > 0)
            await Task.Delay(request.DelayMs);

        using var message = new HttpRequestMessage(new HttpMethod(request.Method.ToUpperInvariant()), uri);
        if (!string.IsNullOrWhiteSpace(request.BearerToken))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.BearerToken);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, request.TimeoutSeconds)));
        try
        {
            using var response = await Client.SendAsync(message, cts.Token);
            if (response.IsSuccessStatusCode)
            {
                _log.Info($"{what}: {(int)response.StatusCode}");
                return true;
            }
            _log.Error($"{what}: HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        }
        catch (OperationCanceledException)
        {
            _log.Error($"{what}: no answer within {request.TimeoutSeconds:0.#} s (is the Mac awake and the service running?)");
        }
        catch (HttpRequestException ex)
        {
            _log.Error($"{what}: {ex.Message}");
        }
        return false;
    }
}
