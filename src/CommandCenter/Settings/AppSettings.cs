using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommandCenter.Displays;

namespace CommandCenter.Settings;

public sealed class AppSettings
{
    public bool StartWithWindows { get; set; } = true;

    public List<MonitorProfile> MonitorProfiles { get; set; } = [];

    public ReturnWatchSettings ReturnWatch { get; set; } = new();

    public List<HotkeyBinding> Hotkeys { get; set; } = [];

    public ClaudeStatusSettings ClaudeStatus { get; set; } = new();

    public RemoteControlSettings RemoteControl { get; set; } = new();

    public ProjectsSettings Projects { get; set; } = new();

    public PhoneDashboardSettings PhoneDashboard { get; set; } = new();

    public EnchNotesSettings EnchNotes { get; set; } = new();

    public AgentQueueSettings AgentQueue { get; set; } = new();

    /// <summary>Defaults for this PC: Gigabyte M28U (KVM) + Dell P2423DE, Mac on USB-C / HDMI.</summary>
    public static AppSettings CreateDefault() => new()
    {
        StartWithWindows = true,
        MonitorProfiles =
        [
            new MonitorProfile
            {
                Id = "mac",
                Name = "Switch to Mac",
                Targets =
                [
                    // Gigabyte first: its KVM moves keyboard and mouse together with the input.
                    // Gigabyte uses 0x10 for USB-C (found by reading it while on the Mac).
                    new MonitorTarget { Model = "GIGABYTE", Input = 0x10, Label = "USB-C" },
                    new MonitorTarget { Model = "P2423DE", Input = 0x11, Label = "HDMI" },
                ],
            },
            new MonitorProfile
            {
                Id = "pc",
                Name = "Switch to PC",
                Targets =
                [
                    new MonitorTarget { Model = "GIGABYTE", Input = 0x0F, Label = "DisplayPort" },
                    new MonitorTarget { Model = "P2423DE", Input = 0x0F, Label = "DisplayPort" },
                ],
            },
        ],
        ReturnWatch = new ReturnWatchSettings(),
        Hotkeys =
        [
            new HotkeyBinding { Keys = "Ctrl+Alt+M", Action = "monitors.mac" },
            new HotkeyBinding { Keys = "Ctrl+Alt+P", Action = "monitors.pc" },
            new HotkeyBinding { Keys = "Alt+T", Action = "app.open" },
        ],
    };
}

public sealed class MonitorProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<MonitorTarget> Targets { get; set; } = [];

    /// <summary>HTTP calls made after the inputs are switched, e.g. to wake the Mac's displays.</summary>
    public List<HttpRequestSettings> Requests { get; set; } = [];
}

public sealed class HttpRequestSettings
{
    public string Method { get; set; } = "POST";
    public string Url { get; set; } = "";

    /// <summary>Sent as "Authorization: Bearer &lt;token&gt;" when set.</summary>
    public string? BearerToken { get; set; }

    /// <summary>Wait this long after switching inputs before calling.</summary>
    public int DelayMs { get; set; }

    public double TimeoutSeconds { get; set; } = 5;
}

public sealed class MonitorTarget
{
    /// <summary>Model name from the DDC capabilities string, e.g. "GIGABYTE" or "P2423DE".</summary>
    public string Model { get; set; } = "";

    /// <summary>VCP 0x60 input code. Written as a hex string in JSON, e.g. "0x10".</summary>
    [JsonConverter(typeof(HexByteConverter))]
    public byte Input { get; set; }

    /// <summary>Optional display name for the input, e.g. "USB-C". Vendors do not always use standard codes.</summary>
    public string? Label { get; set; }

    public string Describe() =>
        string.IsNullOrWhiteSpace(Label) ? $"{Model} → {InputNames.Describe(Input)}" : $"{Model} → {Label} (0x{Input:X2})";
}

/// <summary>
/// After the "after" profile runs, keep reading the leader monitor's input. When it is back on
/// the PC input (you pressed its KVM button), run the "then" profile to bring the other monitors back.
/// </summary>
public sealed class ReturnWatchSettings
{
    public bool Enabled { get; set; } = true;
    public string AfterProfile { get; set; } = "mac";
    public string LeaderModel { get; set; } = "GIGABYTE";

    [JsonConverter(typeof(HexByteConverter))]
    public byte LeaderPcInput { get; set; } = 0x0F;

    public string ThenProfile { get; set; } = "pc";
    public double PollSeconds { get; set; } = 1.5;
}

/// <summary>Tray icon shows what Claude Code is doing (needs the hooks in ~/.claude/settings.json).</summary>
public sealed class ClaudeStatusSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>How fast the icon flashes orange when Claude needs you.</summary>
    public int FlashIntervalMs { get; set; } = 500;
}

/// <summary>
/// Lets another machine (the Mac) run a monitor profile here: POST http://&lt;pc&gt;:&lt;port&gt;/monitors/&lt;id&gt;
/// with "Authorization: Bearer &lt;token&gt;". A token is created on first start if empty.
/// </summary>
public sealed class RemoteControlSettings
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; } = 47124;
    public string Token { get; set; } = "";
}

/// <summary>Project search in the main window: opens a folder of <see cref="Root"/> in VS Code.</summary>
public sealed class ProjectsSettings
{
    /// <summary>Only the folders directly inside this folder are listed.</summary>
    public string Root { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "projects");
}

/// <summary>Phone dashboard (GET / on the remote control port).</summary>
public sealed class PhoneDashboardSettings
{
    /// <summary>
    /// The phone screen goes black after this long with no keyboard or mouse input on the PC,
    /// and comes back on the next input. 0 = never.
    /// </summary>
    public int ScreenOffAfterIdleSeconds { get; set; } = 300;

    /// <summary>Values shown at the bottom of the page, read from servers over SSH.</summary>
    public List<RemoteStatSettings> Stats { get; set; } = [];
}

/// <summary>
/// One Prometheus metric read with <c>ssh &lt;SshHost&gt; curl &lt;Url&gt;</c> (your SSH keys and ~/.ssh/config).
/// <see cref="Metric"/> is the series as written in the metrics text, e.g. game_online_players{kind="player"}.
/// </summary>
public sealed class RemoteStatSettings
{
    public string Label { get; set; } = "";
    public string SshHost { get; set; } = "";
    public string Url { get; set; } = "";
    public string Metric { get; set; } = "";
    public int PollSeconds { get; set; } = 30;
}

/// <summary>
/// Tasks from the EnchNotes MCP server, shown on the phone dashboard. Sign in once with the tray action
/// "Connect EnchNotes"; the token is kept in enchnotes-token.json next to settings.json. Off until a server is set.
/// </summary>
public sealed class EnchNotesSettings
{
    public bool Enabled { get; set; }
    public string Server { get; set; } = "";

    [JsonIgnore]
    public bool IsOn => Enabled && !string.IsNullOrWhiteSpace(Server);

    public int PollMinutes { get; set; } = 5;
}

/// <summary>
/// Starts Claude Code background agents for GitHub issues with the ready label, in one or more projects.
/// The limits count the agents of all projects together. Off until you switch it on in the window.
/// </summary>
public sealed class AgentQueueSettings
{
    public bool Enabled { get; set; }

    /// <summary>Agents that work at the same time.</summary>
    public int MaxWorking { get; set; } = 1;

    /// <summary>Agents that work or wait for you. At this number no new one starts.</summary>
    public int MaxOpen { get; set; } = 3;

    /// <summary>
    /// Merge issues you allowed, when every check passes. Off: only say what would be merged.
    /// </summary>
    public bool AutoMerge { get; set; }

    /// <summary>Merges without you in 24 hours, all projects together.</summary>
    public int MaxMergesPerDay { get; set; } = 10;

    public List<AgentProjectSettings> Projects { get; set; } = [];

    // Settings of older versions, which knew one project. Read, moved to Projects, and not written again.
    public string? Repo { get; set; }
    public string? Folder { get; set; }
    public string? StartPrompt { get; set; }
    public string? ReadyLabel { get; set; }
    public string? PermissionMode { get; set; }

    /// <summary>Turns the settings of an older version into the first project.</summary>
    public void MoveOldSettings()
    {
        Projects ??= [];
        Projects.RemoveAll(p => p is null);
        if (!string.IsNullOrWhiteSpace(Repo) &&
            !Projects.Any(p => string.Equals(p.Repo, Repo, StringComparison.OrdinalIgnoreCase)))
        {
            Projects.Insert(0, new AgentProjectSettings
            {
                Repo = Repo,
                Folder = Folder ?? "",
                StartPrompt = StartPrompt ?? "/worktree #{issue}", // what older versions sent
                ReadyLabel = ReadyLabel ?? "agent ready",
                PermissionMode = PermissionMode ?? "auto",
            });
        }
        Repo = Folder = StartPrompt = ReadyLabel = PermissionMode = null;
    }
}

/// <summary>One repository of the agent queue. An agent starts as <c>claude --bg "&lt;StartPrompt&gt;"</c> in <see cref="Folder"/>.</summary>
public sealed class AgentProjectSettings
{
    /// <summary>False: no new agents for this project. The app sets it when a start goes wrong.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>GitHub repository, e.g. "me/my-app".</summary>
    public string Repo { get; set; } = "";

    /// <summary>Local folder of that repository.</summary>
    public string Folder { get; set; } = "";

    /// <summary>First message of the agent. {issue} is the issue number.</summary>
    public string StartPrompt { get; set; } = "/issue-agent:work #{issue}";

    public string ReadyLabel { get; set; } = "agent ready";
    public string PermissionMode { get; set; } = "auto";

    /// <summary>The repository name without its owner.</summary>
    [JsonIgnore]
    public string Name => Repo[(Repo.LastIndexOf('/') + 1)..];
}

public sealed class HotkeyBinding
{
    public string Keys { get; set; } = "";
    public string Action { get; set; } = "";
}

/// <summary>Reads "0x10", "16" or the number 16; writes "0x10".</summary>
public sealed class HexByteConverter : JsonConverter<byte>
{
    public override byte Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
            return reader.GetByte();

        var text = reader.GetString()?.Trim() ?? "";
        var ok = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? byte.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
            : byte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

        return ok ? value : throw new JsonException($"Invalid input code '{text}'. Use a value like \"0x10\".");
    }

    public override void Write(Utf8JsonWriter writer, byte value, JsonSerializerOptions options) =>
        writer.WriteStringValue($"0x{value:X2}");
}
