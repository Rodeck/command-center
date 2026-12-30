using System.IO;
using System.Text.Json;
using CommandCenter.Core;
using CommandCenter.Settings;

namespace CommandCenter.Features.AgentQueue;

public enum MergeVerdict { Waiting, WouldMerge, Ask, Merged }

/// <summary>Your permission for one issue, with the issue text you allowed, and what the check said. Saved as a file.</summary>
public sealed class MergePermit
{
    public string Repo { get; set; } = "";
    public int Issue { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTime AllowedAt { get; set; }
    public MergeVerdict Verdict { get; set; }
    public List<string> Reasons { get; set; } = [];

    /// <summary>Write time of the agent's result file that was checked last.</summary>
    public DateTime CheckedResult { get; set; }
    public string? Commit { get; set; }
    public DateTime? MergedAt { get; set; }
}

/// <summary>
/// Merges small issues without your approval, if you allowed the issue here and every check passes. While the switch is off
/// it only says what it would do. One issue at a time. Any problem or doubt = it asks you.
/// </summary>
public sealed class AutoMergeService : IDisposable
{
    private const int MaxTries = 3;
    private const int MaxDiff = 200_000;

    private readonly ActivityLog _log;
    private readonly Func<AgentQueueSettings> _settings;
    private readonly IAutoMergeOutside _outside;
    private readonly string _stateFolder;
    private readonly string _agentFolder;
    private readonly string _checkFolder;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<(string Repo, int Issue), MergePermit> _permits = [];
    private readonly Dictionary<(string Repo, int Issue), string> _refused = [];
    private (string Repo, int Issue)? _busy;

    /// <param name="stateFolder">Permissions and logs.</param>
    /// <param name="agentFolder">Shared with the agents: their result files, and the files that hold their pushes (see the plugin's hook).</param>
    /// <param name="checkFolder">Checkouts where the checks run, one per project.</param>
    public AutoMergeService(ActivityLog log, Func<AgentQueueSettings> settings, IAutoMergeOutside outside,
        string stateFolder, string agentFolder, string checkFolder)
    {
        (_log, _settings, _outside, _stateFolder, _agentFolder, _checkFolder) = (log, settings, outside, stateFolder, agentFolder, checkFolder);
        Load();
    }

    /// <summary>Raised on the UI thread when a permission or a result changed.</summary>
    public event Action? Changed;

    public static string DefaultAgentFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".issue-agent");

    public MergePermit? Permit(string repo, int issue) => _permits.GetValueOrDefault(Key(repo, issue));

    /// <summary>Text for the issue's row, or null.</summary>
    public string? Describe(string repo, int issue)
    {
        if (Permit(repo, issue) is not { } permit)
            return _refused.GetValueOrDefault(Key(repo, issue));
        if (_busy == Key(repo, issue))
            return "auto-merge: checking now";
        return permit.Verdict switch
        {
            MergeVerdict.WouldMerge => "auto-merge: would merge, but the switch is off",
            MergeVerdict.Ask => $"auto-merge: asks you, {string.Join("; ", permit.Reasons)}",
            MergeVerdict.Merged => "auto-merge: merged",
            _ => "auto-merge: allowed",
        };
    }

    /// <summary>You allow the issue. Its text must be clear enough now, and must not change until the merge.</summary>
    public async Task<bool> AllowAsync(string repo, int issue)
    {
        try
        {
            var project = Project(repo);
            var git = Git(project);
            if (await git.ReadGateFileAsync(await git.FetchMainAsync()) == null)
                throw new InvalidOperationException($"{GateFile.RepoPath} is not on the main branch");
            var text = await _outside.IssueAsync(project, issue, _cts.Token);
            var reasons = AutoMergeRules.CheckIssue(text);
            if (reasons.Count > 0)
            {
                _log.Warning($"Auto-merge not allowed for {project.Name} #{issue}: {string.Join("; ", reasons)}.");
                Refuse(repo, issue, string.Join("; ", reasons));
                return false;
            }
            var permit = new MergePermit { Repo = repo, Issue = issue, Title = text.Title, Body = text.Body, AllowedAt = DateTime.UtcNow };
            Save(permit);
            Hold(repo, issue, true);
            _permits[Key(repo, issue)] = permit;
            _refused.Remove(Key(repo, issue));
            _log.Info($"Auto-merge allowed for {project.Name} #{issue} {text.Title}");
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex) when (IsProblem(ex))
        {
            _log.Error($"Auto-merge for #{issue}: {ex.Message}");
            Refuse(repo, issue, ex.Message);
            return false;
        }
    }

    /// <summary>Shown in the issue's row until you try again.</summary>
    private void Refuse(string repo, int issue, string reason)
    {
        _refused[Key(repo, issue)] = $"auto-merge: refused at {DateTime.Now:HH:mm}, {reason}";
        Changed?.Invoke();
    }

    public void Disallow(string repo, int issue)
    {
        if (!_permits.Remove(Key(repo, issue)))
            return;
        File.Delete(PermitFile(repo, issue));
        Hold(repo, issue, false);
        _log.Info($"Auto-merge taken back for #{issue}.");
        Changed?.Invoke();
    }

    /// <summary>A new agent starts: a result of an earlier one must not count.</summary>
    public void Starting(string repo, int issue) => File.Delete(ResultFile(repo, issue));

    /// <summary>Called after each read of the queue. Checks the first allowed issue whose agent asks for approval.</summary>
    public async Task LookAsync(IReadOnlyList<AgentItem> items)
    {
        if (_busy != null || _cts.IsCancellationRequested)
            return;
        var item = items.FirstOrDefault(i => IsReady(i) && _permits.TryGetValue(Key(i.Repo, i.Issue), out var p) &&
            p.Verdict != MergeVerdict.Merged && File.Exists(ResultFile(i.Repo, i.Issue)) &&
            File.GetLastWriteTimeUtc(ResultFile(i.Repo, i.Issue)) > p.CheckedResult);
        if (item == null)
            return;

        var permit = _permits[Key(item.Repo, item.Issue)];
        _busy = Key(item.Repo, item.Issue);
        Changed?.Invoke();
        try
        {
            await CheckAsync(item, permit);
        }
        catch (OperationCanceledException)
        {
            return; // the app closes: checked again after the next start
        }
        catch (Exception ex)
        {
            await FinishAsync(item, permit, MergeVerdict.Ask, [ex.Message]);
        }
        finally
        {
            _busy = null;
            Changed?.Invoke();
        }
    }

    /// <summary>Only a finished turn with "input needed" on the issue: the agent waits and does not change files.</summary>
    private static bool IsReady(AgentItem item) =>
        item.State == AgentState.NeedsYou && item.Detail == AgentQueuePlanner.WaitsForAnswer && !string.IsNullOrEmpty(item.SessionId);

    private async Task CheckAsync(AgentItem item, MergePermit permit)
    {
        var project = Project(item.Repo);
        var git = Git(project);
        var resultFile = ResultFile(item.Repo, item.Issue);
        permit.CheckedResult = File.GetLastWriteTimeUtc(resultFile);
        var result = JsonSerializer.Deserialize<AgentResult>(await File.ReadAllTextAsync(resultFile, _cts.Token), SettingsStore.JsonOptions)
            ?? throw new AskOwnerException("the agent's result file is empty");
        var worktree = await git.FindWorktreeAsync(item.Issue);

        for (var i = 0; i < MaxTries; i++)
        {
            var main = await git.FetchMainAsync();
            var gate = await git.ReadGateFileAsync(main) ?? throw new AskOwnerException($"{GateFile.RepoPath} is not on the main branch");
            var issue = await _outside.IssueAsync(project, item.Issue, _cts.Token);
            var tree = await git.TreeAsync(worktree);
            var from = await git.BaseAsync(worktree, main);

            var reasons = StillAllowed(permit, issue);
            reasons.AddRange(AutoMergeRules.CheckIssue(issue));
            reasons.AddRange(AutoMergeRules.CheckResult(result));
            reasons.AddRange(AutoMergeRules.CheckChange(gate, issue, await git.ChangesAsync(from, tree)));
            if (reasons.Count > 0)
            {
                await FinishAsync(item, permit, MergeVerdict.Ask, reasons);
                return;
            }

            using var projectLock = MergeRepo.TryLock(gate.LockPort);
            if (projectLock == null)
            {
                permit.CheckedResult = default; // the project's own merge script runs: again at the next read
                return;
            }

            var commit = await git.CommitAsync(tree, from, main, Message(result, issue));
            var diff = await git.DiffAsync(main, commit);
            if (diff.Length > MaxDiff)
                throw new AskOwnerException("the diff is too long for the reviewer");
            if (diff.Length == 0)
                throw new AskOwnerException("the main branch already has this change");
            await git.PrepareAsync(gate, commit);
            var checks = git.ChecksAsync(gate, Path.Combine(Folder(_stateFolder, item.Repo), $"issue-{item.Issue}"));
            var review = _outside.ReviewAsync(CheckFolder(project), issue, diff, _cts.Token);
            await Task.WhenAll(checks, review);
            reasons.AddRange(checks.Result.Select(c => $"check failed: {c}"));
            reasons.AddRange(review.Result.Select(p => $"reviewer: {p}"));
            if (reasons.Count > 0)
            {
                await FinishAsync(item, permit, MergeVerdict.Ask, reasons);
                return;
            }

            permit.Commit = commit;
            if (!_settings().AutoMerge)
            {
                await FinishAsync(item, permit, MergeVerdict.WouldMerge, []);
                return;
            }
            if (MergedLastDay() >= _settings().MaxMergesPerDay)
                throw new AskOwnerException($"{_settings().MaxMergesPerDay} merges in 24 hours is the limit");

            // The checks took minutes: look at everything that can have changed once more.
            reasons.AddRange(StillAllowed(permit, await _outside.IssueAsync(project, item.Issue, _cts.Token), working: true));
            if (await git.TreeAsync(worktree) != tree || File.GetLastWriteTimeUtc(resultFile) != permit.CheckedResult)
                reasons.Add("the agent went on working during the check");
            if (reasons.Count > 0)
            {
                await FinishAsync(item, permit, MergeVerdict.Ask, reasons);
                return;
            }
            // No await between this last look at your switches and the push.
            if (!_settings().AutoMerge || Find(item.Repo) is not { Enabled: true } || Permit(item.Repo, item.Issue) != permit)
                throw new AskOwnerException("switched off during the check");
            if (!await git.PushAsync(commit))
                continue; // main moved: check again on top of the new one

            permit.MergedAt = DateTime.UtcNow;
            await FinishAsync(item, permit, MergeVerdict.Merged, []);
            await CleanUpAsync(item, project, git, gate, worktree, tree);
            return;
        }
        throw new AskOwnerException($"the main branch moved {MaxTries} times during the check");
    }

    private static List<string> StillAllowed(MergePermit permit, IssueText issue, bool working = false)
    {
        var reasons = new List<string>();
        if (issue.Title != permit.Title || issue.Body != permit.Body)
            reasons.Add("the issue text changed after you allowed it");
        if (!issue.Open && working)
            reasons.Add("the issue was closed during the check");
        if (!issue.Has(AgentQueuePlanner.InputNeededLabel))
            reasons.Add("the agent does not wait for approval any more");
        return reasons;
    }

    private static string Message(AgentResult result, IssueText issue)
    {
        var title = result.CommitTitle.ReplaceLineEndings(" ").Trim();
        if (title.Length is 0 or > 100)
            title = issue.Title;
        return $"{title}\n\nMerged by Command Center after its checks, without a review by the owner.\n\nCloses #{issue.Number}\n\nCo-Authored-By: Claude <noreply@anthropic.com>";
    }

    private async Task FinishAsync(AgentItem item, MergePermit permit, MergeVerdict verdict, List<string> reasons)
    {
        permit.Verdict = verdict;
        permit.Reasons = reasons;
        var known = Permit(item.Repo, item.Issue) == permit;
        if (known || verdict == MergeVerdict.Merged)
        {
            _permits[Key(item.Repo, item.Issue)] = permit;
            Save(permit);
        }
        // From here the owner decides in the session, so the agent may publish after a yes.
        if (known && verdict != MergeVerdict.Merged)
            Hold(item.Repo, item.Issue, false);

        File.AppendAllText(Path.Combine(_stateFolder, "auto-merge.jsonl"),
            JsonSerializer.Serialize(new { time = DateTime.UtcNow, item.Repo, item.Issue, verdict = verdict.ToString(), reasons, permit.Commit }) + "\n");
        var name = $"{item.Repo[(item.Repo.LastIndexOf('/') + 1)..]} #{item.Issue}";
        var shortCommit = permit.Commit?[..Math.Min(9, permit.Commit.Length)];
        var (line, comment) = verdict switch
        {
            MergeVerdict.Merged => ($"Auto-merge: merged {name} as {shortCommit}", $"Merged by Command Center as {permit.Commit}. To undo it: `git revert {shortCommit}`."),
            MergeVerdict.WouldMerge => ($"Auto-merge: would merge {name}, the switch is off", "Auto-merge check: **would merge**. The switch is off, so the owner decides."),
            _ => ($"Auto-merge: {name} asks you: {string.Join("; ", reasons)}", "Auto-merge check: **asks the owner**.\n" + string.Join("\n", reasons.Select(r => $"- {r}"))),
        };
        if (verdict == MergeVerdict.Ask)
            _log.Warning(line);
        else
            _log.Success(line);
        await TryAsync($"comment on {name}", () => _outside.CommentAsync(Project(item.Repo), item.Issue, comment, _cts.Token));
    }

    /// <summary>After the push. A problem here changes nothing about the merge, it is only reported.</summary>
    private async Task CleanUpAsync(AgentItem item, AgentProjectSettings project, MergeRepo git, GateFile gate, string worktree, string tree)
    {
        await TryAsync($"close #{item.Issue}", () => _outside.CloseAsync(project, item.Issue, _cts.Token));
        await TryAsync($"clean up {worktree}", async () =>
        {
            await _outside.StopSessionAsync(project, item.SessionId!, _cts.Token);
            await git.CleanUpAsync(gate, worktree, tree);
            Hold(item.Repo, item.Issue, false); // only now: the agent cannot push any more
            File.Delete(ResultFile(item.Repo, item.Issue));
        });
    }

    private async Task TryAsync(string what, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (IsProblem(ex))
        {
            _log.Error($"Auto-merge: could not {what}: {ex.Message}");
        }
    }

    private static bool IsProblem(Exception ex) => ex is InvalidOperationException or TimeoutException or JsonException
        or KeyNotFoundException or IOException or UnauthorizedAccessException or AskOwnerException;

    private int MergedLastDay() => _permits.Values.Count(p => p.MergedAt > DateTime.UtcNow.AddDays(-1));

    private MergeRepo Git(AgentProjectSettings project) => new(project, CheckFolder(project), _cts.Token);

    private string CheckFolder(AgentProjectSettings project) => Path.Combine(_checkFolder, Slug(project.Repo));

    private AgentProjectSettings Project(string repo) =>
        Find(repo) ?? throw new InvalidOperationException($"{repo} is not in agentQueue.projects");

    private AgentProjectSettings? Find(string repo) =>
        _settings().Projects.FirstOrDefault(p => string.Equals(p.Repo, repo, StringComparison.OrdinalIgnoreCase));

    private static (string, int) Key(string repo, int issue) => (repo.ToLowerInvariant(), issue);

    /// <summary>"Me/My-App" → "me-my-app". The plugin's hook makes the same name from the address of origin.</summary>
    internal static string Slug(string repo) => repo.ToLowerInvariant().Replace('/', '-');

    private static string Folder(string root, string repo)
    {
        var folder = Path.Combine(root, Slug(repo));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private string PermitFile(string repo, int issue) => Path.Combine(Folder(_stateFolder, repo), $"issue-{issue}.json");
    private string ResultFile(string repo, int issue) => Path.Combine(Folder(_agentFolder, repo), $"issue-{issue}.json");

    private void Hold(string repo, int issue, bool on)
    {
        var file = Path.Combine(Folder(_agentFolder, repo), $"issue-{issue}.hold");
        if (on)
            File.WriteAllText(file, "");
        else
            File.Delete(file);
    }

    private void Save(MergePermit permit) =>
        File.WriteAllText(PermitFile(permit.Repo, permit.Issue), JsonSerializer.Serialize(permit, SettingsStore.JsonOptions));

    private void Load()
    {
        Directory.CreateDirectory(_stateFolder);
        foreach (var file in Directory.EnumerateFiles(_stateFolder, "issue-*.json", SearchOption.AllDirectories))
        {
            try
            {
                if (JsonSerializer.Deserialize<MergePermit>(File.ReadAllText(file), SettingsStore.JsonOptions) is { Repo.Length: > 0 } permit)
                    _permits[Key(permit.Repo, permit.Issue)] = permit;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                _log.Warning($"Auto-merge: {Path.GetFileName(file)} cannot be read, so that issue is not allowed.");
            }
        }
    }

    public void Dispose() => _cts.Cancel();
}
