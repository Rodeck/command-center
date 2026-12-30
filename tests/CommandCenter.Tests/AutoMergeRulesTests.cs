using System.Text.Json;
using CommandCenter.Features.AgentQueue;

namespace CommandCenter.Tests;

public class AutoMergeRulesTests
{
    private const string Body = "## Scope\nSize: S\nFiles: `src/ui/Timer.ts`, src/{a,b}/**, tests\n\n## Acceptance Criteria\n- [ ] The timer shows hours\n";

    private static readonly GateFile Gate = new()
    {
        MaxFiles = 2,
        MaxLines = 20,
        NotCounted = ["tests/", "docs/**"],
        AlwaysAllowed = ["tests/", "docs/**"],
        RiskyPaths = ["**/migrations/**", "package*.json"],
        RiskyCode = [new RiskyCode { Paths = ["src/**"], Pattern = @"addCrowns\(", Why = "changes crowns" }],
        BugOnly = ["**/*.css"],
        Tests = ["tests/**"],
        Checks = { ["test"] = "npm test" },
    };

    private static IssueText Issue(string body = Body, bool open = true, params string[] labels) => new(1, "Timer", body, open, labels);

    private static ChangedFile File(string path, int? lines = 1, char status = 'M', string old = "", string text = "", string added = "", bool special = false) =>
        new(path, status, lines, special, old, text, [added]);

    private static string Reasons(params ChangedFile[] files) => string.Join("; ", AutoMergeRules.CheckChange(Gate, Issue(), files));

    [Fact]
    public void A_clear_small_issue_and_change_pass()
    {
        Assert.Empty(AutoMergeRules.CheckIssue(Issue()));
        Assert.Equal(["src/ui/Timer.ts", "src/{a,b}/**"], AutoMergeRules.IssueFiles(Issue()));
        Assert.Equal("", Reasons(File("src/ui/Timer.ts", 20), File("src/b/x/y.ts", 0), File("tests/timer.test.ts", 500, 'A'), File("docs/a.md", 90)));
    }

    [Theory]
    [InlineData("Size: S", "", "no line \"Size: S\"")]
    [InlineData("Size: S", "Size: M", "size M")]
    [InlineData("Files: `src/ui/Timer.ts`, src/{a,b}/**, tests", "Files: tests", "no line \"Files:\"")]
    [InlineData("src/{a,b}/**", "**/*.ts", "too wide")]
    [InlineData("- [ ] The timer shows hours", "", "no acceptance criteria")]
    [InlineData("The timer shows hours", "The owner approves the look", "needs your decision")]
    [InlineData("The timer shows hours", "Colour that you choose", "needs your decision")]
    public void An_unclear_issue_asks(string from, string to, string expected) =>
        Assert.Contains(expected, string.Join("; ", AutoMergeRules.CheckIssue(Issue(Body.Replace(from, to)))));

    [Fact]
    public void A_closed_issue_asks() => Assert.NotEmpty(AutoMergeRules.CheckIssue(Issue(open: false)));

    [Fact]
    public void Every_change_rule_can_fail()
    {
        Assert.Equal("nothing was changed", Reasons());
        Assert.Contains("3 files", Reasons(File("src/a/1"), File("src/a/2"), File("src/a/3")));
        Assert.Contains("21 changed lines", Reasons(File("src/a/1", 21)));
        Assert.Contains("not in the issue's files", Reasons(File("src/other/x.ts")));
        Assert.Contains("risky place", Reasons(File("src/a/migrations/1.sql")));
        Assert.Contains("risky place", Reasons(File("package-lock.json")));
        Assert.Contains("risky place", Reasons(File(".claude/auto-merge.json")));
        Assert.Contains("link or submodule", Reasons(File("src/a/x", special: true)));
        Assert.Contains("changes the look", Reasons(File("src/a/x.css")));
        Assert.Contains("changes crowns", Reasons(File("src/a/x.ts", old: "addCrowns(1)")));
        Assert.Contains("changes crowns", Reasons(File("src/a/x.ts", text: "addCrowns(1)")));
        Assert.Contains("test file removed", Reasons(File("tests/a.test.ts", status: 'D')));
        Assert.Contains("fewer test cases", Reasons(File("tests/a.test.ts", old: "it('a'); test.each([1])('b')", text: "it('a')")));
        Assert.Contains("skips a test", Reasons(File("tests/a.test.ts", added: "it.skip('a')")));
        Assert.Contains("skips a test", Reasons(File("src/a/x.ts", added: "// eslint-disable-next-line")));
    }

    [Fact]
    public void Look_changes_pass_on_a_bug() =>
        Assert.Empty(AutoMergeRules.CheckChange(Gate, Issue(Body, true, "bug"), [File("src/a/x.css")]));

    [Theory]
    [InlineData("none", "", null)]
    [InlineData("short", "PASS", null)]
    [InlineData("short", "INCOMPLETE", "tester: INCOMPLETE")]
    [InlineData("short", "", "no result")]
    [InlineData("full", "PASS", "risky")]
    [InlineData("", "PASS", "no valid test size")]
    public void Checks_the_agents_result(string size, string tester, string? expected)
    {
        var reasons = AutoMergeRules.CheckResult(new AgentResult { TestSize = size, Tester = tester });
        Assert.Equal(expected == null, reasons.Count == 0);
        Assert.Contains(expected ?? "", string.Join("; ", reasons));
        Assert.NotEmpty(AutoMergeRules.CheckResult(new AgentResult { TestSize = "none", OpenProblems = ["x"] }));
    }

    [Theory]
    [InlineData("src/a.ts", "src/*.ts", true)]
    [InlineData("src/x/a.ts", "src/*.ts", false)]
    [InlineData("a.css", "**/*.css", true)]
    [InlineData("src/x/a.css", "**/*.css", true)]
    [InlineData("src/ui/deep/a.ts", "src/ui/", true)]
    [InlineData("src/uix/a.ts", "src/ui/", false)]
    [InlineData("src/en.ts", "src/{en,pl}.ts", true)]
    [InlineData("srcxen.ts", "src?en.ts", true)]
    [InlineData("src/aXts", "src/a.ts", false)]
    public void Matches_paths(string path, string pattern, bool expected) => Assert.Equal(expected, AutoMergeRules.Matches(path, [pattern]));

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "checks": { "a": "b" } }""")]
    [InlineData("""{ "riskyPaths": ["a"] }""")]
    [InlineData("nonsense")]
    public void A_gate_file_without_checks_or_risky_places_is_an_error(string json) => Assert.Throws<JsonException>(() => GateFile.Parse(json));

    [Fact]
    public void Reads_the_reviewers_answer()
    {
        Assert.Empty(AutoMergeOutside.ParseReview("""{"is_error":false,"structured_output":{"verdict":"OK","problems":["minor"]}}"""));
        Assert.Equal(["x"], AutoMergeOutside.ParseReview("""{"is_error":false,"structured_output":{"verdict":"FIX FIRST","problems":["x"]}}"""));
        Assert.Single(AutoMergeOutside.ParseReview("""{"is_error":false,"structured_output":{"verdict":"FIX FIRST","problems":[]}}"""));
        Assert.Throws<InvalidOperationException>(() => AutoMergeOutside.ParseReview("""{"is_error":false,"result":"VERDICT: OK"}"""));
    }
}
