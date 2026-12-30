using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommandCenter.Settings;

namespace CommandCenter.Features.AgentQueue;

/// <summary>Order is the order in the window: what needs you comes first.</summary>
public enum AgentState { NeedsYou, Failed, Working, Queued, Stopped, Finished }

/// <summary>An open GitHub issue.</summary>
public sealed record QueueIssue(int Number, string Title, IReadOnlyList<string> Labels, DateTime CreatedAt, string? Body = null)
{
    public bool Has(string label) => Labels.Contains(label, StringComparer.OrdinalIgnoreCase);
}

/// <summary>A background session that works on an issue, from <c>claude agents --json --all</c>.</summary>
public sealed record AgentSession(string Id, int Issue, string? State, string? Status, string? WaitingFor, DateTime StartedAt);

/// <summary>What was read for one project. CanStart is false when no new agent may start there.</summary>
public sealed record ProjectWork(
    string Repo, IReadOnlyList<AgentSession> Sessions, IReadOnlyList<QueueIssue> OpenIssues, string ReadyLabel, bool CanStart = true, bool UsesMerge = false);

/// <summary>One row in the window. SessionId is null while the issue waits in the queue. An issue number is only unique with its Repo.</summary>
/// <param name="NoMerge">Why auto-merge can never take this issue as it is written now, or null.</param>
public sealed record AgentItem(string Repo, int Issue, string? Title, AgentState State, string Detail, string? SessionId, DateTime? StartedAt,
    string? NoMerge = null);

/// <summary>Rules of the agent queue. No I/O, so it can be tested.</summary>
public static partial class AgentQueuePlanner
{
    public const string InProgressLabel = "in progress";
    public const string InputNeededLabel = "input needed";

    /// <summary>Detail of an agent that ended its turn with a question to you.</summary>
    public const string WaitsForAnswer = "question or approval";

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

    /// <summary>Reads <c>gh issue list --json number,title,labels,createdAt,body</c>.</summary>
    public static IReadOnlyList<QueueIssue> ParseIssues(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .Select(e => new QueueIssue(
                e.GetProperty("number").GetInt32(),
                Text(e, "title") ?? "",
                e.GetProperty("labels").EnumerateArray().Select(l => Text(l, "name") ?? "").ToList(),
                e.GetProperty("createdAt").GetDateTime().ToUniversalTime(),
                Text(e, "body")))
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
                return (AgentState.NeedsYou, WaitsForAnswer);
            case "done" when openIssue.Has(InProgressLabel):
                return (AgentState.NeedsYou, "ended its turn, issue still in progress");
            case "done":
                return (AgentState.Finished, "finished, issue still open");
            default:
                // A state this app does not know: count it as work, so the queue never starts too many.
                return (AgentState.Working, session.State ?? "unknown state");
        }
    }

    /// <summary>Issues with the ready label that no agent has taken.</summary>
    private static IEnumerable<QueueIssue> Ready(ProjectWork project) =>
        project.OpenIssues.Where(i => i.Has(project.ReadyLabel) && !i.Has(InProgressLabel) && !i.Has(InputNeededLabel));

    /// <summary>
    /// Rows for the window: all sessions (only the newest ended ones), then one queue for all projects in start order:
    /// priority P1, P2, P3, none; then the oldest issue. Issues of projects that cannot start come last.
    /// </summary>
    public static IReadOnlyList<AgentItem> BuildItems(IReadOnlyList<ProjectWork> projects)
    {
        var items = projects.SelectMany(p =>
        {
            var byNumber = p.OpenIssues.ToDictionary(i => i.Number);
            return p.Sessions.Select(s =>
            {
                var issue = byNumber.GetValueOrDefault(s.Issue);
                var (state, detail) = Describe(s, issue);
                return new AgentItem(p.Repo, s.Issue, issue?.Title, state, detail, s.Id, s.StartedAt, NoMerge(p, issue));
            });
        }).ToList();

        // An ended session does not keep its issue out of the queue: the label was set again.
        var active = items.Where(i => IsOpen(i.State)).Select(i => (i.Repo, i.Issue)).ToHashSet();
        var queued = projects
            .SelectMany(p => Ready(p).Select(issue => (Project: p, Issue: issue)))
            .Where(q => !active.Contains((q.Project.Repo, q.Issue.Number)))
            .OrderByDescending(q => q.Project.CanStart)
            .ThenBy(q => Priority(q.Issue))
            .ThenBy(q => q.Issue.CreatedAt)
            .ThenBy(q => q.Issue.Number)
            .ToList();
        var queuedKeys = queued.Select(q => (q.Project.Repo, q.Issue.Number)).ToHashSet();

        var ended = items
            .Where(i => i.State is AgentState.Finished or AgentState.Stopped && !queuedKeys.Contains((i.Repo, i.Issue)))
            .OrderByDescending(i => i.StartedAt)
            .Take(MaxEndedShown);

        return items.Where(i => i.State is AgentState.NeedsYou or AgentState.Failed or AgentState.Working)
            .Where(i => !queuedKeys.Contains((i.Repo, i.Issue)))
            .OrderBy(i => i.State).ThenBy(i => i.StartedAt)
            .Concat(queued.Select((q, n) => new AgentItem(q.Project.Repo, q.Issue.Number, q.Issue.Title, AgentState.Queued,
                q.Project.CanStart ? $"in the queue, {n + 1}." : "waits, its project does not start agents now", null, null,
                NoMerge(q.Project, q.Issue))))
            .Concat(ended)
            .ToList();
    }

    /// <summary>
    /// The issue to start now, or null. Two limits for all projects together: how many agents work at the same time,
    /// and how many are open in total (working or waiting for you), so questions do not pile up.
    /// </summary>
    public static AgentItem? Next(IReadOnlyList<AgentItem> items, int maxWorking, int maxOpen, Func<string, bool> canStart)
    {
        if (items.Count(i => i.State == AgentState.Working) >= maxWorking || items.Count(i => IsOpen(i.State)) >= maxOpen)
            return null;
        return items.FirstOrDefault(i => i.State == AgentState.Queued && canStart(i.Repo));
    }

    /// <summary>
    /// What is wrong with a project's settings, or null. Folders must not overlap: Claude lists sessions by folder,
    /// so the agents of the inner project would also count for the outer one.
    /// </summary>
    public static string? SettingsError(AgentProjectSettings project, IEnumerable<AgentProjectSettings> before)
    {
        if (string.IsNullOrWhiteSpace(project.Repo) || string.IsNullOrWhiteSpace(project.Folder))
            return "set repo and folder in agentQueue.projects";
        foreach (var other in before)
        {
            if (string.Equals(other.Repo, project.Repo, StringComparison.OrdinalIgnoreCase))
                return "the repo is in agentQueue.projects twice";
            if (Inside(project.Folder, other.Folder) || Inside(other.Folder, project.Folder))
                return $"its folder overlaps the folder of {other.Name}";
        }
        return null;
    }

    private static bool Inside(string folder, string parent) =>
        !string.IsNullOrWhiteSpace(parent) && Slashed(folder).StartsWith(Slashed(parent), StringComparison.OrdinalIgnoreCase);

    private static string Slashed(string folder) => folder.Trim().Replace('/', '\\').TrimEnd('\\') + '\\';

    /// <summary>The same check as when you allow the merge, on the text of the last read.</summary>
    private static string? NoMerge(ProjectWork project, QueueIssue? issue)
    {
        if (!project.UsesMerge || issue?.Body is not { } body)
            return null;
        var reasons = AutoMergeRules.CheckIssue(new IssueText(issue.Number, issue.Title, body, true, issue.Labels));
        return reasons.Count == 0 ? null : string.Join("; ", reasons);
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
