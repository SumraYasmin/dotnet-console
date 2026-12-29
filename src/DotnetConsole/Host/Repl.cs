using System.Diagnostics;
using System.Reflection;
using System.Text;
using DotnetConsole.Editing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;

namespace DotnetConsole.Host;

/// <summary>The read-eval-print loop: compiles each submission with Roslyn and keeps variables between them.</summary>
internal sealed class Repl(AppSession session, string appName, string environment, Sandbox? sandbox = null, ProductionGuard? guard = null, WriteTally? tally = null)
{
    private static readonly CSharpParseOptions ScriptParseOptions =
        CSharpParseOptions.Default.WithKind(SourceCodeKind.Script).WithLanguageVersion(LanguageVersion.Latest);

    private static readonly (string Namespace, string Assembly)[] WellKnownNamespaces =
    [
        ("System.IO", "System.Runtime"),
        ("System.Net.Http", "System.Net.Http"),
        ("System.Net.Http.Json", "System.Net.Http.Json"),
        ("Microsoft.Extensions.Configuration", "Microsoft.Extensions.Configuration.Abstractions"),
        ("Microsoft.Extensions.Logging", "Microsoft.Extensions.Logging.Abstractions"),
        ("Microsoft.Extensions.Hosting", "Microsoft.Extensions.Hosting.Abstractions"),
        ("Microsoft.Extensions.Options", "Microsoft.Extensions.Options"),
        ("Microsoft.AspNetCore.Identity", "Microsoft.Extensions.Identity.Core"),
    ];

    private const string ServicesKey = "DotnetConsole.Services";

    private ScriptOptions _options = ScriptOptions.Default;
    private ScriptState<object>? _state;
    private CancellationTokenSource? _running;
    private LineEditor? _editor;   // null when input is piped: then lines are read plainly
    private string _pending = "";  // earlier lines of an unfinished submission, for completion
    private ConsoleColor _promptColor = ConsoleColor.Cyan;  // red in Production

    public async Task<int> RunAsync()
    {
        _options = BuildScriptOptions();

        // The prompt's helpers are defined in C# by the first submission rather than by a globals
        // class: script code must never reference this tool's own assembly, because the tool runs
        // in its own load context and its types would not match the ones a script sees.
        AppContext.SetData(ServicesKey, session.Services);

        var variables = DbContextVariables();
        try
        {
            var init = new StringBuilder($$"""
                var Services = (global::System.IServiceProvider)global::System.AppContext.GetData("{{ServicesKey}}")!;
                T Get<T>() where T : notnull => global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<T>(Services);
                object Get(global::System.Type type) => global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService(Services, type);

                """);
            foreach (var (name, type) in variables)
            {
                init.AppendLine($"var {name} = ({TypeName(type)})Services.GetService(typeof({TypeName(type)}))!;");
            }

            _state = await CSharpScript.RunAsync<object>(init.ToString(), _options);
        }
        catch (CompilationErrorException ex)
        {
            Ui.Error("Could not set up the console:");
            foreach (var d in ex.Diagnostics) Ui.Error("  " + d);
            return 1;
        }

        PrintBanner(variables);
        Console.CancelKeyPress += OnCancelKeyPress;

        if (!Console.IsInputRedirected && !Console.IsOutputRedirected
            && !IsDumbTerminal(Environment.GetEnvironmentVariable("TERM")))
        {
            // Up/Down still work within the session when saving is turned off.
            var history = History.IsDisabled(Environment.GetEnvironmentVariable(History.DisableVariable))
                ? History.InMemory()
                : History.Load(History.FileFor(appName, Directory.GetCurrentDirectory()));
            _editor = new LineEditor(new SystemTerminal(), history,
                (line, caret) => Completer.Complete(_state!.Script, _options, _pending, line, caret));
        }

        var prompt = $"{appName}({ShortEnvironment(environment)}{(sandbox is null ? "" : ", sandbox")})> ";
        _promptColor = ProductionGuard.IsProduction(environment) && sandbox is null ? ConsoleColor.Red : ConsoleColor.Cyan;
        var continuation = new string(' ', prompt.Length - 4) + "..> ";

        while (true)
        {
            var submission = ReadSubmission(prompt, continuation);
            if (submission is null) return 0; // Ctrl+D
            var (code, addedSemicolon) = submission.Value;

            switch (code.Trim())
            {
                case "":
                    continue;
                case var command when IsExitCommand(command):
                    return 0;
                case "reload" or "reload!":
                    return HostEntry.ReloadExitCode;
                case "help" or "?":
                    PrintHelp();
                    continue;
            }

            await EvaluateAsync(code, addedSemicolon);

            // Code committed or rolled back the sandbox transaction: stop before anything else is saved for real.
            if (sandbox is { Broken: true }) return 1;
        }
    }

    private async Task EvaluateAsync(string code, bool addedSemicolon)
    {
        var showResult = EndsWithExpression(code);
        // `var p = db.Projects.First()` typed without `;`: show p afterwards, like irb does.
        var showVariable = addedSemicolon ? DeclaredVariable(code) : null;
        var stopwatch = Stopwatch.StartNew();
        _running = new CancellationTokenSource();
        var failed = true;
        var didNotRun = false; // a compile error: no time worth showing
        Exception? error = null;
        sandbox?.BeforeLine();
        tally?.BeforeLine();

        try
        {
            guard?.BeforeLine(code, _running.Token);

            var next = await _state!.ContinueWithAsync<object>(code, _options, catchException: _ => true, _running.Token);
            var value = next.ReturnValue;

            if (next.Exception is not null)
            {
                error = next.Exception;
                ReportError(next.Exception);
                return;
            }

            _state = next; // only keep state from submissions that worked

            if (value is Task task)
            {
                // `db.Users.CountAsync()` without `await`: await it for the user, like they meant to.
                await task.WaitAsync(_running.Token);
                value = Printer.TaskResult(task);
                showResult = showResult && value is not Printer.NoResult;
            }

            if (showVariable is not null && next.GetVariable(showVariable) is { } variable)
            {
                showResult = true;
                value = variable.Value;
            }

            if (showResult)
            {
                // Format first: printing a query runs it, and its SQL log must not land mid-result.
                var text = Printer.Format(value);
                Ui.Write([("=> ", ConsoleColor.DarkGray), (text + Environment.NewLine, null)]);
            }

            var elapsed = stopwatch.Elapsed;
            if (tally?.Note(failed: false, showResult ? value : null) is { } note) Ui.Info(note);
            Ui.Info($"({elapsed.TotalMilliseconds:0.0}ms)");
            failed = false;
        }
        catch (CompilationErrorException ex)
        {
            didNotRun = true;
            var errors = ex.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            var hints = Suggestions.For(_state!.Script, _options, code, errors);
            foreach (var diagnostic in errors)
            {
                Ui.Error(FormatDiagnostic(diagnostic));
                if (hints.TryGetValue(diagnostic.Location.SourceSpan.Start, out var hint)) Ui.Info("  " + hint);
            }
        }
        catch (OperationCanceledException ex) when (Declined(ex) is null)
        {
            Ui.Error("Cancelled.");
        }
        catch (Exception ex)
        {
            error = ex;
            ReportError(ex);
        }
        finally
        {
            // A line that failed after running long (a SQL timeout, say) shows how long it took too.
            if (failed && !didNotRun)
            {
                var elapsed = stopwatch.Elapsed;
                if (tally?.Note(failed: true, shown: null) is { } note) Ui.Line(note, ConsoleColor.Yellow);
                Ui.Info($"({elapsed.TotalMilliseconds:0.0}ms)");
            }

            guard?.AfterLine();
            _running.Dispose();
            _running = null;

            // In a sandbox, a line that failed undoes only its own database changes.
            sandbox?.AfterLine(failed, error);
        }
    }

    /// <summary>
    /// Reads one submission, continuing on following lines until the C# is complete.
    /// A statement that only lacks its closing <c>;</c> runs right away, the way a Ruby line would.
    /// </summary>
    private (string Code, bool AddedSemicolon)? ReadSubmission(string prompt, string continuation)
    {
        var buffer = new StringBuilder();

        while (true)
        {
            _pending = buffer.ToString();
            var read = ReadLine(buffer.Length == 0 ? prompt : continuation);

            if (read.Status == LineStatus.Cancelled)
            {
                buffer.Clear(); // Ctrl+C drops the whole unfinished submission
                continue;
            }

            if (read.Status == LineStatus.EndOfInput) return buffer.Length == 0 ? null : Finish(buffer.ToString());
            var line = read.Text;

            // `exit` on a line of its own always leaves, even in the middle of a statement.
            if (buffer.Length > 0 && IsExitCommand(line) && !EndsInsideStringOrComment(buffer.ToString()))
            {
                Ui.Info($"Left without running the unfinished statement: {Shorten(buffer.ToString())}");
                return (line.Trim(), false);
            }

            // A blank line ends an unfinished submission, so the user can always get out of it.
            if (buffer.Length > 0 && line.Trim().Length == 0) return Finish(buffer.ToString());

            buffer.AppendLine(line);
            var text = buffer.ToString();
            if (IsComplete(text)) return (text, false);

            var withSemicolon = WithSemicolon(text);
            if (withSemicolon is not null) return (withSemicolon, true);
        }

        static (string, bool) Finish(string text) =>
            WithSemicolon(text) is { } fixedText ? (fixedText, true) : (text, false);
    }

    private LineResult ReadLine(string prompt)
    {
        if (_editor is null)
        {
            Ui.Write(prompt, _promptColor);
            var line = Ui.ReadLineEchoed();
            return line is null ? new LineResult(LineStatus.EndOfInput, "") : new LineResult(LineStatus.Line, line);
        }

        var result = _editor.ReadLine(prompt, _promptColor);
        if (result.Status == LineStatus.Line) _editor.History.Add(result.Text);
        return result;
    }

    /// <summary>
    /// <c>TERM=dumb</c> says the terminal can't move its cursor or report where it is. The line
    /// editor needs both: .NET waits forever for the position, before the first prompt is drawn.
    /// </summary>
    internal static bool IsDumbTerminal(string? term) => term == "dumb";

    internal static bool IsExitCommand(string line) => line.Trim() is "exit" or "quit" or "exit;" or "quit;";

    /// <summary>
    /// Whether the text stops inside a string or <c>/* */</c> comment that goes on to the next line,
    /// where a line reading <c>exit</c> is text, not a command.
    /// </summary>
    internal static bool EndsInsideStringOrComment(string code)
    {
        var tokens = SyntaxFactory.ParseTokens(code).ToList();
        var end = tokens.LastOrDefault();
        if (end.LeadingTrivia.Any(t => t.IsKind(SyntaxKind.MultiLineCommentTrivia) && !t.ToString().EndsWith("*/", StringComparison.Ordinal)))
        {
            return true;
        }

        // An unterminated string runs to the end of the text, with an error on it.
        var last = tokens.LastOrDefault(t => !t.IsKind(SyntaxKind.EndOfFileToken));
        return last.Span.End >= code.TrimEnd().Length
            && last.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.InterpolatedStringToken
                or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.SingleLineRawStringLiteralToken
                or SyntaxKind.Utf8StringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken
            && last.ContainsDiagnostics;
    }

    private static string Shorten(string code)
    {
        var oneLine = string.Join(" ", code.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return oneLine.Length <= 80 ? oneLine : oneLine[..77] + "...";
    }

    /// <summary>The text with a <c>;</c> added, if that alone makes it complete, error-free C#.</summary>
    internal static string? WithSemicolon(string text)
    {
        var candidate = text.TrimEnd() + ";";
        var tree = CSharpSyntaxTree.ParseText(candidate, ScriptParseOptions);
        if (!SyntaxFactory.IsCompleteSubmission(tree) || tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return null;
        }

        // `if (x)` / `for (...)` / `while (x)` + `;` is valid C# with an empty body: the user
        // is about to type the body on the next line, so don't run it.
        return tree.GetRoot().GetLastToken().Parent is EmptyStatementSyntax ? null : candidate;
    }

    internal static bool IsComplete(string text) =>
        SyntaxFactory.IsCompleteSubmission(CSharpSyntaxTree.ParseText(text, ScriptParseOptions));

    /// <summary>The variable a submission ends by declaring (<c>var p = ...</c>), if any.</summary>
    internal static string? DeclaredVariable(string code)
    {
        var root = CSharpSyntaxTree.ParseText(code, ScriptParseOptions).GetCompilationUnitRoot();
        var declaration = root.Members.LastOrDefault() switch
        {
            GlobalStatementSyntax { Statement: LocalDeclarationStatementSyntax local } => local.Declaration,
            FieldDeclarationSyntax field => field.Declaration,
            _ => null,
        };
        return declaration?.Variables.LastOrDefault()?.Identifier.Text;
    }

    /// <summary>True when the last thing typed is an expression with no trailing semicolon: print its value.</summary>
    internal static bool EndsWithExpression(string code)
    {
        var root = CSharpSyntaxTree.ParseText(code, ScriptParseOptions).GetCompilationUnitRoot();
        return root.Members.LastOrDefault() is GlobalStatementSyntax { Statement: ExpressionStatementSyntax statement }
               && statement.SemicolonToken.IsMissing;
    }

    private ScriptOptions BuildScriptOptions()
    {
        // Everything the app can load (its deps.json + the shared frameworks) is referenceable at the prompt.
        var paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            // Never let scripts bind to the tool itself (see the comment in RunAsync).
            .Where(p => !Path.GetFileName(p).Equals("dotnet-console.dll", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var references = new List<MetadataReference>();
        foreach (var path in paths)
        {
            try
            {
                references.Add(MetadataReference.CreateFromFile(path));
            }
            catch
            {
                // Not a managed assembly; skip.
            }
        }

        return ScriptOptions.Default
            .WithReferences(references)
            .WithImports(Imports())
            .WithLanguageVersion(LanguageVersion.Latest)
            .WithOptimizationLevel(OptimizationLevel.Debug)
            .WithAllowUnsafe(true);
    }

    /// <summary>Common namespaces plus every namespace in the app's own code, so models are usable by short name.</summary>
    private IEnumerable<string> Imports()
    {
        var imports = new List<string>
        {
            "System", "System.Collections.Generic", "System.Linq", "System.Text", "System.Threading.Tasks",
            "Microsoft.Extensions.DependencyInjection",
        };

        if (session.DbContexts.Count > 0) imports.Add("Microsoft.EntityFrameworkCore");

        // The namespaces .NET's implicit usings give an app, when the app can load them
        // (importing a namespace that doesn't exist would break every line).
        var available = new HashSet<string>(
            ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(Path.GetFileNameWithoutExtension)!,
            StringComparer.OrdinalIgnoreCase);

        foreach (var (ns, assembly) in WellKnownNamespaces)
        {
            if (available.Contains(assembly)) imports.Add(ns);
        }

        imports.AddRange(session.UserAssemblies
            .SelectMany(AppSession.SafeGetTypes)
            .Where(t => t.IsPublic && !string.IsNullOrEmpty(t.Namespace))
            .Select(t => t.Namespace!)
            .Distinct()
            .Order());

        return imports.Distinct();
    }

    private List<(string Name, Type Type)> DbContextVariables()
    {
        var contexts = session.DbContexts.Where(t => !t.IsGenericType && (t.IsPublic || t.IsNestedPublic)).ToList();
        var variables = new List<(string, Type)>();

        if (contexts.Count == 1) variables.Add(("db", contexts[0]));

        foreach (var type in contexts)
        {
            var name = char.ToLowerInvariant(type.Name[0]) + type.Name[1..];
            if (name != "db" && SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None) variables.Add((name, type));
        }

        return variables;
    }

    private void PrintBanner(List<(string Name, Type Type)> variables)
    {
        Ui.Line($"dotnet console for {appName} ({environment}). Type `help` for help, `exit` to leave.", ConsoleColor.Green);

        if (variables.Count > 0)
        {
            // `db` and the context's own name are the same object: one row, both names.
            var rows = variables.GroupBy(v => v.Type)
                .Select(g => (Names: string.Join(", ", g.Select(v => v.Name)), Type: g.Key))
                .ToList();
            var width = Math.Max(16, rows.Max(r => r.Names.Length) + 2);
            foreach (var (names, type) in rows) Ui.Info($"  {names.PadRight(width)}{type.FullName}");
        }
        else
        {
            Ui.Info("  No DbContext registered; use Get<T>() for services.");
        }

        if (ProductionGuard.IsProduction(environment))
        {
            Ui.Line("  PRODUCTION: this console uses the app's production settings and database.", ConsoleColor.Red);
            if (sandbox is not null) Ui.Line("  Sandbox is on: database changes are rolled back when you leave.", ConsoleColor.Red);
            else if (guard is not null) Ui.Line("  You'll be asked before anything is written to the database through EF Core.", ConsoleColor.Red);
            else Ui.Line("  --no-confirm: writes are NOT confirmed. Be careful.", ConsoleColor.Red);
        }

        if (sandbox is not null)
        {
            Ui.Line($"  Sandbox: changes through {string.Join(", ", sandbox.ContextNames)} are rolled back when you leave,", ConsoleColor.Yellow);
            Ui.Line("  including contexts the app makes later (IDbContextFactory, new scopes).", ConsoleColor.Yellow);
            Ui.Info("  Emails, API calls, files and queue messages your code sends still really happen.");
        }
    }

    private static void PrintHelp()
    {
        Ui.Line("""
              db                     Your DbContext, when the app registers exactly one; also under its own name
              Get<T>()               Resolve a registered service, e.g. Get<IEmailSender>()
              Services               The app's IServiceProvider (one scope for the session)
              query.ToQueryString()  Show the SQL a LINQ query would run

              Leave off the `;` to print a value. Tasks are awaited for you.
              An unfinished line continues on the next one; a blank line runs it anyway.

              Tab                    Complete names: db.Pro<Tab>, Get<IEm<Tab>
              Up / Down              Earlier lines; type a start first to search (db.<Up>)
              Ctrl+A / Ctrl+E        Start / end of line;  Ctrl+Left / Right  by word
              Ctrl+U / Ctrl+K        Delete to start / end;  Ctrl+W  previous word
              Ctrl+C                 Drop the current line;  Ctrl+L  clear the screen

              reload!                Rebuild the app and start a fresh console
              exit                   Leave (or Ctrl+D)
            """);
    }

    private static void ReportError(Exception ex)
    {
        if (Declined(ex) is { } declined)
        {
            Ui.Error(declined.Message);
            if (declined.FromSaveChanges) Ui.Info("The changes are still tracked in memory; db.ChangeTracker.Clear() drops them.");
            return;
        }

        Ui.Error(Printer.Describe(ex));
    }

    /// <summary>A declined write, which may come back wrapped by EF Core or by the app's own code.</summary>
    private static WriteDeclinedException? Declined(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is WriteDeclinedException declined) return declined;
            if (e is AggregateException { InnerExceptions.Count: > 0 } aggregate && aggregate.InnerExceptions.Select(Declined).FirstOrDefault(d => d is not null) is { } inner) return inner;
        }

        return null;
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        // Ctrl+C while something runs cancels it. At the prompt the line editor reads Ctrl+C as a
        // key and drops the line; with piped or plain input it ends the console.
        if (_running is null) return;
        e.Cancel = true;
        _running.Cancel();
    }

    private static string FormatDiagnostic(Diagnostic diagnostic)
    {
        var line = diagnostic.Location.IsInSource ? diagnostic.Location.GetLineSpan().StartLinePosition : default;
        return $"({line.Line + 1},{line.Character + 1}): {diagnostic.Id}: {diagnostic.GetMessage()}";
    }

    private static string TypeName(Type type) => "global::" + type.FullName!.Replace('+', '.');

    private static string ShortEnvironment(string env) => env switch
    {
        "Development" => "dev",
        _ when ProductionGuard.IsProduction(env) => "prod",
        _ => env.ToLowerInvariant(),
    };
}
