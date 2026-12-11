namespace DotnetConsole.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EndToEnd
{
    // The fixture apps get built by the tool itself, so these tests must not run at the same time.
    public const string Name = "end-to-end";
}

/// <summary>The real tool against real apps: build, boot, type lines, read the answers.</summary>
[Collection(EndToEnd.Name)]
public class EndToEndTests
{
    private static readonly string Net8App = ConsoleRunner.Fixture("samples/SampleApp");
    private static readonly string Net7App = ConsoleRunner.Fixture("tests/Fixtures/Net7App");
    private static readonly string WorkerApp = ConsoleRunner.Fixture("tests/Fixtures/WorkerApp");

    [Fact]
    public void Net8_web_app_queries_services_and_errors()
    {
        var result = ConsoleRunner.Run(Net8App,
        [
            "db.Database.EnsureCreated()",
            "db.Users.Count()",
            "var ada = db.Users.First(x => x.Name == \"Ada\")",
            "Get<IGreeter>().Greet(\"Test\")",
            "db.Users.CountAsync()",
            "foo",
            "db.Users.First(x => x.Id == 999)",
            "ada.Email",
            "exit",
        ]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("db               SampleApp.Data.AppDbContext", result.Output);
        Assert.Contains("=> 2", result.Output);                                   // Count() and CountAsync()
        Assert.Contains("User { Id = 1, Email = \"ada@example.com\", Name = \"Ada\"", result.Output); // var without ;
        Assert.Contains("=> \"Hi, Test!\"", result.Output);                       // app service + config
        Assert.Contains("CS0103: The name 'foo' does not exist", result.Output);  // compile error
        Assert.Contains("InvalidOperationException: Sequence contains no elements", result.Output);
        Assert.Contains("=> \"ada@example.com\"", result.Output);                 // variables survive errors
    }

    [Fact]
    public void Net7_app_that_ships_its_own_roslyn()
    {
        // Regression: a net8-only host (System.Runtime 8.0) and a clashing Microsoft.CodeAnalysis.
        var result = ConsoleRunner.Run(Net7App,
        [
            "db.Database.EnsureCreated()",
            "db.Users.Count()",
            "typeof(Microsoft.CodeAnalysis.SyntaxTree).Assembly.GetName().Version",
            "exit",
        ]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("=> 2", result.Output);
        Assert.Contains("=> 4.0.0.0", result.Output); // the app's own Roslyn is still the one the prompt sees
        Assert.DoesNotContain("FileLoadException", result.Output);
    }

    [Fact]
    public void Worker_app_without_ef_core()
    {
        var result = ConsoleRunner.Run(WorkerApp,
        [
            "Get<IClock>().Today.Year",
            "Get<IConfiguration>()[\"Name\"]",
            "exit",
        ]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("No DbContext registered", result.Output);
        Assert.Contains("=> 2026", result.Output);
        Assert.Contains("=> \"worker\"", result.Output);
        Assert.DoesNotContain("Hosted services must not start", result.Output);
    }

    [Fact]
    public void Environment_argument_boots_production()
    {
        var result = ConsoleRunner.Run(Net8App, ["exit"], "production");

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("SampleApp (Production)", result.Output);
        Assert.Contains("PRODUCTION", result.Output);
    }

    [Fact]
    public void Reload_rebuilds_and_starts_a_fresh_console()
    {
        var result = ConsoleRunner.Run(Net8App, ["reload!", "exit"]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("Reloading...", result.Output);
        Assert.Equal(2, result.Output.Split("dotnet console for SampleApp").Length - 1);
    }

    [Fact]
    public void Outside_a_project_it_explains_what_to_do()
    {
        var empty = Directory.CreateTempSubdirectory("dotnet-console-empty-").FullName;
        try
        {
            var result = ConsoleRunner.Run(empty, []);

            Assert.Equal(1, result.ExitCode);
            Assert.Contains("No .csproj or .sln found", result.Output);
        }
        finally
        {
            Directory.Delete(empty);
        }
    }
}
