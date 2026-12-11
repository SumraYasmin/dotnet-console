using System.Diagnostics;

namespace DotnetConsole.Tests;

/// <summary>Runs the real tool, as a user would, with typed lines on stdin.</summary>
internal static class ConsoleRunner
{
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    public static readonly string RepoRoot = FindRepoRoot();

    public static string Fixture(string relativePath) => Path.Combine(RepoRoot, relativePath);

    public sealed record Result(int ExitCode, string Output)
    {
        public override string ToString() => $"exit {ExitCode}:\n{Output}";
    }

    public static Result Run(string workingDirectory, IEnumerable<string> lines, params string[] args) =>
        RunCore(workingDirectory, lines, database: null, args);

    /// <summary>Runs against a SQLite file the caller owns, so several runs can share data.</summary>
    public static Result RunOnDatabase(string database, string workingDirectory, IEnumerable<string> lines, params string[] args) =>
        RunCore(workingDirectory, lines, database, args);

    private static Result RunCore(string workingDirectory, IEnumerable<string> lines, string? database, string[] args)
    {
        var tool = Path.Combine(RepoRoot, "src", "DotnetConsole", "bin", Configuration, "net8.0", "dotnet-console.dll");
        if (!File.Exists(tool)) throw new InvalidOperationException($"Build the solution first; {tool} is missing.");

        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(tool);
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        // A fresh SQLite file per run unless the caller gave one, so tests never share data by accident.
        var db = database ?? Path.Combine(Path.GetTempPath(), $"dotnet-console-test-{Guid.NewGuid():N}.db");
        psi.Environment["ConnectionStrings__Default"] = $"Data Source={db}";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment.Remove("ASPNETCORE_ENVIRONMENT");
        psi.Environment.Remove("DOTNET_ENVIRONMENT");

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        foreach (var line in lines) process.StandardInput.WriteLine(line);
        process.StandardInput.Close();

        if (!process.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"dotnet console did not exit.\n{stdout.Result}{stderr.Result}");
        }

        if (database is null)
        {
            try { File.Delete(db); } catch { /* best effort */ }
        }
        return new Result(process.ExitCode, stdout.Result + stderr.Result);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DotnetConsole.sln"))) return dir.FullName;
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }
}
