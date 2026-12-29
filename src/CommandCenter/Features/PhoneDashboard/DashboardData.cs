using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommandCenter.Features.ClaudeStatus;
using CommandCenter.Features.EnchNotes;

namespace CommandCenter.Features.PhoneDashboard;

/// <summary>The phone dashboard page, built into the app (dashboard.html).</summary>
public static class DashboardPage
{
    private const string VersionMark = "__PAGE_VERSION__";

    /// <summary>Hash of the page. An open page reloads itself when the API reports another one.</summary>
    public static readonly string Version;

    public static readonly string Html;

    static DashboardPage()
    {
        var template = Load();
        Version = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(template)))[..12];
        Html = template.Replace(VersionMark, Version);
    }

    private static string Load()
    {
        using var stream = typeof(DashboardPage).Assembly.GetManifestResourceStream("CommandCenter.PhoneDashboard.dashboard.html")
            ?? throw new InvalidOperationException("dashboard.html is missing from the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>JSON for GET /api/claude.</summary>
public static class DashboardData
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>
    /// "now" is the PC clock, so the page can show "how long ago" even if the phone clock is wrong.
    /// "pc" tells the page when to turn the phone screen black: no keyboard or mouse input for
    /// screenOffAfterSeconds (0 = never).
    /// </summary>
    public static string ClaudeJson(
        ClaudeSummary summary, bool enabled, DateTime now, TimeSpan userIdle, int screenOffAfterSeconds,
        IReadOnlyList<StatValue>? stats = null, EnchTasks? tasks = null) =>
        JsonSerializer.Serialize(new
        {
            enabled,
            machine = Environment.MachineName,
            page = DashboardPage.Version,
            now,
            pc = new
            {
                idleSeconds = (int)userIdle.TotalSeconds,
                screenOffAfterSeconds = Math.Max(0, screenOffAfterSeconds),
            },
            stats = (stats ?? []).Select(s => new { label = s.Label, value = s.Value, stale = s.Stale }),
            tasks = (tasks ?? EnchTasks.Off) is var t && t.Status == EnchTasksStatus.Off
                ? null
                : new
                {
                    status = t.Status,
                    until = t.Until.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    items = t.Items.Select(i => new
                    {
                        title = i.Title,
                        due = i.Due.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                        late = i.Late,
                        today = i.Today,
                        priority = i.Priority,
                        list = i.List,
                    }),
                },
            state = summary.State,
            sessions = summary.Sessions.Select(s => new
            {
                id = s.SessionId,
                title = s.Title,
                project = s.Project,
                repo = s.Repo,
                branch = s.Branch,
                state = s.State,
                detail = s.Detail,
                since = s.Since,
            }),
        }, Options);
}
