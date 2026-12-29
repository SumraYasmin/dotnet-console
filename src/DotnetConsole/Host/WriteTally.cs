using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Transactions;

namespace DotnetConsole.Host;

/// <summary>
/// Counts the rows a line writes through EF Core, so a line that prints no value
/// (<c>using (var c = ...) { ...; c.SaveChanges(); }</c>) still says that it saved something.
/// Listens to EF Core's diagnostic events, which cover every DbContext in the process.
///
/// Rows written in a transaction the code opened itself only count once it commits.
/// </summary>
internal sealed class WriteTally : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string EfListener = "Microsoft.EntityFrameworkCore";
    private const string SaveChangesCompleted = "Microsoft.EntityFrameworkCore.Update.SaveChangesCompleted";
    private const string CommandExecuted = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted";
    private const string TransactionCommitted = "Microsoft.EntityFrameworkCore.Database.Transaction.TransactionCommitted";
    private const string TransactionRolledBack = "Microsoft.EntityFrameworkCore.Database.Transaction.TransactionRolledBack";
    private const string TransactionDisposed = "Microsoft.EntityFrameworkCore.Database.Transaction.TransactionDisposed";

    // SaveChanges reports its own total; migrations keep their own bookkeeping rows.
    private static readonly HashSet<string> NotCounted = ["SaveChanges", "Migrations"];

    // For other statements the count means nothing: after CREATE TABLE, SQLite repeats the last one.
    private static readonly Regex ChangesRows = new(
        @"(^|;)\s*(WITH|INSERT|UPDATE|DELETE|MERGE|UPSERT|REPLACE|EXEC|EXECUTE|CALL|COPY)\b",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private readonly bool _sandbox;
    private readonly object _gate = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly Dictionary<object, (int Total, int ThisLine)> _uncommitted = []; // by EF Core's transaction id
    private int _written;

    private WriteTally(bool sandbox) => _sandbox = sandbox;

    /// <param name="sandbox">Everything runs in the sandbox's own transaction, so rows count at once.</param>
    public static WriteTally Start(bool sandbox)
    {
        var tally = new WriteTally(sandbox);
        var subscription = DiagnosticListener.AllListeners.Subscribe(tally);
        lock (tally._gate) tally._subscriptions.Add(subscription);
        return tally;
    }

    public void BeforeLine()
    {
        lock (_gate)
        {
            _written = 0;
            foreach (var id in _uncommitted.Keys.ToList()) _uncommitted[id] = (_uncommitted[id].Total, 0);
        }
    }

    /// <summary>What to say about the line's writes, or null if there's nothing to add.</summary>
    /// <param name="shown">The value the line printed: <c>=> 1</c> after SaveChanges already says it.</param>
    public string? Note(bool failed, object? shown)
    {
        lock (_gate) return Describe(_written, _uncommitted.Values.Sum(u => u.ThisLine), failed, _sandbox, shown);
    }

    internal static string? Describe(int written, int uncommitted, bool failed, bool sandbox, object? shown)
    {
        // A failed line in a sandbox is undone, and the sandbox says so itself.
        if (failed && sandbox) return null;

        var parts = new List<string>();
        if (written > 0 && !(shown is int value && value == written))
        {
            parts.Add(sandbox ? $"Wrote {Rows(written)}; the sandbox rolls that back when you leave."
                : failed ? $"Wrote {Rows(written)} before the line failed. That is saved."
                : $"Wrote {Rows(written)} to the database.");
        }

        if (uncommitted > 0) parts.Add($"Wrote {Rows(uncommitted)} in a transaction that isn't committed yet.");
        return parts.Count == 0 ? null : string.Join(Environment.NewLine, parts);
    }

    private static string Rows(int count) => count == 1 ? "1 row" : $"{count} rows";

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        if (listener.Name != EfListener) return;
        var subscription = listener.Subscribe(this,
            (name, _, _) => name is SaveChangesCompleted or CommandExecuted
                or TransactionCommitted or TransactionRolledBack or TransactionDisposed);
        lock (_gate) _subscriptions.Add(subscription);
    }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> e)
    {
        if (e.Value is null) return;
        switch (e.Key)
        {
            case SaveChangesCompleted:
                Add(e.Value, Property(e.Value, "EntitiesSavedCount") as int? ?? 0);
                break;

            // ExecuteUpdate, ExecuteDelete and ExecuteSql report the rows they touched.
            case CommandExecuted when Property(e.Value, "ExecuteMethod")?.ToString() == "ExecuteNonQuery"
                                      && !NotCounted.Contains(Property(e.Value, "CommandSource")?.ToString() ?? "")
                                      && LooksLikeRowChange(Property(Property(e.Value, "Command"), "CommandText") as string):
                Add(e.Value, Property(e.Value, "Result") as int? ?? 0);
                break;

            // Disposed without a commit is a rollback; after a commit there is nothing left to drop.
            case TransactionCommitted or TransactionRolledBack or TransactionDisposed
                when Property(e.Value, "TransactionId") is { } id:
                End(id, committed: e.Key == TransactionCommitted);
                break;
        }
    }

    internal static bool LooksLikeRowChange(string? sql) => sql is not null && ChangesRows.IsMatch(sql);

    private void Add(object payload, int rows)
    {
        if (rows <= 0) return;
        var transaction = _sandbox ? null : Property(Property(Property(payload, "Context"), "Database"), "CurrentTransaction");
        var scope = _sandbox || transaction is not null ? null : Transaction.Current; // a TransactionScope
        var id = Property(transaction, "TransactionId") ?? scope;
        bool first;
        lock (_gate)
        {
            if (id is null)
            {
                _written += rows;
                return;
            }

            first = !_uncommitted.ContainsKey(id);
            var (total, thisLine) = _uncommitted.GetValueOrDefault(id);
            _uncommitted[id] = (total + rows, thisLine + rows);
        }

        if (first && scope is not null)
        {
            scope.TransactionCompleted += (_, e) =>
                End(scope, committed: e.Transaction?.TransactionInformation.Status == TransactionStatus.Committed);
        }
    }

    private void End(object id, bool committed)
    {
        lock (_gate)
        {
            if (_uncommitted.Remove(id, out var rows) && committed) _written += rows.Total;
        }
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
        lock (_gate)
        {
            foreach (var subscription in _subscriptions) subscription.Dispose();
            _subscriptions.Clear();
        }
    }
}
