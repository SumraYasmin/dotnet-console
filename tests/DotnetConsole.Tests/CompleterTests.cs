using DotnetConsole.Host;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace DotnetConsole.Tests;

/// <summary>Completion against a real script session, like the prompt's.</summary>
public class CompleterTests
{
    public class Project
    {
        public string ProjectNumber { get; set; } = "";
        public string Name { get; set; } = "";
    }

    public class FakeDb
    {
        public List<Project> Projects { get; } = [];
        public List<Project> ProjectNotes { get; } = [];
        public int SaveChanges() => 0;
    }

    private static readonly ScriptOptions Options = ScriptOptions.Default
        .WithReferences(typeof(CompleterTests).Assembly, typeof(Enumerable).Assembly)
        .WithImports("System", "System.Linq", "System.Collections.Generic");

    private static async Task<ScriptState<object>> Session() =>
        await CSharpScript.RunAsync<object>(
            "var db = new DotnetConsole.Tests.CompleterTests.FakeDb(); var count = 3;", Options);

    private static async Task<List<string>> Complete(string line, string pending = "")
    {
        var state = await Session();
        var result = Completer.Complete(state.Script, Options, pending, line, line.Length);
        return result?.Items.ToList() ?? [];
    }

    [Fact]
    public async Task Members_after_a_dot()
    {
        Assert.Equal(["ProjectNotes", "Projects"], await Complete("db.Pro"));
        Assert.Contains("SaveChanges", await Complete("db."));
    }

    [Fact]
    public async Task Linq_extension_methods_on_collections()
    {
        var items = await Complete("db.Projects.Wh");

        Assert.Equal(["Where"], items);
    }

    [Fact]
    public async Task Lambda_parameters_know_their_type()
    {
        var items = await Complete("db.Projects.FirstOrDefault(x => x.Proj");

        Assert.Equal(["ProjectNumber"], items);
    }

    [Fact]
    public async Task Earlier_variables_and_types_in_scope()
    {
        Assert.Contains("count", await Complete("cou"));
        Assert.Contains("Console", await Complete("Conso"));
    }

    [Fact]
    public async Task Static_members_of_a_type()
    {
        Assert.Contains("WriteLine", await Complete("Console.WriteL"));
        Assert.Contains("UtcNow", await Complete("DateTime.Utc"));
    }

    [Fact]
    public async Task Case_insensitive_when_nothing_matches_exactly()
    {
        Assert.Equal(["Projects"], await Complete("db.projects"));
    }

    [Fact]
    public async Task Earlier_lines_of_an_unfinished_submission_count()
    {
        var items = await Complete("p.Na", pending: "foreach (var p in db.Projects)\n{\n");

        Assert.Equal(["Name"], items);
    }

    [Fact]
    public async Task Nothing_to_offer_returns_null()
    {
        Assert.Empty(await Complete("db.Zzz"));
    }
}
