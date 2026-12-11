using System.Text;

namespace DotnetConsole.Editing;

internal enum LineStatus
{
    /// <summary>The user pressed Enter.</summary>
    Line,

    /// <summary>Ctrl+C: drop what was typed.</summary>
    Cancelled,

    /// <summary>Ctrl+D on an empty line: leave.</summary>
    EndOfInput,
}

internal readonly record struct LineResult(LineStatus Status, string Text);

/// <summary>Completion candidates that replace the text from <see cref="ReplaceStart"/> to the cursor.</summary>
internal sealed record CompletionList(int ReplaceStart, IReadOnlyList<string> Items);

/// <summary>
/// Reads one line with readline-style editing: cursor keys, word jumps, history with prefix
/// search, Tab completion, Ctrl+C to drop the line and Ctrl+D to leave.
/// </summary>
internal sealed class LineEditor(ITerminal terminal, History history, Func<string, int, CompletionList?>? complete = null)
{
    private const int MaxListed = 100;

    private readonly StringBuilder _buffer = new();
    private int _cursor;
    private string _prompt = "";
    private ConsoleColor? _promptColor;
    private int _startLeft;
    private int _startTop;
    private int _rendered;

    // History navigation: index into history.Entries (Count = the line being typed), and the
    // text typed before navigating, which is both what Down returns to and the search prefix.
    private int _historyIndex;
    private string? _draft;

    public History History => history;

    public LineResult ReadLine(string prompt, ConsoleColor? promptColor = null)
    {
        _prompt = prompt;
        _promptColor = promptColor;
        _buffer.Clear();
        _cursor = 0;
        _rendered = 0;
        ResetHistoryNavigation();

        _startLeft = terminal.CursorLeft;
        _startTop = terminal.CursorTop;
        Render();

        var treatCtrlC = terminal.TreatControlCAsInput;
        terminal.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                var key = terminal.ReadKey();
                var result = Handle(key);
                if (result is not null) return result.Value;
            }
        }
        finally
        {
            terminal.TreatControlCAsInput = treatCtrlC;
        }
    }

    private LineResult? Handle(ConsoleKeyInfo key)
    {
        var ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
        var alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;

        if (key.Key is not (ConsoleKey.UpArrow or ConsoleKey.DownArrow) && !(ctrl && key.Key is ConsoleKey.P or ConsoleKey.N))
        {
            ResetHistoryNavigation();
        }

        switch (key.Key)
        {
            case ConsoleKey.Enter:
                MoveCursor(_buffer.Length);
                terminal.Write(Environment.NewLine);
                return new LineResult(LineStatus.Line, _buffer.ToString());

            case ConsoleKey.C when ctrl:
                MoveCursor(_buffer.Length);
                terminal.Write("^C" + Environment.NewLine);
                return new LineResult(LineStatus.Cancelled, "");

            case ConsoleKey.D when ctrl:
                if (_buffer.Length == 0)
                {
                    terminal.Write(Environment.NewLine);
                    return new LineResult(LineStatus.EndOfInput, "");
                }

                DeleteForward();
                break;

            case ConsoleKey.LeftArrow when ctrl || alt:
                MoveCursor(WordStartBefore(_cursor));
                break;
            case ConsoleKey.RightArrow when ctrl || alt:
                MoveCursor(WordEndAfter(_cursor));
                break;
            case ConsoleKey.LeftArrow:
            case ConsoleKey.B when ctrl:
                MoveCursor(_cursor - 1);
                break;
            case ConsoleKey.RightArrow:
            case ConsoleKey.F when ctrl:
                MoveCursor(_cursor + 1);
                break;
            case ConsoleKey.Home:
            case ConsoleKey.A when ctrl:
                MoveCursor(0);
                break;
            case ConsoleKey.End:
            case ConsoleKey.E when ctrl:
                MoveCursor(_buffer.Length);
                break;

            case ConsoleKey.UpArrow:
            case ConsoleKey.P when ctrl:
                HistoryStep(-1);
                break;
            case ConsoleKey.DownArrow:
            case ConsoleKey.N when ctrl:
                HistoryStep(+1);
                break;

            case ConsoleKey.Backspace when ctrl || alt:
            case ConsoleKey.W when ctrl:
                DeleteRange(WordStartBefore(_cursor), _cursor);
                break;
            case ConsoleKey.Backspace:
            case ConsoleKey.H when ctrl:
                if (_cursor > 0) DeleteRange(_cursor - 1, _cursor);
                break;
            case ConsoleKey.Delete:
                DeleteForward();
                break;
            case ConsoleKey.U when ctrl:
                DeleteRange(0, _cursor);
                break;
            case ConsoleKey.K when ctrl:
                DeleteRange(_cursor, _buffer.Length);
                break;
            case ConsoleKey.Escape:
                DeleteRange(0, _buffer.Length);
                break;

            case ConsoleKey.L when ctrl:
                terminal.Clear();
                _startLeft = 0;
                _startTop = 0;
                _rendered = 0;
                Render();
                break;

            case ConsoleKey.Tab when key.Modifiers == 0:
                Complete();
                break;

            default:
                if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar) && !ctrl)
                {
                    Insert(key.KeyChar.ToString());
                }

                break;
        }

        return null;
    }

    // --- editing ---

    private void Insert(string text)
    {
        _buffer.Insert(_cursor, text);
        _cursor += text.Length;
        Render();
    }

    private void DeleteForward()
    {
        if (_cursor < _buffer.Length) DeleteRange(_cursor, _cursor + 1);
    }

    private void DeleteRange(int from, int to)
    {
        if (to <= from) return;
        _buffer.Remove(from, to - from);
        _cursor = from;
        Render();
    }

    private void Replace(string text)
    {
        _buffer.Clear().Append(text);
        _cursor = text.Length;
        Render();
    }

    private int WordStartBefore(int index)
    {
        var i = index;
        while (i > 0 && !IsWordChar(_buffer[i - 1])) i--;
        while (i > 0 && IsWordChar(_buffer[i - 1])) i--;
        return i;
    }

    private int WordEndAfter(int index)
    {
        var i = index;
        while (i < _buffer.Length && !IsWordChar(_buffer[i])) i++;
        while (i < _buffer.Length && IsWordChar(_buffer[i])) i++;
        return i;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    // --- history ---

    private void ResetHistoryNavigation()
    {
        _historyIndex = history.Entries.Count;
        _draft = null;
    }

    /// <summary>Up/Down through earlier lines that start with what was typed before navigating.</summary>
    private void HistoryStep(int direction)
    {
        var entries = history.Entries;
        _draft ??= _buffer.ToString();
        var current = _buffer.ToString();

        for (var i = _historyIndex + direction; i >= 0 && i < entries.Count; i += direction)
        {
            if (entries[i].StartsWith(_draft, StringComparison.Ordinal) && entries[i] != current)
            {
                _historyIndex = i;
                Replace(entries[i]);
                return;
            }
        }

        if (direction > 0)
        {
            // Past the newest entry: back to what was being typed.
            _historyIndex = entries.Count;
            Replace(_draft);
        }
    }

    // --- completion ---

    private void Complete()
    {
        if (complete is null) return;

        var line = _buffer.ToString();
        CompletionList? list;
        try
        {
            list = complete(line, _cursor);
        }
        catch
        {
            return; // completion must never break typing
        }

        if (list is null || list.Items.Count == 0) return;

        var typed = line[list.ReplaceStart.._cursor];
        var insert = list.Items.Count == 1 ? list.Items[0] : CommonPrefix(list.Items);

        if (insert.Length > typed.Length || (list.Items.Count == 1 && insert != typed))
        {
            _buffer.Remove(list.ReplaceStart, _cursor - list.ReplaceStart).Insert(list.ReplaceStart, insert);
            _cursor = list.ReplaceStart + insert.Length;
            Render();
            return;
        }

        if (list.Items.Count > 1) ShowList(list.Items);
    }

    private static string CommonPrefix(IReadOnlyList<string> items)
    {
        var prefix = items[0];
        foreach (var item in items)
        {
            var n = 0;
            while (n < prefix.Length && n < item.Length && prefix[n] == item[n]) n++;
            prefix = prefix[..n];
        }

        return prefix;
    }

    /// <summary>Prints the candidates in columns under the line, then redraws the line below them.</summary>
    private void ShowList(IReadOnlyList<string> items)
    {
        MoveCursor(_buffer.Length);
        terminal.Write(Environment.NewLine);

        var shown = items.Take(MaxListed).ToList();
        var columnWidth = shown.Max(i => i.Length) + 2;
        var columns = Math.Max(1, (terminal.Width - 1) / columnWidth);

        var text = new StringBuilder();
        for (var i = 0; i < shown.Count; i++)
        {
            var last = i % columns == columns - 1 || i == shown.Count - 1;
            text.Append(last ? shown[i] : shown[i].PadRight(columnWidth));
            if (last) text.Append(Environment.NewLine);
        }

        if (items.Count > shown.Count) text.Append($"... and {items.Count - shown.Count} more{Environment.NewLine}");
        terminal.Write(text.ToString(), ConsoleColor.DarkGray);

        _startLeft = terminal.CursorLeft;
        _startTop = terminal.CursorTop;
        _rendered = 0;
        Render();
    }

    // --- drawing ---

    /// <summary>Redraws prompt + text from where the prompt started, then places the cursor.</summary>
    private void Render()
    {
        var width = terminal.Width;

        terminal.SetCursor(_startLeft, _startTop);
        terminal.Write(_prompt, _promptColor);
        terminal.Write(_buffer.ToString());

        var length = _prompt.Length + _buffer.Length;
        if (_rendered > length) terminal.Write(new string(' ', _rendered - length));

        // If drawing ran past the bottom, the terminal scrolled: the prompt now starts higher up.
        // Asking the terminal where the cursor is costs a round trip (slow over SSH), so only ask
        // when the text reaches the bottom row, the only time it can have scrolled.
        var end = _startLeft + Math.Max(length, _rendered);
        var expectedRow = _startTop + end / width;
        if (end % width != 0 && expectedRow >= terminal.Height - 1)
        {
            var scrolled = expectedRow - terminal.CursorTop;
            if (scrolled > 0) _startTop -= scrolled;
        }

        _rendered = length;
        MoveCursor(_cursor);
    }

    private void MoveCursor(int index)
    {
        _cursor = Math.Clamp(index, 0, _buffer.Length);
        var width = terminal.Width;
        var absolute = _startLeft + _prompt.Length + _cursor;
        var top = _startTop + absolute / width;

        // The cursor wraps onto a row that doesn't exist yet: scroll by one to make it.
        if (top >= terminal.Height)
        {
            terminal.SetCursor(terminal.Width - 1, terminal.Height - 1);
            terminal.Write(Environment.NewLine);
            _startTop -= top - (terminal.Height - 1);
            top = terminal.Height - 1;
        }

        terminal.SetCursor(absolute % width, top);
    }
}
