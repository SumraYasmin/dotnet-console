using System.Data.Common;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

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
/// Contexts the app makes later (through IDbContextFactory, a new DI scope, or <c>new</c>) join
/// the same connection and transaction as soon as EF Core initializes them, so their writes are
/// rolled back too. A context that can't join may still read, but its writes are refused: nothing
/// is ever saved for real without the user knowing.
///
/// Everything goes through reflection: the tool has no compile-time reference to EF Core, so it
/// works with whichever EF Core version the app uses.
/// </summary>
internal sealed class Sandbox : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private const string SavepointName = "dotnet_console_line";
    private const string ContextInitialized = "Microsoft.EntityFrameworkCore.Infrastructure.ContextInitialized";
    private const string CommandExecuting = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";

    public sealed class Entry(string contextName, object context, object database, object transaction, DbTransaction? ownedTransaction)
    {
        /// <summary>The connection and transaction that other contexts of this type join.</summary>
        public DbConnection? Connection { get; set; }
        /// <summary>As configured (opening a connection can strip its password), to match other contexts against.</summary>
        public string? ConnectionString { get; set; }
        public DbTransaction? DbTransaction { get; set; }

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
    private readonly List<IDisposable> _subscriptions = [];
    private readonly ConditionalWeakTable<object, Entry> _joined = new();
    private volatile bool _wroteDuringLine; // through any context on the sandbox's connection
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

                var configured = ConnectionStringOf(database);
                var (transaction, owned) = BeginSqliteDeferred(database) ?? (Call(database, "BeginTransaction"), null);
                var entry = new Entry(type.Name, context, database, transaction, owned)
                {
                    SupportsSavepoints = TryProperty(transaction, "SupportsSavepoints") as bool? ?? false,
                };
                ListenForSaves(entry);
                entries.Add(entry);

                var extensions = FindType("Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions");
                entry.Connection = extensions is null ? null : Static(extensions, "GetDbConnection", database) as DbConnection;
                entry.DbTransaction = owned ?? DbTransactionOf(transaction);
                entry.ConnectionString = configured;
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

        var sandbox = new Sandbox(entries);
        foreach (var entry in entries) sandbox._joined.AddOrUpdate(entry.Context, entry);
        sandbox._subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(sandbox));
        return sandbox;
    }

    private static string? ConnectionStringOf(object database)
    {
        try
        {
            var extensions = FindType("Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions");
            return extensions is null ? null : Static(extensions, "GetConnectionString", database) as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Whether two connection strings name the same database: equal, or equal key by key once
    /// parsed (so key case and order don't matter). Unknown counts as different.
    /// </summary>
    internal static bool SameDatabase(string? a, string? b)
    {
        if (a is null || b is null) return false;
        if (a == b) return true;
        try
        {
            static string Normal(string value)
            {
                var builder = new DbConnectionStringBuilder { ConnectionString = value };
                return string.Join(";", builder.Keys.Cast<string>()
                    .Select(k => k.ToLowerInvariant() + "=" + builder[k])
                    .Order(StringComparer.Ordinal));
            }

            return Normal(a) == Normal(b);
        }
        catch
        {
            return false;
        }
    }

    private static DbTransaction? DbTransactionOf(object transaction)
    {
        try
        {
            var extensions = FindType("Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions");
            return extensions is null ? null : Static(extensions, "GetDbTransaction", transaction) as DbTransaction;
        }
        catch
        {
            return null;
        }
    }

    // --- contexts made after the sandbox started ---

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        if (listener.Name != "Microsoft.EntityFrameworkCore") return;
        lock (_subscriptions)
        {
            _subscriptions.Add(listener.Subscribe(this, (name, _, _) => name is ContextInitialized or CommandExecuting));
        }
    }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> e)
    {
        if (_rolledBack || e.Value is null) return;
        if (e.Key == ContextInitialized) Join(TryProperty(e.Value, "Context"));
        else if (e.Key == CommandExecuting) RefuseEscapingWrite(e.Value);
    }

    /// <summary>Points a new context at the sandbox's connection and transaction, before it opens its own.</summary>
    private void Join(object? context)
    {
        if (context is null || _joined.TryGetValue(context, out _)) return;

        var entry = _entries.FirstOrDefault(x => x.Context.GetType() == context.GetType());
        if (entry?.Connection is null || entry.DbTransaction is null) return; // can't join: its writes are refused

        try
        {
            var database = Property(context, "Database");

            // Same type, other database (a tenant's, a read replica): joining would quietly point it
            // at the sandbox's database. Leave it on its own, so it reads its own data; writes are refused.
            if (!SameDatabase(ConnectionStringOf(database), entry.ConnectionString)) return;

            var extensions = FindType("Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions")!;
            if (extensions.GetMethods().Any(m => m.Name == "SetDbConnection" && m.GetParameters().Length == 3))
            {
                Static(extensions, "SetDbConnection", database, entry.Connection, false); // the sandbox keeps the connection
            }
            else
            {
                Static(extensions, "SetDbConnection", database, entry.Connection);
            }

            Static(extensions, "UseTransaction", database, entry.DbTransaction);
            _joined.AddOrUpdate(context, entry);
        }
        catch
        {
            // Left out: RefuseEscapingWrite stops its writes.
        }
    }

    /// <summary>
    /// A write on a connection outside the sandbox would be saved for real: stop it. Reads go
    /// ahead, so a context that couldn't join can still be looked at.
    /// </summary>
    private void RefuseEscapingWrite(object payload)
    {
        var command = TryProperty(payload, "Command") as DbCommand;
        if (!ProductionGuard.IsWrite(payload)) return;
        if (command?.Connection is { } connection && _entries.Any(x => ReferenceEquals(x.Connection, connection)))
        {
            _wroteDuringLine = true; // inside the sandbox: a failed line will undo it
            return;
        }

        var context = TryProperty(payload, "Context");
        var name = context?.GetType().Name ?? "A DbContext";
        throw new WriteDeclinedException(
            $"Not written: {name} has its own database connection, outside the sandbox, so this write would be saved for real. " +
            "Sandbox covers contexts of the types it started with, on the same database; run this without --sandbox to really save it.",
            fromSaveChanges: false);
    }

    void IObserver<DiagnosticListener>.OnError(Exception error) { }
    void IObserver<DiagnosticListener>.OnCompleted() { }
    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error) { }
    void IObserver<KeyValuePair<string, object?>>.OnCompleted() { }

    /// <summary>Marks the database state before a line runs.</summary>
    public void BeforeLine()
    {
        if (Broken) return;
        _wroteDuringLine = false;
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

        // Also through another context that joined: then the console's own CurrentTransaction is
        // unchanged, but the DbTransaction underneath has lost its connection.
        var ended = _entries.Where(e => !ReferenceEquals(TryProperty(e.Database, "CurrentTransaction"), e.Transaction)
                                        || e.DbTransaction is { Connection: null }).ToList();
        if (ended.Count > 0)
        {
            Broken = true;
            Ui.Error($"Sandbox ended: code in this line committed or rolled back the sandbox transaction of {string.Join(", ", ended.Select(e => e.ContextName))}.");
            Ui.Error("If it was a commit, what was saved up to then is now really in the database, and so is anything saved after it in this line.");
            Ui.Error("Closing the console so nothing else is saved for real.");
            return;
        }

        var cleared = new List<string>();
        var undone = false;
        foreach (var entry in _entries)
        {
            if (failed && entry.SupportsSavepoints)
            {
                Try(() => Call(entry.Transaction, "RollbackToSavepoint", SavepointName));
                undone |= _wroteDuringLine || entry.SavedDuringLine;

                // SaveChanges worked earlier in the line, so EF now tracks rows the database no longer has.
                if (entry.SavedDuringLine && Try(() => Call(Property(entry.Context, "ChangeTracker"), "Clear")))
                {
                    cleared.Add(entry.ContextName);
                }
            }
            else if (entry.SupportsSavepoints)
            {
                Try(() => Call(entry.Transaction, "ReleaseSavepoint", SavepointName));
            }

            entry.SavedDuringLine = false;
        }

        if (cleared.Count > 0) Ui.Info($"Sandbox: undid this line's database changes and cleared {string.Join(", ", cleared)}'s tracked entities to match.");
        else if (undone) Ui.Info("Sandbox: undid this line's database changes.");
        _wroteDuringLine = false;

        if (error is not null && Chain(error).Any(e => e.Message.Contains("already in a transaction", StringComparison.OrdinalIgnoreCase)))
        {
            Ui.Info("Sandbox: this code starts its own transaction, and EF Core can't nest one inside the console's sandbox transaction. Run without --sandbox to try it.");
        }
    }

    public void RollBack(bool quiet = false)
    {
        if (_rolledBack) return;
        _rolledBack = true;

        lock (_subscriptions)
        {
            foreach (var subscription in _subscriptions) subscription.Dispose();
            _subscriptions.Clear();
        }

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
