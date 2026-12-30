using System.IO;
using System.Text.Json;
using CommandCenter.Core;
using CommandCenter.Settings;

namespace CommandCenter.Features.AgentQueue;

/// <summary>
/// Shows the agents that work on GitHub issues of your projects and, when switched on, starts new ones for issues with the ready label.
/// A problem in one project does not stop the others.
/// Reads only while the queue is on or the window is open. Runs on the UI thread (its commands are async).
/// It starts agents and nothing else: questions, approvals and merges stay between you and the agent.
/// </summary>
public sealed class AgentQueueService : IDisposable
{
    private static readonly TimeSpan SessionPoll = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IssuePoll = TimeSpan.FromSeconds(60);

    /// <summary>A started agent must be in Claude's list after this long.</summary>
    private static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(2);

    private readonly ActivityLog _log;
    private readonly Func<AgentQueueSettings> _settings;
    private readonly IAgentCommands _commands;
    private readonly Action<string, string> _switchOff;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Dictionary<string, ProjectState> _states = new(StringComparer.OrdinalIgnoreCase);
    private bool _viewed;

    /// <param name="switchOff">Turns one project off (and saves that): its repo and the reason. Called when a start goes wrong.</param>
    public AgentQueueService(ActivityLog log, Func<AgentQueueSettings> settings, IAgentCommands commands, Action<string, string> switchOff)
    {
        _log = log;
        _settings = settings;
        _commands = commands;
        _switchOff = switchOff;
    }

    public IReadOnlyList<AgentItem> Items { get; private set; } = [];

    /// <summary>The last read problems, one line per project, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Raised on the UI thread after each read.</summary>
    public event Action? Changed;

    /// <summary>Raised right before an agent starts: repo and issue.</summary>
    public event Action<string, int>? Starting;

    public void Start() => _ = LoopAsync();

    /// <summary>The window was shown or hidden.</summary>
    public void SetViewed(bool viewed)
    {
        _viewed = viewed;
        if (viewed)
            Refresh();
    }

    /// <summary>Reads everything again now.</summary>
    public void Refresh()
    {
        foreach (var state in _states.Values)
            state.IssuesReadAt = DateTime.MinValue;
        if (_wake.CurrentCount == 0)
            _wake.Release();
    }

    public void Attach(AgentItem item) => Try(() => _commands.Attach(Project(item.Repo), item.SessionId!));

    public void OpenIssue(AgentItem item) => Try(() => _commands.OpenIssue(Project(item.Repo), item.Issue));

    private AgentProjectSettings Project(string repo) =>
        Find(repo) ?? throw new InvalidOperationException($"{repo} is not in agentQueue.projects any more");

    private AgentProjectSettings? Find(string repo) =>
        _settings().Projects.FirstOrDefault(p => string.Equals(p.Repo, repo, StringComparison.OrdinalIgnoreCase));

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log.Error($"Agents: {ex.Message}");
        }
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                if (_viewed || _settings().Enabled)
                    await TickAsync(DateTime.UtcNow);
                await _wake.WaitAsync(SessionPoll, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                SetError(ex.Message);
            }
        }
    }

    /// <summary>One read of every project, and at most one start.</summary>
    internal async Task TickAsync(DateTime now)
    {
        var projects = ReadableProjects(out var problems);
        await Task.WhenAll(projects.Select(p => ReadAsync(p, now)));
        BuildItems();
        problems.AddRange(projects.Where(p => State(p).Error != null).Select(p => $"{p.Name}: {State(p).Error}"));
        SetError(problems.Count == 0 ? null : string.Join("\n", problems));

        if (_settings().Enabled && Pick() is { } next)
            await StartAsync(Project(next.Repo), now);
    }

    /// <summary>Projects with usable settings. The others are only reported.</summary>
    private List<AgentProjectSettings> ReadableProjects(out List<string> problems)
    {
        problems = [];
        var all = _settings().Projects;
        if (all.Count == 0)
            problems.Add("add a project to agentQueue.projects in settings.json");

        var good = new List<AgentProjectSettings>();
        foreach (var project in all)
        {
            if (AgentQueuePlanner.SettingsError(project, good) is { } error)
                problems.Add($"{(project.Name.Length > 0 ? project.Name : "a project")}: {error}");
            else
                good.Add(project);
        }
        foreach (var gone in _states.Keys.Where(repo => !good.Any(p => string.Equals(p.Repo, repo, StringComparison.OrdinalIgnoreCase))).ToList())
            _states.Remove(gone);
        return good;
    }

    private ProjectState State(AgentProjectSettings project)
    {
        if (!_states.TryGetValue(project.Repo, out var state))
            _states[project.Repo] = state = new ProjectState();
        return state;
    }

    /// <summary>
    /// Reads one project. On a problem its old data stays: it is still shown and counted for the limits, but
    /// nothing starts there.
    /// </summary>
    private async Task ReadAsync(AgentProjectSettings project, DateTime now, bool issuesNow = false)
    {
        var state = State(project);
        string? error = null;
        try
        {
            if (issuesNow || now - state.IssuesReadAt >= IssuePoll)
            {
                state.Issues = AgentQueuePlanner.ParseIssues(await _commands.ListIssuesAsync(project, _cts.Token));
                state.IssuesReadAt = now;
            }
        }
        catch (Exception ex) when (IsReadProblem(ex))
        {
            error = ex.Message;
        }
        try
        {
            // Also after a GitHub problem: the running agents must be counted.
            var sessions = AgentQueuePlanner.ParseSessions(await _commands.ListSessionsAsync(project, _cts.Token)).ToList();
            AddStarting(project, state, sessions, now);
            state.Sessions = sessions;
        }
        catch (Exception ex) when (IsReadProblem(ex))
        {
            error ??= ex.Message;
        }
        state.Error = error;
    }

    private static bool IsReadProblem(Exception ex) =>
        ex is InvalidOperationException or TimeoutException or JsonException or KeyNotFoundException;

    /// <summary>An agent that was started but is not in Claude's list yet already takes a place.</summary>
    private void AddStarting(AgentProjectSettings project, ProjectState state, List<AgentSession> sessions, DateTime now)
    {
        foreach (var (issue, startedAt) in state.Starting.ToList())
        {
            // A small margin: the session's own start time can be a moment before this app's.
            if (sessions.Any(s => s.Issue == issue && s.StartedAt >= startedAt - TimeSpan.FromSeconds(10)))
                state.Starting.Remove(issue);
            else if (now - startedAt > StartGrace)
            {
                state.Starting.Remove(issue);
                _switchOff(project.Repo, $"the agent for #{issue} was started but is not in Claude's list. Check `claude agents`");
            }
            else
            {
                sessions.RemoveAll(s => s.Issue == issue);
                sessions.Add(new AgentSession("", issue, "working", null, null, startedAt));
            }
        }
    }

    private void BuildItems()
    {
        Items = AgentQueuePlanner.BuildItems(_settings().Projects
            .Where(p => _states.ContainsKey(p.Repo))
            .DistinctBy(p => p.Repo, StringComparer.OrdinalIgnoreCase)
            .Select(p => new ProjectWork(p.Repo, State(p).Sessions, State(p).Issues, p.ReadyLabel, CanStart(p.Repo),
                File.Exists(Path.Combine(p.Folder, GateFile.RepoPath))))
            .ToList());
        Changed?.Invoke();
    }

    private bool CanStart(string repo) =>
        Find(repo) is { Enabled: true } && _states.TryGetValue(repo, out var state) && state.Error == null;

    private AgentItem? Pick() => AgentQueuePlanner.Next(Items, _settings().MaxWorking, _settings().MaxOpen, CanStart);

    private async Task StartAsync(AgentProjectSettings project, DateTime now)
    {
        // Labels may be up to a minute old: read them again right before a start.
        await ReadAsync(project, now, issuesNow: true);
        BuildItems();
        // The best issue can now be one of another project: the next read starts that one.
        if (!_settings().Enabled || Pick() is not { } next || !string.Equals(next.Repo, project.Repo, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            // Take the issue first. If this fails, nothing was started.
            await _commands.SetLabelsAsync(project, next.Issue, AgentQueuePlanner.InProgressLabel, project.ReadyLabel, _cts.Token);
        }
        catch (Exception ex) when (IsReadProblem(ex))
        {
            State(project).Error = ex.Message;
            SetError($"{project.Name}: {ex.Message}");
            return;
        }

        try
        {
            Starting?.Invoke(project.Repo, next.Issue);
            await _commands.StartAsync(project, next.Issue, _cts.Token);
            State(project).Starting[next.Issue] = now;
            _log.Success($"Agents: started {project.Name} #{next.Issue} {next.Title}");
        }
        catch (TimeoutException ex)
        {
            // It may run or not, so the labels stay as they are.
            _switchOff(project.Repo, $"#{next.Issue}: {ex.Message}. Check `claude agents`");
        }
        catch (InvalidOperationException ex)
        {
            _switchOff(project.Repo, $"#{next.Issue} did not start: {ex.Message}");
            try
            {
                await _commands.SetLabelsAsync(project, next.Issue, project.ReadyLabel, AgentQueuePlanner.InProgressLabel, _cts.Token);
            }
            catch (Exception label) when (label is InvalidOperationException or TimeoutException)
            {
                _log.Error($"Agents: could not put the label back on {project.Name} #{next.Issue}: {label.Message}");
            }
        }
        Refresh();
    }

    private void SetError(string? error)
    {
        if (error == Error)
            return;
        // Log a problem once, and once when it is fixed, not every read.
        if (error != null)
            _log.Warning($"Agents: {error.Replace("\n", "; ")}");
        else
            _log.Info("Agents: reading works again.");
        Error = error;
        Changed?.Invoke();
    }

    /// <summary>What is known about one project between reads.</summary>
    private sealed class ProjectState
    {
        public IReadOnlyList<QueueIssue> Issues { get; set; } = [];
        public DateTime IssuesReadAt { get; set; } = DateTime.MinValue;
        public IReadOnlyList<AgentSession> Sessions { get; set; } = [];
        public Dictionary<int, DateTime> Starting { get; } = [];
        public string? Error { get; set; }
    }

    public void Dispose() => _cts.Cancel(); // not disposed: the loop may still be waiting on its token
}
