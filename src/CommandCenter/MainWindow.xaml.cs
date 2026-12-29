using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CommandCenter.Features.ProjectLauncher;
using CommandCenter.ViewModels;

namespace CommandCenter;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _allowClose;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        IsVisibleChanged += async (_, e) =>
        {
            _vm.SetWindowVisible(e.NewValue is true);
            if (e.NewValue is true)
            {
                _vm.RefreshProjects();
                await _vm.RefreshDisplaysAsync();
            }
        };
    }

    /// <summary>Puts the cursor in the project search box, with any old text selected.</summary>
    public void FocusProjectSearch() =>
        // After Show/Activate have finished, or WPF may move focus again.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            ProjectSearchBox.Focus();
            Keyboard.Focus(ProjectSearchBox);
            ProjectSearchBox.SelectAll();
        });

    private void ProjectSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                _vm.MoveProjectSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                _vm.MoveProjectSelection(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                if (_vm.OpenProject())
                    Hide();
                e.Handled = true;
                break;
            case Key.Escape:
                if (_vm.ProjectQuery.Length > 0)
                    _vm.ProjectQuery = "";
                else
                    Hide();
                e.Handled = true;
                break;
        }
    }

    private void ProjectItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: ProjectInfo project } && _vm.OpenProject(project))
            Hide();
    }

    /// <summary>Lets the next Close() really close (used on Exit). Otherwise closing hides to tray.</summary>
    public void AllowClose() => _allowClose = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Hide();
}
