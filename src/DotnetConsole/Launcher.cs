using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using DotnetConsole.Host;

namespace DotnetConsole;

/// <summary>
/// What `dotnet console` runs: find the project, build it, start the host process, and
/// rebuild + restart it when the user types <c>reload!</c>.
/// </summary>
internal static class Launcher
{
    private sealed record Options(string? Project, string Environment, bool NoBuild, string Configuration, bool Sandbox, bool NoHistory, bool NoConfirm);

    public static int Run(string[] args)
    {
        Options options;
        try
        {
            var parsed = Parse(args);
            if (parsed is null) return 0; // --help / --version
            options = parsed;
        }
        catch (UsageException ex)
        {
            Ui.Error(ex.Message);
            Ui.Line("Run `dotnet console --help` for usage.");
            return 1;
        }

        string project;
        try
        {
            project = ProjectLocator.Find(options.Project, Directory.GetCurrentDirectory());
        }
        catch (UsageException ex)
        {
            Ui.Error(ex.Message);
            return 1;
        }

        var projectDir = Path.GetDirectoryName(project)!;
        var projectName = Path.GetFileNameWithoutExtension(project);

        // The console process inherits this; the variable also works on its own.
        if (options.NoHistory) Environment.SetEnvironmentVariable(Editing.History.DisableVariable, "1");

        while (true)
        {
            if (!options.NoBuild)
            {
                Ui.Info($"Building {projectName}...");
                if (!Build(project, options.Configuration)) return 1;
            }

            var targetPath = GetTargetPath(project, options.Configuration);
            if (targetPath is null) return 1;

            var depsFile = Path.ChangeExtension(targetPath, ".deps.json");
            var runtimeConfig = Path.ChangeExtension(targetPath, ".runtimeconfig.json");
            if (!File.Exists(targetPath) || !File.Exists(runtimeConfig))
            {
                Ui.Error($"Could not find the built app at {targetPath}.");
                Ui.Error("dotnet console needs an executable project (a web app, worker or console app that uses the .NET Generic Host).");
                return 1;
            }

            var host = HostLocator.Find(runtimeConfig);
            if (host is null) return 1;

            var exitCode = StartHost(host, targetPath, depsFile, runtimeConfig, projectDir, options.Environment, options.Sandbox, options.NoConfirm);

            if (exitCode == HostEntry.ReloadExitCode)
            {
                Ui.Info("Reloading...");
                continue;
            }

            return exitCode;
        }
    }

    private static Options? Parse(string[] args)
    {
        string? project = null;
        string? environment = null;
        var noBuild = false;
        var sandbox = false;
        var noHistory = false;
        var noConfirm = false;
        var configuration = "Debug";

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h" or "--help" or "help":
                    PrintHelp();
                    return null;
                case "--version":
                    Ui.Line(ShortVersion(typeof(Launcher).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion));
                    return null;
                case "-p" or "--project":
                    project = Value(args, ref i, arg);
                    break;
                case "-e" or "--environment":
                    environment = Value(args, ref i, arg);
                    break;
                case "-c" or "--configuration":
                    configuration = Value(args, ref i, arg);
                    break;
                case "--no-build":
                    noBuild = true;
                    break;
                case "-s" or "--sandbox":
                    sandbox = true;
                    break;
                case "--no-history":
                    noHistory = true;
                    break;
                case "--no-confirm":
                    noConfirm = true;
                    break;
                default:
                    // Rails style: `dotnet console production`
                    if (!arg.StartsWith('-') && environment is null)
                    {
                        environment = arg;
                        break;
                    }

                    throw new UsageException($"Unknown option '{arg}'.");
            }
        }

        environment ??= System.Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                        ?? System.Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                        ?? "Development";

        return new Options(project, NormalizeEnvironment(environment), noBuild, configuration, sandbox, noHistory, noConfirm);
    }

    /// <summary><c>0.3.0+13f61fd...</c> (40 hex digits of commit) as <c>0.3.0+13f61fd</c>.</summary>
    internal static string ShortVersion(string? informational)
    {
        if (string.IsNullOrEmpty(informational)) return "unknown";
        var plus = informational.IndexOf('+');
        return plus < 0 || informational.Length <= plus + 8 ? informational : informational[..(plus + 8)];
    }

    private static string NormalizeEnvironment(string env) => env.ToLowerInvariant() switch
    {
        "dev" or "development" => "Development",
        "prod" or "production" => "Production",
        "staging" => "Staging",
        _ => env,
    };

    private static string Value(string[] args, ref int i, string name)
    {
        if (i + 1 >= args.Length) throw new UsageException($"Missing value for {name}.");
        return args[++i];
    }

    private static void PrintHelp()
    {
        Ui.Line("""
            dotnet console - a Rails-console-style prompt for your .NET app

            Usage:
              dotnet console [environment] [options]

            Examples:
              dotnet console                  Boot the app in this folder (Development)
              dotnet console production       Same, with ASPNETCORE_ENVIRONMENT=Production;
                                              asks before each line that writes to the database
              dotnet console -p src/Api       Pick the project explicitly
              dotnet console --sandbox        Roll back every database change on exit

            Options:
              -e, --environment <name>    Environment to boot (default: Development)
              -p, --project <path>        Project file or folder (default: found automatically)
              -c, --configuration <name>  Build configuration (default: Debug)
              -s, --sandbox               Run in one database transaction, rolled back on exit
                  --no-build              Use the last build as-is
                  --no-history            Don't save typed lines (or set DOTNET_CONSOLE_NO_HISTORY=1)
                  --no-confirm            In Production, don't ask before database writes
              -h, --help                  Show this help
                  --version               Show the version

            Inside the console:
              db                          Your DbContext (when the app registers exactly one; also under its own name)
              Get<T>()                    Resolve any registered service
              reload!                     Rebuild the app and start a fresh console
              exit                        Leave
            """);
    }

    private static bool Build(string project, string configuration)
    {
        var (exitCode, output) = RunDotnet(project, ["build", project, "-c", configuration, "-nologo", "-v", "q", "-clp:NoSummary;ErrorsOnly"]);
        if (exitCode == 0) return true;

        Ui.Error("Build failed:");
        Ui.Line(output.Trim());
        return false;
    }

    private static string? GetTargetPath(string project, string configuration)
    {
        var (exitCode, output) = RunDotnet(project, ["msbuild", project, "-getProperty:TargetPath", $"-p:Configuration={configuration}", "-nologo"]);
        var path = output.Trim();
        if (exitCode == 0 && path.Length > 0) return path;

        Ui.Error("Could not ask MSBuild where the app is built (needs the .NET 8 SDK or newer):");
        Ui.Line(output.Trim());
        return null;
    }

    private static int StartHost(string self, string targetPath, string depsFile, string runtimeConfig, string projectDir, string environment, bool sandbox, bool noConfirm)
    {
        var psi = new ProcessStartInfo(DotnetPath())
        {
            UseShellExecute = false,
            // Same folder `dotnet run` uses, so appsettings.json and the content root resolve as usual.
            WorkingDirectory = projectDir,
        };

        psi.ArgumentList.Add("exec");
        if (File.Exists(depsFile))
        {
            psi.ArgumentList.Add("--depsfile");
            psi.ArgumentList.Add(depsFile);
        }
        psi.ArgumentList.Add("--runtimeconfig");
        psi.ArgumentList.Add(runtimeConfig);
        psi.ArgumentList.Add(self);
        psi.ArgumentList.Add(HostEntry.Verb);
        psi.ArgumentList.Add("--assembly");
        psi.ArgumentList.Add(targetPath);
        if (sandbox) psi.ArgumentList.Add("--sandbox");
        if (noConfirm) psi.ArgumentList.Add("--no-confirm");

        psi.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        psi.Environment["DOTNET_ENVIRONMENT"] = environment;

        using var process = Process.Start(psi)!;

        // Ctrl+C belongs to the console: let the child decide what to do with it.
        ConsoleCancelEventHandler ignore = (_, e) => e.Cancel = true;
        Console.CancelKeyPress += ignore;
        try
        {
            process.WaitForExit();
        }
        finally
        {
            Console.CancelKeyPress -= ignore;
        }

        return process.ExitCode;
    }

    private static (int ExitCode, string Output) RunDotnet(string project, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(DotnetPath())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // dotnet picks the SDK from the global.json nearest the *current folder*, so build from
            // the project's folder: `dotnet console -p other/app` must use that app's SDK, not ours.
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(project))!,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        ClearLeakedBuildVariables(psi);

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    /// <summary>
    /// MSBuild variables that pin a build to one SDK. They leak into processes started from inside
    /// another build or test run (`dotnet test` sets them), and would make the app build with that
    /// SDK instead of the one its own global.json asks for.
    /// </summary>
    internal static readonly string[] LeakedBuildVariables =
    [
        "MSBuildSDKsPath",
        "MSBuildExtensionsPath",
        "MSBUILD_EXE_PATH",
        "MSBuildLoadMicrosoftTargetsReadOnly",
    ];

    internal static void ClearLeakedBuildVariables(ProcessStartInfo psi)
    {
        foreach (var name in LeakedBuildVariables)
        {
            // Environment names are case-sensitive on Linux and macOS, so match regardless of case.
            foreach (var key in psi.Environment.Keys.Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                psi.Environment.Remove(key);
            }
        }
    }

    private static string DotnetPath()
    {
        // Set by the SDK when it runs a tool; otherwise fall back to DOTNET_ROOT, then PATH.
        var hostPath = System.Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(hostPath) && File.Exists(hostPath)) return hostPath;

        var root = System.Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(root))
        {
            var candidate = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate)) return candidate;
        }

        return "dotnet";
    }
}

internal sealed class UsageException(string message) : Exception(message);

/// <summary>
/// The host runs inside the app's runtime, so it must be built for that runtime or older:
/// a net8 build can't load in a net7 app. The tool package carries one build per supported
/// runtime; pick the newest one the app can run.
/// </summary>
internal static class HostLocator
{
    private static readonly int[] SupportedMajors = [8, 7];

    public static string? Find(string runtimeConfigPath)
    {
        var appMajor = ReadRuntimeMajor(runtimeConfigPath);
        if (appMajor is null)
        {
            Ui.Error($"Could not tell which .NET version the app runs on from {Path.GetFileName(runtimeConfigPath)}.");
            return null;
        }

        var major = PickHostMajor(appMajor.Value);
        if (major is null)
        {
            Ui.Error($"This app runs on .NET {appMajor}. dotnet console supports apps on .NET {SupportedMajors.Min()} and newer.");
            return null;
        }

        var tfm = $"net{major}.0";
        var self = typeof(HostLocator).Assembly.Location;
        var selfDir = Path.GetDirectoryName(self)!;
        var fileName = Path.GetFileName(self);

        // Installed tool:  .../tools/net8.0/any/dotnet-console.dll -> .../tools/net7.0/any/
        // Local build:     .../bin/Debug/net8.0/dotnet-console.dll  -> .../bin/Debug/net7.0/
        string[] candidates =
        [
            Path.Combine(selfDir, "..", "..", tfm, "any", fileName),
            Path.Combine(selfDir, "..", tfm, fileName),
        ];

        var found = candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
        if (found is null)
        {
            Ui.Error($"This app runs on .NET {appMajor}, but this copy of dotnet console has no {tfm} build. Reinstall the tool.");
        }

        return found;
    }

    /// <summary>The newest host build that can run inside an app on .NET <paramref name="appMajor"/>.</summary>
    internal static int? PickHostMajor(int appMajor) =>
        SupportedMajors.Where(m => m <= appMajor).Select(m => (int?)m).FirstOrDefault();

    internal static int? ReadRuntimeMajor(string runtimeConfigPath)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(runtimeConfigPath));
        if (!doc.RootElement.TryGetProperty("runtimeOptions", out var options)) return null;

        // "tfm": "net7.0" is the simplest signal; fall back to the framework version.
        if (options.TryGetProperty("tfm", out var tfm)
            && Regex.Match(tfm.GetString() ?? "", @"^net(\d+)\.") is { Success: true } m)
        {
            return int.Parse(m.Groups[1].Value);
        }

        var frameworks = new List<System.Text.Json.JsonElement>();
        if (options.TryGetProperty("framework", out var single)) frameworks.Add(single);
        if (options.TryGetProperty("frameworks", out var many)) frameworks.AddRange(many.EnumerateArray());

        foreach (var framework in frameworks)
        {
            if (framework.TryGetProperty("version", out var version)
                && Version.TryParse(version.GetString(), out var parsed))
            {
                return parsed.Major;
            }
        }

        return null;
    }
}

/// <summary>Finds the project to boot, the way a person would: this folder, then up the tree.</summary>
internal static partial class ProjectLocator
{
    public static string Find(string? explicitPath, string cwd)
    {
        if (explicitPath is not null)
        {
            var full = Path.GetFullPath(explicitPath, cwd);
            if (File.Exists(full) && full.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return full;
            if (File.Exists(full) && full.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)) return FromSolution(full);
            if (Directory.Exists(full)) return FromDirectory(full) ?? throw new UsageException($"No .csproj or .sln found in {full}.");
            throw new UsageException($"'{explicitPath}' is not a project, solution or folder.");
        }

        for (var dir = new DirectoryInfo(cwd); dir is not null; dir = dir.Parent)
        {
            var found = FromDirectory(dir.FullName);
            if (found is not null) return found;
        }

        throw new UsageException("No .csproj or .sln found in this folder or any parent folder. Run dotnet console inside your project, or pass --project.");
    }

    private static string? FromDirectory(string dir)
    {
        var projects = Directory.GetFiles(dir, "*.csproj");
        if (projects.Length == 1) return projects[0];
        if (projects.Length > 1) return PickRunnable(projects, dir);

        var solutions = Directory.GetFiles(dir, "*.sln").Concat(Directory.GetFiles(dir, "*.slnx")).ToArray();
        if (solutions.Length == 1) return FromSolution(solutions[0]);
        if (solutions.Length > 1)
            throw new UsageException($"Found several solutions in {dir}. Pick one with --project:\n  " + string.Join("\n  ", solutions.Select(Path.GetFileName)));

        return null;
    }

    private static string FromSolution(string solution)
    {
        var dir = Path.GetDirectoryName(solution)!;
        var text = File.ReadAllText(solution);

        var projects = SolutionProjectRegex().Matches(text)
            .Select(m => m.Groups["path"].Value.Replace('\\', Path.DirectorySeparatorChar))
            .Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetFullPath(p, dir))
            .Where(File.Exists)
            .ToArray();

        if (projects.Length == 0) throw new UsageException($"{Path.GetFileName(solution)} has no C# projects.");
        return PickRunnable(projects, solution);
    }

    /// <summary>Prefer web apps, then other executables; only ask when it's genuinely ambiguous.</summary>
    private static string PickRunnable(string[] projects, string where)
    {
        var web = projects.Where(IsWebProject).ToArray();
        if (web.Length == 1) return web[0];

        var candidates = web.Length > 1 ? web : projects.Where(IsExecutable).ToArray();
        if (candidates.Length == 1) return candidates[0];
        if (candidates.Length == 0) candidates = projects;

        throw new UsageException(
            $"Found several apps in {where}. Pick one with --project:\n  " +
            string.Join("\n  ", candidates.Select(p => Path.GetRelativePath(Directory.GetCurrentDirectory(), p))));
    }

    private static bool IsWebProject(string csproj) =>
        File.ReadAllText(csproj).Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase);

    private static bool IsExecutable(string csproj)
    {
        var text = File.ReadAllText(csproj);
        return text.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase)
               || text.Contains("Microsoft.NET.Sdk.Worker", StringComparison.OrdinalIgnoreCase)
               || Regex.IsMatch(text, @"<OutputType>\s*(Exe|WinExe)\s*</OutputType>", RegexOptions.IgnoreCase);
    }

    // .sln:  Project("{...}") = "Name", "src\Api\Api.csproj", "{...}"
    // .slnx: <Project Path="src/Api/Api.csproj" />
    [GeneratedRegex("""(?:Project\("[^"]*"\)\s*=\s*"[^"]*",\s*"(?<path>[^"]+)")|(?:<Project\s+Path="(?<path>[^"]+)")""")]
    private static partial Regex SolutionProjectRegex();
}
