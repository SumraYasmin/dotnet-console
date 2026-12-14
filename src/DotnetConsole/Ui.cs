namespace DotnetConsole;

/// <summary>
/// Tiny helpers for coloured terminal output.
///
/// The app's own loggers (EF Core's SQL log, for one) write to the same console from a background
/// thread. Anything written in several calls can get a log line in the middle, so each helper
/// writes its whole text, colour included, in one call where the platform allows it.
/// </summary>
internal static class Ui
{
    private static readonly bool UseColor =
        !Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null;

    // Outside Windows the terminal understands ANSI colour codes, so colour and text can go out
    // together. The classic Windows console sets colour through a separate API call instead.
    private static readonly bool UseAnsi = UseColor && !OperatingSystem.IsWindows();

    public static void Write(string text, ConsoleColor? color = null) => Write([(text, color)]);

    /// <summary>Writes several differently coloured pieces as one piece of output.</summary>
    public static void Write(IReadOnlyList<(string Text, ConsoleColor? Color)> parts)
    {
        if (!UseColor || parts.All(p => p.Color is null))
        {
            Console.Write(string.Concat(parts.Select(p => p.Text)));
            return;
        }

        if (UseAnsi)
        {
            Console.Write(Render(parts));
            return;
        }

        foreach (var (text, color) in parts)
        {
            if (color is null)
            {
                Console.Write(text);
                continue;
            }

            var previous = Console.ForegroundColor;
            Console.ForegroundColor = color.Value;
            Console.Write(text);
            Console.ForegroundColor = previous;
        }
    }

    public static void Line(string text = "", ConsoleColor? color = null) => Write(text + Environment.NewLine, color);

    public static void Info(string text) => Line(text, ConsoleColor.DarkGray);

    public static void Error(string text) => Line(text, ConsoleColor.Red);

    /// <summary>The pieces as one string with ANSI colour codes; each coloured piece resets to the default colour.</summary>
    internal static string Render(IReadOnlyList<(string Text, ConsoleColor? Color)> parts) =>
        string.Concat(parts.Select(p => p.Color is { } color ? $"\u001b[{AnsiCode(color)}m{p.Text}\u001b[39m" : p.Text));

    private static int AnsiCode(ConsoleColor color) => color switch
    {
        ConsoleColor.Black => 30,
        ConsoleColor.DarkRed => 31,
        ConsoleColor.DarkGreen => 32,
        ConsoleColor.DarkYellow => 33,
        ConsoleColor.DarkBlue => 34,
        ConsoleColor.DarkMagenta => 35,
        ConsoleColor.DarkCyan => 36,
        ConsoleColor.Gray => 37,
        ConsoleColor.DarkGray => 90,
        ConsoleColor.Red => 91,
        ConsoleColor.Green => 92,
        ConsoleColor.Yellow => 93,
        ConsoleColor.Blue => 94,
        ConsoleColor.Magenta => 95,
        ConsoleColor.Cyan => 96,
        _ => 97, // White
    };
}
