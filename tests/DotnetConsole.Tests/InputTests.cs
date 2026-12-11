using DotnetConsole.Host;

namespace DotnetConsole.Tests;

/// <summary>How a typed line is interpreted: when it runs, and whether its value is printed.</summary>
public class InputTests
{
    [Theory]
    [InlineData("var p = db.Projects.FirstOrDefault(x => x.ProjectNumber == \"C-39907\")")]
    [InlineData("var n = 41")]
    [InlineData("x = 5")]
    [InlineData("Console.WriteLine(\"hi\")")]
    public void A_statement_missing_only_its_semicolon_gets_one(string line)
    {
        Assert.Equal(line + ";", Repl.WithSemicolon(line));
    }

    [Theory]
    [InlineData("for (var i = 0; i < 2; i++) {")]
    [InlineData("db.Users.Where(u =>")]
    [InlineData("if (true)")]
    [InlineData("foreach (var u in db.Users)")]
    [InlineData("while (running)")]
    [InlineData("var x = ")]
    public void An_unfinished_statement_waits_for_more_lines(string line)
    {
        Assert.False(Repl.IsComplete(line));
        Assert.Null(Repl.WithSemicolon(line));
    }

    [Theory]
    [InlineData("db.Users.Count()", true)]
    [InlineData("1 + 1", true)]
    [InlineData("db.Users.Count();", false)]
    [InlineData("var x = 1;", false)]
    public void Only_a_trailing_expression_without_semicolon_is_printed(string code, bool printed)
    {
        Assert.Equal(printed, Repl.EndsWithExpression(code));
    }

    [Theory]
    [InlineData("var p = 1;", "p")]
    [InlineData("int a = 1, b = 2;", "b")]
    [InlineData("Console.WriteLine();", null)]
    public void The_declared_variable_is_found(string code, string? expected)
    {
        Assert.Equal(expected, Repl.DeclaredVariable(code));
    }
}
