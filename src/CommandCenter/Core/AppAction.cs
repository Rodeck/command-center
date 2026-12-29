namespace CommandCenter.Core;

/// <summary>Something the user can run from a shortcut, the tray menu or the dashboard.</summary>
public sealed record AppAction(string Id, string Title, string Subtitle, Func<Task> Run);
