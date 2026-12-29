using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using CommandCenter.Settings;

namespace CommandCenter.Features.AgentQueue;

/// <summary>The outside commands of the queue. An interface, so tests never start a real agent.</summary>
public interface IAgentCommands
{
    Task<string> ListSessionsAsync(AgentQueueSettings settings, CancellationToken ct);
    Task<string> ListIssuesAsync(AgentQueueSettings settings, CancellationToken ct);
    Task SetLabelsAsync(AgentQueueSettings settings, int issue, string add, string remove, CancellationToken ct);
    Task StartAsync(AgentQueueSettings settings, int issue, CancellationToken ct);
    void Attach(AgentQueueSettings settings, string sessionId);
    void OpenIssue(AgentQueueSettings settings, int issue);
}

/// <summary>Runs <c>claude</c> and <c>gh</c>. Uses their own sign-in, so no secret is stored here.</summary>
public sealed partial class AgentCommands : IAgentCommands
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    [GeneratedRegex("^[0-9A-Za-z-]+$")]
    private static partial Regex IdPattern();

    public Task<string> ListSessionsAsync(AgentQueueSettings settings, CancellationToken ct) =>
        RunAsync(settings, FindClaude(), ["agents", "--json", "--all", "--cwd", settings.Folder], ct);

    public Task<string> ListIssuesAsync(AgentQueueSettings settings, CancellationToken ct) =>
        RunAsync(settings, "gh", ["issue", "list", "-R", settings.Repo, "--state", "open", "--limit", "500",
            "--json", "number,title,labels,createdAt"], ct);

    public Task SetLabelsAsync(AgentQueueSettings settings, int issue, string add, string remove, CancellationToken ct) =>
        RunAsync(settings, "gh", ["issue", "edit", $"{issue}", "-R", settings.Repo, "--add-label", add, "--remove-label", remove], ct);

    public Task StartAsync(AgentQueueSettings settings, int issue, CancellationToken ct) =>
        RunAsync(settings, FindClaude(), ["--bg", "-n", AgentQueuePlanner.SessionName(issue),
            "--permission-mode", settings.PermissionMode, AgentQueuePlanner.StartPrompt(settings.StartPrompt, issue)], ct, readOutput: false);

    /// <summary>Opens the session in a new terminal window.</summary>
    public void Attach(AgentQueueSettings settings, string sessionId)
    {
        if (!IdPattern().IsMatch(sessionId))
            throw new InvalidOperationException("the session id is not valid");
        Process.Start(new ProcessStartInfo(FindClaude(), $"attach {sessionId}")
        {
            UseShellExecute = true, // a console program started this way gets its own window
            WorkingDirectory = settings.Folder,
        })?.Dispose();
    }

    public void OpenIssue(AgentQueueSettings settings, int issue) =>
        Process.Start(new ProcessStartInfo($"https://github.com/{settings.Repo}/issues/{issue}") { UseShellExecute = true })?.Dispose();

    /// <summary>claude.exe from PATH, or from its default install folder (a tray app can have an old PATH).</summary>
    private static string FindClaude()
    {
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(home)
            .Select(dir => Path.Combine(dir, "claude.exe"))
            .FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("claude.exe not found on PATH");
    }

    private static async Task<string> RunAsync(AgentQueueSettings settings, string file, IEnumerable<string> args,
        CancellationToken ct, bool readOutput = true)
    {
        if (!Directory.Exists(settings.Folder))
            throw new InvalidOperationException($"folder {settings.Folder} not found");

        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = settings.Folder,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        // The agents must use the Claude subscription, and must not think they run inside another Claude session.
        foreach (var key in psi.Environment.Keys.Where(k =>
                     k.Equals("ANTHROPIC_API_KEY", StringComparison.OrdinalIgnoreCase) ||
                     k.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(key);

        var name = Path.GetFileNameWithoutExtension(file);
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException($"{name} did not start");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"{name} did not start: {ex.Message}");
        }

        using (process)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(Timeout);
            process.StandardInput.Close();
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                if (process.ExitCode != 0)
                {
                    await Task.WhenAny(stderr, Task.Delay(TimeSpan.FromSeconds(2), ct));
                    throw new InvalidOperationException(
                        $"{name} exit {process.ExitCode}: {FirstLine(stderr.IsCompletedSuccessfully ? stderr.Result : "")}");
                }
                // "claude --bg" can leave its background service behind with the output still open, so reading
                // to the end could wait forever.
                return readOutput ? await stdout : "";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (!process.HasExited)
                    process.Kill(); // not the tree: claude's background service may be a child
                throw new TimeoutException($"{name} took longer than {Timeout.TotalSeconds:0} s");
            }
        }
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "no message";
}
