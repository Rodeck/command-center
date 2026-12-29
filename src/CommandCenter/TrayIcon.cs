using CommandCenter.Features.ClaudeStatus;
using WinForms = System.Windows.Forms;

namespace CommandCenter;

/// <summary>Notification-area icon with quick access to all actions. Also shows the Claude Code status.</summary>
public sealed class TrayIcon : IDisposable
{
    private const string ClaudeItemTag = "claude";
    private const int MaxTooltipLength = 127;

    private readonly AppHost _host;
    private readonly WinForms.NotifyIcon _icon;
    private readonly ClaudeTrayIcons _icons = new();
    private readonly WinForms.Timer _flashTimer = new();
    private readonly Action _open;
    private readonly Action _exit;
    private bool _flashOn;

    public TrayIcon(AppHost host, Action open, Action exit)
    {
        _host = host;
        _open = open;
        _exit = exit;

        _icon = new WinForms.NotifyIcon
        {
            Icon = _icons.Idle,
            Text = "Command Center",
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => _open();
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                _host.ClaudeStatus.Acknowledge();
        };

        _flashTimer.Tick += (_, _) =>
        {
            _flashOn = !_flashOn;
            _icon.Icon = _flashOn ? _icons.Alert : _icons.NeedsYou;
        };

        _host.Reloaded += OnReloaded;
        _host.ClaudeStatus.Changed += UpdateClaudeStatus;
        BuildMenu();
        UpdateClaudeStatus();
    }

    private void OnReloaded()
    {
        BuildMenu();
        UpdateClaudeStatus();
    }

    private void BuildMenu()
    {
        var menu = new WinForms.ContextMenuStrip();
        var openText = _host.Shortcuts.TryGetValue(AppHost.OpenActionId, out var openKeys)
            ? $"Open Command Center\t{openKeys}"
            : "Open Command Center";
        menu.Items.Add(openText, null, (_, _) => _open());
        menu.Items.Add(new WinForms.ToolStripSeparator());

        foreach (var action in _host.Actions.Where(a => a.Id != AppHost.OpenActionId))
        {
            var text = _host.Shortcuts.TryGetValue(action.Id, out var keys) ? $"{action.Title}\t{keys}" : action.Title;
            menu.Items.Add(text, null, (_, _) => _ = _host.RunActionAsync(action.Id));
        }

        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => _exit());
        menu.Opening += (_, _) => FillClaudeItems(menu);

        var old = _icon.ContextMenuStrip;
        _icon.ContextMenuStrip = menu;
        old?.Dispose();
    }

    /// <summary>Claude sessions go above "Exit", refreshed each time the menu opens.</summary>
    private void FillClaudeItems(WinForms.ContextMenuStrip menu)
    {
        foreach (var item in menu.Items.Cast<WinForms.ToolStripItem>().Where(i => Equals(i.Tag, ClaudeItemTag)).ToList())
        {
            menu.Items.Remove(item);
            item.Dispose();
        }

        var summary = _host.ClaudeStatus.Summary;
        if (!_host.ClaudeStatus.Enabled || summary.Sessions.Count == 0)
            return;

        var index = menu.Items.Count - 1; // before "Exit"
        var now = DateTime.UtcNow;
        var items = new List<WinForms.ToolStripItem>
        {
            new WinForms.ToolStripMenuItem("Claude Code") { Enabled = false },
        };
        items.AddRange(summary.Sessions.Select(s =>
            new WinForms.ToolStripMenuItem($"   {s.Project} — {Describe(s.State)} ({Ago(now - s.Since)})") { Enabled = false }));
        if (summary.Sessions.Any(s => s.State is ClaudeState.Done or ClaudeState.NeedsYou))
            items.Add(new WinForms.ToolStripMenuItem("   Mark as seen", null, (_, _) => _host.ClaudeStatus.Acknowledge()));
        items.Add(new WinForms.ToolStripSeparator());

        foreach (var item in items)
        {
            item.Tag = ClaudeItemTag;
            menu.Items.Insert(index++, item);
        }
    }

    private void UpdateClaudeStatus()
    {
        var summary = _host.ClaudeStatus.Summary;

        if (summary.Flash)
        {
            _flashTimer.Interval = Math.Clamp(_host.Settings.ClaudeStatus.FlashIntervalMs, 150, 5000);
            if (!_flashTimer.Enabled)
            {
                _flashOn = true;
                _icon.Icon = _icons.Alert;
                _flashTimer.Start();
            }
        }
        else
        {
            _flashTimer.Stop();
            _icon.Icon = _icons.For(summary.State);
        }

        _icon.Text = Tooltip(summary);
    }

    private static string Tooltip(ClaudeSummary summary)
    {
        var active = summary.Sessions.Where(s => s.State != ClaudeState.Idle).ToList();
        if (active.Count == 0)
            return "Command Center";

        var lines = active.Select(s => $"{s.Project}: {Describe(s.State)}");
        var text = "Claude — " + string.Join("\n", lines);
        return text.Length <= MaxTooltipLength ? text : text[..(MaxTooltipLength - 1)] + "…";
    }

    private static string Describe(ClaudeState state) => state switch
    {
        ClaudeState.NeedsYou => "needs you",
        ClaudeState.Working => "working",
        ClaudeState.Done => "done",
        _ => "idle",
    };

    private static string Ago(TimeSpan t) =>
        t.TotalMinutes < 1 ? "now" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min" : $"{(int)t.TotalHours} h";

    public void Dispose()
    {
        _host.Reloaded -= OnReloaded;
        _host.ClaudeStatus.Changed -= UpdateClaudeStatus;
        _flashTimer.Dispose();
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        _icons.Dispose();
    }
}
