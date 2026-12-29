using System.Windows;
using CommandCenter.Core;
using CommandCenter.ViewModels;

namespace CommandCenter;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\CommandCenter.SingleInstance";
    private const string ShowEventName = @"Local\CommandCenter.Show";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWait;
    private AppHost? _host;
    private TrayIcon? _tray;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out var isFirst);
        if (!isFirst)
        {
            // Already running: ask that instance to show its window, then quit.
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existing))
            {
                existing.Set();
                existing.Dispose();
            }
            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent,
            (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        DispatcherUnhandledException += (_, args) =>
        {
            _host?.Log.Error($"Unexpected error: {args.Exception.Message}");
            args.Handled = true;
        };

        _host = new AppHost();
        _host.OpenRequested += ShowWindow;
        _host.Reload();
        _host.AgentQueue.Start();
        _host.Log.Info("Command Center started.");

        _window = new MainWindow(new MainViewModel(_host));
        _tray = new TrayIcon(_host, ShowWindow, ExitApp);

        var startInTray = e.Args.Contains(Autostart.TrayArgument, StringComparer.OrdinalIgnoreCase);
        if (!startInTray)
            ShowWindow();
    }

    private void ShowWindow()
    {
        if (_window == null)
            return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
        _window.FocusProjectSearch();
    }

    private void ExitApp()
    {
        _window?.AllowClose();
        _window?.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showWait?.Unregister(null);
        _showEvent?.Dispose();
        _tray?.Dispose();
        _host?.Dispose();
        if (_host != null)
            _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
