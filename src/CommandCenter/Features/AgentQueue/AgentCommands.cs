using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using CommandCenter.Settings;

namespace CommandCenter.Features.AgentQueue;

/// <summary>The outside commands of the queue. An interface, so tests never start a real agent.</summary>
public interface IAgentCommands
{
    Task<string> ListSessionsAsync(AgentProjectSettings project, CancellationToken ct);
    Task<string> ListIssuesAsync(AgentProjectSettings project, CancellationToken ct);
    Task SetLabelsAsync(AgentProjectSettings project, int issue, string add, string remove, CancellationToken ct);
    Task StartAsync(AgentProjectSettings project, int issue, CancellationToken ct);
    void Attach(AgentProjectSettings project, string sessionId);
    void OpenIssue(AgentProjectSettings project, int issue);
}

/// <summary>Runs <c>claude</c> and <c>gh</c>. Uses their own sign-in, so no secret is stored here.</summary>
public sealed partial class AgentCommands : IAgentCommands
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    [GeneratedRegex("^[0-9A-Za-z-]+$")]
    private static partial Regex IdPattern();

    public Task<string> ListSessionsAsync(AgentProjectSettings project, CancellationToken ct) =>
        RunAsync(project, FindClaude(), ["agents", "--json", "--all", "--cwd", project.Folder], ct);

    public Task<string> ListIssuesAsync(AgentProjectSettings project, CancellationToken ct) =>
        RunAsync(project, "gh", ["issue", "list", "-R", project.Repo, "--state", "open", "--limit", "500",
            "--json", "number,title,labels,createdAt,body"], ct);

    public Task SetLabelsAsync(AgentProjectSettings project, int issue, string add, string remove, CancellationToken ct) =>
        RunAsync(project, "gh", ["issue", "edit", $"{issue}", "-R", project.Repo, "--add-label", add, "--remove-label", remove], ct);

    public Task StartAsync(AgentProjectSettings project, int issue, CancellationToken ct) =>
        RunAsync(project, FindClaude(), ["--bg", "-n", AgentQueuePlanner.SessionName(issue),
            "--permission-mode", project.PermissionMode, AgentQueuePlanner.StartPrompt(project.StartPrompt, issue)], ct, readOutput: false);

    /// <summary>Opens the session in a new terminal window.</summary>
    public void Attach(AgentProjectSettings project, string sessionId)
    {
        if (!IdPattern().IsMatch(sessionId))
            throw new InvalidOperationException("the session id is not valid");
        Process.Start(new ProcessStartInfo(FindClaude(), $"attach {sessionId}")
        {
            UseShellExecute = true, // a console program started this way gets its own window
            WorkingDirectory = project.Folder,
        })?.Dispose();
    }

    public void OpenIssue(AgentProjectSettings project, int issue) =>
        Process.Start(new ProcessStartInfo($"https://github.com/{project.Repo}/issues/{issue}") { UseShellExecute = true })?.Dispose();

    /// <summary>claude.exe from PATH, or from its default install folder (a tray app can have an old PATH).</summary>
    internal static string FindClaude()
    {
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(home)
            .Select(dir => Path.Combine(dir, "claude.exe"))
            .FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("claude.exe not found on PATH");
    }

    private static async Task<string> RunAsync(AgentProjectSettings project, string file, IEnumerable<string> args,
        CancellationToken ct, bool readOutput = true)
    {
        var result = await ProcessRunner.RunAsync(project.Folder, file, args, Timeout, ct, readOutput: readOutput);
        return result.ExitCode == 0
            ? result.Output
            : throw new InvalidOperationException($"{System.IO.Path.GetFileNameWithoutExtension(file)} exit {result.ExitCode}: {result.FirstError}");
    }
}
