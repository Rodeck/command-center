using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using CommandCenter.Features.AgentQueue;
using CommandCenter.Settings;

namespace CommandCenter.ViewModels;

public sealed class AgentRow(AgentItem item, ICommand attach, ICommand openIssue, string? merge = null, ICommand? toggleMerge = null, bool allowed = false)
{
    public string Number { get; } = $"#{item.Issue}";
    public string Title { get; } = item.Title ?? "";
    public AgentState State { get; } = item.State;
    public string Detail { get; } = $"{item.Repo[(item.Repo.LastIndexOf('/') + 1)..]}  ·  {item.Detail}" +
        (item.StartedAt is { } t && item.State != AgentState.Queued ? $"  ·  started {t.ToLocalTime():HH:mm}" : "");

    /// <summary>False while the issue is only in the queue, or its session is not listed yet.</summary>
    public bool CanAttach { get; } = !string.IsNullOrEmpty(item.SessionId);
    public ICommand Attach { get; } = attach;
    public ICommand OpenIssue { get; } = openIssue;

    private readonly bool _active = item.State is AgentState.Queued or AgentState.Working or AgentState.NeedsYou;

    /// <summary>What auto-merge says about the issue: its state, or why it is not possible. Null = you can allow it.</summary>
    public string? Merge => !allowed && _active && item.NoMerge is { } reason ? $"auto-merge: not possible, {reason}" : merge;
    public ICommand? ToggleMerge { get; } = toggleMerge;
    public bool CanToggleMerge { get; } = toggleMerge != null && item.State is AgentState.Queued or AgentState.Working or AgentState.NeedsYou
        && (allowed || item.NoMerge == null);
    public string ToggleMergeText { get; } = allowed ? "Ask me" : "Allow merge";
}

/// <summary>One project: its switch, and the GitHub label that puts an issue in the queue. A click copies the label.</summary>
public sealed class AgentProjectRow : ObservableObject
{
    private readonly AppHost _host;

    public AgentProjectRow(AppHost host, AgentProjectSettings settings)
    {
        _host = host;
        Settings = settings;
        CopyLabel = new RelayCommand(Copy);
    }

    public AgentProjectSettings Settings { get; }
    public string Name => Settings.Name;
    public string Repo => Settings.Repo;
    public string ReadyLabel => Settings.ReadyLabel;
    public ICommand CopyLabel { get; }
    public string CopyResult { get; private set; } = "";

    public bool Enabled
    {
        get => Settings.Enabled;
        set => _host.UpdateAgentQueue(_ => Settings.Enabled = value,
            value ? $"Agents: {Name} is on." : $"Agents: {Name} is off. Running agents go on.");
    }

    public void RaiseEnabled() => Raise(nameof(Enabled));

    private async void Copy()
    {
        try
        {
            Clipboard.SetDataObject(ReadyLabel, copy: true);
            CopyResult = "Copied";
        }
        catch (ExternalException)
        {
            CopyResult = "Could not copy: another app is using the clipboard"; // it is locked for a moment
        }
        Raise(nameof(CopyResult));
        await Task.Delay(2000);
        CopyResult = "";
        Raise(nameof(CopyResult));
    }
}

/// <summary>The AGENTS section: queue switch, the two limits, the projects, and one row per issue.</summary>
public sealed class AgentQueueViewModel : ObservableObject
{
    private const int Highest = 9;
    private readonly AppHost _host;
    private IReadOnlyList<AgentItem> _shown = [];

    public AgentQueueViewModel(AppHost host)
    {
        _host = host;
        FewerWorking = new RelayCommand(() => MaxWorking--);
        MoreWorking = new RelayCommand(() => MaxWorking++);
        FewerOpen = new RelayCommand(() => MaxOpen--);
        MoreOpen = new RelayCommand(() => MaxOpen++);
        Refresh = new RelayCommand(_host.AgentQueue.Refresh);

        _host.AgentQueue.Changed += Load;
        _host.AutoMerge.Changed += () =>
        {
            _shown = []; // the rows also show the merge state
            Load();
        };
        _host.AgentQueueSettingsChanged += RaiseSettings;
        _host.Reloaded += RaiseSettings;
        RaiseSettings();
        Load();
    }

    public ObservableCollection<AgentRow> Rows { get; } = [];
    public ObservableCollection<AgentProjectRow> Projects { get; } = [];
    public ICommand FewerWorking { get; }
    public ICommand MoreWorking { get; }
    public ICommand FewerOpen { get; }
    public ICommand MoreOpen { get; }
    public ICommand Refresh { get; }

    public bool Enabled
    {
        get => _host.Settings.AgentQueue.Enabled;
        set => _host.UpdateAgentQueue(s => s.Enabled = value, value ? "Agent queue is on." : "Agent queue is off. Running agents go on.");
    }

    public int MaxWorking
    {
        get => _host.Settings.AgentQueue.MaxWorking;
        private set => _host.UpdateAgentQueue(s =>
        {
            s.MaxWorking = Math.Clamp(value, 1, Highest);
            s.MaxOpen = Math.Max(s.MaxOpen, s.MaxWorking);
        });
    }

    public int MaxOpen
    {
        get => _host.Settings.AgentQueue.MaxOpen;
        private set => _host.UpdateAgentQueue(s => s.MaxOpen = Math.Clamp(value, s.MaxWorking, Highest));
    }

    public string? Error => _host.AgentQueue.Error;
    public bool IsEmpty => Rows.Count == 0;

    public string Summary
    {
        get
        {
            int Count(AgentState state) => _shown.Count(i => i.State == state);
            return $"{Count(AgentState.Working)} working  ·  {Count(AgentState.NeedsYou)} need you  ·  {Count(AgentState.Queued)} in the queue";
        }
    }

    private void Load()
    {
        var items = _host.AgentQueue.Items;
        if (_shown.Count == 0 || !_shown.SequenceEqual(items))
        {
            _shown = items;
            Rows.Clear();
            foreach (var item in items)
            {
                Rows.Add(new AgentRow(item,
                    new RelayCommand(() => _host.AgentQueue.Attach(item)),
                    new RelayCommand(() => _host.AgentQueue.OpenIssue(item)),
                    _host.AutoMerge.Describe(item.Repo, item.Issue),
                    new RelayCommand(() => ToggleMerge(item)),
                    _host.AutoMerge.Permit(item.Repo, item.Issue) != null));
            }
        }
        Raise(nameof(Summary));
        Raise(nameof(IsEmpty));
        Raise(nameof(Error));
    }

    private void ToggleMerge(AgentItem item)
    {
        if (_host.AutoMerge.Permit(item.Repo, item.Issue) != null)
            _host.AutoMerge.Disallow(item.Repo, item.Issue);
        else
            _ = _host.AutoMerge.AllowAsync(item.Repo, item.Issue); // reports problems in ACTIVITY
    }

    /// <summary>The switch for merges without you.</summary>
    public bool AutoMerge
    {
        get => _host.Settings.AgentQueue.AutoMerge;
        set => _host.UpdateAgentQueue(s => s.AutoMerge = value, value
            ? "Auto-merge is on: allowed issues are merged when every check passes."
            : "Auto-merge is off: it only says what it would merge.");
    }

    private void RaiseSettings()
    {
        Raise(nameof(Enabled));
        Raise(nameof(MaxWorking));
        Raise(nameof(MaxOpen));
        Raise(nameof(AutoMerge));

        var projects = _host.Settings.AgentQueue.Projects;
        if (!Projects.Select(p => p.Settings).SequenceEqual(projects))
        {
            Projects.Clear();
            foreach (var project in projects)
                Projects.Add(new AgentProjectRow(_host, project));
        }
        foreach (var row in Projects)
            row.RaiseEnabled();
    }
}
