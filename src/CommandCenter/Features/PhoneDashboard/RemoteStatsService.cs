using System.Diagnostics;
using System.Globalization;
using CommandCenter.Core;
using CommandCenter.Settings;

namespace CommandCenter.Features.PhoneDashboard;

/// <summary>One footer value of the phone dashboard. Value is null until the first good read.</summary>
public sealed record StatValue(string Label, double? Value, bool Stale);

/// <summary>
/// Reads Prometheus metrics from servers over SSH (e.g. online players of a game server):
/// <c>ssh &lt;host&gt; curl &lt;url&gt;</c>, then the line of the metric. Uses the user's own SSH keys and
/// ~/.ssh/config, so no new secret is stored. Polls only while the phone dashboard is open.
/// </summary>
public sealed class RemoteStatsService : IDisposable
{
    /// <summary>Stop polling when no phone asked for data for this long.</summary>
    private static readonly TimeSpan ViewerTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SshTimeout = TimeSpan.FromSeconds(15);

    private readonly ActivityLog _log;
    private readonly Func<IReadOnlyList<RemoteStatSettings>> _settings;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    private long _lastViewedTicks;
    private volatile IReadOnlyList<StatValue> _current = [];

    private sealed class State
    {
        public double? Value;
        public DateTime UpdatedAt;
        public DateTime TriedAt;
        public string? LastError;
    }

    public RemoteStatsService(ActivityLog log, Func<IReadOnlyList<RemoteStatSettings>> settings)
    {
        _log = log;
        _settings = settings;
        _ = LoopAsync();
    }

    /// <summary>Latest values, in settings order. Safe to read from any thread.</summary>
    public IReadOnlyList<StatValue> Current => _current;

    /// <summary>Called on every dashboard request: keeps polling while a phone is looking.</summary>
    public void MarkViewed()
    {
        var wasIdle = DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastViewedTicks), DateTimeKind.Utc) > ViewerTimeout;
        Interlocked.Exchange(ref _lastViewedTicks, DateTime.UtcNow.Ticks);
        if (wasIdle)
            _wake.Release();
    }

    private readonly SemaphoreSlim _wake = new(0);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await TickAsync();
                // Wake every 5 s, or at once when a phone opens the dashboard after a pause.
                await _wake.WaitAsync(TimeSpan.FromSeconds(5), _cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Error($"Phone dashboard stats: {ex.Message}");
            }
        }
    }

    private async Task TickAsync()
    {
        var now = DateTime.UtcNow;
        var stats = _settings().Where(s => !string.IsNullOrWhiteSpace(s.Label)).ToList();
        var viewed = now - new DateTime(Interlocked.Read(ref _lastViewedTicks), DateTimeKind.Utc) <= ViewerTimeout;

        foreach (var s in stats)
        {
            if (!_states.TryGetValue(s.Label, out var state))
                _states[s.Label] = state = new State();
            var poll = TimeSpan.FromSeconds(Math.Max(10, s.PollSeconds));
            if (viewed && now - state.TriedAt >= poll)
            {
                state.TriedAt = now;
                await ReadAsync(s, state);
            }
        }

        foreach (var key in _states.Keys.Where(k => stats.All(s => s.Label != k)).ToList())
            _states.Remove(key);

        _current = stats.Select(s =>
        {
            var state = _states[s.Label];
            var maxAge = TimeSpan.FromSeconds(3 * Math.Max(10, s.PollSeconds));
            return new StatValue(s.Label, state.Value, state.Value == null || DateTime.UtcNow - state.UpdatedAt > maxAge);
        }).ToList();
    }

    private async Task ReadAsync(RemoteStatSettings s, State state)
    {
        string? error;
        try
        {
            var output = await RunSshAsync(s.SshHost, s.Url);
            var value = ParseMetric(output, s.Metric);
            if (value != null)
            {
                state.Value = value;
                state.UpdatedAt = DateTime.UtcNow;
                error = null;
            }
            else
                error = $"metric {s.Metric} not found in the answer";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            error = ex.Message;
        }

        // Log a problem once, and once when it is fixed, not every poll.
        if (error != state.LastError)
        {
            if (error != null)
                _log.Warning($"Phone dashboard: cannot read \"{s.Label}\": {error}");
            else
                _log.Info($"Phone dashboard: \"{s.Label}\" works again.");
            state.LastError = error;
        }
    }

    private async Task<string> RunSshAsync(string host, string url)
    {
        if (string.IsNullOrWhiteSpace(host) || host.StartsWith('-'))
            throw new InvalidOperationException("sshHost is empty or invalid");
        // The URL goes into a remote shell command in single quotes.
        if (!Uri.TryCreate(url, UriKind.Absolute, out _) || url.Contains('\''))
            throw new InvalidOperationException("url is not a valid URL");

        var psi = new ProcessStartInfo("ssh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-o", "BatchMode=yes", "-o", "ConnectTimeout=8", host, $"curl -s -m 5 '{url}'" })
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("ssh did not start");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(SshTimeout);
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("ssh took longer than 15 s");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ssh exit {process.ExitCode}: {(await stderr).Trim()}");
        return await stdout;
    }

    /// <summary>
    /// Value of one series in Prometheus text format. <paramref name="metric"/> is the series exactly as
    /// written, e.g. <c>game_online_players{kind="player"}</c>.
    /// </summary>
    internal static double? ParseMetric(string text, string metric)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length <= metric.Length || !line.StartsWith(metric, StringComparison.Ordinal) || line[metric.Length] != ' ')
                continue;
            var value = line[(metric.Length + 1)..].Trim().Split(' ')[0];
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                return number;
        }
        return null;
    }

    public void Dispose()
    {
        // Not disposed: the loop may still be waiting on its token.
        _cts.Cancel();
    }
}
