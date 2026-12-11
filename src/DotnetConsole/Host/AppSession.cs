using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace DotnetConsole.Host;

/// <summary>
/// A booted app: its host, one DI scope for the whole console session (like a Rails console,
/// a single DbContext lives for the session), and what we learned about the app's code.
/// </summary>
internal sealed class AppSession : IAsyncDisposable
{
    private const string DbContextTypeName = "Microsoft.EntityFrameworkCore.DbContext";

    private readonly object _host;
    private readonly AsyncServiceScope _scope;

    private AppSession(object host, IServiceProvider rootServices, Assembly app, IReadOnlyList<Assembly> userAssemblies)
    {
        _host = host;
        _scope = rootServices.CreateAsyncScope();
        App = app;
        UserAssemblies = userAssemblies;
        DbContexts = FindDbContexts(userAssemblies, Services);
    }

    public Assembly App { get; }

    /// <summary>The app plus the projects it references (from its deps.json), i.e. "your code".</summary>
    public IReadOnlyList<Assembly> UserAssemblies { get; }

    public IServiceProvider Services => _scope.ServiceProvider;

    /// <summary>DbContext types the app registers in DI.</summary>
    public IReadOnlyList<Type> DbContexts { get; }

    public static AppSession Start(string assemblyPath)
    {
        var app = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
        var host = AppBooter.BuildHost(app, TimeSpan.FromSeconds(60));

        var services = GetServices(host)
                       ?? throw new BootException($"Built a {host.GetType().Name}, but could not get its services.");

        var userAssemblies = LoadUserAssemblies(app, Path.ChangeExtension(assemblyPath, ".deps.json"));
        return new AppSession(host, services, app, userAssemblies);
    }

    private static IServiceProvider? GetServices(object host)
    {
        // IHost.Services; read via reflection so we don't need a compile-time reference to Hosting.
        var hostInterface = host.GetType().GetInterface("Microsoft.Extensions.Hosting.IHost");
        return hostInterface?.GetProperty("Services")?.GetValue(host) as IServiceProvider
               ?? host.GetType().GetProperty("Services")?.GetValue(host) as IServiceProvider;
    }

    private static List<Assembly> LoadUserAssemblies(Assembly app, string depsFile)
    {
        var result = new List<Assembly> { app };
        if (!File.Exists(depsFile)) return result;

        using var doc = JsonDocument.Parse(File.ReadAllText(depsFile));
        if (!doc.RootElement.TryGetProperty("libraries", out var libraries)) return result;

        foreach (var library in libraries.EnumerateObject())
        {
            if (!library.Value.TryGetProperty("type", out var type) || type.GetString() != "project") continue;

            var name = library.Name.Split('/')[0];
            if (name == app.GetName().Name) continue;

            try
            {
                result.Add(Assembly.Load(new AssemblyName(name)));
            }
            catch
            {
                // A project whose assembly name differs from its project name; skip it.
            }
        }

        return result;
    }

    private static List<Type> FindDbContexts(IEnumerable<Assembly> assemblies, IServiceProvider services)
    {
        var found = new List<Type>();

        foreach (var type in assemblies.SelectMany(SafeGetTypes))
        {
            if (type.IsAbstract || type.IsGenericTypeDefinition || !InheritsFrom(type, DbContextTypeName)) continue;

            try
            {
                if (services.GetService(type) is not null) found.Add(type);
            }
            catch
            {
                // Registered but can't be created right now (e.g. missing connection string); skip it.
            }
        }

        return found;
    }

    private static bool InheritsFrom(Type type, string baseFullName)
    {
        for (var t = type.BaseType; t is not null; t = t.BaseType)
        {
            if (t.FullName == baseFullName) return true;
        }

        return false;
    }

    public static IEnumerable<Type> SafeGetTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null)!;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();

        switch (_host)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync();
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }
}
