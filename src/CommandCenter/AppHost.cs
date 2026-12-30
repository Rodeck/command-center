using System.IO;
using System.Security.Cryptography;
using CommandCenter.Core;
using CommandCenter.Displays;
using CommandCenter.Features.AgentQueue;
using CommandCenter.Features.ClaudeStatus;
using CommandCenter.Features.EnchNotes;
using CommandCenter.Features.MonitorSwitch;
using CommandCenter.Features.PhoneDashboard;
using CommandCenter.Features.ProjectLauncher;
using CommandCenter.Settings;
using Microsoft.Win32;

namespace CommandCenter;

/// <summary>Owns settings, services, actions and global shortcuts. One per app run.</summary>
public sealed class AppHost : IDisposable
{
    private readonly GlobalHotkeys _hotkeys = new();
    private string? _settingsError;
    private RemoteControlServer? _remote;

    public AppHost()
    {
        Store = new SettingsStore(SettingsStore.DefaultPath);
        Log = new ActivityLog(Path.Combine(Path.GetDirectoryName(Store.FilePath)!, "logs", "app.log"));
        Ddc = new DdcService();
        Monitors = new MonitorSwitchService(Ddc, Log, new HttpCaller(Log), () => Settings);
        ClaudeStatus = new ClaudeStatusWatcher(ClaudeStatusWatcher.DefaultDir, Log);
        Projects = new ProjectLauncherService(Log, () => Settings.Projects);
        Stats = new RemoteStatsService(Log, () => Settings.PhoneDashboard.Stats);
        EnchAuth = new EnchNotesAuth(Log, Path.Combine(Path.GetDirectoryName(Store.FilePath)!, "enchnotes-token.json"));
        Tasks = new EnchTasksService(Log, EnchAuth, () => Settings.EnchNotes);
        AgentQueue = new AgentQueueService(Log, () => Settings.AgentQueue, new AgentCommands(), (repo, reason) =>
        {
            UpdateAgentQueue(s =>
            {
                foreach (var project in s.Projects.Where(p => string.Equals(p.Repo, repo, StringComparison.OrdinalIgnoreCase)))
                    project.Enabled = false;
            });
            Log.Error($"Agents: {repo} switched off: {reason}.");
        });

        var folder = Path.GetDirectoryName(Store.FilePath)!;
        AutoMerge = new AutoMergeService(Log, () => Settings.AgentQueue, new AutoMergeOutside(), Path.Combine(folder, "agents"),
            AutoMergeService.DefaultAgentFolder,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CommandCenter", "checks"));
        AgentQueue.Starting += AutoMerge.Starting;
        AgentQueue.Changed += () => _ = AutoMerge.LookAsync(AgentQueue.Items);

        _hotkeys.Pressed += id => _ = RunActionAsync(id);
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    public SettingsStore Store { get; }
    public ActivityLog Log { get; }
    public DdcService Ddc { get; }
    public MonitorSwitchService Monitors { get; }
    public ClaudeStatusWatcher ClaudeStatus { get; }
    public ProjectLauncherService Projects { get; }
    public RemoteStatsService Stats { get; }
    public EnchNotesAuth EnchAuth { get; }
    public EnchTasksService Tasks { get; }
    public AgentQueueService AgentQueue { get; }
    public AutoMergeService AutoMerge { get; }
    public AppSettings Settings { get; private set; } = AppSettings.CreateDefault();

    public IReadOnlyList<AppAction> Actions { get; private set; } = [];

    /// <summary>Action id → shortcut text, only for shortcuts that registered successfully.</summary>
    public IReadOnlyDictionary<string, string> Shortcuts { get; private set; } = new Dictionary<string, string>();

    /// <summary>Raised after settings, actions and shortcuts were (re)loaded.</summary>
    public event Action? Reloaded;

    public void Reload()
    {
        (Settings, _settingsError) = Store.Load();
        if (_settingsError != null)
            Log.Error(_settingsError);

        Actions = BuildActions(Settings);
        Shortcuts = RegisterShortcuts(Settings);
        ClaudeStatus.SetEnabled(Settings.ClaudeStatus.Enabled);
        RestartRemoteControl();

        try
        {
            Autostart.Apply(Settings.StartWithWindows);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Error($"Cannot update 'start with Windows': {ex.Message}");
        }

        Reloaded?.Invoke();
    }

    public async Task RunActionAsync(string actionId)
    {
        var action = Actions.FirstOrDefault(a => a.Id == actionId);
        if (action == null)
        {
            Log.Error($"Unknown action '{actionId}'. Check the hotkeys in settings.json.");
            return;
        }

        try
        {
            await action.Run();
        }
        catch (Exception ex)
        {
            Log.Error($"{action.Title} failed: {ex.Message}");
        }
    }

    public void SetStartWithWindows(bool enabled)
    {
        if (_settingsError != null)
        {
            Log.Warning("Settings file has errors, so it was not changed. Fix it and press Reload.");
            return;
        }

        Settings.StartWithWindows = enabled;
        Store.Save(Settings);
        Autostart.Apply(enabled);
        Log.Info(enabled ? "Command Center will start with Windows." : "Command Center will not start with Windows.");
    }

    /// <summary>Raised when the queue switch or limits changed.</summary>
    public event Action? AgentQueueSettingsChanged;

    /// <summary>Changes the queue settings and saves them.</summary>
    public void UpdateAgentQueue(Action<AgentQueueSettings> change, string? message = null)
    {
        change(Settings.AgentQueue);
        if (_settingsError == null)
            Store.Save(Settings);
        else
            Log.Warning("Settings file has errors, so this change is not saved. Fix it and press Reload.");
        if (message != null)
            Log.Info(message);
        AgentQueueSettingsChanged?.Invoke();
        AgentQueue.Refresh();
    }

    public const string OpenActionId = "app.open";

    /// <summary>Raised by the "app.open" action (e.g. its shortcut). The app shows its window.</summary>
    public event Action? OpenRequested;

    private List<AppAction> BuildActions(AppSettings settings) =>
        new[]
        {
            new AppAction(OpenActionId, "Open Command Center", "Show this window", () =>
            {
                OpenRequested?.Invoke();
                return Task.CompletedTask;
            }),
        }
        .Concat(settings.MonitorProfiles
            .Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .Select(p => new AppAction(
                $"monitors.{p.Id}",
                string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name,
                string.Join("  ·  ", p.Targets.Select(t => t.Describe())
                    .Concat(p.Requests.Select(r => $"{r.Method.ToUpperInvariant()} {r.Url}"))),
                () => Monitors.ApplyProfileAsync(p.Id))))
            .Concat(settings.EnchNotes.IsOn
                ? [new AppAction("enchnotes.connect", "Connect EnchNotes", $"Sign in to {settings.EnchNotes.Server} in the browser",
                    async () =>
                    {
                        await EnchAuth.SignInAsync(settings.EnchNotes.Server, CancellationToken.None);
                        Tasks.Refresh();
                    })]
                : Array.Empty<AppAction>())
            .ToList();

    private Dictionary<string, string> RegisterShortcuts(AppSettings settings)
    {
        _hotkeys.UnregisterAll();
        var result = new Dictionary<string, string>();

        foreach (var binding in settings.Hotkeys)
        {
            if (!HotkeyGesture.TryParse(binding.Keys, out var gesture, out var error))
            {
                Log.Error(error!);
                continue;
            }
            if (Actions.All(a => a.Id != binding.Action))
            {
                Log.Error($"Shortcut {gesture} points to unknown action '{binding.Action}'.");
                continue;
            }
            if (!_hotkeys.Register(gesture!, binding.Action))
            {
                Log.Error($"Shortcut {gesture} is already used by another app.");
                continue;
            }
            result[binding.Action] = gesture!.ToString();
        }
        return result;
    }

    private void RestartRemoteControl()
    {
        _remote?.Dispose();
        _remote = null;

        var remote = Settings.RemoteControl;
        if (!remote.Enabled)
            return;

        if (string.IsNullOrWhiteSpace(remote.Token))
        {
            if (_settingsError != null)
            {
                Log.Warning("Remote control is off: settings file has errors, so no token could be saved.");
                return;
            }
            remote.Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            Store.Save(Settings);
            Log.Info("Remote control: created a token in settings.json (remoteControl.token).");
        }

        _remote = RemoteControlServer.TryStart(
            remote.Port,
            remote.Token,
            id => Settings.MonitorProfiles.Any(p => p.Id == id),
            id => RunActionAsync($"monitors.{id}"),
            () =>
            {
                Stats.MarkViewed();
                Tasks.MarkViewed();
                return DashboardData.ClaudeJson(
                    ClaudeStatus.Summary, ClaudeStatus.Enabled, DateTime.UtcNow,
                    UserIdle.Get(), Settings.PhoneDashboard.ScreenOffAfterIdleSeconds, Stats.Current, Tasks.Current);
            },
            Log);
        if (_remote != null)
            Log.Info($"Phone dashboard: {string.Join(" or ", LanAddresses().Select(ip => $"http://{ip}:{_remote.Port}/"))}");
    }

    /// <summary>IPv4 addresses of network cards that are up and have a gateway (skips WSL and VirtualBox adapters).</summary>
    private static IEnumerable<string> LanAddresses() =>
        System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .Select(n => n.GetIPProperties())
            .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
            .SelectMany(p => p.UnicastAddresses)
            .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .Select(a => a.Address.ToString())
            .DefaultIfEmpty(Environment.MachineName);

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Ddc.InvalidateCache();

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _remote?.Dispose();
        Monitors.Dispose();
        ClaudeStatus.Dispose();
        Stats.Dispose();
        Tasks.Dispose();
        AgentQueue.Dispose();
        AutoMerge.Dispose();
        _hotkeys.Dispose();
    }
}
