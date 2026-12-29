using System.Diagnostics;
using System.IO;
using CommandCenter.Features.ClaudeStatus;

namespace CommandCenter.Tests;

public class ClaudeStatusTests
{
    private static readonly DateTime T0 = new(2026, 11, 7, 12, 0, 0, DateTimeKind.Utc);

    private static ClaudeEvent Ev(string id, string ev, DateTime time, string? type = null, string? tool = null) =>
        new(id, ev, @"D:\projects\command-center", type, tool, time);

    [Theory]
    [InlineData("UserPromptSubmit", null, null, ClaudeState.Working)]
    [InlineData("PostToolUse", null, "Bash", ClaudeState.Working)]
    [InlineData("PreToolUse", null, "AskUserQuestion", ClaudeState.NeedsYou)]
    [InlineData("PreToolUse", null, "Bash", ClaudeState.Working)]
    [InlineData("Notification", "permission_prompt", null, ClaudeState.NeedsYou)]
    [InlineData("Notification", null, null, ClaudeState.NeedsYou)]
    [InlineData("Stop", null, null, ClaudeState.Done)]
    public void Maps_events_to_states(string ev, string? type, string? tool, ClaudeState expected) =>
        Assert.Equal(expected, ClaudeStatusTracker.Map(Ev("s", ev, T0, type, tool)));

    [Theory]
    [InlineData("idle_prompt")]
    [InlineData("auth_success")]
    public void Idle_notifications_keep_the_last_state(string type)
    {
        var t = new ClaudeStatusTracker();
        t.Sync([Ev("a", "Stop", T0)]);
        t.Sync([Ev("a", "Notification", T0.AddMinutes(1), type)]);
        Assert.Equal(ClaudeState.Done, t.Summarize(T0.AddMinutes(1)).State);
    }

    [Fact]
    public void Highest_state_wins_and_needs_you_flashes()
    {
        var t = new ClaudeStatusTracker();
        t.Sync([Ev("a", "UserPromptSubmit", T0), Ev("b", "Notification", T0, "permission_prompt")]);

        var s = t.Summarize(T0);
        Assert.Equal(ClaudeState.NeedsYou, s.State);
        Assert.True(s.Flash);
        Assert.Equal("command-center", s.Sessions[0].Project);
    }

    [Fact]
    public void Click_stops_flashing_and_a_new_question_starts_it_again()
    {
        var t = new ClaudeStatusTracker();
        t.Sync([Ev("a", "Notification", T0, "permission_prompt")]);
        Assert.True(t.Acknowledge());

        var s = t.Summarize(T0);
        Assert.Equal(ClaudeState.NeedsYou, s.State); // still shown, steady orange dot
        Assert.False(s.Flash);

        t.Sync([Ev("a", "Notification", T0.AddSeconds(30), "permission_prompt")]);
        Assert.True(t.Summarize(T0.AddSeconds(30)).Flash);
    }

    [Fact]
    public void Answering_returns_to_working_then_done_until_seen()
    {
        var t = new ClaudeStatusTracker();
        t.Sync([Ev("a", "Notification", T0, "permission_prompt")]);
        t.Sync([Ev("a", "PostToolUse", T0.AddSeconds(5), tool: "Bash")]);
        Assert.Equal(ClaudeState.Working, t.Summarize(T0.AddSeconds(5)).State);

        t.Sync([Ev("a", "Stop", T0.AddSeconds(9))]);
        Assert.Equal(ClaudeState.Done, t.Summarize(T0.AddSeconds(9)).State);

        t.Acknowledge();
        Assert.Equal(ClaudeState.Idle, t.Summarize(T0.AddSeconds(10)).State);
    }

    [Fact]
    public void Old_working_sessions_become_idle()
    {
        var t = new ClaudeStatusTracker();
        t.Sync([Ev("a", "UserPromptSubmit", T0)]);
        var later = T0 + ClaudeStatusTracker.WorkingTimeout + TimeSpan.FromSeconds(1);
        Assert.Equal(ClaudeState.Idle, t.Summarize(later).State);
    }

    [Fact]
    public void Session_end_and_missing_files_remove_the_session()
    {
        var t = new ClaudeStatusTracker();
        t.Sync([Ev("a", "Stop", T0), Ev("b", "Stop", T0)]);
        t.Sync([Ev("a", "SessionEnd", T0.AddSeconds(1))]);
        Assert.Empty(t.Summarize(T0).Sessions);
    }

    [Fact]
    public void Session_from_before_boot_is_stale()
    {
        var boot = T0;
        Assert.True(ClaudeStatusWatcher.IsStale(Ev("a", "Stop", boot.AddSeconds(-30)), boot.AddMinutes(1), boot));
        Assert.False(ClaudeStatusWatcher.IsStale(Ev("a", "Stop", boot.AddSeconds(30)), boot.AddMinutes(1), boot));
        Assert.True(ClaudeStatusWatcher.IsStale(Ev("a", "SessionEnd", boot.AddSeconds(30)), boot.AddMinutes(1), boot));
        Assert.True(ClaudeStatusWatcher.IsStale(Ev("a", "Stop", boot.AddSeconds(30)), boot.AddDays(2), boot));
    }

    [Fact]
    public void Parses_hook_file()
    {
        var e = ClaudeStatusWatcher.Parse("abc", """
            {"event":"Notification","cwd":"D:\\projects\\x","notificationType":"permission_prompt","tool":""}
            """, T0);
        Assert.Equal("Notification", e.Event);
        Assert.Equal(@"D:\projects\x", e.Cwd);
        Assert.Equal("permission_prompt", e.NotificationType);
        Assert.Null(e.Tool);
    }

    /// <summary>Runs the real hook script with Git Bash, like Claude Code does.</summary>
    [Fact]
    public void Hook_script_writes_a_session_file()
    {
        var script = Path.Combine(AppContext.BaseDirectory, "claude-status-hook.sh");
        Assert.True(File.Exists(script), "claude-status-hook.sh is not copied to the output folder.");

        var appData = Path.Combine(Path.GetTempPath(), "cc-hook-" + Guid.NewGuid().ToString("N"));
        try
        {
            // A real-looking payload: tool output that also contains "cwd" must not win.
            Run(script, appData, """
                {"session_id":"s-1","transcript_path":"C:\\t.jsonl","cwd":"D:\\projects\\command-center","hook_event_name":"PostToolUse","tool_name":"Read","tool_response":{"cwd":"C:\\wrong"}}
                """);
            var file = Path.Combine(appData, "CommandCenter", "claude", "sessions", "s-1.json");
            var e = ClaudeStatusWatcher.Parse("s-1", File.ReadAllText(file), T0);
            Assert.Equal("PostToolUse", e.Event);
            Assert.Equal(@"D:\projects\command-center", e.Cwd);
            Assert.Equal("Read", e.Tool);

            // The 60 s "waiting for input" notification must not overwrite "done".
            Run(script, appData, """{"session_id":"s-1","hook_event_name":"Notification","notification_type":"idle_prompt"}""");
            Assert.Equal("PostToolUse", ClaudeStatusWatcher.Parse("s-1", File.ReadAllText(file), T0).Event);

            // A bad session id writes nothing (no paths outside the folder).
            var exit = Run(script, appData, """{"session_id":"../x","hook_event_name":"Stop"}""");
            Assert.Equal(0, exit);
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!));
        }
        finally
        {
            if (Directory.Exists(appData))
                Directory.Delete(appData, recursive: true);
        }
    }

    private static int Run(string script, string appData, string stdin)
    {
        var psi = new ProcessStartInfo(GitBash(), $"\"{script.Replace('\\', '/')}\"")
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        psi.Environment["APPDATA"] = appData;
        using var p = Process.Start(psi)!;
        p.StandardInput.Write(stdin);
        p.StandardInput.Close();
        Assert.True(p.WaitForExit(10_000), "Hook script did not finish.");
        return p.ExitCode;
    }

    /// <summary>Plain "bash" on Windows can be WSL. Claude Code uses Git Bash, so the test does too.</summary>
    private static string GitBash()
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("CLAUDE_CODE_GIT_BASH_PATH"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "bin", "bash.exe"),
        };
        return candidates.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p))
            ?? throw new InvalidOperationException("Git Bash not found. Set CLAUDE_CODE_GIT_BASH_PATH.");
    }
}
