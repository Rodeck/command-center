using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CommandCenter.Features.AgentQueue;

/// <summary>Order is the order in the window: what needs you comes first.</summary>
public enum AgentState { NeedsYou, Failed, Working, Queued, Stopped, Finished }

/// <summary>An open GitHub issue.</summary>
public sealed record QueueIssue(int Number, string Title, IReadOnlyList<string> Labels, DateTime CreatedAt)
{
    public bool Has(string label) => Labels.Contains(label, StringComparer.OrdinalIgnoreCase);
}

/// <summary>A background session that works on an issue, from <c>claude agents --json --all</c>.</summary>
public sealed record AgentSession(string Id, int Issue, string? State, string? Status, string? WaitingFor, DateTime StartedAt);

/// <summary>One row in the window. SessionId is null while the issue waits in the queue.</summary>
public sealed record AgentItem(int Issue, string? Title, AgentState State, string Detail, string? SessionId, DateTime? StartedAt);

/// <summary>Rules of the agent queue. No I/O, so it can be tested.</summary>
public static partial class AgentQueuePlanner
{
    public const string InProgressLabel = "in progress";
    public const string InputNeededLabel = "input needed";

    private const int MaxEndedShown = 5;

    [GeneratedRegex(@"^issue-(\d{1,6})$", RegexOptions.IgnoreCase)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"[\\/]\.claude[\\/]worktrees[\\/]issue-(\d{1,6})(-|[\\/]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex WorktreePattern();

    public static string SessionName(int issue) => $"issue-{issue}";

    public static string StartPrompt(string template, int issue) =>
        template.Replace("{issue}", issue.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    /// <summary>
    /// Background sessions that belong to an issue, by session name (issue-12) or worktree folder
    /// (issue-12-short-title). The newest one per issue.
    /// </summary>
    public static IReadOnlyList<AgentSession> ParseSessions(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var sessions = new List<AgentSession>();
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (Text(e, "kind") != "background" || Text(e, "id") is not { Length: > 0 } id)
                continue;
            var match = NamePattern().Match(Text(e, "name") ?? "");
            if (!match.Success)
                match = WorktreePattern().Match(Text(e, "cwd") ?? "");
            if (!match.Success)
                continue;

            var started = e.TryGetProperty("startedAt", out var ms) && ms.TryGetInt64(out var value)
                ? DateTimeOffset.FromUnixTimeMilliseconds(value).UtcDateTime
                : DateTime.MinValue;
            sessions.Add(new AgentSession(
                id, int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                Text(e, "state"), Text(e, "status"), Text(e, "waitingFor"), started));
        }
        return sessions.GroupBy(s => s.Issue).Select(g => g.MaxBy(s => s.StartedAt)!).ToList();
    }

    /// <summary>Reads <c>gh issue list --json number,title,labels,createdAt</c>.</summary>
    public static IReadOnlyList<QueueIssue> ParseIssues(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .Select(e => new QueueIssue(
                e.GetProperty("number").GetInt32(),
                Text(e, "title") ?? "",
                e.GetProperty("labels").EnumerateArray().Select(l => Text(l, "name") ?? "").ToList(),
                e.GetProperty("createdAt").GetDateTime().ToUniversalTime()))
            .ToList();
    }

    /// <summary>
    /// What the session is doing. Claude reports "done" after every finished turn, also when the agent asked
    /// for your approval in plain text, so "done" is checked against the issue: still open with a work label = needs you.
    /// </summary>
    public static (AgentState State, string Detail) Describe(AgentSession session, QueueIssue? openIssue)
    {
        switch (session.State)
        {
            case "working" when session.Status == "waiting":
            case "blocked":
                return (AgentState.NeedsYou, session.WaitingFor ?? "waiting for you");
            case "working":
                return (AgentState.Working, "working");
            case "failed":
                return (AgentState.Failed, "ended with an error");
            case "stopped":
                return (AgentState.Stopped, "stopped");
            case "done" when openIssue == null:
                return (AgentState.Finished, "finished, issue closed");
            case "done" when openIssue.Has(InputNeededLabel):
                return (AgentState.NeedsYou, "question or approval");
            case "done" when openIssue.Has(InProgressLabel):
                return (AgentState.NeedsYou, "ended its turn, issue still in progress");
            case "done":
                return (AgentState.Finished, "finished, issue still open");
            default:
                // A state this app does not know: count it as work, so the queue never starts too many.
                return (AgentState.Working, session.State ?? "unknown state");
        }
    }

    /// <summary>Issues with the ready label, best first: priority P1, P2, P3, none; then the oldest.</summary>
    public static IReadOnlyList<QueueIssue> Ready(IEnumerable<QueueIssue> open, string readyLabel) =>
        open.Where(i => i.Has(readyLabel) && !i.Has(InProgressLabel) && !i.Has(InputNeededLabel))
            .OrderBy(Priority)
            .ThenBy(i => i.CreatedAt)
            .ThenBy(i => i.Number)
            .ToList();

    /// <summary>Rows for the window: all sessions (only the newest ended ones), then the queue in start order.</summary>
    public static IReadOnlyList<AgentItem> BuildItems(
        IReadOnlyList<AgentSession> sessions, IReadOnlyList<QueueIssue> open, string readyLabel)
    {
        var byNumber = open.ToDictionary(i => i.Number);
        var items = sessions
            .Select(s =>
            {
                var issue = byNumber.GetValueOrDefault(s.Issue);
                var (state, detail) = Describe(s, issue);
                return new AgentItem(s.Issue, issue?.Title, state, detail, s.Id, s.StartedAt);
            })
            .ToList();

        // An ended session does not keep its issue out of the queue: the label was set again.
        var active = items.Where(i => IsOpen(i.State)).Select(i => i.Issue).ToHashSet();
        var queued = Ready(open, readyLabel).Where(i => !active.Contains(i.Number)).ToList();
        var queuedNumbers = queued.Select(i => i.Number).ToHashSet();

        var ended = items
            .Where(i => i.State is AgentState.Finished or AgentState.Stopped && !queuedNumbers.Contains(i.Issue))
            .OrderByDescending(i => i.StartedAt)
            .Take(MaxEndedShown);

        return items.Where(i => i.State is AgentState.NeedsYou or AgentState.Failed or AgentState.Working)
            .Where(i => !queuedNumbers.Contains(i.Issue))
            .OrderBy(i => i.State).ThenBy(i => i.StartedAt)
            .Concat(queued.Select((q, n) => new AgentItem(q.Number, q.Title, AgentState.Queued, $"in the queue, {n + 1}.", null, null)))
            .Concat(ended)
            .ToList();
    }

    /// <summary>
    /// The issue to start now, or null. Two limits: how many agents work at the same time, and how many
    /// are open in total (working or waiting for you), so questions do not pile up.
    /// </summary>
    public static AgentItem? Next(IReadOnlyList<AgentItem> items, int maxWorking, int maxOpen)
    {
        if (items.Count(i => i.State == AgentState.Working) >= maxWorking || items.Count(i => IsOpen(i.State)) >= maxOpen)
            return null;
        return items.FirstOrDefault(i => i.State == AgentState.Queued);
    }

    private static bool IsOpen(AgentState state) => state is AgentState.Working or AgentState.NeedsYou;

    private static int Priority(QueueIssue issue)
    {
        for (var p = 1; p <= 3; p++)
        {
            if (issue.Has($"priority: P{p}"))
                return p;
        }
        return 4;
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
