using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using CommandCenter.Features.AgentQueue;

namespace CommandCenter.ViewModels;

public sealed class AgentRow(AgentItem item, ICommand attach, ICommand openIssue)
{
    public string Number { get; } = $"#{item.Issue}";
    public string Title { get; } = item.Title ?? "";
    public AgentState State { get; } = item.State;
    public string Detail { get; } = item.StartedAt is { } t && item.State != AgentState.Queued
        ? $"{item.Detail}  ·  started {t.ToLocalTime():HH:mm}"
        : item.Detail;

    /// <summary>False while the issue is only in the queue, or its session is not listed yet.</summary>
    public bool CanAttach { get; } = !string.IsNullOrEmpty(item.SessionId);
    public ICommand Attach { get; } = attach;
    public ICommand OpenIssue { get; } = openIssue;
}

/// <summary>The AGENTS section: queue switch, the two limits, and one row per issue.</summary>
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
        CopyLabel = new RelayCommand(CopyReadyLabel);

        _host.AgentQueue.Changed += Load;
        _host.AgentQueueSettingsChanged += RaiseSettings;
        _host.Reloaded += RaiseSettings;
        Load();
    }

    public ObservableCollection<AgentRow> Rows { get; } = [];
    public ICommand FewerWorking { get; }
    public ICommand MoreWorking { get; }
    public ICommand FewerOpen { get; }
    public ICommand MoreOpen { get; }
    public ICommand Refresh { get; }
    public ICommand CopyLabel { get; }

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

    /// <summary>The GitHub label that puts an issue in the queue. Always shown, a click copies it.</summary>
    public string ReadyLabel => _host.Settings.AgentQueue.ReadyLabel;
    public string CopyResult { get; private set; } = "";

    public string Summary
    {
        get
        {
            int Count(AgentState state) => _shown.Count(i => i.State == state);
            return $"{Count(AgentState.Working)} working  ·  {Count(AgentState.NeedsYou)} need you  ·  {Count(AgentState.Queued)} in the queue";
        }
    }

    private async void CopyReadyLabel()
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

    private void Load()
    {
        var items = _host.AgentQueue.Items;
        if (!_shown.SequenceEqual(items))
        {
            _shown = items;
            Rows.Clear();
            foreach (var item in items)
            {
                Rows.Add(new AgentRow(item,
                    new RelayCommand(() => _host.AgentQueue.Attach(item.SessionId!)),
                    new RelayCommand(() => _host.AgentQueue.OpenIssue(item.Issue))));
            }
        }
        Raise(nameof(Summary));
        Raise(nameof(IsEmpty));
        Raise(nameof(Error));
    }

    private void RaiseSettings()
    {
        Raise(nameof(Enabled));
        Raise(nameof(MaxWorking));
        Raise(nameof(MaxOpen));
        Raise(nameof(ReadyLabel));
    }
}
