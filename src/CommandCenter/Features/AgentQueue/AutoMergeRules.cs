using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CommandCenter.Features.AgentQueue;

/// <summary>Code that must not be merged without you, found by a search in whole files.</summary>
public sealed class RiskyCode
{
    public List<string> Paths { get; set; } = [];
    public string Pattern { get; set; } = "";
    public string Why { get; set; } = "risky code";
}

/// <summary>
/// The gate file of a project, <c>.claude/auto-merge.json</c>, read from the main branch on GitHub and never from the
/// agent's worktree. No file = no auto-merge for that project.
/// </summary>
public sealed class GateFile
{
    public const string RepoPath = ".claude/auto-merge.json";

    public int MaxFiles { get; set; } = 10;
    public int MaxLines { get; set; } = 150;

    /// <summary>Files that do not count for the size, e.g. tests and docs.</summary>
    public List<string> NotCounted { get; set; } = [];

    /// <summary>Files the agent may change although the issue does not name them.</summary>
    public List<string> AlwaysAllowed { get; set; } = [];

    public List<string> RiskyPaths { get; set; } = [];
    public List<RiskyCode> RiskyCode { get; set; } = [];

    /// <summary>Look and art: allowed only on an issue with the label "bug".</summary>
    public List<string> BugOnly { get; set; } = [];

    public List<string> Tests { get; set; } = [];
    public string TestCase { get; set; } = @"\b(it|test)(\.each\b.*)?\(";

    /// <summary>Must not appear in new lines, e.g. a skipped test.</summary>
    public string ForbiddenNew { get; set; } = @"\b(it|test|describe)\.(skip|only)\b|eslint-disable|@ts-(ignore|nocheck)";

    /// <summary>Commands that prepare the check folder. They run again when one of the lock files changed.</summary>
    public List<string> Setup { get; set; } = [];
    public List<string> LockFiles { get; set; } = [];

    /// <summary>Name → command. All must end with exit code 0.</summary>
    public Dictionary<string, string> Checks { get; set; } = [];
    public int CheckMinutes { get; set; } = 15;

    /// <summary>Commands that run in the agent's worktree after a merge, before it is removed.</summary>
    public List<string> Cleanup { get; set; } = [];

    /// <summary>Local TCP port that a project's own merge script uses as its lock.</summary>
    public int? LockPort { get; set; }

    public static GateFile Parse(string json)
    {
        var file = JsonSerializer.Deserialize<GateFile>(json, Settings.SettingsStore.JsonOptions) ?? throw new JsonException("the file is empty");
        if (file.Checks.Count == 0)
            throw new JsonException("it has no checks");
        if (file.RiskyPaths.Count == 0)
            throw new JsonException("it has no riskyPaths");
        return file;
    }
}

/// <summary>What the agent wrote before it asked for approval.</summary>
public sealed class AgentResult
{
    public string TestSize { get; set; } = "";
    public string Tester { get; set; } = "";
    public List<string> OpenProblems { get; set; } = [];
    public string CommitTitle { get; set; } = "";
}

/// <summary>An issue as GitHub has it now.</summary>
public sealed record IssueText(int Number, string Title, string Body, bool Open, IReadOnlyList<string> Labels)
{
    public bool Has(string label) => Labels.Contains(label, StringComparer.OrdinalIgnoreCase);

    public static IssueText Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var e = doc.RootElement;
        return new IssueText(e.GetProperty("number").GetInt32(), e.GetProperty("title").GetString() ?? "",
            (e.GetProperty("body").GetString() ?? "").Replace("\r\n", "\n"), e.GetProperty("state").GetString() == "OPEN",
            e.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "").ToList());
    }
}

/// <summary>One changed file. Lines is null for a binary file. The texts are "" where the file does not exist.</summary>
public sealed record ChangedFile(string Path, char Status, int? Lines, bool Special, string OldText, string NewText, IReadOnlyList<string> AddedLines);

/// <summary>
/// Decides if a change may be merged without you. Every method returns the reasons against it; an empty list is a yes.
/// No I/O, so it can be tested. When something is missing or not clear, that is a reason.
/// </summary>
public static partial class AutoMergeRules
{
    [GeneratedRegex(@"^\s*Size:\s*\**\s*(\w+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex SizeLine();

    [GeneratedRegex(@"^\s*Files:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex FilesLine();

    [GeneratedRegex(@"^\s*[-*] \[[ xX]\]\s*(.+)$", RegexOptions.Multiline)]
    private static partial Regex Criterion();

    [GeneratedRegex(@"\bowner\b|\bapprov|\byou (choose|decide|pick|confirm|like)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NeedsOwner();

    /// <summary>Is the issue clear and small enough? Checked when you allow it, and again before the merge.</summary>
    public static List<string> CheckIssue(IssueText issue)
    {
        var reasons = new List<string>();
        if (!issue.Open)
            reasons.Add("the issue is closed");
        var size = SizeLine().Match(issue.Body);
        if (!size.Success)
            reasons.Add("the issue has no line \"Size: S\"");
        else if (!size.Groups[1].Value.Equals("S", StringComparison.OrdinalIgnoreCase))
            reasons.Add($"the issue has size {size.Groups[1].Value}, only S is merged");
        var files = IssueFiles(issue);
        if (files.Count == 0)
            reasons.Add("the issue has no line \"Files:\" with paths");
        foreach (var wide in files.Where(f => f.StartsWith('*')))
            reasons.Add($"\"{wide}\" in the issue's files is too wide");
        var criteria = Criterion().Matches(issue.Body).Select(m => m.Groups[1].Value).ToList();
        if (criteria.Count == 0)
            reasons.Add("the issue has no acceptance criteria (\"- [ ] ...\")");
        foreach (var c in criteria.Where(c => NeedsOwner().IsMatch(c)))
            reasons.Add($"a criterion needs your decision: \"{c.Trim()}\"");
        return reasons;
    }

    /// <summary>The paths of the "Files:" line. Words without a slash or a dot, like "tests", are left out.</summary>
    public static IReadOnlyList<string> IssueFiles(IssueText issue)
    {
        var line = FilesLine().Match(issue.Body);
        return !line.Success ? [] : SplitOutsideBraces(line.Groups[1].Value)
            .Select(f => f.Trim().Trim('`').Trim())
            .Where(f => f.Length > 0 && !f.Contains(' ') && (f.Contains('/') || f.Contains('.')))
            .ToList();
    }

    public static List<string> CheckResult(AgentResult result)
    {
        var reasons = new List<string>();
        var size = result.TestSize.Trim().ToLowerInvariant();
        if (size is not ("none" or "short"))
            reasons.Add(size == "full" ? "test size full means the change is risky" : "the agent gave no valid test size");
        else if (size == "short" && result.Tester.Trim() != "PASS")
            reasons.Add($"tester: {(result.Tester.Length > 0 ? result.Tester.Trim() : "no result")}");
        reasons.AddRange(result.OpenProblems.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => $"open problem: {p.Trim()}"));
        return reasons;
    }

    public static List<string> CheckChange(GateFile gate, IssueText issue, IReadOnlyList<ChangedFile> files)
    {
        var reasons = new List<string>();
        if (files.Count == 0)
            return ["nothing was changed"];

        var counted = files.Where(f => !Matches(f.Path, gate.NotCounted)).ToList();
        var lines = counted.Sum(f => f.Lines ?? 0);
        if (counted.Count > gate.MaxFiles)
            reasons.Add($"{counted.Count} files, at most {gate.MaxFiles}");
        if (lines > gate.MaxLines)
            reasons.Add($"{lines} changed lines, at most {gate.MaxLines}");

        var allowed = IssueFiles(issue).Concat(gate.AlwaysAllowed).ToList();
        foreach (var f in files)
        {
            // The gate file and the agents' own rules are always risky, also when a project forgets to list them.
            if (f.Path.StartsWith(".claude/", StringComparison.OrdinalIgnoreCase) || f.Path.StartsWith(".github/", StringComparison.OrdinalIgnoreCase) || Matches(f.Path, gate.RiskyPaths))
                reasons.Add($"risky place: {f.Path}");
            if (f.Special)
                reasons.Add($"link or submodule: {f.Path}");
            if (!Matches(f.Path, allowed))
                reasons.Add($"not in the issue's files: {f.Path}");
            if (!issue.Has("bug") && Matches(f.Path, gate.BugOnly))
                reasons.Add($"changes the look, and the issue is not a bug: {f.Path}");
            foreach (var risky in gate.RiskyCode.Where(r => Matches(f.Path, r.Paths)))
            {
                if (Search(risky.Pattern, f.OldText) || Search(risky.Pattern, f.NewText))
                    reasons.Add($"{risky.Why}: {f.Path}");
            }
            if (Matches(f.Path, gate.Tests))
            {
                if (f.Status == 'D')
                    reasons.Add($"test file removed: {f.Path}");
                else if (Count(gate.TestCase, f.NewText) < Count(gate.TestCase, f.OldText))
                    reasons.Add($"fewer test cases: {f.Path}");
            }
            if (f.AddedLines.Any(l => Search(gate.ForbiddenNew, l)))
                reasons.Add($"skips a test or a check: {f.Path}");
        }
        return reasons;
    }

    /// <summary>"**" = any folders, "*" = inside one folder name, "{a,b}" = one of them, a "/" at the end = everything below.</summary>
    public static bool Matches(string path, IEnumerable<string> patterns) => patterns.Any(p =>
    {
        var text = new StringBuilder("^");
        var glob = p.EndsWith('/') ? p + "**" : p;
        var depth = 0;
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                i++;
                if (i + 1 < glob.Length && glob[i + 1] == '/')
                {
                    i++;
                    text.Append("(.*/)?");
                }
                else
                    text.Append(".*");
            }
            else if (c == '{') { depth++; text.Append("(?:"); }
            else if (c == '}' && depth > 0) { depth--; text.Append(')'); }
            else if (c == ',' && depth > 0) text.Append('|');
            else text.Append(c switch { '*' => "[^/]*", '?' => "[^/]", _ => Regex.Escape(c.ToString()) });
        }
        return Regex.IsMatch(path, text.Append('$').ToString(), RegexOptions.IgnoreCase, RegexTime);
    });

    private static readonly TimeSpan RegexTime = TimeSpan.FromSeconds(2);

    private static bool Search(string pattern, string text) => pattern.Length > 0 && Regex.IsMatch(text, pattern, RegexOptions.None, RegexTime);

    private static int Count(string pattern, string text) => Regex.Count(text, pattern, RegexOptions.None, RegexTime);

    private static IEnumerable<string> SplitOutsideBraces(string text)
    {
        var (start, depth) = (0, 0);
        for (var i = 0; i < text.Length; i++)
        {
            depth += text[i] == '{' ? 1 : text[i] == '}' ? -1 : 0;
            if (text[i] == ',' && depth <= 0)
            {
                yield return text[start..i];
                start = i + 1;
            }
        }
        yield return text[start..];
    }
}
