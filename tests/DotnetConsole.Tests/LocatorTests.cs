namespace DotnetConsole.Tests;

/// <summary>Finding the project to boot, and the host build that matches its runtime.</summary>
public sealed class LocatorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("dotnet-console-tests-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Project(string relativePath, string sdk = "Microsoft.NET.Sdk", string? outputType = null)
    {
        // GetFullPath turns `src/Api` into `src\Api` on Windows, as the tool's own results are.
        var path = Path.GetFullPath(Path.Combine(_root, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var output = outputType is null ? "" : $"<PropertyGroup><OutputType>{outputType}</OutputType></PropertyGroup>";
        File.WriteAllText(path, $"<Project Sdk=\"{sdk}\">{output}</Project>");
        return path;
    }

    private void Solution(string name, params string[] projects)
    {
        var lines = projects.Select((p, i) =>
            $"Project(\"{{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}}\") = \"P{i}\", \"{p.Replace('/', '\\')}\", \"{{{Guid.NewGuid()}}}\"\nEndProject");
        File.WriteAllText(Path.Combine(_root, name), "Microsoft Visual Studio Solution File, Format Version 12.00\n" + string.Join("\n", lines));
    }

    [Fact]
    public void Uses_the_project_in_the_current_folder()
    {
        var api = Project("Api/Api.csproj", "Microsoft.NET.Sdk.Web");

        Assert.Equal(api, ProjectLocator.Find(null, Path.Combine(_root, "Api")));
    }

    [Fact]
    public void Walks_up_from_a_subfolder()
    {
        var api = Project("Api/Api.csproj", "Microsoft.NET.Sdk.Web");
        Directory.CreateDirectory(Path.Combine(_root, "Api/Models/Deep"));

        Assert.Equal(api, ProjectLocator.Find(null, Path.Combine(_root, "Api/Models/Deep")));
    }

    [Fact]
    public void Picks_the_web_project_from_a_solution()
    {
        Project("src/Domain/Domain.csproj");
        var api = Project("src/Api/Api.csproj", "Microsoft.NET.Sdk.Web");
        Project("tests/Api.Tests/Api.Tests.csproj");
        Solution("App.sln", "src/Domain/Domain.csproj", "src/Api/Api.csproj", "tests/Api.Tests/Api.Tests.csproj");

        Assert.Equal(api, ProjectLocator.Find(null, _root));
    }

    [Fact]
    public void Falls_back_to_the_only_executable()
    {
        Project("src/Lib/Lib.csproj");
        var worker = Project("src/Worker/Worker.csproj", outputType: "Exe");
        Solution("App.sln", "src/Lib/Lib.csproj", "src/Worker/Worker.csproj");

        Assert.Equal(worker, ProjectLocator.Find(null, _root));
    }

    [Fact]
    public void Asks_when_there_are_several_web_projects()
    {
        Project("src/Api/Api.csproj", "Microsoft.NET.Sdk.Web");
        Project("src/Admin/Admin.csproj", "Microsoft.NET.Sdk.Web");
        Solution("App.sln", "src/Api/Api.csproj", "src/Admin/Admin.csproj");

        var ex = Assert.Throws<UsageException>(() => ProjectLocator.Find(null, _root));
        Assert.Contains("--project", ex.Message);
    }

    [Fact]
    public void Explains_when_there_is_no_project()
    {
        var ex = Assert.Throws<UsageException>(() => ProjectLocator.Find(null, _root));
        Assert.Contains("No .csproj or .sln found", ex.Message);
    }

    [Theory]
    [InlineData("""{ "runtimeOptions": { "tfm": "net7.0", "framework": { "name": "Microsoft.AspNetCore.App", "version": "7.0.0" } } }""", 7)]
    [InlineData("""{ "runtimeOptions": { "tfm": "net10.0" } }""", 10)]
    [InlineData("""{ "runtimeOptions": { "frameworks": [ { "name": "Microsoft.NETCore.App", "version": "8.0.0" } ] } }""", 8)]
    public void Reads_the_app_runtime_version(string json, int expected)
    {
        var path = Path.Combine(_root, "app.runtimeconfig.json");
        File.WriteAllText(path, json);

        Assert.Equal(expected, HostLocator.ReadRuntimeMajor(path));
    }

    [Theory]
    [InlineData(6, null)]
    [InlineData(7, 7)]
    [InlineData(8, 8)]
    [InlineData(9, 8)]
    [InlineData(10, 8)]
    [InlineData(11, 8)]
    public void Picks_the_newest_host_the_app_can_run(int appMajor, int? expected)
    {
        Assert.Equal(expected, HostLocator.PickHostMajor(appMajor));
    }

    [Fact]
    public void Builds_drop_msbuild_variables_that_pin_another_sdk()
    {
        var psi = new System.Diagnostics.ProcessStartInfo("dotnet");
        psi.Environment["MSBuildSDKsPath"] = "/sdk/8.0.426/Sdks";
        psi.Environment["MSBuildExtensionsPath"] = "/sdk/8.0.426/";
        psi.Environment["msbuild_exe_path"] = "/sdk/8.0.426/MSBuild.dll";
        psi.Environment["MSBUILDUSESERVER"] = "0";
        psi.Environment["PATH"] = "/usr/bin";

        Launcher.ClearLeakedBuildVariables(psi);

        Assert.False(psi.Environment.ContainsKey("MSBuildSDKsPath"));
        Assert.False(psi.Environment.ContainsKey("MSBuildExtensionsPath"));
        Assert.False(psi.Environment.ContainsKey("msbuild_exe_path"));
        Assert.Equal("0", psi.Environment["MSBUILDUSESERVER"]); // harmless ones stay
        Assert.Equal("/usr/bin", psi.Environment["PATH"]);
    }

    [Theory]
    [InlineData("0.3.0-preview.2+805bae5eb9b8deef65e4a9797f00360afaf97f5d", "0.3.0-preview.2+805bae5")]
    [InlineData("0.3.0+13f61fd", "0.3.0+13f61fd")]
    [InlineData("0.3.0", "0.3.0")]
    [InlineData(null, "unknown")]
    public void Version_shows_a_short_commit_id(string? informational, string expected) =>
        Assert.Equal(expected, Launcher.ShortVersion(informational));
}
