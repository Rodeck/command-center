using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommandCenter.Core;
using CommandCenter.Settings;

namespace CommandCenter.Features.EnchNotes;

/// <summary>One open todo item due by the end of the month (or late).</summary>
public sealed record EnchTask(string Title, DateOnly Due, bool Late, string? Priority, string List, bool Today = false);

public enum EnchTasksStatus { Off, Loading, Ok, SignIn, Error }

/// <summary>What the phone shows. <see cref="Until"/> is the last day of the current month.</summary>
public sealed record EnchTasks(EnchTasksStatus Status, DateOnly Until, IReadOnlyList<EnchTask> Items)
{
    public static EnchTasks Off { get; } = new(EnchTasksStatus.Off, default, []);
}

/// <summary>
/// Reads open todo items from the EnchNotes MCP server (tools list_todo_lists and get_todo_list) and keeps
/// those due by the end of this month, late ones included. Items without a due date are left out.
/// Polls only while the phone dashboard is open, like <see cref="PhoneDashboard.RemoteStatsService"/>.
/// </summary>
public sealed class EnchTasksService : IDisposable
{
    private static readonly TimeSpan ViewerTimeout = TimeSpan.FromMinutes(2);

    private readonly ActivityLog _log;
    private readonly EnchNotesAuth _auth;
    private readonly Func<EnchNotesSettings> _settings;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0);
    private long _lastViewedTicks;
    private DateTime _triedAt;
    private string? _lastError;
    private volatile EnchTasks _current = EnchTasks.Off;

    public EnchTasksService(ActivityLog log, EnchNotesAuth auth, Func<EnchNotesSettings> settings)
    {
        _log = log;
        _auth = auth;
        _settings = settings;
        _ = LoopAsync();
    }

    /// <summary>Latest tasks. Safe to read from any thread.</summary>
    public EnchTasks Current => _current;

    /// <summary>Called on every dashboard request: keeps polling while a phone is looking.</summary>
    public void MarkViewed()
    {
        var wasIdle = DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastViewedTicks), DateTimeKind.Utc) > ViewerTimeout;
        Interlocked.Exchange(ref _lastViewedTicks, DateTime.UtcNow.Ticks);
        if (wasIdle)
            _wake.Release();
    }

    /// <summary>Read again at the next tick, e.g. right after signing in.</summary>
    public void Refresh()
    {
        _triedAt = default;
        _wake.Release();
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await TickAsync();
                await _wake.WaitAsync(TimeSpan.FromSeconds(5), _cts.Token);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Error($"EnchNotes tasks: {ex.Message}");
            }
        }
    }

    private async Task TickAsync()
    {
        var settings = _settings();
        if (!settings.IsOn)
        {
            _current = EnchTasks.Off;
            return;
        }

        var now = DateTime.UtcNow;
        var viewed = now - new DateTime(Interlocked.Read(ref _lastViewedTicks), DateTimeKind.Utc) <= ViewerTimeout;
        if (!viewed || now - _triedAt < TimeSpan.FromMinutes(Math.Max(1, settings.PollMinutes)))
            return;
        _triedAt = now;

        var today = DateOnly.FromDateTime(DateTime.Now);
        var until = EndOfMonth(today);
        if (_current.Status == EnchTasksStatus.Off)
            _current = new EnchTasks(EnchTasksStatus.Loading, until, []);

        string? error = null;
        try
        {
            var items = await ReadAsync(settings.Server, today, until);
            _current = items == null
                ? new EnchTasks(EnchTasksStatus.SignIn, until, [])
                : new EnchTasks(EnchTasksStatus.Ok, until, items);
            if (items == null)
                error = "not signed in. Use \"Connect EnchNotes\" in the tray menu.";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException
                                       or KeyNotFoundException or TaskCanceledException)
        {
            error = ex.Message;
            // Keep the last good list on a short outage; the page marks it as an error.
            _current = _current with { Status = EnchTasksStatus.Error };
        }

        if (error != _lastError)
        {
            if (error != null)
                _log.Warning($"EnchNotes tasks: {error}");
            else
                _log.Info($"EnchNotes tasks: {_current.Items.Count} due by {until:yyyy-MM-dd}.");
            _lastError = error;
        }
    }

    /// <summary>Null when the user must sign in.</summary>
    private async Task<List<EnchTask>?> ReadAsync(string server, DateOnly today, DateOnly until)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;

        var token = await _auth.GetAccessTokenAsync(server, ct);
        if (token == null)
            return null;
        var mcp = server.TrimEnd('/') + "/mcp";
        try
        {
            var lists = ParseLists(McpHttpClient.ToolText(
                await McpHttpClient.CallToolAsync(mcp, token, "list_todo_lists", [], ct)));

            var tasks = new List<EnchTask>();
            foreach (var list in lists.Where(l => l.Open > 0))
            {
                var text = McpHttpClient.ToolText(await McpHttpClient.CallToolAsync(mcp, token, "get_todo_list", new JsonObject
                {
                    ["list"] = list.Id,
                    ["workspace"] = list.WorkspaceId,
                    ["include_done"] = false,
                }, ct));
                tasks.AddRange(ParseDueItems(text, today, until));
            }
            return Sort(tasks);
        }
        catch (McpUnauthorizedException)
        {
            return null;
        }
    }

    internal sealed record TodoList(string Id, string WorkspaceId, int Open);

    /// <summary>The JSON text of list_todo_lists.</summary>
    internal static List<TodoList> ParseLists(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.EnumerateArray()
            .Select(l => new TodoList(
                l.GetProperty("id").GetString()!,
                l.TryGetProperty("workspace_id", out var w) ? w.GetString() ?? "" : "",
                l.TryGetProperty("open", out var o) && o.TryGetInt32(out var open) ? open : 0))
            .ToList();
    }

    /// <summary>Open items of one get_todo_list answer with a due date on or before <paramref name="until"/>.</summary>
    internal static IEnumerable<EnchTask> ParseDueItems(string text, DateOnly today, DateOnly until)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var listName = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        var result = new List<EnchTask>();
        foreach (var item in root.GetProperty("items").EnumerateArray())
        {
            if (item.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
                continue;
            if (!item.TryGetProperty("due_date", out var dueEl) || dueEl.ValueKind != JsonValueKind.String
                || !DateOnly.TryParseExact(dueEl.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due)
                || due > until)
                continue;
            var priority = item.TryGetProperty("priority", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            result.Add(new EnchTask(item.GetProperty("title").GetString() ?? "", due, due < today, priority, listName, due == today));
        }
        return result;
    }

    private static readonly string[] PriorityOrder = ["high", "medium", "low"];

    /// <summary>Earliest due date first, then higher priority, then title.</summary>
    internal static List<EnchTask> Sort(IEnumerable<EnchTask> tasks) =>
        tasks.OrderBy(t => t.Due)
            .ThenBy(t => Array.IndexOf(PriorityOrder, t.Priority) is var i && i >= 0 ? i : PriorityOrder.Length)
            .ThenBy(t => t.Title, StringComparer.CurrentCulture)
            .ToList();

    internal static DateOnly EndOfMonth(DateOnly day) => new(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month));

    public void Dispose() => _cts.Cancel();
}
