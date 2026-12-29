using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;

namespace DotnetConsole.Host;

/// <summary>
/// "Did you mean Projects?" for a mistyped name: looks at what the compiler could have accepted
/// at that spot (the same lookup Tab completion uses) and picks the closest names.
/// </summary>
internal static class Suggestions
{
    private const int MaxShown = 3;

    // Unknown name, type, instance member, static or initializer member, and type in a namespace.
    private static readonly HashSet<string> UnknownName = ["CS0103", "CS0246", "CS1061", "CS0117", "CS0234"];

    /// <summary>The hint for each compile error that has one, by the error's position in the code.</summary>
    public static IReadOnlyDictionary<int, string> For(Script script, ScriptOptions options, string code, IEnumerable<Diagnostic> errors)
    {
        var hints = new Dictionary<int, string>();
        try
        {
            var unknown = errors.Where(e => UnknownName.Contains(e.Id) && e.Location.IsInSource).ToList();
            if (unknown.Count == 0) return hints;

            var compilation = script.ContinueWith(code, options).GetCompilation();
            var tree = compilation.SyntaxTrees.Single();
            var model = compilation.GetSemanticModel(tree);

            foreach (var error in unknown)
            {
                var node = tree.GetRoot().FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true);
                // The name itself: in `Frist<User>` that is Frist, not the User inside it.
                var name = node as SimpleNameSyntax ?? node.DescendantNodes().OfType<SimpleNameSyntax>().LastOrDefault();
                if (name is null) continue;

                var names = Candidates(model, tree, name, typesOnly: error.Id is "CS0246" or "CS0234").Select(s => s.Name);
                var closest = Closest(name.Identifier.Text, names);
                if (closest.Count > 0) hints[error.Location.SourceSpan.Start] = Text(closest);
            }
        }
        catch
        {
            // A hint is an extra: the compiler's own message is still shown.
        }

        return hints;
    }

    private static IEnumerable<ISymbol> Candidates(SemanticModel model, SyntaxTree tree, SimpleNameSyntax name, bool typesOnly)
    {
        // `new User { Nmae = "x" }`: the members of User that can be set, not the names in scope.
        if (name.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax { Parent: { } creation } } assignment
            && assignment.Left == name)
        {
            return model.GetTypeInfo(creation).Type is { } type
                ? model.LookupSymbols(name.SpanStart, type)
                    .Where(s => !s.IsStatic && s is IFieldSymbol or IPropertySymbol { IsReadOnly: false })
                : [];
        }

        return Completer.SymbolsAt(model, tree, name.SpanStart)
            .Where(s => s.CanBeReferencedByName && (!typesOnly || s is INamespaceOrTypeSymbol));
    }

    /// <summary>The names nearest to what was typed; none when nothing is near enough to be a typo.</summary>
    internal static IReadOnlyList<string> Closest(string typed, IEnumerable<string> names)
    {
        // Short names are near everything, so there only a difference in case counts.
        var limit = typed.Length switch { < 4 => 0, < 8 => 1, _ => 2 };

        return names.Distinct()
            .Where(n => n != typed && Math.Abs(n.Length - typed.Length) <= limit)
            .Select(n => (Name: n, Distance: Distance(typed.ToUpperInvariant(), n.ToUpperInvariant())))
            .Where(n => n.Distance <= limit)
            .GroupBy(n => n.Distance)
            .MinBy(g => g.Key)?
            .Select(n => n.Name)
            .Order(StringComparer.Ordinal)
            .Take(MaxShown)
            .ToList() ?? [];
    }

    private static string Text(IReadOnlyList<string> names) =>
        "Did you mean " + (names.Count == 1 ? names[0] : string.Join(", ", names.SkipLast(1)) + " or " + names[^1]) + "?";

    /// <summary>Letters to add, drop, change or swap with their neighbour to turn one name into the other.</summary>
    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                var change = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + change);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }
        }

        return d[a.Length, b.Length];
    }
}
