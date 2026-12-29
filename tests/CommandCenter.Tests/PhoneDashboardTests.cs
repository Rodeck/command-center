using System.Text.Json;
using CommandCenter.Core;
using CommandCenter.Features.ClaudeStatus;
using CommandCenter.Features.PhoneDashboard;

namespace CommandCenter.Tests;

public class PhoneDashboardTests
{
    [Fact]
    public void Json_has_sessions_and_pc_idle_time()
    {
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        var summary = new ClaudeSummary(ClaudeState.NeedsYou, true,
        [
            new ClaudeSessionView("s1", "command-center", ClaudeState.NeedsYou, now, "Permission",
                Title: "Phone dashboard", Repo: "command-center", Branch: "main"),
        ]);

        using var doc = JsonDocument.Parse(DashboardData.ClaudeJson(summary, true, now, TimeSpan.FromSeconds(42.7), 300));
        var root = doc.RootElement;

        Assert.Equal(42, root.GetProperty("pc").GetProperty("idleSeconds").GetInt32());
        Assert.Equal(300, root.GetProperty("pc").GetProperty("screenOffAfterSeconds").GetInt32());
        var s = root.GetProperty("sessions")[0];
        Assert.Equal("needsYou", s.GetProperty("state").GetString());
        Assert.Equal("Phone dashboard", s.GetProperty("title").GetString());
        Assert.Equal("main", s.GetProperty("branch").GetString());
        Assert.Equal("Permission", s.GetProperty("detail").GetString());
    }

    [Fact]
    public void Negative_screen_off_setting_means_never()
    {
        using var doc = JsonDocument.Parse(DashboardData.ClaudeJson(ClaudeSummary.Empty, true, DateTime.UtcNow, TimeSpan.Zero, -5));
        Assert.Equal(0, doc.RootElement.GetProperty("pc").GetProperty("screenOffAfterSeconds").GetInt32());
    }

    [Fact]
    public void Json_has_footer_stats()
    {
        var stats = new[] { new StatValue("Players online", 3, false), new StatValue("Other", null, true) };
        using var doc = JsonDocument.Parse(DashboardData.ClaudeJson(ClaudeSummary.Empty, true, DateTime.UtcNow, TimeSpan.Zero, 0, stats));
        var list = doc.RootElement.GetProperty("stats");
        Assert.Equal("Players online", list[0].GetProperty("label").GetString());
        Assert.Equal(3, list[0].GetProperty("value").GetDouble());
        Assert.True(list[1].GetProperty("stale").GetBoolean());
    }

    [Theory]
    [InlineData("game_online_players{kind=\"player\"}", 2)]
    [InlineData("game_online_players{kind=\"bot\"}", 5)]
    [InlineData("process_up", 1)]
    public void Reads_one_series_from_metrics_text(string metric, double expected)
    {
        const string text = "# HELP game_online_players Online\n# TYPE game_online_players gauge\n" +
            "game_online_players{kind=\"player\"} 2\ngame_online_players{kind=\"bot\"} 5\nprocess_up 1\nprocess_up_total 9\n";
        Assert.Equal(expected, RemoteStatsService.ParseMetric(text, metric));
    }

    [Fact]
    public void Missing_series_gives_null() =>
        Assert.Null(RemoteStatsService.ParseMetric("process_up_total 9\n", "process_up"));

    [Fact]
    public void Page_carries_the_version_the_api_reports()
    {
        Assert.DoesNotContain("__PAGE_VERSION__", DashboardPage.Html);
        Assert.Contains($"'{DashboardPage.Version}'", DashboardPage.Html);
        using var doc = JsonDocument.Parse(DashboardData.ClaudeJson(ClaudeSummary.Empty, true, DateTime.UtcNow, TimeSpan.Zero, 0));
        Assert.Equal(DashboardPage.Version, doc.RootElement.GetProperty("page").GetString());
    }

    [Fact]
    public void User_idle_time_is_not_negative() => Assert.True(UserIdle.Get() >= TimeSpan.Zero);
}
