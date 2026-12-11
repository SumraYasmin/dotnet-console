namespace DotnetConsole.Host;

/// <summary>
/// Entry point of the child process, once <see cref="IsolatedEntry"/> has moved it into the
/// tool's own load context: boot the app, then run the prompt.
/// </summary>
internal static class HostEntry
{
    public const string Verb = "__host";
    public const int ReloadExitCode = 42;

    public static async Task<int> RunAsync(string[] args)
    {
        string? assemblyPath = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--assembly" && i + 1 < args.Length) assemblyPath = args[++i];
        }

        if (assemblyPath is null)
        {
            Ui.Error("Internal error: no --assembly given to the host.");
            return 1;
        }

        assemblyPath = Path.GetFullPath(assemblyPath);
        var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development";
        var appName = Path.GetFileNameWithoutExtension(assemblyPath);

        Ui.Info($"Loading {appName} ({environment})...");

        AppSession session;
        try
        {
            session = AppSession.Start(assemblyPath);
        }
        catch (BootException ex)
        {
            Ui.Error(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Ui.Error("The app crashed while starting:");
            Ui.Error(Printer.Describe(ex));
            return 1;
        }

        await using (session)
        {
            var repl = new Repl(session, appName, environment);
            return await repl.RunAsync();
        }
    }
}

internal sealed class BootException(string message) : Exception(message);
