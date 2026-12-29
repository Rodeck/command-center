using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using CommandCenter.Core;

namespace CommandCenter.Features.ClaudeStatus;

/// <summary>
/// Reads the session files written by the Claude Code hook (claude-status-hook.sh) and keeps
/// <see cref="Summary"/> up to date. Runs on the UI thread.
/// </summary>
public sealed class ClaudeStatusWatcher : IDisposable
{
    /// <summary>Session files with no change for this long are deleted.</summary>
    private static readonly TimeSpan FileMaxAge = TimeSpan.FromDays(1);

    /// <summary>
    /// When Windows started. A session file last written before this belongs to a Claude process
    /// that a restart or shutdown killed, so it never wrote "SessionEnd".
    /// The tick count includes time spent in sleep, so this does not move after sleep.
    /// </summary>
    private static readonly DateTime BootTimeUtc = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    private readonly ActivityLog _log;
    private readonly ClaudeStatusTracker _tracker = new();
    private readonly SessionDetails _details = new();
    private readonly DispatcherTimer _timer;
    private readonly HashSet<string> _badFiles = new(StringComparer.OrdinalIgnoreCase);

    public ClaudeStatusWatcher(string sessionsDir, ActivityLog log)
    {
        SessionsDir = sessionsDir;
        _log = log;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Scan();
    }

    public static string DefaultDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CommandCenter", "claude", "sessions");

    public string SessionsDir { get; }

    private volatile ClaudeSummary _summary = ClaudeSummary.Empty;

    /// <summary>Immutable, so other threads (the phone dashboard server) may read it.</summary>
    public ClaudeSummary Summary => _summary;

    private volatile bool _enabled;

    /// <summary>Safe to read from other threads.</summary>
    public bool Enabled => _enabled;

    /// <summary>Raised on the UI thread when <see cref="Summary"/> changes.</summary>
    public event Action? Changed;

    public void SetEnabled(bool enabled)
    {
        if (enabled == _timer.IsEnabled)
            return;
        _enabled = enabled;
        if (enabled)
        {
            _timer.Start();
            Scan();
        }
        else
        {
            _timer.Stop();
            Publish(ClaudeSummary.Empty);
        }
    }

    /// <summary>Stops the orange flashing and clears "done" until the next event.</summary>
    public void Acknowledge()
    {
        if (_tracker.Acknowledge())
            Publish(Summarize(DateTime.UtcNow));
    }

    private void Scan()
    {
        var now = DateTime.UtcNow;
        _tracker.Sync(ReadEvents(now));
        Publish(Summarize(now));
    }

    private ClaudeSummary Summarize(DateTime now)
    {
        var summary = _tracker.Summarize(now);
        _details.Prune(summary.Sessions);
        return summary with { Sessions = summary.Sessions.Select(v => _details.Enrich(v, now)).ToList() };
    }

    private List<ClaudeEvent> ReadEvents(DateTime now)
    {
        var events = new List<ClaudeEvent>();
        if (!Directory.Exists(SessionsDir))
            return events;

        foreach (var path in Directory.EnumerateFiles(SessionsDir, "*.json"))
        {
            try
            {
                var time = File.GetLastWriteTimeUtc(path);
                var e = Parse(Path.GetFileNameWithoutExtension(path), File.ReadAllText(path), time);

                if (IsStale(e, now, BootTimeUtc))
                {
                    File.Delete(path);
                    continue;
                }
                events.Add(e);
                _badFiles.Remove(path);
            }
            catch (IOException)
            {
                // The hook is writing it right now. Read it on the next tick.
            }
            catch (Exception ex) when (ex is JsonException or UnauthorizedAccessException)
            {
                if (_badFiles.Add(path))
                    _log.Warning($"Cannot read Claude status file {Path.GetFileName(path)}: {ex.Message}");
            }
        }
        return events;
    }

    /// <summary>True if the session has ended: it said so, it is from before the last boot, or it is too old.</summary>
    internal static bool IsStale(ClaudeEvent e, DateTime now, DateTime bootTime) =>
        e.Event == "SessionEnd" || e.Time < bootTime || now - e.Time > FileMaxAge;

    internal static ClaudeEvent Parse(string sessionId, string json, DateTime time)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? Get(string name) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
                ? s
                : null;

        return new ClaudeEvent(sessionId, Get("event") ?? "", Get("cwd"), Get("notificationType"), Get("tool"), time, Get("transcript"));
    }

    private void Publish(ClaudeSummary summary)
    {
        if (SameAs(Summary, summary))
            return;
        _summary = summary;
        Changed?.Invoke();
    }

    private static bool SameAs(ClaudeSummary a, ClaudeSummary b) =>
        a.State == b.State && a.Flash == b.Flash && a.Sessions.SequenceEqual(b.Sessions);

    public void Dispose() => _timer.Stop();
}
