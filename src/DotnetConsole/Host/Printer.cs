using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace DotnetConsole.Host;

/// <summary>Turns values into readable text, roughly like Ruby's <c>inspect</c>.</summary>
internal static class Printer
{
    private const int MaxItems = 50;
    private const int MaxInlineItems = 10; // a list inside an object, printed in full
    private const int MaxInlineLength = 80;

    /// <summary>Marks a Task that had no result (plain <c>Task</c>), so nothing is printed.</summary>
    public sealed class NoResult
    {
        public static readonly NoResult Instance = new();
    }

    public static object? TaskResult(Task task)
    {
        for (var type = task.GetType(); type is not null; type = type.BaseType)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var result = type.GetProperty("Result")!.GetValue(task);
                // async methods returning plain Task are Task<VoidTaskResult> under the hood
                return result?.GetType().Name == "VoidTaskResult" ? NoResult.Instance : result;
            }
        }

        return NoResult.Instance;
    }

    public static string Format(object? value)
    {
        // Only when it has more than one line: "done\n" reads better escaped.
        if (value is string text && text.TrimEnd('\r', '\n').Contains('\n')) return MultiLine(text);
        if (value is string or null || IsScalar(value.GetType())) return Scalar(value);

        if (value is IDictionary dictionary) return FormatDictionary(dictionary);

        // Includes IQueryable: enumerating runs the query, which is what you want at a prompt.
        if (value is IEnumerable enumerable) return FormatSequence(enumerable);

        return FormatObject(value, depth: 0);
    }

    /// <summary>
    /// Text with line breaks (SQL from <c>ToQueryString()</c>, say), shown as its lines, in a C# raw
    /// string literal so it's still clearly a string.
    /// </summary>
    private static string MultiLine(string text)
    {
        var quotes = "\"\"\"";
        while (text.Contains(quotes, StringComparison.Ordinal)) quotes += "\"";

        const string indent = "   "; // lines up under the value, after "=> "
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(l => l.Length == 0 ? l : indent + l);
        return quotes + Environment.NewLine + string.Join(Environment.NewLine, lines) + Environment.NewLine + indent + quotes;
    }

    public static string Describe(Exception ex)
    {
        while (ex is TargetInvocationException or AggregateException && ex.InnerException is not null)
        {
            ex = ex.InnerException!;
        }

        var text = new StringBuilder($"{ex.GetType().Name}: {ex.Message}");
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
        {
            text.Append($"{Environment.NewLine}  ---> {inner.GetType().Name}: {inner.Message}");
        }

        return text.ToString();
    }

    private static string FormatSequence(IEnumerable sequence)
    {
        var items = new List<object?>();
        var more = false;

        foreach (var item in sequence)
        {
            if (items.Count == MaxItems)
            {
                more = true;
                break;
            }

            items.Add(item);
        }

        if (items.Count == 0) return "[]";

        var parts = items.Select(i => i is string or null || IsScalar(i.GetType()) ? Scalar(i) : FormatObject(i, depth: 0)).ToList();
        if (more) parts.Add($"... (showing first {MaxItems})");

        var oneLine = "[" + string.Join(", ", parts) + "]";
        if (oneLine.Length <= 100 && !more) return oneLine;

        return "[" + Environment.NewLine + string.Join("," + Environment.NewLine, parts.Select(p => "  " + p)) + Environment.NewLine + "]";
    }

    private static string FormatDictionary(IDictionary dictionary)
    {
        var parts = new List<string>();
        foreach (DictionaryEntry entry in dictionary)
        {
            if (parts.Count == MaxItems)
            {
                parts.Add("...");
                break;
            }

            parts.Add($"{Nested(entry.Key, 1)} => {Nested(entry.Value, 1)}");
        }

        return "{ " + string.Join(", ", parts) + " }";
    }

    /// <summary>
    /// <c>User { Id = 1, Email = "a@b.com", Orders = [3 items] }</c>; an anonymous object as
    /// <c>{ Id = 1, Tags = ["a", "b"] }</c>.
    /// </summary>
    private static string FormatObject(object value, int depth)
    {
        var type = value.GetType();

        // Types that chose their own ToString know how to describe themselves.
        if (HasHandWrittenToString(type) && depth == 0) return value.ToString() ?? "";

        var name = IsAnonymous(type) ? "" : FriendlyName(type);

        // One level down, show the values of small data shapes (anonymous objects, records), but only
        // the name of anything else: an entity's navigations could pull in half the database.
        if (depth > 0 && (depth > 2 || !IsDataShape(type))) return name.Length == 0 ? "{...}" : $"{name} {{...}}";

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .ToList();

        if (properties.Count == 0) return value.ToString() ?? name;

        var fields = properties.Select(p =>
        {
            string shown;
            try
            {
                shown = Nested(p.GetValue(value), depth + 1);
            }
            catch (Exception ex)
            {
                shown = $"<{Describe(ex).Split(':')[0]}>";
            }

            return $"{p.Name} = {shown}";
        });

        var body = "{ " + string.Join(", ", fields) + " }";
        return name.Length == 0 ? body : $"{name} {body}";
    }

    /// <summary>
    /// A value inside an object. A collection that's already in memory is shown when it's short and
    /// holds plain values; otherwise it's summarised. Anything else enumerable is never enumerated:
    /// it could be a query, or lazy-load a whole table.
    /// </summary>
    private static string Nested(object? value, int depth)
    {
        if (value is string or null || IsScalar(value.GetType())) return Scalar(value);
        if (value is IDictionary dictionary) return "{" + Count(dictionary.Count, "entry", "entries") + "}";
        if (value is ICollection collection) return InlineCollection(collection);
        if (value is IEnumerable) return "[...]";
        if (HasHandWrittenToString(value.GetType())) return value.ToString() ?? "";
        return FormatObject(value, depth);
    }

    private static string InlineCollection(ICollection collection)
    {
        if (collection.Count == 0) return "[]";
        var summary = "[" + Count(collection.Count, "item", "items") + "]";
        if (collection.Count > MaxInlineItems) return summary;

        var parts = new List<string>();
        foreach (var item in collection)
        {
            if (item is not (string or null) && !IsScalar(item.GetType())) return summary;
            parts.Add(Scalar(item));
        }

        var inline = "[" + string.Join(", ", parts) + "]";
        return inline.Length <= MaxInlineLength ? inline : summary;
    }

    private static string Count(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

    private static string Scalar(object? value) => value switch
    {
        null => "null",
        string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r") + "\"",
        char c => $"'{c}'",
        bool b => b ? "true" : "false",
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + (d.Kind == DateTimeKind.Utc ? " UTC" : ""),
        DateTimeOffset d => d.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
        Enum e => $"{e.GetType().Name}.{e}",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static bool IsScalar(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive || type.IsEnum
               || type == typeof(decimal) || type == typeof(DateTime) || type == typeof(DateTimeOffset)
               || type == typeof(TimeSpan) || type == typeof(Guid) || type == typeof(DateOnly) || type == typeof(TimeOnly)
               || type == typeof(Uri) || type == typeof(Type) || type.IsSubclassOf(typeof(Type));
    }

    /// <summary>
    /// A ToString someone wrote. The compiler's own for records and anonymous types prints strings
    /// unquoted, null as nothing and lists as their type name, so those get ours instead.
    /// </summary>
    private static bool HasHandWrittenToString(Type type)
    {
        if (IsAnonymous(type)) return false;
        var toString = type.GetMethod(nameof(ToString), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
        var declaring = toString?.DeclaringType;
        if (declaring is null || declaring == typeof(object) || declaring == typeof(ValueType)) return false;
        if (!toString!.IsDefined(typeof(CompilerGeneratedAttribute), false)) return true;

        // A record whose PrintMembers someone wrote, often to keep a secret out of logs: respect it.
        return HasHandWrittenPrintMembers(type);
    }

    private static bool HasHandWrittenPrintMembers(Type type)
    {
        for (var t = type; t is not null && t != typeof(object); t = t.BaseType)
        {
            var printMembers = t.GetMethod("PrintMembers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, [typeof(StringBuilder)]);
            if (printMembers is not null && !printMembers.IsDefined(typeof(CompilerGeneratedAttribute), false)) return true;
        }

        return false;
    }

    private static bool IsAnonymous(Type type) =>
        type.Name.Contains("AnonymousType", StringComparison.Ordinal) && type.IsDefined(typeof(CompilerGeneratedAttribute), false);

    /// <summary>Anonymous objects and records: shapes made to carry data, not entities with navigations.</summary>
    private static bool IsDataShape(Type type) =>
        IsAnonymous(type)
        || (type.GetMethod(nameof(ToString), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)?.IsDefined(typeof(CompilerGeneratedAttribute), false) == true
            && !HasHandWrittenPrintMembers(type));

    private static string FriendlyName(Type type)
    {
        // EF Core lazy-loading proxies: show "User", not "Castle.Proxies.UserProxy".
        if (type.Namespace == "Castle.Proxies" && type.BaseType is not null) type = type.BaseType;

        if (!type.IsGenericType) return type.Name;
        var name = type.Name[..type.Name.IndexOf('`')];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(FriendlyName))}>";
    }
}
