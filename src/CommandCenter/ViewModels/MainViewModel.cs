using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using CommandCenter.Core;
using CommandCenter.Displays;
using CommandCenter.Features.ProjectLauncher;

namespace CommandCenter.ViewModels;

public sealed class ActionItem(string title, string subtitle, string? shortcut, ICommand run)
{
    public string Title { get; } = title;
    public string Subtitle { get; } = subtitle;
    public string? Shortcut { get; } = shortcut;
    public string[] ShortcutKeys { get; } = shortcut?.Split('+') ?? [];
    public ICommand Run { get; } = run;
}

public sealed class DisplayItem(DisplayInfo info)
{
    public string Name { get; } = string.IsNullOrEmpty(info.Model) ? "Unknown monitor" : info.Model;
    public string Device { get; } = info.Device.Replace(@"\\.\", "");
    public bool DdcSupported { get; } = info.DdcSupported;

    public string Input { get; } = info.CurrentInput is { } c ? InputNames.Describe(c) : "—";

    public string Status { get; } = info.DdcSupported ? "DDC/CI" : "No DDC/CI";

    public string Inputs { get; } = info.SupportedInputs.Count == 0
        ? ""
        : "Reports: " + string.Join(", ", info.SupportedInputs.Select(b => $"0x{b:X2}"));
}

public sealed class LogItem(LogEntry entry)
{
    public string Time { get; } = entry.Time.ToString("HH:mm:ss");
    public string Message { get; } = entry.Message;
    public LogLevel Level { get; } = entry.Level;
}

public sealed class MainViewModel : ObservableObject
{
    private const int MaxLogItems = 200;
    private const int MaxProjectResults = 8;
    private readonly AppHost _host;
    private string? _watchStatus;
    private bool _scanning;
    private bool _startWithWindows;
    private IReadOnlyList<ProjectInfo> _projects = [];
    private string _projectQuery = "";
    private ProjectInfo? _selectedProject;

    public MainViewModel(AppHost host)
    {
        _host = host;
        AgentQueue = new AgentQueueViewModel(host);

        RefreshDisplays = new AsyncCommand(RefreshDisplaysAsync);
        OpenSettingsFile = new RelayCommand(() => Process.Start(new ProcessStartInfo(_host.Store.FilePath) { UseShellExecute = true }));
        ReloadSettings = new RelayCommand(() => { _host.Reload(); _host.Log.Info("Settings reloaded."); });
        CancelWatch = new RelayCommand(() => { _host.Monitors.StopWatch(); _host.Log.Info("Return watch cancelled."); });

        foreach (var entry in _host.Log.Recent())
            Activity.Insert(0, new LogItem(entry));

        _host.Log.EntryAdded += e => OnUi(() =>
        {
            Activity.Insert(0, new LogItem(e));
            while (Activity.Count > MaxLogItems)
                Activity.RemoveAt(Activity.Count - 1);
        });
        _host.Monitors.WatchStatusChanged += s => OnUi(() => WatchStatus = s);
        _host.Reloaded += () => OnUi(LoadFromHost);

        LoadFromHost();
    }

    public AgentQueueViewModel AgentQueue { get; }
    public ObservableCollection<ActionItem> Actions { get; } = [];
    public ObservableCollection<DisplayItem> Displays { get; } = [];
    public ObservableCollection<LogItem> Activity { get; } = [];
    public ObservableCollection<ProjectInfo> ProjectResults { get; } = [];

    public ICommand RefreshDisplays { get; }
    public ICommand OpenSettingsFile { get; }
    public ICommand ReloadSettings { get; }
    public ICommand CancelWatch { get; }

    public string? WatchStatus
    {
        get => _watchStatus;
        private set => Set(ref _watchStatus, value);
    }

    /// <summary>Text in the project search box. Results update as you type.</summary>
    public string ProjectQuery
    {
        get => _projectQuery;
        set
        {
            if (Set(ref _projectQuery, value ?? ""))
                UpdateProjectResults();
        }
    }

    public ProjectInfo? SelectedProject
    {
        get => _selectedProject;
        set => Set(ref _selectedProject, value);
    }

    /// <summary>True when something is typed but no project matches.</summary>
    public bool NoProjectMatch => ProjectQuery.Trim().Length > 0 && ProjectResults.Count == 0;

    /// <summary>The agent list is read only while someone can see it (or the queue is on).</summary>
    public void SetWindowVisible(bool visible) => _host.AgentQueue.SetViewed(visible);

    /// <summary>Reads the project folders again (called each time the window is shown).</summary>
    public void RefreshProjects()
    {
        _projects = _host.Projects.ListProjects();
        UpdateProjectResults();
    }

    /// <summary>Moves the selection in the result list by <paramref name="step"/>, wrapping around.</summary>
    public void MoveProjectSelection(int step)
    {
        if (ProjectResults.Count == 0)
            return;
        var index = SelectedProject == null ? -1 : ProjectResults.IndexOf(SelectedProject);
        index = index < 0
            ? (step > 0 ? 0 : ProjectResults.Count - 1)
            : (index + step + ProjectResults.Count) % ProjectResults.Count;
        SelectedProject = ProjectResults[index];
    }

    /// <summary>Opens the given project (or the selected one) in VS Code. Returns false when nothing was opened.</summary>
    public bool OpenProject(ProjectInfo? project = null)
    {
        project ??= SelectedProject;
        if (project == null)
            return false;
        _host.Projects.Open(project);
        ProjectQuery = "";
        return true;
    }

    private void UpdateProjectResults()
    {
        ProjectResults.Clear();
        foreach (var project in ProjectSearch.Search(_projects, ProjectQuery, MaxProjectResults))
            ProjectResults.Add(project);
        SelectedProject = ProjectResults.FirstOrDefault();
        Raise(nameof(NoProjectMatch));
    }

    public bool Scanning
    {
        get => _scanning;
        private set => Set(ref _scanning, value);
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (Set(ref _startWithWindows, value))
                _host.SetStartWithWindows(value);
        }
    }

    public async Task RefreshDisplaysAsync()
    {
        Scanning = true;
        try
        {
            var displays = await _host.Ddc.ScanAsync();
            OnUi(() =>
            {
                Displays.Clear();
                foreach (var d in displays.OrderByDescending(d => d.DdcSupported).ThenBy(d => d.Model))
                    Displays.Add(new DisplayItem(d));
            });
        }
        finally
        {
            Scanning = false;
        }
    }

    private void LoadFromHost()
    {
        Actions.Clear();
        foreach (var action in _host.Actions)
        {
            var id = action.Id;
            Actions.Add(new ActionItem(
                action.Title,
                action.Subtitle,
                _host.Shortcuts.TryGetValue(id, out var keys) ? keys : null,
                new AsyncCommand(async () =>
                {
                    await _host.RunActionAsync(id);
                    await RefreshDisplaysAsync();
                })));
        }

        // Update the checkbox without writing settings again.
        _startWithWindows = _host.Settings.StartWithWindows;
        Raise(nameof(StartWithWindows));
    }

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }
}
