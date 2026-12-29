using DotnetConsole.Editing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;

namespace DotnetConsole.Host;

/// <summary>
/// Tab completion from Roslyn's semantic model: compile what's typed so far as the next
/// submission (so earlier variables like <c>db</c> are known), then ask which names are in
/// scope at the cursor, or which members the expression before a <c>.</c> has.
/// </summary>
internal static class Completer
{
    public static CompletionList? Complete(Script script, ScriptOptions options, string pending, string line, int caret)
    {
        var wordStart = caret;
        while (wordStart > 0 && IsIdentifierChar(line[wordStart - 1])) wordStart--;
        var prefix = line[wordStart..caret];

        var code = pending + line[..caret];
        var compilation = script.ContinueWith(code, options).GetCompilation();
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var position = pending.Length + wordStart;

        var symbols = SymbolsAt(model, tree, position);
        var names = symbols
            .Where(s => s.CanBeReferencedByName && s.Kind is not (SymbolKind.ErrorType or SymbolKind.Preprocessing))
            .Select(s => s.Name)
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal))
            .Distinct()
            .ToList();

        // Nothing with the exact case: be forgiving, `db.proj` still finds Projects.
        if (names.Count == 0 && prefix.Length > 0)
        {
            names = symbols
                .Where(s => s.CanBeReferencedByName)
                .Select(s => s.Name)
                .Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .ToList();
        }

        names.Sort(StringComparer.Ordinal);
        return names.Count == 0 ? null : new CompletionList(wordStart, names);
    }

    internal static IReadOnlyList<ISymbol> SymbolsAt(SemanticModel model, SyntaxTree tree, int position)
    {
        var before = position > 0 ? tree.GetRoot().FindToken(position - 1) : default;
        if (!before.IsKind(SyntaxKind.DotToken)) return model.LookupSymbols(position);

        // `something.` : members of whatever `something` is.
        var left = before.Parent switch
        {
            MemberAccessExpressionSyntax member => member.Expression,
            QualifiedNameSyntax qualified => qualified.Left,
            _ => null,
        };
        if (left is null) return [];

        switch (model.GetSymbolInfo(left).Symbol)
        {
            case INamespaceSymbol ns:
                return model.LookupNamespacesAndTypes(position, ns);
            case ITypeSymbol type when left is not ThisExpressionSyntax && IsTypeName(model, left):
                return model.LookupStaticMembers(position, type);
        }

        var instanceType = model.GetTypeInfo(left).Type;
        if (instanceType is null or IErrorTypeSymbol) return [];

        return model.LookupSymbols(position, instanceType, includeReducedExtensionMethods: true)
            .Where(s => !s.IsStatic || s is IMethodSymbol { MethodKind: MethodKind.ReducedExtension })
            .ToList();
    }

    /// <summary>True when the expression names a type (<c>DateTime.</c>), not a value of that type.</summary>
    private static bool IsTypeName(SemanticModel model, ExpressionSyntax expression) =>
        model.GetSymbolInfo(expression).Symbol is ITypeSymbol;

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
