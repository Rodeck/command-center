using System.Text.Json;
using CommandCenter.Features.ClaudeStatus;
using CommandCenter.Features.EnchNotes;
using CommandCenter.Features.PhoneDashboard;

namespace CommandCenter.Tests;

public class EnchNotesTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);
    private static readonly DateOnly Until = new(2026, 12, 31);

    // Shape of the get_todo_list answer of the EnchNotes MCP server.
    private const string ListJson = """
        {
          "id": "a8s", "name": "TODO", "workspace_id": "hQc",
          "items": [
            { "title": "Late task", "done": false, "priority": "medium", "due_date": "2026-10-30" },
            { "title": "Call today", "done": false, "priority": "medium", "due_date": "2026-12-12" },
            { "title": "End of month", "done": false, "priority": "medium", "due_date": "2026-12-31" },
            { "title": "Low priority", "done": false, "priority": "low", "due_date": "2026-12-31" },
            { "title": "Next year", "done": false, "priority": "low", "due_date": "2027-02-28" },
            { "title": "No date", "done": false, "priority": "high", "due_date": null },
            { "title": "Finished", "done": true, "priority": "high", "due_date": "2026-12-01" }
          ]
        }
        """;

    [Fact]
    public void Keeps_open_items_due_by_the_end_of_the_month()
    {
        var tasks = EnchTasksService.ParseDueItems(ListJson, Today, Until).ToList();

        Assert.Equal(["Late task", "Call today", "End of month", "Low priority"], tasks.Select(t => t.Title));
        Assert.True(tasks[0].Late);
        Assert.False(tasks[0].Today);
        Assert.True(tasks[1].Today);
        Assert.False(tasks[1].Late);
        Assert.False(tasks[2].Today);
        Assert.All(tasks, t => Assert.Equal("TODO", t.List));
    }

    [Fact]
    public void Reads_todo_lists_with_open_counts()
    {
        const string text = """
            [ { "id": "L1", "name": "Ideas", "workspace_id": "W1", "open": 0, "done": 0 },
              { "id": "L2", "name": "TODO", "workspace_id": "W2", "open": 15, "done": 18 } ]
            """;
        var lists = EnchTasksService.ParseLists(text);
        Assert.Equal(2, lists.Count);
        Assert.Equal(new EnchTasksService.TodoList("L2", "W2", 15), lists[1]);
    }

    [Fact]
    public void Sorts_by_due_date_then_priority_then_title()
    {
        var d = new DateOnly(2026, 12, 31);
        var sorted = EnchTasksService.Sort(
        [
            new EnchTask("b low", d, false, "low", "L"),
            new EnchTask("a none", d, false, null, "L"),
            new EnchTask("c high", d, false, "high", "L"),
            new EnchTask("late", new DateOnly(2026, 10, 30), true, "low", "L"),
        ]);
        Assert.Equal(["late", "c high", "b low", "a none"], sorted.Select(t => t.Title));
    }

    [Theory]
    [InlineData(2026, 12, 12, 31)]
    [InlineData(2027, 2, 1, 28)]
    [InlineData(2028, 2, 29, 29)]
    public void End_of_month(int y, int m, int d, int last) =>
        Assert.Equal(new DateOnly(y, m, last), EnchTasksService.EndOfMonth(new DateOnly(y, m, d)));

    [Fact]
    public void Reads_the_last_json_rpc_answer_from_sse()
    {
        const string body = "event: message\r\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\r\ndata: \"result\":{}}\r\n\r\n";
        using var doc = JsonDocument.Parse(McpHttpClient.LastSseData(body));
        Assert.Equal(1, doc.RootElement.GetProperty("id").GetInt32());
    }

    [Fact]
    public void Dashboard_json_has_tasks()
    {
        var tasks = new EnchTasks(EnchTasksStatus.Ok, Until,
            [new EnchTask("Late task", new DateOnly(2026, 10, 30), true, "medium", "TODO")]);
        using var doc = JsonDocument.Parse(DashboardData.ClaudeJson(ClaudeSummary.Empty, true, DateTime.UtcNow, TimeSpan.Zero, 0, null, tasks));
        var t = doc.RootElement.GetProperty("tasks");

        Assert.Equal("ok", t.GetProperty("status").GetString());
        Assert.Equal("2026-12-31", t.GetProperty("until").GetString());
        var item = t.GetProperty("items")[0];
        Assert.Equal("Late task", item.GetProperty("title").GetString());
        Assert.Equal("2026-10-30", item.GetProperty("due").GetString());
        Assert.True(item.GetProperty("late").GetBoolean());
        Assert.False(item.GetProperty("today").GetBoolean());
    }

    [Fact]
    public void Dashboard_json_has_no_tasks_when_off()
    {
        using var doc = JsonDocument.Parse(DashboardData.ClaudeJson(ClaudeSummary.Empty, true, DateTime.UtcNow, TimeSpan.Zero, 0));
        Assert.False(doc.RootElement.TryGetProperty("tasks", out _));
    }

    [Fact]
    public void Sign_in_status_is_camel_case()
    {
        using var doc = JsonDocument.Parse(DashboardData.ClaudeJson(ClaudeSummary.Empty, true, DateTime.UtcNow, TimeSpan.Zero, 0, null,
            new EnchTasks(EnchTasksStatus.SignIn, Until, [])));
        Assert.Equal("signIn", doc.RootElement.GetProperty("tasks").GetProperty("status").GetString());
    }
}
