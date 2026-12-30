using System.IO;
using CommandCenter.Core;
using CommandCenter.Features.AgentQueue;
using CommandCenter.Settings;
using CommandCenter.ViewModels;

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

    [Theory]
    [InlineData("Size: M\nFiles: src/a.ts\n- [ ] Works", true, false, "size M", false)]
    [InlineData("Size: S\nFiles: src/a.ts\n- [ ] Works", true, false, null, true)]
    [InlineData("Size: M\nFiles: src/a.ts\n- [ ] Works", false, false, null, true)] // the project has no gate file
    [InlineData("Size: M\nFiles: src/a.ts\n- [ ] Works", true, true, "allowed", true)] // allowed before the text changed: can be taken back
    public void A_row_says_upfront_that_auto_merge_is_not_possible(string body, bool usesMerge, bool allowed, string? text, bool button)
    {
        var issues = new[] { Issue(1, "ready") with { Body = body }, Issue(2, "in progress") with { Body = body } };
        var items = AgentQueuePlanner.BuildItems([new ProjectWork("me/app", [Session(2, "working")], issues, "ready", UsesMerge: usesMerge)]);

        Assert.Equal([AgentState.Working, AgentState.Queued], items.Select(i => i.State));
        var none = new RelayCommand(() => { });
        foreach (var row in items.Select(i => new AgentRow(i, none, none, allowed ? "auto-merge: allowed" : null, none, allowed)))
        {
            Assert.Equal(button, row.CanToggleMerge);
            if (text == null)
                Assert.Null(row.Merge);
            else
                Assert.Contains(text, row.Merge);
        }
    }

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
        var items = AgentQueuePlanner.BuildItems([Work("me/app", [],
            [
                Issue(1, "agent ready"),
                Issue(9, "agent ready", "priority: P2"),
                Issue(5, "agent ready", "priority: P2"),
                Issue(20, "agent ready", "priority: P1"),
                Issue(2, "bug"),
                Issue(3, "agent ready", "in progress"),
                Issue(4, "agent ready", "input needed"),
            ])]);

        Assert.Equal([20, 5, 9, 1], items.Select(i => i.Issue));
    }

    [Fact]
    public void Limits_working_and_open_agents()
    {
        QueueIssue[] issues = [Issue(1, "in progress"), Issue(2, "input needed"), Issue(3, "agent ready")];
        var items = AgentQueuePlanner.BuildItems([Work("me/app", [Session(1, "working"), Session(2, "done")], issues)]);

        Assert.Equal([AgentState.NeedsYou, AgentState.Working, AgentState.Queued], items.Select(i => i.State));
        Assert.Null(AgentQueuePlanner.Next(items, maxWorking: 1, maxOpen: 9, _ => true));
        Assert.Null(AgentQueuePlanner.Next(items, maxWorking: 9, maxOpen: 2, _ => true));
        Assert.Equal(3, AgentQueuePlanner.Next(items, maxWorking: 2, maxOpen: 3, _ => true)!.Issue);
    }

    [Fact]
    public void An_issue_marked_ready_again_is_queued_only_after_its_session_ended()
    {
        QueueIssue[] issues = [Issue(1, "agent ready"), Issue(2, "agent ready")];
        var items = AgentQueuePlanner.BuildItems([Work("me/app", [Session(1, "stopped"), Session(2, "working")], issues)]);

        Assert.Equal(1, Assert.Single(items, i => i.State == AgentState.Queued).Issue);
        Assert.Equal(2, items.Select(i => i.Issue).Distinct().Count());
    }

    [Fact]
    public void Same_issue_number_in_two_projects_is_two_items()
    {
        var items = AgentQueuePlanner.BuildItems([
            Work("me/one", [Session(7, "working")], [Issue(7, "in progress")]),
            Work("me/two", [], [Issue(7, "agent ready")]),
        ]);

        Assert.Equal([("me/one", AgentState.Working), ("me/two", AgentState.Queued)], items.Select(i => (i.Repo, i.State)));
    }

    [Fact]
    public void One_queue_and_one_limit_for_all_projects()
    {
        var items = AgentQueuePlanner.BuildItems([
            Work("me/one", [Session(1, "working")], [Issue(1, "in progress"), Issue(5, "agent ready")]),
            Work("me/two", [], [Issue(4, "agent ready"), Issue(9, "agent ready", "priority: P1")]),
            Work("me/off", [], [Issue(2, "agent ready", "priority: P1")], canStart: false),
        ]);

        Assert.Equal([("me/two", 9), ("me/two", 4), ("me/one", 5), ("me/off", 2)],
            items.Where(i => i.State == AgentState.Queued).Select(i => (i.Repo, i.Issue)));
        Assert.Null(AgentQueuePlanner.Next(items, maxWorking: 1, maxOpen: 9, _ => true));
        Assert.Equal(9, AgentQueuePlanner.Next(items, maxWorking: 2, maxOpen: 9, _ => true)!.Issue);
        Assert.Equal(5, AgentQueuePlanner.Next(items, maxWorking: 2, maxOpen: 9, repo => repo == "me/one")!.Issue);
    }

    [Theory]
    [InlineData("me/two", @"D:\p\two", null)]
    [InlineData("me/two", @"D:\p\one-more", null)]
    [InlineData("", @"D:\p\two", "set repo and folder")]
    [InlineData("ME/One", @"D:\p\two", "twice")]
    [InlineData("me/two", "d:/p/one/", "overlaps")]
    [InlineData("me/two", @"D:\p\one\inner", "overlaps")]
    [InlineData("me/two", @"D:\p", "overlaps")]
    public void Checks_project_settings(string repo, string folder, string? expected)
    {
        var error = AgentQueuePlanner.SettingsError(Project(repo, folder), [Project("me/one", @"D:\p\one")]);
        if (expected == null)
            Assert.Null(error);
        else
            Assert.Contains(expected, error);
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
        var fake = new FakeCommands { Issues = { ["me/app"] = IssuesJson("agent ready", 10, 11) } };
        var service = Service(fake, new AgentQueueSettings { Enabled = true, MaxWorking = 1, MaxOpen = 3 });

        await service.TickAsync(Now);
        fake.Issues["me/app"] = IssuesJson("agent ready", 11);
        await service.TickAsync(Now.AddSeconds(10));

        Assert.Equal(["label app 10 +in progress -agent ready", "start app 10"], fake.Calls);
        Assert.Equal(AgentState.Working, service.Items.Single(i => i.Issue == 10).State);
    }

    [Fact]
    public async Task A_started_agent_of_one_project_uses_the_limit_of_all()
    {
        var fake = new FakeCommands { Issues = { ["me/app"] = IssuesJson("agent ready", 10), ["me/web"] = IssuesJson("agent ready", 11) } };
        var service = Service(fake, new AgentQueueSettings { Enabled = true, MaxWorking = 1, MaxOpen = 3 }, "me/app", "me/web");

        await service.TickAsync(Now);
        fake.Issues["me/app"] = "[]";
        await service.TickAsync(Now.AddSeconds(10));

        Assert.Equal(["label app 10 +in progress -agent ready", "start app 10"], fake.Calls);
    }

    [Fact]
    public async Task A_failed_start_puts_the_label_back_and_switches_off_only_that_project()
    {
        var settings = new AgentQueueSettings { Enabled = true };
        var fake = new FakeCommands
        {
            Issues = { ["me/app"] = IssuesJson("agent ready", 10), ["me/web"] = IssuesJson("agent ready", 11) },
            StartErrors = { ["me/app"] = new InvalidOperationException("claude exit 1: not signed in") },
        };
        var service = Service(fake, settings, "me/app", "me/web");
        await service.TickAsync(Now);

        Assert.True(settings.Enabled);
        Assert.Equal([false, true], settings.Projects.Select(p => p.Enabled));
        Assert.Equal("label app 10 +agent ready -in progress", fake.Calls.Last());

        await service.TickAsync(Now.AddSeconds(10));
        Assert.Equal("start web 11", fake.Calls.Last());
    }

    [Fact]
    public async Task An_unclear_start_switches_the_project_off_and_leaves_the_labels()
    {
        var settings = new AgentQueueSettings { Enabled = true };
        var fake = new FakeCommands { StartErrors = { ["me/app"] = new TimeoutException("claude took longer than 45 s") } };
        await Service(fake, settings).TickAsync(Now);

        Assert.False(settings.Projects[0].Enabled);
        Assert.Equal(["label app 10 +in progress -agent ready", "start app 10"], fake.Calls);
    }

    [Fact]
    public async Task A_started_agent_that_never_shows_up_switches_the_project_off()
    {
        var settings = new AgentQueueSettings { Enabled = true };
        var fake = new FakeCommands();
        var service = Service(fake, settings);
        await service.TickAsync(Now);
        fake.Issues["me/app"] = "[]";
        await service.TickAsync(Now.AddMinutes(3));

        Assert.False(settings.Projects[0].Enabled);
    }

    [Fact]
    public async Task A_project_that_cannot_be_read_starts_nothing_and_the_others_go_on()
    {
        var fake = new FakeCommands
        {
            Issues = { ["me/app"] = IssuesJson("agent ready", 10), ["me/web"] = IssuesJson("agent ready", 11) },
            SessionErrors = { ["me/app"] = new InvalidOperationException("claude exit 1") },
        };
        var service = Service(fake, new AgentQueueSettings { Enabled = true }, "me/app", "me/web");
        await service.TickAsync(Now);

        Assert.Equal(["label web 11 +in progress -agent ready", "start web 11"], fake.Calls);
        Assert.Equal("app: claude exit 1", service.Error);
    }

    [Fact]
    public async Task Agents_of_a_project_that_cannot_be_read_any_more_still_count()
    {
        var fake = new FakeCommands
        {
            Issues = { ["me/app"] = IssuesJson("in progress", 10), ["me/web"] = "[]" },
            Sessions = { ["me/app"] = """[{ "id": "a", "kind": "background", "name": "issue-10", "state": "working" }]""" },
        };
        var service = Service(fake, new AgentQueueSettings { Enabled = true, MaxWorking = 1 }, "me/app", "me/web");
        await service.TickAsync(Now);
        fake.SessionErrors["me/app"] = new InvalidOperationException("claude exit 1");
        fake.Issues["me/web"] = IssuesJson("agent ready", 11);
        await service.TickAsync(Now.AddMinutes(2));

        Assert.Empty(fake.Calls);
        Assert.Equal(2, service.Items.Count);
    }

    [Fact]
    public async Task Without_a_project_it_says_what_to_set()
    {
        var fake = new FakeCommands();
        var service = Service(fake, new AgentQueueSettings { Enabled = true }, []);
        await service.TickAsync(Now);

        Assert.Contains("agentQueue.projects", service.Error);
        Assert.Empty(fake.Calls);
    }

    [Theory]
    [InlineData("/worktree #{issue}", "/worktree #12")]
    [InlineData("/issue-agent:work #{issue}", "/issue-agent:work #12")]
    public void Start_prompt_gets_the_issue_number(string template, string expected) =>
        Assert.Equal(expected, AgentQueuePlanner.StartPrompt(template, 12));

    private static ProjectWork Work(string repo, AgentSession[] sessions, QueueIssue[] issues, bool canStart = true) =>
        new(repo, sessions, issues, "agent ready", canStart);

    private static AgentProjectSettings Project(string repo, string folder) => new() { Repo = repo, Folder = folder };

    private AgentQueueService Service(FakeCommands fake, AgentQueueSettings settings) => Service(fake, settings, "me/app");

    private AgentQueueService Service(FakeCommands fake, AgentQueueSettings settings, params string[] repos)
    {
        settings.Projects = repos.Select(r => Project(r, r.Replace('/', '-'))).ToList();
        return new(new ActivityLog(Path.Combine(_dir, "app.log")), () => settings, fake,
            (repo, _) => settings.Projects.Single(p => p.Repo == repo).Enabled = false);
    }

    private static string IssuesJson(string label, params int[] numbers) =>
        "[" + string.Join(",", numbers.Select(n =>
            $$"""{"number":{{n}},"title":"Issue {{n}}","labels":[{"name":"{{label}}"}],"createdAt":"2026-12-01T00:00:{{n:00}}Z"}""")) + "]";

    private sealed class FakeCommands : IAgentCommands
    {
        public List<string> Calls { get; } = [];
        public Dictionary<string, string> Issues { get; } = new() { ["me/app"] = IssuesJson("agent ready", 10) };
        public Dictionary<string, string> Sessions { get; } = [];
        public Dictionary<string, Exception> StartErrors { get; } = [];
        public Dictionary<string, Exception> SessionErrors { get; } = [];

        public Task<string> ListSessionsAsync(AgentProjectSettings project, CancellationToken ct) =>
            SessionErrors.TryGetValue(project.Repo, out var error)
                ? Task.FromException<string>(error)
                : Task.FromResult(Sessions.GetValueOrDefault(project.Repo, "[]"));

        public Task<string> ListIssuesAsync(AgentProjectSettings project, CancellationToken ct) => Task.FromResult(Issues[project.Repo]);

        public Task SetLabelsAsync(AgentProjectSettings project, int issue, string add, string remove, CancellationToken ct)
        {
            Calls.Add($"label {project.Name} {issue} +{add} -{remove}");
            return Task.CompletedTask;
        }

        public Task StartAsync(AgentProjectSettings project, int issue, CancellationToken ct)
        {
            Calls.Add($"start {project.Name} {issue}");
            return StartErrors.TryGetValue(project.Repo, out var error) ? Task.FromException(error) : Task.CompletedTask;
        }

        public void Attach(AgentProjectSettings project, string sessionId) { }
        public void OpenIssue(AgentProjectSettings project, int issue) { }
    }
}
