using DotnetConsole.Editing;

namespace DotnetConsole.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-console-history-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Entries_survive_a_restart()
    {
        var file = Path.Combine(_dir, "nested", "app.txt");

        var first = History.Load(file);
        first.Add("db.Users.Count()");
        first.Add("var x = 1");

        Assert.Equal(["db.Users.Count()", "var x = 1"], History.Load(file).Entries);
    }

    [Fact]
    public void Blank_lines_and_repeats_are_skipped()
    {
        var history = History.Load(Path.Combine(_dir, "app.txt"));
        history.Add("a");
        history.Add("a");
        history.Add("   ");
        history.Add("b");
        history.Add("a");

        Assert.Equal(["a", "b", "a"], history.Entries);
    }

    [Fact]
    public void Only_the_newest_entries_are_kept()
    {
        var file = Path.Combine(_dir, "app.txt");
        File.WriteAllLines(file, Enumerable.Range(1, History.MaxEntries + 50).Select(i => $"line {i}"));

        var history = History.Load(file);

        Assert.Equal(History.MaxEntries, history.Entries.Count);
        Assert.Equal($"line {History.MaxEntries + 50}", history.Entries[^1]);
    }

    [Fact]
    public void Each_project_gets_its_own_file()
    {
        var a = History.FileFor("Api", "/work/one/Api");
        var b = History.FileFor("Api", "/work/two/Api");

        Assert.NotEqual(a, b);
        Assert.StartsWith("Api-", Path.GetFileName(a));
    }
}
