using System.Data.Common;
using System.Linq.Expressions;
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
/// The sandbox must never end silently: after every line it checks that its transaction is
/// still the active one, and if code committed or rolled it back, the console stops.
///
/// Everything goes through reflection: the tool has no compile-time reference to EF Core, so it
/// works with whichever EF Core version the app uses.
/// </summary>
internal sealed class Sandbox
{
    private const string SavepointName = "dotnet_console_line";

    public sealed class Entry(string contextName, object context, object database, object transaction, DbTransaction? ownedTransaction)
    {
        public string ContextName { get; } = contextName;
        public object Context { get; } = context;
        public object Database { get; } = database;
        public object Transaction { get; } = transaction;
        public DbTransaction? OwnedTransaction { get; } = ownedTransaction;
        public bool SupportsSavepoints { get; init; }
        public bool SavedDuringLine { get; set; }

        // Called from the DbContext.SavedChanges event.
        public void MarkSaved() => SavedDuringLine = true;
    }

    private readonly List<Entry> _entries;
    private bool _rolledBack;

    private Sandbox(List<Entry> entries) => _entries = entries;

    public IReadOnlyList<string> ContextNames => _entries.Select(e => e.ContextName).ToList();

    /// <summary>True once code ended the sandbox transaction; the console must stop.</summary>
    public bool Broken { get; private set; }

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

                // EF Core only complains about this on the first query, so check up front.
                if (RetriesOnFailure(database))
                {
                    throw new BootException(
                        $"--sandbox can't run with {type.Name}: its database retries failed commands (EnableRetryOnFailure or a " +
                        "custom execution strategy), and EF Core rejects every query inside a transaction the console opens. " +
                        "Nothing was started. Run without --sandbox.");
                }

                var (transaction, owned) = BeginSqliteDeferred(database) ?? (Call(database, "BeginTransaction"), null);
                var entry = new Entry(type.Name, context, database, transaction, owned)
                {
                    SupportsSavepoints = TryProperty(transaction, "SupportsSavepoints") as bool? ?? false,
                };
                ListenForSaves(entry);
                entries.Add(entry);
            }
        }
        catch (BootException)
        {
            new Sandbox(entries).RollBack(quiet: true);
            throw;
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
        if (Broken) return;
        foreach (var entry in _entries)
        {
            entry.SavedDuringLine = false;
            if (entry.SupportsSavepoints) Try(() => Call(entry.Transaction, "CreateSavepoint", SavepointName));
        }
    }

    /// <summary>
    /// A line that failed undoes its own changes; one that worked keeps them (until exit).
    /// Stops the sandbox loudly if the line ended its transaction.
    /// </summary>
    public void AfterLine(bool failed, Exception? error = null)
    {
        if (Broken) return;

        var ended = _entries.Where(e => !ReferenceEquals(TryProperty(e.Database, "CurrentTransaction"), e.Transaction)).ToList();
        if (ended.Count > 0)
        {
            Broken = true;
            Ui.Error($"Sandbox ended: code in this line committed or rolled back the sandbox transaction of {string.Join(", ", ended.Select(e => e.ContextName))}.");
            Ui.Error("If it was a commit, what was saved up to then is now really in the database, and so is anything saved after it in this line.");
            Ui.Error("Closing the console so nothing else is saved for real.");
            return;
        }

        foreach (var entry in _entries)
        {
            if (failed && entry.SupportsSavepoints)
            {
                Try(() => Call(entry.Transaction, "RollbackToSavepoint", SavepointName));

                // SaveChanges worked earlier in the line, so EF now tracks rows the database no longer has.
                if (entry.SavedDuringLine && Try(() => Call(Property(entry.Context, "ChangeTracker"), "Clear")))
                {
                    Ui.Info($"Sandbox: undid this line's database changes and cleared {entry.ContextName}'s tracked entities to match.");
                }
            }
            else if (entry.SupportsSavepoints)
            {
                Try(() => Call(entry.Transaction, "ReleaseSavepoint", SavepointName));
            }

            entry.SavedDuringLine = false;
        }

        if (error is not null && Chain(error).Any(e => e.Message.Contains("already in a transaction", StringComparison.OrdinalIgnoreCase)))
        {
            Ui.Info("Sandbox: this code starts its own transaction, and EF Core can't nest one inside the console's sandbox transaction. Run without --sandbox to try it.");
        }
    }

    public void RollBack(bool quiet = false)
    {
        if (_rolledBack) return;
        _rolledBack = true;

        Exception? failure = null;
        foreach (var entry in _entries)
        {
            try
            {
                Call(entry.Transaction, "Rollback");
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }

            Try(() => Call(entry.Transaction, "Dispose"));
            if (entry.OwnedTransaction is { } owned) Try(owned.Dispose);
        }

        // A broken sandbox already said what happened.
        if (quiet || Broken) return;
        if (failure is null) Ui.Line("Sandbox: rolled back all database changes.", ConsoleColor.Yellow);
        else Ui.Error($"Sandbox: rolling back failed ({Unwrap(failure).Message}). Closing the connection now, which discards a transaction that is still open.");
    }

    private static string Explain(Exception ex)
    {
        ex = Unwrap(ex);
        var message = ex.Message;

        if (message.Contains("in-memory", StringComparison.OrdinalIgnoreCase) || message.Contains("InMemory", StringComparison.Ordinal))
        {
            return "--sandbox can't start: the EF Core in-memory database doesn't support transactions. Nothing was started.";
        }

        return "--sandbox can't start a database transaction, so nothing was started.\nDetails: " + Printer.Describe(ex);
    }

    private static bool RetriesOnFailure(object database)
    {
        try
        {
            var strategy = Call(database, "CreateExecutionStrategy");
            return TryProperty(strategy, "RetriesOnFailure") as bool? ?? false;
        }
        catch
        {
            return false; // not a relational provider, or an EF Core without the API: nothing to check
        }
    }

    /// <summary>
    /// Microsoft.Data.Sqlite starts transactions with BEGIN IMMEDIATE, which locks the whole file
    /// against other writers at once. A deferred transaction takes no lock until it is used, and
    /// in WAL mode reads never block other writers.
    /// </summary>
    private static (object Transaction, DbTransaction? Owned)? BeginSqliteDeferred(object database)
    {
        try
        {
            var extensions = FindType("Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions");
            if (extensions is null) return null;
            if (Static(extensions, "GetDbConnection", database) is not DbConnection connection) return null;
            if (connection.GetType().FullName != "Microsoft.Data.Sqlite.SqliteConnection") return null;
            if (connection.GetType().GetMethod("BeginTransaction", [typeof(bool)]) is not { } begin) return null;

            Static(extensions, "OpenConnection", database);
            var owned = (DbTransaction)begin.Invoke(connection, [true])!;
            var transaction = Static(extensions, "UseTransaction", database, owned)
                              ?? throw new InvalidOperationException("EF Core did not accept the transaction.");
            return (transaction, owned);
        }
        catch
        {
            return null; // fall back to EF Core's own BeginTransaction
        }
    }

    private static void ListenForSaves(Entry entry)
    {
        try
        {
            var savedChanges = entry.Context.GetType().GetEvent("SavedChanges");
            if (savedChanges?.EventHandlerType is not { } handlerType) return;

            var parameters = handlerType.GetMethod("Invoke")!.GetParameters()
                .Select(p => Expression.Parameter(p.ParameterType)).ToArray();
            var body = Expression.Call(Expression.Constant(entry), typeof(Entry).GetMethod(nameof(Entry.MarkSaved))!);
            savedChanges.AddEventHandler(entry.Context, Expression.Lambda(handlerType, body, parameters).Compile());
        }
        catch
        {
            // Older EF Core without the event: a failed line still rolls back, only the tracker isn't cleared.
        }
    }

    // --- reflection helpers ---

    private static Type? FindType(string fullName) =>
        AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType(fullName, throwOnError: false))
            .FirstOrDefault(t => t is not null);

    private static object? Static(Type type, string name, params object[] args)
    {
        var method = type.GetMethods(BindingFlags.Public | BindingFlags.Static)
                         .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length)
                     ?? throw new MissingMethodException(type.Name, name);
        return Invoke(method, null, args);
    }

    private static object Property(object target, string name) =>
        target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target)
        ?? throw new MissingMemberException(target.GetType().Name, name);

    /// <summary>Reads a property from the type or, if it is an explicit implementation, from its interfaces.</summary>
    private static object? TryProperty(object target, string name)
    {
        try
        {
            var type = target.GetType();
            var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
                           ?? type.GetInterfaces().Select(i => i.GetProperty(name)).FirstOrDefault(p => p is not null);
            return property?.GetValue(target);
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
        return Invoke(method, target, args)!;
    }

    private static object? Invoke(MethodInfo method, object? target, object[] args)
    {
        try
        {
            return method.Invoke(target, args.Length == 0 ? null : args);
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

    private static IEnumerable<Exception> Chain(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException) yield return e;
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
