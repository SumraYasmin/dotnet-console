namespace DotnetConsole.Tests;

public class UiTests
{
    [Fact]
    public void Coloured_pieces_become_one_string_with_ansi_codes()
    {
        var text = Ui.Render([("=> ", ConsoleColor.DarkGray), ("42\n", null)]);

        Assert.Equal("\u001b[90m=> \u001b[39m42\n", text);
    }

    [Fact]
    public void Each_coloured_piece_resets_to_the_default_colour()
    {
        var text = Ui.Render([("error", ConsoleColor.Red), (" and ", null), ("ok", ConsoleColor.Green)]);

        Assert.Equal("\u001b[91merror\u001b[39m and \u001b[92mok\u001b[39m", text);
    }
}
