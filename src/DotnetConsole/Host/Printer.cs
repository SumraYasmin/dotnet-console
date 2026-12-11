using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace DotnetConsole.Host;

/// <summary>Turns values into readable text, roughly like Ruby's <c>inspect</c>.</summary>
internal static class Printer
{
    private const int MaxItems = 50;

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
        if (value is string or null || IsScalar(value.GetType())) return Scalar(value);

        if (value is IDictionary dictionary) return FormatDictionary(dictionary);

        // Includes IQueryable: enumerating runs the query, which is what you want at a prompt.
        if (value is IEnumerable enumerable) return FormatSequence(enumerable);

        return FormatObject(value, nested: false);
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

        var parts = items.Select(i => i is string or null || IsScalar(i.GetType()) ? Scalar(i) : FormatObject(i, nested: false)).ToList();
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

            parts.Add($"{Nested(entry.Key)} => {Nested(entry.Value)}");
        }

        return "{ " + string.Join(", ", parts) + " }";
    }

    /// <summary><c>User { Id = 1, Email = "a@b.com", Orders = [3 items] }</c></summary>
    private static string FormatObject(object value, bool nested)
    {
        var type = value.GetType();

        // Records, and types that chose their own ToString, already know how to describe themselves.
        if (OverridesToString(type) && !nested) return value.ToString() ?? "";

        var name = FriendlyName(type);
        if (nested) return $"{name} {{...}}";

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .ToList();

        if (properties.Count == 0) return value.ToString() ?? name;

        var fields = properties.Select(p =>
        {
            string shown;
            try
            {
                shown = Nested(p.GetValue(value));
            }
            catch (Exception ex)
            {
                shown = $"<{Describe(ex).Split(':')[0]}>";
            }

            return $"{p.Name} = {shown}";
        });

        return $"{name} {{ {string.Join(", ", fields)} }}";
    }

    /// <summary>One level down: never enumerate (it could lazy-load a whole table), just summarise.</summary>
    private static string Nested(object? value)
    {
        if (value is string or null || IsScalar(value.GetType())) return Scalar(value);
        if (value is ICollection collection) return $"[{collection.Count} items]";
        if (value is IEnumerable) return "[...]";
        if (OverridesToString(value.GetType())) return value.ToString() ?? "";
        return FormatObject(value, nested: true);
    }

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

    private static bool OverridesToString(Type type)
    {
        var toString = type.GetMethod(nameof(ToString), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
        var declaring = toString?.DeclaringType;
        return declaring is not null && declaring != typeof(object) && declaring != typeof(ValueType);
    }

    private static string FriendlyName(Type type)
    {
        // EF Core lazy-loading proxies: show "User", not "Castle.Proxies.UserProxy".
        if (type.Namespace == "Castle.Proxies" && type.BaseType is not null) type = type.BaseType;

        if (!type.IsGenericType) return type.Name;
        var name = type.Name[..type.Name.IndexOf('`')];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(FriendlyName))}>";
    }
}
