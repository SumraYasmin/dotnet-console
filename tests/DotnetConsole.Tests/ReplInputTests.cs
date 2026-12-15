using DotnetConsole.Host;

namespace DotnetConsole.Tests;

public class ReplInputTests
{
    [Theory]
    [InlineData("exit", true)]
    [InlineData("  quit; ", true)]
    [InlineData("exit()", false)]
    [InlineData("exitCode", false)]
    public void Recognises_exit_lines(string line, bool exit) => Assert.Equal(exit, Repl.IsExitCommand(line));

    [Theory]
    [InlineData("var s = @\"line one\n", true)]
    [InlineData("var s = $@\"line {1}\n", true)]
    [InlineData("var s = \"\"\"\nline one\n", true)]
    [InlineData("/* note\n", true)]
    [InlineData("db.Items.Count(\n", false)]
    [InlineData("var s = @\"done\"; Foo(\n", false)]
    [InlineData("var s = \"\"\"\nline\n\"\"\"; Foo(\n", false)]
    [InlineData("/* done */ Foo(\n", false)]
    public void Exit_is_text_only_inside_an_open_string_or_comment(string code, bool inside) =>
        Assert.Equal(inside, Repl.EndsInsideStringOrComment(code));
}
