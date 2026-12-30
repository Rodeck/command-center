using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace CommandCenter.Features.AgentQueue;

public sealed record ProcessResult(int ExitCode, string Output, string Error)
{
    public string FirstError => (Error + "\n" + Output)
        .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "no message";
}

/// <summary>Runs a console program without a window.</summary>
public static class ProcessRunner
{
    /// <param name="readOutput">
    /// False for "claude --bg": it can leave its background service behind with the output still open, so reading to the end
    /// could wait forever. Then only the exit code and, after an error, the error text are returned.
    /// </param>
    public static async Task<ProcessResult> RunAsync(string folder, string file, IEnumerable<string> args, TimeSpan limit, CancellationToken ct,
        string? input = null, IReadOnlyDictionary<string, string>? environment = null, bool readOutput = true, bool killTree = false)
    {
        if (!Directory.Exists(folder))
            throw new InvalidOperationException($"folder {folder} not found");

        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = folder,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        // The agents must use the Claude subscription, and must not think they run inside another Claude session.
        foreach (var key in psi.Environment.Keys.Where(k =>
                     k.Equals("ANTHROPIC_API_KEY", StringComparison.OrdinalIgnoreCase) ||
                     k.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(key);
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
            psi.Environment[key] = value;

        var name = Path.GetFileNameWithoutExtension(file);
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException($"{name} did not start");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"{name} did not start: {ex.Message}");
        }

        using (process)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(limit);
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                try
                {
                    if (input != null)
                        await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // The program ended without reading its input: its exit code tells why.
                }
                await process.WaitForExitAsync(timeout.Token);
                if (readOutput)
                    return new ProcessResult(process.ExitCode, await stdout, await stderr);
                if (process.ExitCode != 0)
                    await Task.WhenAny(stderr, Task.Delay(TimeSpan.FromSeconds(2), ct));
                return new ProcessResult(process.ExitCode, "", stderr.IsCompletedSuccessfully ? stderr.Result : "");
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                    process.Kill(killTree); // not the tree for claude: its background service may be a child
                if (ct.IsCancellationRequested)
                    throw;
                throw new TimeoutException($"{name} took longer than {limit.TotalSeconds:0} s");
            }
        }
    }
}
