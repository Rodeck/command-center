using System.IO;
using System.Text.Json;

namespace CommandCenter.Settings;

public sealed class SettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        // Local file only: write "Ctrl+Alt+M", not "Ctrl+Alt+M".
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public SettingsStore(string filePath) => FilePath = filePath;

    public string FilePath { get; }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CommandCenter", "settings.json");

    /// <summary>
    /// Loads settings. Creates the file with defaults if it is missing.
    /// If the file is invalid, returns defaults and an error, and leaves the file untouched.
    /// </summary>
    public (AppSettings Settings, string? Error) Load()
    {
        if (!File.Exists(FilePath))
        {
            var defaults = AppSettings.CreateDefault();
            Save(defaults);
            return (defaults, null);
        }

        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions);
            if (settings == null)
                return (AppSettings.CreateDefault(), "Settings file is empty. Using defaults.");
            settings.AgentQueue.MoveOldSettings();
            return (settings, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return (AppSettings.CreateDefault(), $"Cannot read settings ({ex.Message}). Using defaults.");
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
