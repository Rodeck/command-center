using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CommandCenter.Settings;

namespace CommandCenter.Features.AgentQueue;

/// <summary>A result that means "ask the owner", with the reason. Not an error of the app.</summary>
public sealed class AskOwnerException(string reason) : Exception(reason);

/// <summary>
/// The git side of a merge. The agent's worktree is only read. The commit is made from its files on top of the newest main
/// branch, checked in a folder of its own, and pushed exactly as it was checked.
/// </summary>
public sealed class MergeRepo(AgentProjectSettings project, string checkFolder, CancellationToken ct)
{
    private static readonly TimeSpan GitTime = TimeSpan.FromMinutes(3);
    private string _main = "main";

    private async Task<ProcessResult> TryGitAsync(string folder, string[] args, IReadOnlyDictionary<string, string>? env = null) =>
        await ProcessRunner.RunAsync(folder, "git", args, GitTime, ct, environment: env);

    private async Task<string> GitAsync(string folder, params string[] args)
    {
        var r = await TryGitAsync(folder, args);
        return r.ExitCode == 0 ? r.Output : throw new InvalidOperationException($"git {args[0]}: {r.FirstError}");
    }

    /// <summary>Gets the newest main branch. Returns its commit.</summary>
    public async Task<string> FetchMainAsync()
    {
        var head = await GitAsync(project.Folder, "ls-remote", "--symref", "origin", "HEAD");
        var line = head.Split('\n').FirstOrDefault(l => l.StartsWith("ref: refs/heads/", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("the main branch of origin is unknown");
        _main = line["ref: refs/heads/".Length..].Split('\t')[0].Trim();
        await GitAsync(project.Folder, "fetch", "-q", "origin", $"+refs/heads/{_main}:refs/remotes/origin/{_main}");
        return (await GitAsync(project.Folder, "rev-parse", $"refs/remotes/origin/{_main}")).Trim();
    }

    public async Task<GateFile?> ReadGateFileAsync(string commit)
    {
        var r = await TryGitAsync(project.Folder, ["show", $"{commit}:{GateFile.RepoPath}"]);
        return r.ExitCode == 0 ? GateFile.Parse(r.Output) : null;
    }

    /// <summary>The worktree folder of an issue: issue-12 or issue-12-short-title.</summary>
    public async Task<string> FindWorktreeAsync(int issue)
    {
        var folders = (await GitAsync(project.Folder, "worktree", "list", "--porcelain")).Split('\n')
            .Where(l => l.StartsWith("worktree ", StringComparison.Ordinal)).Select(l => l[9..].Trim())
            .Where(f => Path.GetFileName(f) is var name &&
                (name == $"issue-{issue}" || name.StartsWith($"issue-{issue}-", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return folders.Count == 1 ? Path.GetFullPath(folders[0])
            : throw new AskOwnerException(folders.Count == 0 ? "the agent's worktree was not found" : "the issue has more than one worktree");
    }

    /// <summary>
    /// The git tree of everything in the worktree, committed or not. Uses a copy of the index, so the worktree stays as it is.
    /// The same files always give the same id.
    /// </summary>
    public async Task<string> TreeAsync(string worktree)
    {
        var index = (await GitAsync(worktree, "rev-parse", "--path-format=absolute", "--git-path", "index")).Trim();
        var copy = Path.Combine(Path.GetTempPath(), $"cc-index-{Guid.NewGuid():N}");
        try
        {
            File.Copy(index, copy);
            var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = copy };
            var add = await TryGitAsync(worktree, ["add", "-A"], env);
            if (add.ExitCode != 0)
                throw new InvalidOperationException($"git add: {add.FirstError}");
            var tree = await TryGitAsync(worktree, ["write-tree"], env);
            return tree.ExitCode == 0 ? tree.Output.Trim() : throw new InvalidOperationException($"git write-tree: {tree.FirstError}");
        }
        finally
        {
            File.Delete(copy);
            File.Delete(copy + ".lock");
        }
    }

    public async Task<string> BaseAsync(string worktree, string main) =>
        (await GitAsync(worktree, "merge-base", "HEAD", main)).Trim();

    public async Task<IReadOnlyList<ChangedFile>> ChangesAsync(string from, string tree)
    {
        // ":100644 100644 <old> <new> M\0path\0"
        var raw = (await GitAsync(project.Folder, "diff", "--raw", "-z", "--no-renames", "--no-abbrev", from, tree)).Split('\0');
        var numbers = new Dictionary<string, int?>();
        foreach (var entry in (await GitAsync(project.Folder, "diff", "--numstat", "-z", "--no-renames", from, tree)).Split('\0'))
        {
            var p = entry.Split('\t', 3);
            if (p.Length == 3)
                numbers[p[2]] = int.TryParse(p[0], out var added) && int.TryParse(p[1], out var removed) ? added + removed : null;
        }

        var files = new List<ChangedFile>();
        for (var i = 0; i + 1 < raw.Length; i += 2)
        {
            var meta = raw[i].TrimStart(':').Split(' ');
            var path = raw[i + 1];
            if (files.Count >= 300)
                throw new AskOwnerException("more than 300 changed files");
            var special = meta[0] is "120000" or "160000" || meta[1] is "120000" or "160000";
            var text = numbers.GetValueOrDefault(path) != null && !special;
            var patch = text ? await GitAsync(project.Folder, "diff", "-U0", "--no-renames", "--no-color", "--no-ext-diff", from, tree, "--", $":(literal){path}") : "";
            files.Add(new ChangedFile(path, meta[4][0], numbers.GetValueOrDefault(path), special,
                text && meta[0] != "000000" ? await GitAsync(project.Folder, "cat-file", "blob", meta[2]) : "",
                text && meta[1] != "000000" ? await GitAsync(project.Folder, "cat-file", "blob", meta[3]) : "",
                patch.Split('\n').SkipWhile(l => !l.StartsWith("@@", StringComparison.Ordinal))
                    .Where(l => l.StartsWith('+')).Select(l => l[1..]).ToList()));
        }
        return files;
    }

    public Task<string> DiffAsync(string from, string to) =>
        GitAsync(project.Folder, "diff", "--no-color", "--no-ext-diff", from, to);

    /// <summary>One commit with the agent's files, on top of main.</summary>
    public async Task<string> CommitAsync(string tree, string from, string main, string message)
    {
        var own = (await GitAsync(project.Folder, "commit-tree", tree, "-p", from, "-m", "agent")).Trim();
        var merged = await TryGitAsync(project.Folder, ["merge-tree", "--write-tree", "--no-messages", main, own]);
        if (merged.ExitCode == 1)
            throw new AskOwnerException("conflict with the main branch");
        if (merged.ExitCode != 0)
            throw new InvalidOperationException($"git merge-tree: {merged.FirstError}");
        return (await GitAsync(project.Folder, "commit-tree", merged.Output.Trim(), "-p", main, "-m", message)).Trim();
    }

    /// <summary>Puts the commit into the check folder and installs packages if a lock file changed.</summary>
    public async Task PrepareAsync(GateFile gate, string commit)
    {
        if (!File.Exists(Path.Combine(checkFolder, ".git")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(checkFolder)!);
            await GitAsync(project.Folder, "worktree", "prune");
            await GitAsync(project.Folder, "worktree", "add", "-q", "--detach", checkFolder, commit);
        }
        await GitAsync(checkFolder, "checkout", "-q", "-f", "--detach", commit);
        await GitAsync(checkFolder, "clean", "-fdq"); // ignored files, like node_modules, stay

        var text = new StringBuilder(string.Join('\n', gate.Setup));
        foreach (var file in gate.LockFiles)
            text.Append(await GitAsync(checkFolder, "rev-parse", $"{commit}:{file}"));
        var state = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        var marker = checkFolder + ".setup";
        if (File.Exists(marker) && File.ReadAllText(marker) == state)
            return;
        File.Delete(marker);
        foreach (var command in gate.Setup)
        {
            var r = await ShellAsync(checkFolder, command, gate.CheckMinutes);
            if (r.ExitCode != 0)
                throw new AskOwnerException($"setup failed: {command}");
        }
        File.WriteAllText(marker, state);
    }

    /// <summary>Runs all checks at the same time. Returns the names of the failed ones. The output goes to log files.</summary>
    public async Task<IReadOnlyList<string>> ChecksAsync(GateFile gate, string logStart)
    {
        var results = await Task.WhenAll(gate.Checks.Select(async check =>
        {
            try
            {
                var r = await ShellAsync(checkFolder, check.Value, gate.CheckMinutes);
                File.WriteAllText($"{logStart}-{string.Concat(check.Key.Select(c => char.IsLetterOrDigit(c) ? c : '-'))}.log", r.Output + "\n" + r.Error);
                return r.ExitCode == 0 ? null : check.Key;
            }
            catch (TimeoutException)
            {
                return $"{check.Key} (took longer than {gate.CheckMinutes} min)";
            }
        }));
        return results.OfType<string>().ToList();
    }

    /// <summary>Pushes the commit as the new main branch. False when main moved in between. Never with force.</summary>
    public async Task<bool> PushAsync(string commit)
    {
        var r = await TryGitAsync(project.Folder, ["push", "origin", $"{commit}:refs/heads/{_main}"]);
        if (r.ExitCode == 0)
            return true;
        if (r.Error.Contains("[rejected]") || r.Error.Contains("fetch first") || r.Error.Contains("cannot lock ref"))
            return false;
        // The answer can get lost after the push arrived.
        if (await FetchMainAsync() == commit)
            return true;
        throw new InvalidOperationException($"git push: {r.FirstError}");
    }

    /// <summary>Removes the agent's worktree and branch, but only while its files are still the merged ones.</summary>
    public async Task CleanUpAsync(GateFile gate, string worktree, string mergedTree)
    {
        foreach (var command in gate.Cleanup)
            await ShellAsync(worktree, command, gate.CheckMinutes);
        if (await TreeAsync(worktree) != mergedTree)
            throw new InvalidOperationException("its files changed after the merge");
        var branch = (await GitAsync(worktree, "branch", "--show-current")).Trim();
        await TryGitAsync(project.Folder, ["worktree", "unlock", worktree]);
        await GitAsync(project.Folder, "worktree", "remove", "--force", worktree);
        if (branch.Length > 0 && branch != _main)
            await GitAsync(project.Folder, "branch", "-D", branch);
    }

    /// <summary>Holds the lock port of the project's own merge script, or null when that script runs now.</summary>
    public static IDisposable? TryLock(int? port)
    {
        if (port is not { } number)
            return new MemoryStream();
        var listener = new TcpListener(IPAddress.Loopback, number) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
            return listener;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private Task<ProcessResult> ShellAsync(string folder, string command, int minutes) =>
        ProcessRunner.RunAsync(folder, "cmd.exe", ["/d", "/c", command], TimeSpan.FromMinutes(minutes), ct, killTree: true);
}
