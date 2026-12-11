using System.Reflection;

namespace DotnetConsole.Host;

/// <summary>
/// <c>--sandbox</c>, like <c>rails console --sandbox</c>: every DbContext the app registers runs
/// in one database transaction that is rolled back when the console ends. If the process dies
/// instead, the database discards the uncommitted transaction by itself.
///
/// Each line also gets a savepoint, so a line that fails only undoes itself. Without that, one
/// SQL error would leave some databases (PostgreSQL) refusing every later command in the
/// transaction.
///
/// Everything goes through reflection: the tool has no compile-time reference to EF Core, so it
/// works with whichever EF Core version the app uses.
/// </summary>
internal sealed class Sandbox
{
    private const string SavepointName = "dotnet_console_line";

    private sealed record Entry(string ContextName, object Transaction, bool SupportsSavepoints);

    private readonly List<Entry> _entries;
    private bool _rolledBack;

    private Sandbox(List<Entry> entries) => _entries = entries;

    public IReadOnlyList<string> ContextNames => _entries.Select(e => e.ContextName).ToList();

    public static Sandbox Start(AppSession session)
    {
        if (session.DbContexts.Count == 0)
        {
            throw new BootException("--sandbox needs a DbContext, and this app doesn't register one. Nothing was started.");
        }

        var entries = new List<Entry>();
        try
        {
            foreach (var type in session.DbContexts)
            {
                // The same instance the prompt's `db` and every Get<T>() service use.
                var context = session.Services.GetService(type)!;
                var database = Property(context, "Database");
                var transaction = Call(database, "BeginTransaction");
                var supportsSavepoints = TryProperty(transaction, "SupportsSavepoints") as bool? ?? false;
                entries.Add(new Entry(type.Name, transaction, supportsSavepoints));
            }
        }
        catch (Exception ex)
        {
            new Sandbox(entries).RollBack(quiet: true);
            throw new BootException(Explain(ex));
        }

        return new Sandbox(entries);
    }

    /// <summary>Marks the database state before a line runs.</summary>
    public void BeforeLine()
    {
        foreach (var entry in _entries.Where(e => e.SupportsSavepoints))
        {
            Try(() => Call(entry.Transaction, "CreateSavepoint", SavepointName));
        }
    }

    /// <summary>A line that failed undoes its own changes; one that worked keeps them (until exit).</summary>
    public void AfterLine(bool failed)
    {
        foreach (var entry in _entries.Where(e => e.SupportsSavepoints))
        {
            Try(() => Call(entry.Transaction, failed ? "RollbackToSavepoint" : "ReleaseSavepoint", SavepointName));
        }
    }

    public void RollBack(bool quiet = false)
    {
        if (_rolledBack) return;
        _rolledBack = true;

        var ok = true;
        foreach (var entry in _entries)
        {
            ok &= Try(() => Call(entry.Transaction, "Rollback"));
            Try(() => Call(entry.Transaction, "Dispose"));
        }

        if (quiet) return;
        if (ok) Ui.Line("Sandbox: rolled back all database changes.", ConsoleColor.Yellow);
        else Ui.Error("Sandbox: rolling back failed. The database discards the open transaction when the connection closes, which happens now.");
    }

    private static string Explain(Exception ex)
    {
        ex = Unwrap(ex);
        var message = ex.Message;

        if (message.Contains("execution strategy", StringComparison.OrdinalIgnoreCase))
        {
            return "--sandbox can't start: this app's database retries failed commands (EnableRetryOnFailure), " +
                   "and EF Core doesn't allow that inside a transaction the console opens. Nothing was started.\n" +
                   "Details: " + message;
        }

        if (message.Contains("in-memory", StringComparison.OrdinalIgnoreCase) || message.Contains("InMemory", StringComparison.Ordinal))
        {
            return "--sandbox can't start: the EF Core in-memory database doesn't support transactions. Nothing was started.";
        }

        return "--sandbox can't start a database transaction, so nothing was started.\nDetails: " + Printer.Describe(ex);
    }

    // --- reflection helpers ---

    private static object Property(object target, string name) =>
        target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target)
        ?? throw new MissingMemberException(target.GetType().Name, name);

    private static object? TryProperty(object target, string name)
    {
        try
        {
            return target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);
        }
        catch
        {
            return null;
        }
    }

    private static object Call(object target, string name, params object[] args)
    {
        var types = args.Select(a => a.GetType()).ToArray();
        var method = FindMethod(target.GetType(), name, types)
                     ?? throw new MissingMethodException(target.GetType().Name, name);
        try
        {
            return method.Invoke(target, args.Length == 0 ? null : args)!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    /// <summary>Looks on the type and its interfaces (transactions are often explicit implementations).</summary>
    private static MethodInfo? FindMethod(Type type, string name, Type[] parameterTypes) =>
        type.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, parameterTypes)
        ?? type.GetInterfaces()
            .Select(i => i.GetMethod(name, parameterTypes))
            .FirstOrDefault(m => m is not null);

    private static bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch
        {
            return false;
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
}
