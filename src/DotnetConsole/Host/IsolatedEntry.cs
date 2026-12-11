using System.Reflection;
using System.Runtime.Loader;

namespace DotnetConsole.Host;

/// <summary>
/// The host process runs with the app's deps.json, so the app's assemblies own the default load
/// context. Apps often ship their own (older) Roslyn, e.g. via Microsoft.EntityFrameworkCore.Design,
/// and .NET can't load two versions of one assembly into the same context.
///
/// So the tool's code and its Roslyn live in their own context. Everything else (the framework,
/// the app, DI, EF Core) falls through to the default context, so the console and the app share
/// the same types and the same objects.
/// </summary>
internal static class IsolatedEntry
{
    public static async Task<int> RunAsync(string[] args)
    {
        var self = typeof(IsolatedEntry).Assembly.Location;
        var context = new ToolLoadContext(Path.GetDirectoryName(self)!);

        var isolated = context.LoadFromAssemblyPath(self);
        var entry = isolated.GetType(typeof(HostEntry).FullName!, throwOnError: true)!
            .GetMethod(nameof(HostEntry.RunAsync), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

        try
        {
            return await (Task<int>)entry.Invoke(null, [args])!;
        }
        catch (Exception ex)
        {
            Ui.Error("dotnet console crashed:");
            Ui.Error(Printer.Describe(ex));
            Ui.Error("Please report this with the output above.");
            return 1;
        }
    }

    private sealed class ToolLoadContext(string toolDir) : AssemblyLoadContext("dotnet-console")
    {
        protected override Assembly? Load(AssemblyName name)
        {
            // Only the tool and its compiler are private; returning null shares everything else.
            if (name.Name is not { } simpleName) return null;
            var isTool = simpleName == "dotnet-console" || simpleName.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal);
            if (!isTool) return null;

            var path = Path.Combine(toolDir, simpleName + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }
}
