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
        var sandboxRequested = false;
        var noConfirm = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--assembly" && i + 1 < args.Length) assemblyPath = args[++i];
            else if (args[i] == "--sandbox") sandboxRequested = true;
            else if (args[i] == "--no-confirm") noConfirm = true;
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
            Sandbox? sandbox = null;
            if (sandboxRequested)
            {
                try
                {
                    sandbox = Sandbox.Start(session);
                }
                catch (BootException ex)
                {
                    Ui.Error(ex.Message);
                    return 1;
                }
            }

            // In a sandbox nothing is kept, so there is nothing to confirm.
            using var guard = ProductionGuard.IsProduction(environment) && sandbox is null && !noConfirm
                ? ProductionGuard.Start()
                : null;

            // A guard that can't see EF Core would promise questions that never come: refuse instead.
            if (guard is not null && !guard.AttachTo(session))
            {
                Ui.Error("Production: could not attach to EF Core's events, so writes could not be confirmed.");
                Ui.Error("Start with --sandbox to roll everything back, or --no-confirm to go ahead without questions.");
                return 1;
            }

            using var tally = WriteTally.Start(sandbox: sandbox is not null);

            try
            {
                var repl = new Repl(session, appName, environment, sandbox, guard, tally);
                return await repl.RunAsync();
            }
            finally
            {
                // On exit and on reload!. If the process dies instead, the database rolls the
                // uncommitted transaction back by itself.
                sandbox?.RollBack();
            }
        }
    }
}

internal sealed class BootException(string message) : Exception(message);
