using System.IO;
using CommandCenter.Core;
using CommandCenter.Features.ProjectLauncher;
using CommandCenter.Settings;

namespace CommandCenter.Tests;

public class ProjectSearchTests : IDisposable
{
    private static readonly ProjectInfo[] Projects =
        new[] { "command-center", "mail-notifier", "PhotoMirror", "photo-mirror", "power-manager", "webshop-v3", "webshop-v3-mobile", "dash", "dashboard", "task-runner-backend" }
            .Select(n => new ProjectInfo(n, @"D:\projects\" + n))
            .ToArray();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cc-tests-" + Guid.NewGuid().ToString("N"));

    private static string[] Names(string query, int max = 10) =>
        ProjectSearch.Search(Projects, query, max).Select(p => p.Name).ToArray();

    [Fact]
    public void Empty_query_returns_nothing()
    {
        Assert.Empty(Names(""));
        Assert.Empty(Names("   "));
    }

    [Fact]
    public void Exact_name_ranks_before_longer_names_with_same_start()
    {
        Assert.Equal(["dash", "dashboard"], Names("dash"));
    }

    [Fact]
    public void Finds_text_in_the_middle_of_a_name_case_insensitive()
    {
        Assert.Equal("command-center", Names("CENTER").First());
        Assert.Contains("PhotoMirror", Names("mirror"));
    }

    [Fact]
    public void Every_word_must_match()
    {
        Assert.Equal(["webshop-v3-mobile"], Names("webshop mobile"));
        Assert.Empty(Names("webshop desktop"));
    }

    [Fact]
    public void Ignores_separators_and_matches_letters_in_order()
    {
        Assert.Equal("command-center", Names("commandcenter").First());
        Assert.Equal("command-center", Names("cmdc").First());
    }

    [Fact]
    public void Prefix_ranks_before_word_start_before_contains()
    {
        Assert.Equal(["task-runner-backend"], Names("back"));
        Assert.True(ProjectSearch.Score("power-manager", ["man"]) > ProjectSearch.Score("command-center", ["man"]));
    }

    [Theory]
    [InlineData("weatherstations", "weatherstation")] // extra letter
    [InlineData("comand-center", "command-center")]     // missing letter
    [InlineData("dashbaord", "dashboard")]             // swapped letters
    [InlineData("pwoer", "power-manager")]             // swapped letters, 5-letter word
    public void Finds_names_with_small_typos(string query, string expected)
    {
        var projects = Projects.Append(new ProjectInfo("weatherstation", @"D:\projects\weatherstation"));
        Assert.Equal(expected, ProjectSearch.Search(projects, query, 10).First().Name);
    }

    [Fact]
    public void Short_words_and_big_typos_do_not_match()
    {
        Assert.Empty(Names("dsxh"));          // 4 letters: no typos allowed
        Assert.Empty(Names("spidermansolutions"));
    }

    [Fact]
    public void Typo_distance_counts_changes_to_a_part_of_the_name()
    {
        Assert.Equal(0, ProjectSearch.TypoDistance("weatherstation", "station"));
        Assert.Equal(1, ProjectSearch.TypoDistance("weatherstation", "weatherstations"));
        Assert.Equal(1, ProjectSearch.TypoDistance("dashboard", "dashbaord"));
    }

    [Fact]
    public void Respects_max_results()
    {
        Assert.Equal(2, Names("e", max: 2).Length);
    }

    [Fact]
    public void Lists_only_visible_top_level_folders()
    {
        var root = Path.Combine(_dir, "root");
        Directory.CreateDirectory(Path.Combine(root, "beta", "nested"));
        Directory.CreateDirectory(Path.Combine(root, "Alpha"));
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var hidden = Directory.CreateDirectory(Path.Combine(root, "secret"));
        hidden.Attributes |= FileAttributes.Hidden;
        File.WriteAllText(Path.Combine(root, "notes.txt"), "x");

        var service = new ProjectLauncherService(NewLog(), () => new ProjectsSettings { Root = root });

        Assert.Equal(["Alpha", "beta"], service.ListProjects().Select(p => p.Name));
    }

    [Fact]
    public void Missing_root_returns_empty_list()
    {
        var service = new ProjectLauncherService(NewLog(), () => new ProjectsSettings { Root = Path.Combine(_dir, "missing") });
        Assert.Empty(service.ListProjects());
    }

    private ActivityLog NewLog() => new(Path.Combine(_dir, "logs", "test.log"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }
}
