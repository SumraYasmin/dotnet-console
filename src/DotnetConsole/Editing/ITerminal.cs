namespace DotnetConsole.Editing;

/// <summary>What the line editor needs from a terminal. A fake implements it in tests.</summary>
internal interface ITerminal
{
    int Width { get; }
    int Height { get; }
    int CursorLeft { get; }
    int CursorTop { get; }

    ConsoleKeyInfo ReadKey();
    void Write(string text, ConsoleColor? color = null);
    void SetCursor(int left, int top);
    void Clear();

    /// <summary>Deliver Ctrl+C as a key press instead of a signal, while a line is being edited.</summary>
    bool TreatControlCAsInput { get; set; }
}

internal sealed class SystemTerminal : ITerminal
{
    public int Width => Math.Max(Console.WindowWidth, 20);
    public int Height => Math.Max(Console.WindowHeight, 2);
    public int CursorLeft => Console.CursorLeft;
    public int CursorTop => Console.CursorTop;

    public ConsoleKeyInfo ReadKey() => Console.ReadKey(intercept: true);

    public void Write(string text, ConsoleColor? color = null) => Ui.Write(text, color);

    public void SetCursor(int left, int top) =>
        Console.SetCursorPosition(Math.Clamp(left, 0, Width - 1), Math.Clamp(top, 0, Height - 1));

    public void Clear() => Console.Clear();

    public bool TreatControlCAsInput
    {
        get => Console.TreatControlCAsInput;
        set => Console.TreatControlCAsInput = value;
    }
}
