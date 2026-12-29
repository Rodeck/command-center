using System.IO;
using System.Text;
using System.Text.Json;

namespace CommandCenter.Features.ClaudeStatus;

public sealed record GitInfo(string Repo, string Branch);

/// <summary>
/// Adds the session title (from the transcript) and the git repo and branch (from the .git folder)
/// to each session. Reads files only, starts no processes. Results are cached.
/// </summary>
public sealed class SessionDetails
{
    private static readonly TimeSpan GitRefresh = TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, TitleState> _titles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime ReadAt, GitInfo? Info)> _git = new(StringComparer.OrdinalIgnoreCase);

    private sealed class TitleState
    {
        public long Offset;
        public string? AiTitle;
        public string? CustomTitle;
    }

    public ClaudeSessionView Enrich(ClaudeSessionView view, DateTime now)
    {
        var git = view.Cwd == null ? null : Git(view.Cwd, now);
        return view with
        {
            Title = view.TranscriptPath == null ? null : Title(view.TranscriptPath),
            Repo = git?.Repo,
            Branch = git?.Branch,
        };
    }

    /// <summary>Forgets transcripts and folders that no session uses any more.</summary>
    public void Prune(IReadOnlyCollection<ClaudeSessionView> views)
    {
        var transcripts = views.Select(v => v.TranscriptPath).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _titles.Keys.Where(k => !transcripts.Contains(k)).ToList())
            _titles.Remove(key);

        var dirs = views.Select(v => v.Cwd).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _git.Keys.Where(k => !dirs.Contains(k)).ToList())
            _git.Remove(key);
    }

    private GitInfo? Git(string cwd, DateTime now)
    {
        if (_git.TryGetValue(cwd, out var cached) && now - cached.ReadAt < GitRefresh)
            return cached.Info;

        GitInfo? info;
        try
        {
            info = ReadGit(cwd);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            info = null;
        }
        _git[cwd] = (now, info);
        return info;
    }

    /// <summary>
    /// Finds the repository that contains <paramref name="cwd"/>. Handles worktrees (".git" is a file).
    /// Repo name: last part of the "origin" remote URL, else the repository folder name.
    /// Branch: from HEAD, or the short commit id when detached.
    /// </summary>
    internal static GitInfo? ReadGit(string cwd)
    {
        for (var dir = new DirectoryInfo(cwd); dir != null; dir = dir.Parent)
        {
            var dotGit = Path.Combine(dir.FullName, ".git");
            string gitDir;
            if (Directory.Exists(dotGit))
                gitDir = dotGit;
            else if (File.Exists(dotGit))
            {
                var line = File.ReadAllText(dotGit).Trim();
                if (!line.StartsWith("gitdir:", StringComparison.Ordinal))
                    return null;
                gitDir = Path.GetFullPath(Path.Combine(dir.FullName, line["gitdir:".Length..].Trim()));
            }
            else
                continue;

            var commonDir = gitDir;
            var commonFile = Path.Combine(gitDir, "commondir");
            if (File.Exists(commonFile))
                commonDir = Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(commonFile).Trim()));

            var repoRoot = Path.GetFileName(commonDir) == ".git" ? Path.GetDirectoryName(commonDir)! : dir.FullName;
            var repo = OriginName(Path.Combine(commonDir, "config")) ?? Path.GetFileName(repoRoot);
            return new GitInfo(repo, Branch(Path.Combine(gitDir, "HEAD")));
        }
        return null;
    }

    private static string Branch(string headFile)
    {
        if (!File.Exists(headFile))
            return "?";
        var head = File.ReadAllText(headFile).Trim();
        const string prefix = "ref: refs/heads/";
        if (head.StartsWith(prefix, StringComparison.Ordinal))
            return head[prefix.Length..];
        if (head.StartsWith("ref: ", StringComparison.Ordinal))
            return head["ref: ".Length..];
        return head.Length >= 7 ? head[..7] : head;
    }

    /// <summary>"https://github.com/me/repo.git" or "git@github.com:me/repo.git" → "repo".</summary>
    private static string? OriginName(string configFile)
    {
        if (!File.Exists(configFile))
            return null;
        var inOrigin = false;
        foreach (var raw in File.ReadLines(configFile))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                inOrigin = line.Replace(" ", "") == "[remote\"origin\"]";
                continue;
            }
            if (!inOrigin || !line.StartsWith("url", StringComparison.Ordinal))
                continue;
            var eq = line.IndexOf('=');
            if (eq < 0)
                continue;
            var url = line[(eq + 1)..].Trim().TrimEnd('/');
            var name = url[(url.LastIndexOfAny(['/', ':', '\\']) + 1)..];
            if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];
            return name.Length > 0 ? name : null;
        }
        return null;
    }

    /// <summary>
    /// The session title: the newest "custom-title" (from /rename), else the newest "ai-title"
    /// that Claude Code writes into the transcript. Reads only the part of the file added since the last call.
    /// </summary>
    private string? Title(string transcriptPath)
    {
        if (!_titles.TryGetValue(transcriptPath, out var state))
            _titles[transcriptPath] = state = new TitleState();
        try
        {
            ReadNewLines(transcriptPath, state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Missing or busy: keep what we have, try again next time.
        }
        return state.CustomTitle ?? state.AiTitle;
    }

    private static void ReadNewLines(string path, TitleState state)
    {
        if (!File.Exists(path))
            return;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < state.Offset)
            state.Offset = 0; // file was replaced
        if (stream.Length == state.Offset)
            return;

        stream.Position = state.Offset;
        var buffer = new byte[64 * 1024];
        var pending = new List<byte>();
        long consumed = state.Offset;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            var start = 0;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != (byte)'\n')
                    continue;
                pending.AddRange(new ArraySegment<byte>(buffer, start, i - start));
                consumed += pending.Count + 1;
                ParseLine(pending, state);
                pending.Clear();
                start = i + 1;
            }
            pending.AddRange(new ArraySegment<byte>(buffer, start, read - start));
        }
        // A last line without '\n' is still being written: read it again next time.
        state.Offset = consumed;
    }

    private static readonly byte[] AiTitleMark = Encoding.UTF8.GetBytes("\"ai-title\"");
    private static readonly byte[] CustomTitleMark = Encoding.UTF8.GetBytes("\"custom-title\"");

    private static void ParseLine(List<byte> line, TitleState state)
    {
        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(line);
        // Cheap test first: almost no line is a title line.
        if (span.IndexOf(AiTitleMark) < 0 && span.IndexOf(CustomTitleMark) < 0)
            return;
        try
        {
            using var doc = JsonDocument.Parse(line.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type))
                return;
            var isAi = type.ValueKind == JsonValueKind.String && type.GetString() == "ai-title";
            var isCustom = type.ValueKind == JsonValueKind.String && type.GetString() == "custom-title";
            if (!isAi && !isCustom)
                return;
            if (!root.TryGetProperty(isAi ? "aiTitle" : "customTitle", out var value) || value.ValueKind != JsonValueKind.String)
                return;
            var title = value.GetString()?.Trim();
            if (string.IsNullOrEmpty(title))
                return;
            if (isAi)
                state.AiTitle = title;
            else
                state.CustomTitle = title;
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>For tests: reads the title of a transcript file from the start.</summary>
    internal static string? ReadTitle(string transcriptPath)
    {
        var state = new TitleState();
        ReadNewLines(transcriptPath, state);
        return state.CustomTitle ?? state.AiTitle;
    }
}
