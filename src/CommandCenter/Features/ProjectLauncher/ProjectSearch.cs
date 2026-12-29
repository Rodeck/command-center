namespace CommandCenter.Features.ProjectLauncher;

public sealed record ProjectInfo(string Name, string Path);

/// <summary>
/// Matches a typed query against project folder names. Every word of the query must match.
/// A word matches as: the whole name, the start of the name, the start of a word in the name
/// ("center" in "command-center", "Mirror" in "PhotoMirror"), anywhere in the name, or as
/// letters in order ("cmdc" in "command-center"), or with a small typo ("weatherstations" for
/// "weatherstation"). Better matches rank higher.
/// </summary>
public static class ProjectSearch
{
    private const string Separators = "-_. ";

    public static IReadOnlyList<ProjectInfo> Search(IEnumerable<ProjectInfo> projects, string? query, int max)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
            return [];

        return projects
            .Select(p => (Project: p, Score: Score(p.Name, words)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Project.Name.Length)
            .ThenBy(x => x.Project.Name, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .Select(x => x.Project)
            .ToList();
    }

    /// <summary>0 when any word does not match; otherwise higher is better.</summary>
    public static int Score(string name, IReadOnlyList<string> words)
    {
        var total = 0;
        foreach (var word in words)
        {
            var score = ScoreWord(name, word);
            if (score == 0)
                return 0;
            total += score;
        }
        return total;
    }

    private static int ScoreWord(string name, string word)
    {
        if (name.Equals(word, StringComparison.OrdinalIgnoreCase))
            return 100;
        if (name.StartsWith(word, StringComparison.OrdinalIgnoreCase))
            return 80;

        var index = name.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            for (var i = index; i >= 0; i = NextIndex(name, word, i))
            {
                if (IsWordStart(name, i))
                    return 60;
            }
            return 40;
        }

        // "commandcenter" or "command center" should still find "command-center".
        var bareName = Strip(name);
        var bareWord = Strip(word);
        if (bareWord.Length > 0 && bareName.Contains(bareWord, StringComparison.OrdinalIgnoreCase))
            return 40;

        if (IsSubsequence(bareName, bareWord))
            return 10;

        // Typos: "weatherstations" still finds "weatherstation".
        return TypoDistance(bareName, bareWord) <= AllowedTypos(bareWord.Length) ? 5 : 0;
    }

    /// <summary>No typos for short words (too many false matches), 1 from 5 letters, 2 from 9 letters.</summary>
    private static int AllowedTypos(int length) => length switch
    {
        < 5 => 0,
        < 9 => 1,
        _ => 2,
    };

    /// <summary>
    /// Fewest letter changes (insert, delete, replace, swap two neighbours) that make
    /// <paramref name="word"/> appear somewhere in <paramref name="text"/>. Case-insensitive.
    /// </summary>
    internal static int TypoDistance(string text, string word)
    {
        if (word.Length == 0)
            return 0;

        var t = text.ToLowerInvariant();
        var w = word.ToLowerInvariant();

        // Row i holds the cost of matching w[..i] ending at each text position.
        // Row 0 is all zeros, so the match may start anywhere in the text.
        var beforePrevious = new int[t.Length + 1];
        var previous = new int[t.Length + 1];
        var current = new int[t.Length + 1];
        for (var i = 1; i <= w.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= t.Length; j++)
            {
                var cost = Math.Min(previous[j - 1] + (t[j - 1] == w[i - 1] ? 0 : 1),
                                    Math.Min(previous[j] + 1, current[j - 1] + 1));
                if (i > 1 && j > 1 && t[j - 1] == w[i - 2] && t[j - 2] == w[i - 1])
                    cost = Math.Min(cost, beforePrevious[j - 2] + 1);
                current[j] = cost;
            }
            (beforePrevious, previous, current) = (previous, current, beforePrevious);
        }
        return previous.Min();
    }

    private static int NextIndex(string name, string word, int from) =>
        from + 1 >= name.Length ? -1 : name.IndexOf(word, from + 1, StringComparison.OrdinalIgnoreCase);

    private static bool IsWordStart(string name, int i) =>
        i == 0
        || Separators.Contains(name[i - 1])
        || (char.IsUpper(name[i]) && char.IsLower(name[i - 1]))
        || (char.IsDigit(name[i]) && !char.IsDigit(name[i - 1]));

    private static string Strip(string text) =>
        new(text.Where(c => !Separators.Contains(c)).ToArray());

    private static bool IsSubsequence(string text, string letters)
    {
        if (letters.Length == 0)
            return false;
        var j = 0;
        foreach (var c in text)
        {
            if (char.ToLowerInvariant(c) == char.ToLowerInvariant(letters[j]) && ++j == letters.Length)
                return true;
        }
        return false;
    }
}
