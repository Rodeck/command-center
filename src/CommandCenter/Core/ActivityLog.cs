using System.IO;

namespace CommandCenter.Core;

public enum LogLevel { Info, Success, Warning, Error }

public sealed record LogEntry(DateTime Time, LogLevel Level, string Message);

/// <summary>In-app activity feed, also written to %APPDATA%\CommandCenter\logs\app.log.</summary>
public sealed class ActivityLog
{
    private const long MaxFileBytes = 1_000_000;
    private readonly string _filePath;
    private readonly object _fileLock = new();

    public ActivityLog(string filePath)
    {
        _filePath = filePath;
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
    }

    private const int RecentCapacity = 200;
    private readonly Queue<LogEntry> _recent = new();

    public event Action<LogEntry>? EntryAdded;

    /// <summary>Latest entries, oldest first. Lets a window that opens later show what already happened.</summary>
    public IReadOnlyList<LogEntry> Recent()
    {
        lock (_recent) return _recent.ToList();
    }

    public void Info(string message) => Add(LogLevel.Info, message);
    public void Success(string message) => Add(LogLevel.Success, message);
    public void Warning(string message) => Add(LogLevel.Warning, message);
    public void Error(string message) => Add(LogLevel.Error, message);

    private void Add(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        lock (_recent)
        {
            _recent.Enqueue(entry);
            while (_recent.Count > RecentCapacity)
                _recent.Dequeue();
        }
        lock (_fileLock)
        {
            try
            {
                if (File.Exists(_filePath) && new FileInfo(_filePath).Length > MaxFileBytes)
                    File.Move(_filePath, _filePath + ".old", overwrite: true);
                File.AppendAllText(_filePath, $"{entry.Time:yyyy-MM-dd HH:mm:ss} [{level}] {message}{Environment.NewLine}");
            }
            catch (IOException)
            {
                // Logging must never break an action.
            }
        }
        EntryAdded?.Invoke(entry);
    }
}
