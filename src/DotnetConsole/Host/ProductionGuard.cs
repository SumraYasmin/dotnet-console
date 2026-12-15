using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;

namespace DotnetConsole.Host;

/// <summary>
/// In Production, asks before a line writes to the database through EF Core. It listens to EF
/// Core's diagnostic events, which fire for every DbContext in the process (also ones created by
/// the app's own services) just before SaveChanges starts and before each SQL command runs.
/// Throwing from the listener stops the write. No compile-time EF Core dependency: payloads are
/// read through reflection.
/// </summary>
internal sealed class ProductionGuard : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string EfListener = "Microsoft.EntityFrameworkCore";
    private const string SaveChangesStarting = "Microsoft.EntityFrameworkCore.Update.SaveChangesStarting";
    private const string CommandExecuting = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";

    // EF Core 7+ says where each command comes from. Queries and sequence reads never write.
    private static readonly HashSet<string> ReadSources = ["LinqQuery", "FromSqlQuery", "ValueGenerator", "Scaffolding"];
    // Sources that only sometimes write (or old EF Core with no source): judge by the SQL itself.
    private static readonly HashSet<string> JudgeBySql = ["", "Unknown"];

    private static readonly Regex WriteStatement = new(
        @"(^|;)\s*(INSERT|UPDATE|DELETE|MERGE|UPSERT|REPLACE|DROP|ALTER|CREATE|TRUNCATE|RENAME|GRANT|REVOKE|EXEC|EXECUTE|CALL|COPY)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Calls that change the database without a SQL command EF Core reports, so they are caught
    // from the code itself: on SQLite, EnsureDeleted just deletes the file.
    private static readonly Regex DestructiveCall = new(@"\bEnsureDeleted(Async)?\b", RegexOptions.Compiled);

    private readonly Func<string?> _readAnswer;
    private readonly object _gate = new();          // the line's state and the question
    private readonly object _subscriptionGate = new();
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _lineRunning;
    private bool _approved;
    private CancellationToken _lineCancelled;

    private ProductionGuard(Func<string?> readAnswer) => _readAnswer = readAnswer;

    public static bool IsProduction(string environment) =>
        string.Equals(environment, "Production", StringComparison.OrdinalIgnoreCase);

    public static ProductionGuard Start(Func<string?>? readAnswer = null)
    {
        var guard = new ProductionGuard(readAnswer ?? Ui.ReadLineEchoed);
        guard._subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(guard));
        return guard;
    }

    /// <summary>
    /// Starts watching a line. A yes holds for the rest of that line only. Throws
    /// <see cref="WriteDeclinedException"/> before the line runs if it calls something that
    /// deletes the database and the answer isn't yes.
    /// </summary>
    public void BeforeLine(string code, CancellationToken cancelled)
    {
        lock (_gate)
        {
            _approved = false;
            _lineCancelled = cancelled;
            _lineRunning = true;

            if (CodeQuestion(code) is { } question)
            {
                Ask(question, isSave: false);
                _approved = true;
            }
        }
    }

    /// <summary>The question for a line whose code deletes the database, or null.</summary>
    internal static string? CodeQuestion(string code) =>
        DestructiveCall.IsMatch(code)
            ? "Production: this line calls EnsureDeleted, which deletes the whole database."
            : null;

    public void AfterLine()
    {
        lock (_gate)
        {
            _lineRunning = false;
            _approved = false;
        }
    }

    // --- DiagnosticListener.AllListeners ---

    private int _efListeners;

    /// <summary>
    /// Makes sure EF Core's event source has been found, by touching each DbContext (EF Core
    /// creates the source with a context's internal services). False if the app has DbContexts
    /// but the source still isn't there; true for an app without EF Core.
    /// </summary>
    public bool AttachTo(AppSession session)
    {
        foreach (var type in session.DbContexts)
        {
            if (_efListeners > 0) break;
            try
            {
                var context = session.Services.GetService(type);
                var database = Property(context, "Database");
                _ = Property(database, "ProviderName");
            }
            catch
            {
                // A context that can't be built fails on its first use anyway.
            }
        }

        return session.DbContexts.Count == 0 || _efListeners > 0;
    }

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        if (listener.Name != EfListener) return;
        lock (_subscriptionGate)
        {
            _subscriptions.Add(listener.Subscribe(this, (name, _, _) => name is SaveChangesStarting or CommandExecuting));
            Interlocked.Increment(ref _efListeners);
        }
    }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> e)
    {
        if (e.Value is null) return;

        var isSave = e.Key == SaveChangesStarting;
        var question = isSave ? SaveQuestion(e.Value) : CommandQuestion(e.Value);
        if (question is null) return;

        // Between lines nobody can be asked: the prompt owns the keyboard. The app's hosted
        // services aren't started, so a write now comes from a task a line left running.
        if (!_lineRunning)
        {
            DeclineInBackground(question, isSave);
            return;
        }

        lock (_gate)
        {
            if (!_lineRunning)
            {
                DeclineInBackground(question, isSave);
                return;
            }

            if (_approved) return;
            Ask(question, isSave);
            _approved = true;
        }
    }

    private static void DeclineInBackground(string question, bool isSave)
    {
        Ui.Error(Environment.NewLine + "Not written: a background task tried to write after its line had finished.");
        Ui.Error("  " + question.Replace(Environment.NewLine, Environment.NewLine + "  "));
        Ui.Error("In Production, write inside the line (await the task) so you can be asked.");
        throw new WriteDeclinedException("Not written: a background task tried to write after its line had finished.", isSave);
    }

    private void Ask(string question, bool isSave)
    {
        Ui.Write([(question + Environment.NewLine, ConsoleColor.Yellow), ("Type yes to go ahead: ", ConsoleColor.Yellow)]);
        var answer = _readAnswer()?.Trim();

        if (_lineCancelled.IsCancellationRequested)
        {
            throw new WriteDeclinedException("Not written: the line was cancelled.", isSave);
        }

        if (!string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase) && !string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase))
        {
            throw new WriteDeclinedException("Not written: you didn't answer yes.", isSave);
        }
    }

    /// <summary>The question for a SaveChanges call, or null if it has nothing to save.</summary>
    internal static string? SaveQuestion(object payload)
    {
        var context = Property(payload, "Context");
        if (context is null) return "Production: save changes to the database?";

        var counts = CountChanges(context);
        if (counts is null) return $"Production: save to the database through {context.GetType().Name}?";

        var (added, modified, deleted) = counts.Value;
        if (added + modified + deleted == 0) return null;

        return $"Production: save to the database through {context.GetType().Name}? " +
               $"{added} added, {modified} changed, {deleted} deleted.";
    }

    /// <summary>The question for a SQL command, or null if it only reads.</summary>
    internal static string? CommandQuestion(object payload)
    {
        var source = Property(payload, "CommandSource")?.ToString() ?? "";
        var sql = Property(Property(payload, "Command"), "CommandText") as string ?? "";

        // SaveChanges was already asked about (or had nothing to save) in SaveChangesStarting.
        if (source == "SaveChanges") return null;
        if (ReadSources.Contains(source) || JudgeBySql.Contains(source))
        {
            if (!LooksLikeWrite(sql)) return null;
        }

        var shown = sql.Trim();
        if (shown.Length > 500) shown = shown[..500] + " ...";
        return $"Production: run this SQL?{Environment.NewLine}  {shown.Replace("\n", "\n  ")}";
    }

    internal static bool LooksLikeWrite(string sql) => WriteStatement.IsMatch(sql);

    /// <summary>Whether a command would change the database, SaveChanges' own commands included.</summary>
    internal static bool IsWrite(object commandPayload) =>
        Property(commandPayload, "CommandSource")?.ToString() == "SaveChanges" || CommandQuestion(commandPayload) is not null;

    private static (int Added, int Modified, int Deleted)? CountChanges(object context)
    {
        int added = 0, modified = 0, deleted = 0;
        try
        {
            var tracker = Property(context, "ChangeTracker");
            // Entries(), not the generic Entries<T>() next to it.
            var method = tracker?.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "Entries" && !m.IsGenericMethod && m.GetParameters().Length == 0);
            var entries = method?.Invoke(tracker, null) as System.Collections.IEnumerable;
            if (entries is null) return null;
            foreach (var entry in entries)
            {
                switch (Property(entry, "State")?.ToString())
                {
                    case "Added": added++; break;
                    case "Modified": modified++; break;
                    case "Deleted": deleted++; break;
                }
            }
        }
        catch
        {
            return null; // can't count: ask anyway, without the numbers
        }

        return (added, modified, deleted);
    }

    private static object? Property(object? target, string name)
    {
        if (target is null) return null;
        try
        {
            return target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);
        }
        catch
        {
            return null;
        }
    }

    void IObserver<DiagnosticListener>.OnError(Exception error) { }
    void IObserver<DiagnosticListener>.OnCompleted() { }
    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error) { }
    void IObserver<KeyValuePair<string, object?>>.OnCompleted() { }

    public void Dispose()
    {
        lock (_subscriptionGate)
        {
            foreach (var subscription in _subscriptions) subscription.Dispose();
            _subscriptions.Clear();
        }
    }
}

/// <summary>
/// A write the user declined in Production. Printed as its message alone. It is a cancellation
/// on purpose: EF Core logs cancelled commands and saves quietly, not as errors with a stack trace,
/// and execution strategies don't retry them.
/// </summary>
internal sealed class WriteDeclinedException(string message, bool fromSaveChanges) : OperationCanceledException(message)
{
    /// <summary>The declined write was a SaveChanges, so the changes are still tracked in memory.</summary>
    public bool FromSaveChanges { get; } = fromSaveChanges;
}
