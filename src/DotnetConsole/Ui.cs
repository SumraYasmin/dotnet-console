namespace DotnetConsole;

/// <summary>Tiny helpers for coloured terminal output.</summary>
internal static class Ui
{
    private static readonly bool UseColor =
        !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null;

    public static void Write(string text, ConsoleColor? color = null)
    {
        if (color is null || !UseColor)
        {
            Console.Write(text);
            return;
        }

        var previous = Console.ForegroundColor;
        Console.ForegroundColor = color.Value;
        Console.Write(text);
        Console.ForegroundColor = previous;
    }

    public static void Line(string text = "", ConsoleColor? color = null) => Write(text + Environment.NewLine, color);

    public static void Info(string text) => Line(text, ConsoleColor.DarkGray);

    public static void Error(string text) => Line(text, ConsoleColor.Red);
}
