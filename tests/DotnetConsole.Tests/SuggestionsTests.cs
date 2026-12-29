using DotnetConsole.Host;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace DotnetConsole.Tests;

/// <summary>"Did you mean" hints against a real script session, like the prompt's.</summary>
public class SuggestionsTests
{
    public class Project
    {
        public string Name { get; set; } = "";
        public string Names => Name; // can't be set: no use in an initializer
    }

    public class FakeDb
    {
        public List<Project> Projects { get; } = [];
    }

    private static readonly ScriptOptions Options = ScriptOptions.Default
        .WithReferences(typeof(SuggestionsTests).Assembly, typeof(Enumerable).Assembly)
        .WithImports("System", "System.Linq", "System.Collections.Generic", "DotnetConsole.Tests");

    private static async Task<List<string>> Hints(string code)
    {
        var state = await CSharpScript.RunAsync<object>(
            "using static DotnetConsole.Tests.SuggestionsTests; var db = new FakeDb(); var total = 3;", Options);
        try
        {
            await state.ContinueWithAsync<object>(code, Options);
        }
        catch (CompilationErrorException ex)
        {
            return Suggestions.For(state.Script, Options, code, ex.Diagnostics).OrderBy(h => h.Key).Select(h => h.Value).ToList();
        }

        throw new InvalidOperationException("Expected a compile error.");
    }

    [Theory]
    [InlineData("db.Projectz", "Did you mean Projects?")]                              // member
    [InlineData("db.Projects.Frist()", "Did you mean First?")]                         // extension method
    [InlineData("db.Projects.Frist<Project>()", "Did you mean First?")]                // with its type written out
    [InlineData("db.Projects.Where(p => p.Nmae == \"x\")", "Did you mean Name?")]      // inside a lambda
    [InlineData("totl + 1", "Did you mean total?")]                                    // earlier variable
    [InlineData("Console.WritLine(1)", "Did you mean WriteLine?")]                     // static member
    [InlineData("new List<Projct>()", "Did you mean Project?")]                        // type
    [InlineData("new Project { Nmae = \"x\" }", "Did you mean Name?")]                 // initializer
    public async Task Suggests_the_closest_name(string code, string hint) => Assert.Equal([hint], await Hints(code));

    [Fact]
    public async Task Each_mistake_gets_its_own_hint() =>
        Assert.Equal(["Did you mean Projects?", "Did you mean total?"], await Hints("db.Projectz.Count + totl"));

    [Theory]
    [InlineData("foo")]
    [InlineData("db.Zebras")]
    [InlineData("int n = \"text\";")] // not about a name
    public async Task Stays_quiet_when_nothing_is_close(string code) => Assert.Empty(await Hints(code));

    [Theory]
    [InlineData("id", new[] { "Id", "Is" }, new[] { "Id" })]                  // short: case only
    [InlineData("Naem", new[] { "Name", "Game" }, new[] { "Name" })]          // swapped letters
    [InlineData("Coun", new[] { "Count", "County" }, new[] { "Count" })]      // only the nearest
    [InlineData("Post", new[] { "Posts", "Host", "Most", "Past" }, new[] { "Host", "Most", "Past" })] // at most three
    [InlineData("Users", new[] { "Users" }, new string[0])]                   // never the same name
    public void Picks_the_nearest_names(string typed, string[] names, string[] expected) =>
        Assert.Equal(expected, Suggestions.Closest(typed, names));
}
