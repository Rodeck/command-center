using System.IO;
using CommandCenter.Core;
using CommandCenter.Features.AgentQueue;
using CommandCenter.Settings;

namespace CommandCenter.Tests;

public class AgentQueueTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 27, 18, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cc-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static QueueIssue Issue(int number, params string[] labels) =>
        new(number, $"Issue {number}", labels, Now.AddDays(-1000 + number));

    private static AgentSession Session(int issue, string state, string? status = null, string? waitingFor = null) =>
        new($"id{issue}", issue, state, status, waitingFor, Now.AddMinutes(-issue));

    [Fact]
    public void Reads_only_background_sessions_of_issues_newest_first()
    {
        var sessions = AgentQueuePlanner.ParseSessions("""
            [
              { "cwd": "D:\\p", "kind": "interactive", "startedAt": 1, "name": "issue-7", "status": "busy" },
              { "id": "a1", "cwd": "D:\\p", "kind": "background", "startedAt": 1000, "name": "issue-301", "status": "idle", "state": "done" },
              { "id": "a2", "cwd": "D:\\p", "kind": "background", "startedAt": 2000, "name": "issue-301", "status": "busy", "state": "working" },
              { "id": "b1", "cwd": "D:\\p\\.claude\\worktrees\\issue-12-fleet-fix", "kind": "background", "startedAt": 5, "state": "blocked", "waitingFor": "permission prompt" },
              { "id": "c1", "cwd": "D:\\p", "kind": "background", "startedAt": 5, "name": "Clean up", "state": "working" }
            ]
            """);

        Assert.Equal([12, 301], sessions.Select(s => s.Issue).Order());
        Assert.Equal("a2", sessions.Single(s => s.Issue == 301).Id);
        Assert.Equal("permission prompt", sessions.Single(s => s.Issue == 12).WaitingFor);
    }

    [Theory]
    [InlineData("working", "busy", "in progress", AgentState.Working)]
    [InlineData("working", "waiting", "in progress", AgentState.NeedsYou)]
    [InlineData("blocked", null, "in progress", AgentState.NeedsYou)]
    [InlineData("done", "idle", "input needed", AgentState.NeedsYou)]
    [InlineData("done", "idle", "in progress", AgentState.NeedsYou)]
    [InlineData("done", "idle", "bug", AgentState.Finished)]
    [InlineData("failed", null, "in progress", AgentState.Failed)]
    [InlineData("stopped", null, "in progress", AgentState.Stopped)]
    [InlineData("something new", null, "in progress", AgentState.Working)]
    public void Combines_session_state_with_issue_labels(string state, string? status, string label, AgentState expected) =>
        Assert.Equal(expected, AgentQueuePlanner.Describe(Session(1, state, status), Issue(1, label)).State);

    [Fact]
    public void Done_with_a_closed_issue_is_finished() =>
        Assert.Equal(AgentState.Finished, AgentQueuePlanner.Describe(Session(1, "done"), null).State);

    [Fact]
    public void Queue_order_is_priority_then_age()
    {
        var ready = AgentQueuePlanner.Ready(
            [
                Issue(1, "agent ready"),
                Issue(9, "agent ready", "priority: P2"),
                Issue(5, "agent ready", "priority: P2"),
                Issue(20, "agent ready", "priority: P1"),
                Issue(2, "bug"),
                Issue(3, "agent ready", "in progress"),
                Issue(4, "agent ready", "input needed"),
            ], "agent ready");

        Assert.Equal([20, 5, 9, 1], ready.Select(i => i.Number));
    }

    [Fact]
    public void Limits_working_and_open_agents()
    {
        QueueIssue[] issues = [Issue(1, "in progress"), Issue(2, "input needed"), Issue(3, "agent ready")];
        var items = AgentQueuePlanner.BuildItems([Session(1, "working"), Session(2, "done")], issues, "agent ready");

        Assert.Equal([AgentState.NeedsYou, AgentState.Working, AgentState.Queued], items.Select(i => i.State));
        Assert.Null(AgentQueuePlanner.Next(items, maxWorking: 1, maxOpen: 9));
        Assert.Null(AgentQueuePlanner.Next(items, maxWorking: 9, maxOpen: 2));
        Assert.Equal(3, AgentQueuePlanner.Next(items, maxWorking: 2, maxOpen: 3)!.Issue);
    }

    [Fact]
    public void An_issue_marked_ready_again_is_queued_only_after_its_session_ended()
    {
        QueueIssue[] issues = [Issue(1, "agent ready"), Issue(2, "agent ready")];
        var items = AgentQueuePlanner.BuildItems([Session(1, "stopped"), Session(2, "working")], issues, "agent ready");

        Assert.Equal(1, Assert.Single(items, i => i.State == AgentState.Queued).Issue);
        Assert.Equal(2, items.Select(i => i.Issue).Distinct().Count());
    }

    [Fact]
    public async Task Switched_off_it_reads_but_never_starts()
    {
        var fake = new FakeCommands();
        var service = Service(fake, new AgentQueueSettings { MaxWorking = 5, MaxOpen = 5 });

        Assert.False(new AgentQueueSettings().Enabled);
        await service.TickAsync(Now);

        Assert.Equal(AgentState.Queued, Assert.Single(service.Items).State);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Takes_the_issue_before_starting_and_counts_it_until_it_is_listed()
    {
        var fake = new FakeCommands { Issues = IssuesJson("agent ready", 10, 11) };
        var service = Service(fake, new AgentQueueSettings { Enabled = true, MaxWorking = 1, MaxOpen = 3 });

        await service.TickAsync(Now);
        fake.Issues = IssuesJson("agent ready", 11);
        await service.TickAsync(Now.AddSeconds(10));

        Assert.Equal(["label 10 +in progress -agent ready", "start 10"], fake.Calls);
        Assert.Equal(AgentState.Working, service.Items.Single(i => i.Issue == 10).State);
    }

    [Fact]
    public async Task A_failed_start_puts_the_label_back_and_switches_off()
    {
        var settings = new AgentQueueSettings { Enabled = true };
        var fake = new FakeCommands { StartError = new InvalidOperationException("claude exit 1: not signed in") };
        await Service(fake, settings).TickAsync(Now);

        Assert.False(settings.Enabled);
        Assert.Equal("label 10 +agent ready -in progress", fake.Calls.Last());
    }

    [Fact]
    public async Task An_unclear_start_switches_off_and_leaves_the_labels()
    {
        var settings = new AgentQueueSettings { Enabled = true };
        var fake = new FakeCommands { StartError = new TimeoutException("claude took longer than 45 s") };
        await Service(fake, settings).TickAsync(Now);

        Assert.False(settings.Enabled);
        Assert.Equal(["label 10 +in progress -agent ready", "start 10"], fake.Calls);
    }

    [Fact]
    public async Task A_started_agent_that_never_shows_up_switches_the_queue_off()
    {
        var settings = new AgentQueueSettings { Enabled = true };
        var fake = new FakeCommands();
        var service = Service(fake, settings);
        await service.TickAsync(Now);
        fake.Issues = "[]";
        await service.TickAsync(Now.AddMinutes(3));

        Assert.False(settings.Enabled);
    }

    [Fact]
    public async Task Starts_nothing_when_the_session_list_cannot_be_read()
    {
        var fake = new FakeCommands { SessionsError = new InvalidOperationException("claude exit 1") };
        var service = Service(fake, new AgentQueueSettings { Enabled = true });
        await service.TickAsync(Now);

        Assert.Empty(fake.Calls);
        Assert.NotNull(service.Error);
    }

    [Fact]
    public async Task Without_a_repo_it_says_what_to_set_and_reads_nothing()
    {
        var fake = new FakeCommands { SessionsError = new InvalidOperationException("must not be called") };
        var settings = new AgentQueueSettings { Enabled = true };
        var service = new AgentQueueService(new ActivityLog(Path.Combine(_dir, "app.log")), () => settings, fake, _ => { });
        await service.TickAsync(Now);

        Assert.Contains("agentQueue.repo", service.Error);
        Assert.Empty(fake.Calls);
    }

    [Theory]
    [InlineData("/worktree #{issue}", "/worktree #12")]
    [InlineData("/issue-agent:work #{issue}", "/issue-agent:work #12")]
    public void Start_prompt_gets_the_issue_number(string template, string expected) =>
        Assert.Equal(expected, AgentQueuePlanner.StartPrompt(template, 12));

    private AgentQueueService Service(FakeCommands fake, AgentQueueSettings settings)
    {
        settings.Repo = "me/app";
        settings.Folder = "app";
        return new(new ActivityLog(Path.Combine(_dir, "app.log")), () => settings, fake, _ => settings.Enabled = false);
    }

    private static string IssuesJson(string label, params int[] numbers) =>
        "[" + string.Join(",", numbers.Select(n =>
            $$"""{"number":{{n}},"title":"Issue {{n}}","labels":[{"name":"{{label}}"}],"createdAt":"2026-12-01T00:00:{{n:00}}Z"}""")) + "]";

    private sealed class FakeCommands : IAgentCommands
    {
        public List<string> Calls { get; } = [];
        public string Issues { get; set; } = IssuesJson("agent ready", 10);
        public Exception? StartError { get; init; }
        public Exception? SessionsError { get; init; }

        public Task<string> ListSessionsAsync(AgentQueueSettings settings, CancellationToken ct) =>
            SessionsError == null ? Task.FromResult("[]") : Task.FromException<string>(SessionsError);

        public Task<string> ListIssuesAsync(AgentQueueSettings settings, CancellationToken ct) => Task.FromResult(Issues);

        public Task SetLabelsAsync(AgentQueueSettings settings, int issue, string add, string remove, CancellationToken ct)
        {
            Calls.Add($"label {issue} +{add} -{remove}");
            return Task.CompletedTask;
        }

        public Task StartAsync(AgentQueueSettings settings, int issue, CancellationToken ct)
        {
            Calls.Add($"start {issue}");
            return StartError == null ? Task.CompletedTask : Task.FromException(StartError);
        }

        public void Attach(AgentQueueSettings settings, string sessionId) { }
        public void OpenIssue(AgentQueueSettings settings, int issue) { }
    }
}
