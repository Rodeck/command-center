using System.IO;

namespace CommandCenter.Features.ClaudeStatus;

/// <summary>Order is priority: the tray shows the highest state of all sessions.</summary>
public enum ClaudeState { Idle, Working, Done, NeedsYou }

/// <summary>The latest hook event of one Claude Code session, as written by claude-status-hook.sh.</summary>
public sealed record ClaudeEvent(
    string SessionId,
    string Event,
    string? Cwd,
    string? NotificationType,
    string? Tool,
    DateTime Time,
    string? TranscriptPath = null);

/// <summary>
/// One session as shown in the tray and on the phone dashboard.
/// <see cref="Detail"/> is the current tool while working, or why Claude waits.
/// <see cref="Title"/>, <see cref="Repo"/> and <see cref="Branch"/> are filled in by the watcher (file reads).
/// </summary>
public sealed record ClaudeSessionView(
    string SessionId,
    string Project,
    ClaudeState State,
    DateTime Since,
    string? Detail = null,
    string? Cwd = null,
    string? TranscriptPath = null,
    string? Title = null,
    string? Repo = null,
    string? Branch = null);

public sealed record ClaudeSummary(ClaudeState State, bool Flash, IReadOnlyList<ClaudeSessionView> Sessions)
{
    public static readonly ClaudeSummary Empty = new(ClaudeState.Idle, false, []);
}

/// <summary>
/// Turns the latest event of each session into a state, and combines all sessions into one tray state.
/// No I/O, so it can be tested.
/// </summary>
public sealed class ClaudeStatusTracker
{
    /// <summary>"Working" with no event for this long: the session probably crashed or was closed.</summary>
    public static readonly TimeSpan WorkingTimeout = TimeSpan.FromMinutes(20);

    /// <summary>"Done" and "needs you" fade to idle after this long, even if not clicked.</summary>
    public static readonly TimeSpan AttentionTimeout = TimeSpan.FromHours(8);

    /// <summary>Tools that wait for your answer. Hooked with PreToolUse.</summary>
    private static readonly HashSet<string> QuestionTools = new(StringComparer.Ordinal) { "AskUserQuestion", "ExitPlanMode" };

    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    private sealed class Session
    {
        public required string Project;
        public string? Cwd;
        public string? TranscriptPath;
        public string? Detail;
        public ClaudeState State;
        public DateTime EventTime;
        public bool Acknowledged;
    }

    /// <summary>
    /// What an event means. Null = the event says nothing new (keep the last state).
    /// SessionEnd is handled by the caller (the session is removed).
    /// </summary>
    public static ClaudeState? Map(ClaudeEvent e) => e.Event switch
    {
        "UserPromptSubmit" or "PostToolUse" => ClaudeState.Working,
        "SessionStart" => ClaudeState.Idle,
        "PreToolUse" when e.Tool != null && QuestionTools.Contains(e.Tool) => ClaudeState.NeedsYou,
        "PreToolUse" => ClaudeState.Working,
        "Notification" when e.NotificationType is "idle_prompt" or "auth_success" => null,
        "Notification" => ClaudeState.NeedsYou,
        "Stop" => ClaudeState.Done,
        _ => null,
    };

    /// <summary>
    /// Replaces the known sessions with the given latest events (one per session).
    /// Returns true if anything changed.
    /// </summary>
    public bool Sync(IEnumerable<ClaudeEvent> latest)
    {
        var changed = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var e in latest)
        {
            if (e.Event == "SessionEnd")
                continue;
            seen.Add(e.SessionId);

            if (_sessions.TryGetValue(e.SessionId, out var s) && s.EventTime == e.Time)
                continue;

            var state = Map(e);
            if (s == null)
            {
                _sessions[e.SessionId] = new Session
                {
                    Project = ProjectName(e.Cwd),
                    Cwd = e.Cwd,
                    TranscriptPath = e.TranscriptPath,
                    Detail = state == null ? null : Detail(e),
                    State = state ?? ClaudeState.Idle,
                    EventTime = e.Time,
                };
            }
            else
            {
                if (state != null && state != s.State)
                {
                    s.State = state.Value;
                    s.Acknowledged = false;
                }
                else if (state == ClaudeState.NeedsYou)
                {
                    s.Acknowledged = false; // a new question re-arms the flashing
                }
                if (state != null)
                    s.Detail = Detail(e);
                s.EventTime = e.Time;
                if (e.Cwd != null)
                {
                    s.Project = ProjectName(e.Cwd);
                    s.Cwd = e.Cwd;
                }
                if (e.TranscriptPath != null)
                    s.TranscriptPath = e.TranscriptPath;
            }
            changed = true;
        }

        foreach (var id in _sessions.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            _sessions.Remove(id);
            changed = true;
        }
        return changed;
    }

    /// <summary>Stops the flashing and clears "done" until the next event.</summary>
    public bool Acknowledge()
    {
        var changed = false;
        foreach (var s in _sessions.Values.Where(s => (s.State is ClaudeState.Done or ClaudeState.NeedsYou) && !s.Acknowledged))
        {
            s.Acknowledged = true;
            changed = true;
        }
        return changed;
    }

    public ClaudeSummary Summarize(DateTime now)
    {
        var views = _sessions
            .Select(kv =>
            {
                var state = Effective(kv.Value, now);
                var detail = state is ClaudeState.Working or ClaudeState.NeedsYou ? kv.Value.Detail : null;
                return new ClaudeSessionView(
                    kv.Key, kv.Value.Project, state, kv.Value.EventTime, detail, kv.Value.Cwd, kv.Value.TranscriptPath);
            })
            .OrderByDescending(v => v.State)
            .ThenBy(v => v.Project, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var top = views.Count == 0 ? ClaudeState.Idle : views.Max(v => v.State);
        var flash = _sessions.Values.Any(s => Effective(s, now) == ClaudeState.NeedsYou && !s.Acknowledged);
        return new ClaudeSummary(top, flash, views);
    }

    /// <summary>Short text for the event: the tool while working, or why Claude waits for you.</summary>
    public static string? Detail(ClaudeEvent e) => e.Event switch
    {
        "PreToolUse" when e.Tool == "AskUserQuestion" => "Question",
        "PreToolUse" when e.Tool == "ExitPlanMode" => "Plan approval",
        "PreToolUse" or "PostToolUse" => e.Tool,
        "Notification" when e.NotificationType == "permission_prompt" => "Permission",
        "Notification" => "Waiting for you",
        _ => null,
    };

    private static ClaudeState Effective(Session s, DateTime now)
    {
        var age = now - s.EventTime;
        return s.State switch
        {
            ClaudeState.Working when age > WorkingTimeout => ClaudeState.Idle,
            ClaudeState.Done when s.Acknowledged || age > AttentionTimeout => ClaudeState.Idle,
            ClaudeState.NeedsYou when age > AttentionTimeout => ClaudeState.Idle,
            _ => s.State,
        };
    }

    private static string ProjectName(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd))
            return "Claude";
        var name = Path.GetFileName(cwd.TrimEnd('\\', '/'));
        return string.IsNullOrEmpty(name) ? cwd : name;
    }
}
