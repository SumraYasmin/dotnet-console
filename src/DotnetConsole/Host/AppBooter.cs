using System.Diagnostics;
using System.Reflection;

namespace DotnetConsole.Host;

/// <summary>
/// Runs the app's Main up to the point where its host is built, then stops it.
///
/// .NET's Host/WebApplication builders announce "HostBuilt" on a DiagnosticListener named
/// "Microsoft.Extensions.Hosting". We listen for it, grab the IHost, and throw to unwind Main
/// before <c>app.Run()</c>, so no web server or background services start.
/// This is the same mechanism `dotnet ef` and WebApplicationFactory use (HostFactoryResolver).
/// </summary>
internal sealed class AppBooter : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private const string HostingListenerName = "Microsoft.Extensions.Hosting";
    private const string HostBuiltEvent = "HostBuilt";

    private readonly TaskCompletionSource<object> _host = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<IDisposable> _subscriptions = [];

    public static object BuildHost(Assembly app, TimeSpan timeout)
    {
        var entryPoint = app.EntryPoint
                         ?? throw new BootException($"{app.GetName().Name} has no entry point (Main). Point dotnet console at your app project, not a class library.");

        var booter = new AppBooter();
        using var allListeners = DiagnosticListener.AllListeners.Subscribe(booter);

        try
        {
            var thread = new Thread(() => booter.RunEntryPoint(entryPoint))
            {
                IsBackground = true,
                Name = "dotnet-console: app Main",
            };
            thread.Start();

            if (!booter._host.Task.Wait(timeout))
            {
                throw new BootException(
                    $"The app did not build its host within {timeout.TotalSeconds:0}s. " +
                    "Is something in Program.cs waiting before builder.Build()?");
            }

            return booter._host.Task.Result;
        }
        catch (AggregateException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
        finally
        {
            foreach (var subscription in booter._subscriptions) subscription.Dispose();
        }
    }

    private void RunEntryPoint(MethodInfo entryPoint)
    {
        try
        {
            var parameters = entryPoint.GetParameters().Length == 0 ? null : new object[] { Array.Empty<string>() };
            var result = entryPoint.Invoke(null, parameters);
            if (result is Task task) task.GetAwaiter().GetResult();

            _host.TrySetException(new BootException(
                "The app's Main finished without building a host. dotnet console needs an app that uses " +
                "WebApplication.CreateBuilder, Host.CreateApplicationBuilder or Host.CreateDefaultBuilder."));
        }
        catch (Exception ex)
        {
            var inner = Unwrap(ex);
            if (inner is StopTheHostException) return; // expected: we stopped Main on purpose
            _host.TrySetException(inner);
        }
    }

    private static Exception Unwrap(Exception ex)
    {
        while (ex is TargetInvocationException or AggregateException && ex.InnerException is not null)
        {
            ex = ex.InnerException!;
        }

        return ex;
    }

    // --- DiagnosticListener plumbing ---

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        if (listener.Name == HostingListenerName)
        {
            lock (_subscriptions) _subscriptions.Add(listener.Subscribe(this));
        }
    }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> evt)
    {
        if (evt.Key != HostBuiltEvent || evt.Value is null || _host.Task.IsCompleted) return;

        _host.TrySetResult(evt.Value);
        throw new StopTheHostException();
    }

    void IObserver<DiagnosticListener>.OnCompleted() { }
    void IObserver<DiagnosticListener>.OnError(Exception error) { }
    void IObserver<KeyValuePair<string, object?>>.OnCompleted() { }
    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error) { }

    private sealed class StopTheHostException : Exception;
}
