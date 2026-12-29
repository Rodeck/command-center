using System.Text.Json;
using CommandCenter.Core;
using CommandCenter.Settings;

namespace CommandCenter.Features.AgentQueue;

/// <summary>
/// Shows the agents that work on GitHub issues and, when switched on, starts new ones for issues with the ready label.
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
    private readonly Action<string> _switchOff;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Dictionary<int, DateTime> _starting = [];
    private IReadOnlyList<QueueIssue> _issues = [];
    private DateTime _issuesReadAt = DateTime.MinValue;
    private bool _viewed;

    /// <param name="switchOff">Turns the queue off (and saves that) with the reason. Called when a start goes wrong.</param>
    public AgentQueueService(ActivityLog log, Func<AgentQueueSettings> settings, IAgentCommands commands, Action<string> switchOff)
    {
        _log = log;
        _settings = settings;
        _commands = commands;
        _switchOff = switchOff;
    }

    public IReadOnlyList<AgentItem> Items { get; private set; } = [];

    /// <summary>The last read problem, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Raised on the UI thread after each read.</summary>
    public event Action? Changed;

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
        _issuesReadAt = DateTime.MinValue;
        if (_wake.CurrentCount == 0)
            _wake.Release();
    }

    public void Attach(string sessionId) => Try(() => _commands.Attach(_settings(), sessionId));

    public void OpenIssue(int issue) => Try(() => _commands.OpenIssue(_settings(), issue));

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

    /// <summary>One read, and at most one start.</summary>
    internal async Task TickAsync(DateTime now)
    {
        var settings = _settings();
        if (!settings.IsConfigured)
        {
            SetError("set agentQueue.repo and agentQueue.folder in settings.json");
            return;
        }
        try
        {
            if (now - _issuesReadAt >= IssuePoll)
                await ReadIssuesAsync(settings, now);
            await ReadSessionsAsync(settings, now);
            SetError(null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException or KeyNotFoundException)
        {
            SetError(ex.Message); // old data: show it, but start nothing
            return;
        }

        if (settings.Enabled && Pick(settings) != null)
            await StartNextAsync(settings, now);
    }

    private AgentItem? Pick(AgentQueueSettings s) => AgentQueuePlanner.Next(Items, s.MaxWorking, s.MaxOpen);

    private async Task ReadIssuesAsync(AgentQueueSettings settings, DateTime now)
    {
        _issues = AgentQueuePlanner.ParseIssues(await _commands.ListIssuesAsync(settings, _cts.Token));
        _issuesReadAt = now;
    }

    private async Task ReadSessionsAsync(AgentQueueSettings settings, DateTime now)
    {
        var sessions = AgentQueuePlanner.ParseSessions(await _commands.ListSessionsAsync(settings, _cts.Token)).ToList();

        foreach (var (issue, startedAt) in _starting.ToList())
        {
            // A small margin: the session's own start time can be a moment before this app's.
            if (sessions.Any(s => s.Issue == issue && s.StartedAt >= startedAt - TimeSpan.FromSeconds(10)))
                _starting.Remove(issue);
            else if (now - startedAt > StartGrace)
            {
                _starting.Remove(issue);
                _switchOff($"the agent for #{issue} was started but is not in Claude's list. Check `claude agents`");
            }
            else
            {
                // Not listed yet: it already takes a place.
                sessions.RemoveAll(s => s.Issue == issue);
                sessions.Add(new AgentSession("", issue, "working", null, null, startedAt));
            }
        }

        Items = AgentQueuePlanner.BuildItems(sessions, _issues, settings.ReadyLabel);
        Changed?.Invoke();
    }

    private async Task StartNextAsync(AgentQueueSettings settings, DateTime now)
    {
        // Labels may be up to a minute old: read them again right before a start.
        AgentItem next;
        try
        {
            await ReadIssuesAsync(settings, now);
            await ReadSessionsAsync(settings, now);
            if (!_settings().Enabled || Pick(_settings()) is not { } item)
                return;
            next = item;
            // Take the issue first. If this fails, nothing was started.
            await _commands.SetLabelsAsync(settings, next.Issue, AgentQueuePlanner.InProgressLabel, settings.ReadyLabel, _cts.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException or KeyNotFoundException)
        {
            SetError(ex.Message);
            return;
        }

        try
        {
            await _commands.StartAsync(settings, next.Issue, _cts.Token);
            _starting[next.Issue] = now;
            _log.Success($"Agents: started #{next.Issue} {next.Title}");
        }
        catch (TimeoutException ex)
        {
            // It may run or not, so the labels stay as they are.
            _switchOff($"#{next.Issue}: {ex.Message}. Check `claude agents`");
        }
        catch (InvalidOperationException ex)
        {
            _switchOff($"#{next.Issue} did not start: {ex.Message}");
            try
            {
                await _commands.SetLabelsAsync(settings, next.Issue, settings.ReadyLabel, AgentQueuePlanner.InProgressLabel, _cts.Token);
            }
            catch (Exception label) when (label is InvalidOperationException or TimeoutException)
            {
                _log.Error($"Agents: could not put the label back on #{next.Issue}: {label.Message}");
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
            _log.Warning($"Agents: {error}");
        else
            _log.Info("Agents: reading works again.");
        Error = error;
        Changed?.Invoke();
    }

    public void Dispose() => _cts.Cancel(); // not disposed: the loop may still be waiting on its token
}
