using System.IO;
using System.Windows.Input;
using CommandCenter.Core;
using CommandCenter.Settings;

namespace CommandCenter.Tests;

public class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cc-tests-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_dir, "settings.json");

    [Fact]
    public void Creates_default_file_and_round_trips_hex_inputs()
    {
        var store = new SettingsStore(FilePath);
        var (first, error) = store.Load();
        Assert.Null(error);
        Assert.True(File.Exists(FilePath));
        Assert.Contains("\"0x10\"", File.ReadAllText(FilePath));

        var (second, _) = store.Load();
        var mac = second.MonitorProfiles.Single(p => p.Id == "mac");
        Assert.Equal(0x10, mac.Targets.Single(t => t.Model == "GIGABYTE").Input);
        Assert.Equal(0x11, mac.Targets.Single(t => t.Model == "P2423DE").Input);
        Assert.Equal(first.Hotkeys.Count, second.Hotkeys.Count);
    }

    [Fact]
    public void Accepts_comments_and_plain_numbers()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """
            {
              // my setup
              "monitorProfiles": [ { "id": "x", "name": "X", "targets": [ { "model": "M", "input": 17 } ] } ],
            }
            """);
        var (settings, error) = new SettingsStore(FilePath).Load();
        Assert.Null(error);
        Assert.Equal(0x11, settings.MonitorProfiles[0].Targets[0].Input);
    }

    [Fact]
    public void Reads_profile_requests_and_writes_plain_plus_signs()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """
            {
              "monitorProfiles": [ { "id": "mac", "targets": [],
                "requests": [ { "url": "http://10.0.0.2:1/monitors/mac", "bearerToken": "abc", "delayMs": 250 } ] } ],
              "hotkeys": [ { "keys": "Ctrl+Alt+M", "action": "monitors.mac" } ]
            }
            """);
        var store = new SettingsStore(FilePath);
        var (settings, error) = store.Load();
        Assert.Null(error);
        var request = settings.MonitorProfiles[0].Requests.Single();
        Assert.Equal("POST", request.Method);
        Assert.Equal("abc", request.BearerToken);
        Assert.Equal(250, request.DelayMs);

        store.Save(settings);
        Assert.Contains("\"Ctrl+Alt+M\"", File.ReadAllText(FilePath));
    }

    [Fact]
    public void Agent_queue_of_an_older_version_becomes_the_first_project()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """
            { "agentQueue": { "enabled": true, "repo": "me/my-app", "folder": "D:\\my-app", "readyLabel": "go", "maxWorking": 3, "maxOpen": 5 } }
            """);
        var store = new SettingsStore(FilePath);
        store.Save(store.Load().Settings);
        var queue = store.Load().Settings.AgentQueue;

        Assert.True(queue.Enabled);
        Assert.Equal((3, 5), (queue.MaxWorking, queue.MaxOpen));
        var project = Assert.Single(queue.Projects);
        Assert.Equal(("me/my-app", @"D:\my-app", "go", "/worktree #{issue}", true),
            (project.Repo, project.Folder, project.ReadyLabel, project.StartPrompt, project.Enabled));
        Assert.Null(queue.Repo);
    }

    [Fact]
    public void Invalid_file_returns_error_and_is_not_overwritten()
    {
        Directory.CreateDirectory(_dir);
        const string broken = "{ \"monitorProfiles\": [ { \"targets\": [ { \"input\": \"0xZZ\" } ] } ] }";
        File.WriteAllText(FilePath, broken);

        var (settings, error) = new SettingsStore(FilePath).Load();
        Assert.NotNull(error);
        Assert.NotEmpty(settings.MonitorProfiles); // Fell back to defaults.
        Assert.Equal(broken, File.ReadAllText(FilePath));
    }

    [Theory]
    [InlineData("Ctrl+Alt+M", ModifierKeys.Control | ModifierKeys.Alt, Key.M, "Ctrl+Alt+M")]
    [InlineData("win + shift + 1", ModifierKeys.Windows | ModifierKeys.Shift, Key.D1, "Shift+Win+1")]
    [InlineData("Ctrl+F5", ModifierKeys.Control, Key.F5, "Ctrl+F5")]
    public void Parses_hotkeys(string text, ModifierKeys mods, Key key, string display)
    {
        Assert.True(HotkeyGesture.TryParse(text, out var g, out _));
        Assert.Equal(mods, g!.Modifiers);
        Assert.Equal(key, g.Key);
        Assert.Equal(display, g.ToString());
    }

    [Theory]
    [InlineData("M")]
    [InlineData("Hyper+M")]
    [InlineData("Ctrl+NotAKey")]
    [InlineData("")]
    public void Rejects_bad_hotkeys(string text)
    {
        Assert.False(HotkeyGesture.TryParse(text, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }
}
