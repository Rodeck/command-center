using System.Diagnostics;
using System.IO;
using CommandCenter.Core;
using CommandCenter.Settings;

namespace CommandCenter.Features.ProjectLauncher;

/// <summary>Lists the folders in the projects root and opens one in VS Code.</summary>
public sealed class ProjectLauncherService(ActivityLog log, Func<ProjectsSettings> settings)
{
    /// <summary>Top-level folders of the projects root. Hidden folders and ".name" folders are left out.</summary>
    public IReadOnlyList<ProjectInfo> ListProjects()
    {
        var root = settings().Root;
        try
        {
            return new DirectoryInfo(root)
                .EnumerateDirectories()
                .Where(d => !d.Name.StartsWith('.') && !d.Attributes.HasFlag(FileAttributes.Hidden))
                .Select(d => new ProjectInfo(d.Name, d.FullName))
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log.Error($"Cannot list projects in '{root}': {ex.Message}");
            return [];
        }
    }

    public void Open(ProjectInfo project)
    {
        var editor = FindVsCode();
        if (editor == null)
        {
            log.Error("VS Code not found. Install it or add its 'bin' folder to PATH.");
            return;
        }

        try
        {
            var start = new ProcessStartInfo(editor) { UseShellExecute = false, WorkingDirectory = project.Path };
            start.ArgumentList.Add(project.Path);
            Process.Start(start)?.Dispose();
            log.Info($"Opened {project.Name} in VS Code.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.Error($"Cannot open {project.Name} in VS Code: {ex.Message}");
        }
    }

    /// <summary>
    /// Code.exe, found next to the "code" command on PATH (its bin folder) or in the default install folders.
    /// Started directly, so no console window flashes and folder names need no shell quoting.
    /// </summary>
    internal static string? FindVsCode()
    {
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(dir => File.Exists(Path.Combine(dir, "code.cmd")))
            .Select(dir => Path.Combine(dir, "..", "Code.exe"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "Microsoft VS Code", "Code.exe"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Microsoft VS Code", "Code.exe"));

        return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
    }
}
