using System.Diagnostics;
using System.IO;
using CommandCenter.Core;
using CommandCenter.Features.AgentQueue;
using CommandCenter.Settings;

namespace CommandCenter.Tests;

/// <summary>The whole merge with a real git repo, its "GitHub" (a bare repo) and an agent's worktree. GitHub's API and Claude are fake.</summary>
public abstract class AutoMergeServiceTests : IDisposable
{
    protected const string Repo = "me/app";
    protected const string Body = "Size: S\nFiles: src/\n- [ ] It says two\n";
    protected const string GateJson = """
        { "riskyPaths": ["secret/"], "alwaysAllowed": ["tests/"], "tests": ["tests/"],
          "checks": { "two": "findstr two src\\a.txt" }, "cleanup": ["echo x> cleaned.log"], "setup": ["echo x>> ..\\setup-runs"], "lockFiles": ["lock"] }
        """;

    private protected readonly string _dir = Path.Combine(Path.GetTempPath(), "cc-tests-" + Guid.NewGuid().ToString("N"));
    private protected readonly AgentQueueSettings _settings;
    private protected readonly FakeOutside _outside = new();
    private protected readonly AutoMergeService _service;

    private protected string Main => Path.Combine(_dir, "app");
    private protected string Tree => Path.Combine(Main, ".claude", "worktrees", "issue-12-two");
    private protected string AgentFile(string end) => Path.Combine(_dir, "agent", "me-app", "issue-12" + end);

    protected AutoMergeServiceTests()
    {
        Directory.CreateDirectory(Main);
        Git(_dir, "init", "-q", "--bare", "-b", "main", "origin.git");
        Git(Main, "init", "-q", "-b", "main");
        foreach (var (key, value) in new[] { ("user.name", "T"), ("user.email", "t@example.com"), ("core.autocrlf", "false") })
            Git(Main, "config", key, value);
        Write(Main, "src/a.txt", "one\n");
        Write(Main, "src/b.txt", "b\n");
        Write(Main, "lock", "1\n");
        Write(Main, ".gitignore", ".claude/worktrees/\n*.log\n");
        Write(Main, GateFile.RepoPath, GateJson);
        Git(Main, "add", "-A");
        Git(Main, "commit", "-q", "-m", "start");
        Git(Main, "remote", "add", "origin", Path.Combine(_dir, "origin.git"));
        Git(Main, "push", "-q", "origin", "main");
        Git(Main, "worktree", "add", "-q", "-b", "worktree-issue-12-two", Tree);

        _settings = new AgentQueueSettings { AutoMerge = true, Projects = [new AgentProjectSettings { Repo = Repo, Folder = Main }] };
        _service = NewService();
    }

    private protected AutoMergeService NewService() => new(new ActivityLog(Path.Combine(_dir, "app.log")), () => _settings, _outside,
        Path.Combine(_dir, "state"), Path.Combine(_dir, "agent"), Path.Combine(_dir, "checks"));

    private protected async Task AgentIsDoneAsync(bool allow = true, string text = "two\n")
    {
        if (allow)
            Assert.True(await _service.AllowAsync(Repo, 12));
        Write(Tree, "src/a.txt", text);
        Write(Tree, "src/new.txt", "new\n");
        Directory.CreateDirectory(Path.GetDirectoryName(AgentFile(".json"))!);
        File.WriteAllText(AgentFile(".json"), """{ "testSize": "none", "tester": "", "openProblems": [], "commitTitle": "fix: say two" }""");
        File.SetLastWriteTimeUtc(AgentFile(".json"), DateTime.UtcNow.AddSeconds(++_writes));
    }

    private protected int _writes;

    private protected static AgentItem Item() => new(Repo, 12, "Say two", AgentState.NeedsYou, AgentQueuePlanner.WaitsForAnswer, "s1", DateTime.UtcNow);

    private protected Task LookAsync() => _service.LookAsync([Item()]);

    private protected async Task AssertAsksAsync(string reason)
    {
        await LookAsync();
        var permit = _service.Permit(Repo, 12)!;
        Assert.Equal(MergeVerdict.Ask, permit.Verdict);
        Assert.Contains(reason, string.Join("; ", permit.Reasons));
        Assert.Contains(reason, _outside.Comments.Last());
        Assert.False(File.Exists(AgentFile(".hold")));
        AssertNotMerged();
    }

    private protected void AssertNotMerged()
    {
        Git(Main, "fetch", "-q", "origin");
        Assert.DoesNotContain("Closes #12", Git(Main, "log", "--format=%B", "origin/main"));
        Assert.True(Directory.Exists(Tree));
    }

    private protected string OnMain(string path)
    {
        Git(Main, "fetch", "-q", "origin");
        return Git(Main, "show", $"origin/main:{path}");
    }

    private protected void PushToMain(string path, string text)
    {
        var other = Path.Combine(_dir, "other");
        if (!Directory.Exists(other))
            Git(_dir, "clone", "-q", "origin.git", "other");
        Write(other, path, text);
        Git(other, "-c", "user.name=O", "-c", "user.email=o@example.com", "commit", "-q", "-am", "other");
        Git(other, "push", "-q", "origin", "main");
        Git(Main, "fetch", "-q", "origin");
    }

    private protected static void Write(string folder, string path, string text)
    {
        var file = Path.Combine(folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private protected static string Git(string folder, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {error.Result}");
        return output.Trim();
    }

    public void Dispose()
    {
        _service.Dispose();
        foreach (var file in new DirectoryInfo(_dir).EnumerateFiles("*", SearchOption.AllDirectories))
            file.Attributes = FileAttributes.Normal; // git makes its objects read-only
        Directory.Delete(_dir, recursive: true);
    }

    private protected sealed class FakeOutside : IAutoMergeOutside
    {
        public IssueText Issue { get; set; } = new(12, "Say two", Body, true, ["input needed"]);
        public Func<IReadOnlyList<string>> Review { get; set; } = () => [];
        public List<string> Comments { get; } = [];
        public List<string> Calls { get; } = [];

        public Task<IssueText> IssueAsync(AgentProjectSettings project, int issue, CancellationToken ct) => Task.FromResult(Issue);
        public Task CommentAsync(AgentProjectSettings project, int issue, string text, CancellationToken ct) { Comments.Add(text); return Task.CompletedTask; }
        public Task CloseAsync(AgentProjectSettings project, int issue, CancellationToken ct) { Calls.Add($"close {issue}"); return Task.CompletedTask; }
        public async Task<IReadOnlyList<string>> ReviewAsync(string folder, IssueText issue, string diff, CancellationToken ct) { await Task.Yield(); return Review(); }
        public Task StopSessionAsync(AgentProjectSettings project, string sessionId, CancellationToken ct) { Calls.Add($"stop {sessionId}"); return Task.CompletedTask; }
    }
}

public class AutoMergeServiceTests1 : AutoMergeServiceTests
{
    [Fact]
    public async Task Merges_one_commit_on_the_newest_main_and_cleans_up()
    {
        await AgentIsDoneAsync();
        Assert.True(File.Exists(AgentFile(".hold")));
        PushToMain("src/b.txt", "changed by someone else\n");
        var before = Git(Main, "rev-parse", "origin/main");

        await LookAsync();

        Assert.Equal(MergeVerdict.Merged, _service.Permit(Repo, 12)!.Verdict);
        Assert.Equal("two", OnMain("src/a.txt"));
        Assert.Equal("new", OnMain("src/new.txt"));
        Assert.Equal("changed by someone else", OnMain("src/b.txt"));
        Assert.Equal(before, Git(Main, "rev-parse", "origin/main~1"));
        Assert.Contains("Closes #12", Git(Main, "log", "-1", "--format=%B", "origin/main"));
        Assert.StartsWith("fix: say two", Git(Main, "log", "-1", "--format=%s", "origin/main"));
        Assert.False(Directory.Exists(Tree));
        Assert.Equal("", Git(Main, "branch", "--list", "worktree-*"));
        Assert.False(File.Exists(AgentFile(".hold")));
        Assert.Equal(["stop s1", "close 12"], _outside.Calls.Order().Reverse());

        await LookAsync(); // nothing more to do
        Assert.Single(_outside.Comments);
    }

    [Fact]
    public async Task A_changed_issue_text_asks()
    {
        await AgentIsDoneAsync();
        _outside.Issue = _outside.Issue with { Body = Body + "- [ ] And more\n" };
        await AssertAsksAsync("issue text changed");
    }

    [Fact]
    public async Task The_gate_file_of_the_worktree_is_not_used()
    {
        await AgentIsDoneAsync();
        Write(Tree, GateFile.RepoPath, GateJson.Replace("secret/", "nothing/"));
        await AssertAsksAsync("risky place: .claude/auto-merge.json");
    }

    [Fact]
    public async Task The_daily_limit_asks()
    {
        _settings.MaxMergesPerDay = 0;
        await AgentIsDoneAsync();
        await AssertAsksAsync("limit");
    }
}

public class AutoMergeServiceTests2 : AutoMergeServiceTests
{
    [Fact]
    public async Task Switched_off_it_only_says_what_it_would_do()
    {
        _settings.AutoMerge = false;
        await AgentIsDoneAsync();
        await LookAsync();

        Assert.Equal(MergeVerdict.WouldMerge, _service.Permit(Repo, 12)!.Verdict);
        Assert.Contains("would merge", Assert.Single(_outside.Comments));
        Assert.False(File.Exists(AgentFile(".hold"))); // the owner decides, so the agent may publish after a yes
        _settings.AutoMerge = true;
        await LookAsync(); // the old answer is not merged later
        AssertNotMerged();
    }

    [Fact]
    public async Task A_failed_check_asks()
    {
        await AgentIsDoneAsync(text: "three\n");
        await AssertAsksAsync("check failed: two");
    }

    [Fact]
    public async Task A_conflict_asks()
    {
        await AgentIsDoneAsync();
        PushToMain("src/a.txt", "other\n");
        await AssertAsksAsync("conflict");
    }

    [Fact]
    public async Task A_permission_survives_a_restart_and_an_agent_that_works_is_left_alone()
    {
        await AgentIsDoneAsync();
        var again = NewService();
        Assert.Equal(Body, again.Permit(Repo, 12)!.Body);
        await again.LookAsync([Item() with { State = AgentState.Working }]);
        await again.LookAsync([Item() with { Detail = "permission prompt" }]);
        AssertNotMerged();
    }
}

public class AutoMergeServiceTests3 : AutoMergeServiceTests
{
    [Fact]
    public async Task Without_your_permission_nothing_happens()
    {
        await AgentIsDoneAsync(allow: false);
        await LookAsync();
        Assert.Empty(_outside.Comments);
        AssertNotMerged();
    }

    [Fact]
    public async Task A_reviewer_problem_or_no_answer_asks()
    {
        await AgentIsDoneAsync();
        _outside.Review = () => ["src/a.txt:1 bad"];
        await AssertAsksAsync("reviewer: src/a.txt:1 bad");

        _outside.Review = () => throw new InvalidOperationException("the reviewer gave no clear answer");
        await AgentIsDoneAsync(allow: false);
        await AssertAsksAsync("no clear answer");
    }

    [Fact]
    public async Task Changes_and_switches_during_the_check_stop_the_merge()
    {
        await AgentIsDoneAsync();
        _outside.Review = () => { Write(Tree, "src/a.txt", "two and more\n"); return []; };
        await AssertAsksAsync("went on working");

        _outside.Review = () => { _settings.AutoMerge = false; return []; };
        await AgentIsDoneAsync(allow: false);
        await LookAsync();
        AssertNotMerged();
        _settings.AutoMerge = true;

        _outside.Review = () => { _service.Disallow(Repo, 12); return []; };
        await AgentIsDoneAsync(allow: false);
        await LookAsync();
        AssertNotMerged();
        Assert.Null(_service.Permit(Repo, 12));
    }
}

public class AutoMergeServiceTests4 : AutoMergeServiceTests
{
    [Fact]
    public async Task An_unclear_issue_cannot_be_allowed()
    {
        _outside.Issue = _outside.Issue with { Body = "do something" };
        Assert.False(await _service.AllowAsync(Repo, 12));
        Assert.Contains("refused at", _service.Describe(Repo, 12));
        Assert.Null(_service.Permit(Repo, 12));
    }

    [Fact]
    public async Task A_file_outside_the_issue_asks_before_the_reviewer_runs()
    {
        await AgentIsDoneAsync();
        Write(Tree, "secret/key.txt", "x");
        _outside.Review = () => throw new InvalidOperationException("must not run");
        await AssertAsksAsync("risky place: secret/key.txt");
    }

    [Fact]
    public async Task Main_that_moves_during_the_check_is_checked_again()
    {
        await AgentIsDoneAsync();
        var reviews = 0;
        _outside.Review = () => { if (++reviews == 1) PushToMain("src/b.txt", "moved\n"); return []; };
        await LookAsync();

        Assert.Equal(2, reviews);
        Assert.Equal(MergeVerdict.Merged, _service.Permit(Repo, 12)!.Verdict);
        Assert.Equal("moved", OnMain("src/b.txt"));
        Assert.Equal("x", File.ReadAllText(Path.Combine(_dir, "checks", "setup-runs")).Trim()); // the lock file did not change
    }
}
